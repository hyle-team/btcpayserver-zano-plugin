using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;

using Microsoft.Extensions.Logging;

using Reason = BTCPayServer.Plugins.Zano.Services.ZanoPaymentReconciliationNotification.Reason;

namespace BTCPayServer.Plugins.Zano.Services
{
    internal enum ZanoWalletAnswer
    {
        // Nothing is decided yet: no answer, the wallet has not read this block, or it has the
        // payment in another block. Changes nothing and is asked again.
        Open,

        // The wallet has the payment in this block, with at least the recorded amount.
        Counted,

        // The wallet has read this block and counts less than that, or nothing.
        NotCounted
    }

    // What the shop's wallet says about payments that are in a block. Read once per poll, for
    // all payments that need it.
    //
    // The daemon proves that a transaction is in a block. Whether the shop can spend what came
    // with it, only the wallet knows. It leaves out an output when an earlier one has the same
    // key, because only one of the two can ever be spent, and an auditable wallet leaves out
    // outputs that are not marked as "no mixing". It decides that when it reads the block. While
    // a transaction waits in the pool, the wallet lists it with everything in it.
    internal sealed class ZanoWalletLedger
    {
        internal const int MaxPaymentIdsPerCall = 500;
        internal const int MaxOlderRowsPerPoll = 20;

        // A block with this many blocks on top of it is not replaced any more.
        internal const int SafeDepth = 10;

        // The wallet keeps an output in its list for this many blocks after it was spent, a week.
        internal const int KeepsSpentOutputs = 7 * 24 * 60;

        private readonly HashSet<string> _asked;
        private readonly ILookup<string, Payment> _payments;
        private readonly Dictionary<string, ZanoTransfer> _mined = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _waiting = new(StringComparer.OrdinalIgnoreCase);

        // payments: the wallet's answer about these payment IDs. wallet has to be read before
        // them, then they include everything up to its height. rows: the history, read before both.
        public ZanoWalletLedger(GetWalletInfoResponse wallet, IEnumerable<string> paymentIds, IEnumerable<Payment> payments, IEnumerable<ZanoTransfer> rows)
        {
            _asked = paymentIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            Height = wallet.CurrentHeight;
            // If it does not say it, its outputs are compared as well. That costs a call.
            WatchOnly = wallet.IsWatchOnly ?? true;
            Address = wallet.Address;
            _payments = payments.Where(p => p.BlockHeight > 0).ToLookup(p => Key(p.TxHash, p.PaymentId), StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows.Where(r => !string.IsNullOrEmpty(r.TxHash)))
            {
                if (row.Height > 0)
                {
                    _mined[row.TxHash] = row;
                }
                else
                {
                    _waiting.Add(row.TxHash);
                }
            }
        }

        // The last block that the wallet has read.
        public long Height { get; }
        public bool WatchOnly { get; }
        public string Address { get; }

        // Only for a watch-only wallet. Null until they are read (see NeedsOutputs).
        public ZanoWalletOutputs Outputs { get; set; }

        // They cannot be read at all. Then the wallet's list alone decides.
        public bool WithoutOutputs { get; set; }

        // A payment ID is hex. The wallet refuses the whole list for one that is not.
        public static bool IsPaymentId(string paymentId)
            => !string.IsNullOrEmpty(paymentId) && paymentId.All(char.IsAsciiHexDigit);

        public static async Task<ZanoWalletLedger> ReadAsync(
            JsonRpcClient walletRpcClient, IEnumerable<string> paymentIds, IEnumerable<ZanoTransfer> rows, CancellationToken cancellationToken)
        {
            var wallet = await walletRpcClient.SendCommandAsync<JsonRpcClient.NoRequestModel, GetWalletInfoResponse>(
                "get_wallet_info", JsonRpcClient.NoRequestModel.Instance, cancellationToken);
            var asked = paymentIds.Where(IsPaymentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var payments = new List<Payment>();
            if (wallet is null)
            {
                throw new InvalidOperationException("The wallet gave no result.");
            }
            foreach (var ids in asked.Chunk(MaxPaymentIdsPerCall))
            {
                var response = await walletRpcClient.SendCommandAsync<GetBulkPaymentsRequest, GetBulkPaymentsResponse>(
                    "get_bulk_payments",
                    new GetBulkPaymentsRequest { PaymentIds = [.. ids], AllowLockedTransactions = true },
                    cancellationToken);
                if (response is null)
                {
                    throw new InvalidOperationException("The wallet gave no result.");
                }
                // The wallet leaves out an empty list.
                payments.AddRange(response.Payments ?? []);
            }
            return new ZanoWalletLedger(wallet, asked, payments, rows);
        }

        // How much of an asset came in is in the wallet's answer, or in the payment's row. It is
        // in the row when the wallet is older than 2.2.2.513, or counts only the ZANO of the
        // payment. A row that is older than the history that was read is asked for by itself.
        // If that fails, this payment stays open, and the others do not wait for it.
        public async Task ReadOlderRowsAsync(
            JsonRpcClient walletRpcClient, IEnumerable<ZanoOpenPayment> payments, ILogger logger, CancellationToken budget, CancellationToken cancellationToken)
        {
            var missing = payments.Where(p => !IsNative(p.AssetId)).OrderBy(p => p.Told)
                .SelectMany(p => _payments[Key(p.TransactionId, p.PaymentId)])
                .Where(p => p.PaymentSubtransfers is not { Count: > 0 } && RowOf(p) is null)
                .Select(p => (p.TxHash, p.BlockHeight)).Distinct().Take(MaxOlderRowsPerPoll).ToList();
            var (failures, error) = (0, "");
            foreach (var (transactionId, height) in missing)
            {
                try
                {
                    var found = await walletRpcClient.SendCommandAsync<SearchForTransactionsRequest, SearchForTransactionsResponse>(
                        "search_for_transactions2",
                        new SearchForTransactionsRequest { TransactionId = transactionId, MinHeight = height, MaxHeight = height },
                        budget);
                    foreach (var row in (found?.In ?? []).Concat(found?.Out ?? []))
                    {
                        _mined[row.TxHash] = row;
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    (failures, error) = (failures + 1, ex.GetType().Name);
                }
            }
            if (failures > 0)
            {
                logger.LogWarning("Zano: the wallet did not say how much of an asset {Count} payments brought ({ErrorType}). It is asked again on the next poll", failures, error);
            }
        }

        // blockHeight is where the daemon has the transaction, amount what BTCPay recorded, in
        // atomic units. Counted is what the wallet counts of it.
        public (ZanoWalletAnswer Answer, decimal Counted) Ask(string transactionId, string paymentId, string assetId, decimal amount, long blockHeight)
        {
            if (blockHeight <= 0 || !_asked.Contains(paymentId))
            {
                return (ZanoWalletAnswer.Open, 0);
            }
            var listed = _payments[Key(transactionId, paymentId)].ToList();
            if (listed.Count == 0)
            {
                // The wallet drops a waiting payment when it reads its block. One that still waits
                // was in no block that the wallet read: it has not followed a reorganization yet.
                var hasReadBlock = Height >= blockHeight && (!_waiting.Contains(transactionId) || Height >= blockHeight + SafeDepth);
                return (hasReadBlock ? ZanoWalletAnswer.NotCounted : ZanoWalletAnswer.Open, 0);
            }
            // In another block: the wallet or the daemon has not followed a reorganization yet.
            var counted = listed.Where(p => p.BlockHeight == blockHeight && IsShown(p)).Select(p => AmountOf(p, assetId)).Max();
            if (counted is null)
            {
                return (ZanoWalletAnswer.Open, 0);
            }
            var spendable = Math.Max(0, counted.Value - (Outputs?.RepeatedAmount(transactionId, assetId) ?? 0));
            return (spendable >= amount ? ZanoWalletAnswer.Counted : ZanoWalletAnswer.NotCounted, spendable);
        }

        // The block in which the wallet has a payment.
        public long? ListedAt(string transactionId, string paymentId)
            => _payments[Key(transactionId, paymentId)].Select(p => (long?)p.BlockHeight).Max();

        // Whether the wallet counts a payment now, in whatever block.
        public bool CountsNow(string transactionId, string paymentId, string assetId, decimal amount)
            => ListedAt(transactionId, paymentId) is { } height
               && Ask(transactionId, paymentId, assetId, amount, height).Answer == ZanoWalletAnswer.Counted;

        // The same for a payment that it did not count before. reason is what was said about it
        // then.
        public bool CountsAgain(string transactionId, string paymentId, string assetId, decimal amount, Reason? reason)
            => CountsNow(transactionId, paymentId, assetId, amount)
               && (!WatchOnly || reason switch
               {
                   // This wallet was not asked before, so the payment is like any other one.
                   Reason.OtherWallet => true,
                   // The earlier output with this key can be gone from a list with gaps because
                   // it was spent, and then this one never can be. Nobody sends two outputs with
                   // one key by accident, so it does no harm if the gap has another reason.
                   Reason.SameKey => Outputs is { Removed: 0 },
                   // A wallet that can spend may have left it out because of its key.
                   _ => Outputs != null
               });

        // Whether an address certainly belongs to another wallet than this one.
        //
        // An address is base58, 11 characters for 8 bytes: a prefix of 2 or 3 bytes, the two
        // public keys of the wallet (64 bytes), then the payment ID or nothing. The prefixes of a
        // wallet's own address and of its integrated ones have the same length. So between the
        // first 11 characters and the end of the keys, both have the same text.
        public bool IsAddressOfAnotherWallet(string address)
        {
            const int start = 11, end = 88;
            return address?.Length >= end && Address?.Length >= end && !address.AsSpan(start..end).SequenceEqual(Address.AsSpan(start..end));
        }

        // The transactions that the wallet lists in blocks for the payment IDs that were asked for.
        public IReadOnlySet<string> Transactions => _payments.SelectMany(g => g).Select(p => p.TxHash).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Those of them that the list of outputs does not show.
        public IEnumerable<string> NotShown => _payments.SelectMany(g => g).Where(p => !IsShown(p)).Select(p => p.TxHash).Distinct();

        // For a watch-only wallet the outputs decide too. They say something about a payment only
        // if they show it with the same amounts. An old one may be missing because it was spent,
        // and what could be spent was good.
        private bool IsShown(Payment payment)
            => !WatchOnly || WithoutOutputs
               || (Outputs != null
                   && (Height - payment.BlockHeight > KeepsSpentOutputs
                       || (Outputs.AmountOf(payment.TxHash, ZanoAssets.NativeAssetId) >= payment.Amount
                           && (payment.PaymentSubtransfers ?? []).All(s => Outputs.AmountOf(payment.TxHash, s.AssetId) >= s.Amount))));

        // Whether the outputs decide about a payment that the wallet lists with this many confirmations.
        public bool NeedsOutputs(string transactionId, string paymentId, long confirmations)
            => WatchOnly && _payments[Key(transactionId, paymentId)].Any(p => Height - p.BlockHeight + 1 >= confirmations);

        private decimal? AmountOf(Payment payment, string assetId)
        {
            if (IsNative(assetId))
            {
                return payment.Amount;
            }
            if (payment.PaymentSubtransfers is { Count: > 0 } subtransfers)
            {
                return subtransfers.Where(s => IsAsset(s.AssetId)).Sum(s => s.Amount);
            }
            // See ReadOlderRowsAsync.
            return RowOf(payment) is { } row
                ? (row.SubtransfersByPid ?? [])
                    .Where(g => string.Equals(g.PaymentId, payment.PaymentId, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(g => g.Subtransfers ?? [])
                    .Where(s => s.IsIncome && IsAsset(s.AssetId))
                    .Sum(s => s.Amount)
                : null;

            bool IsAsset(string other) => string.Equals(other, assetId, StringComparison.OrdinalIgnoreCase);
        }

        // The payment's row in the history, once it is in the same block.
        private ZanoTransfer RowOf(Payment payment)
            => _mined.TryGetValue(payment.TxHash, out var row) && row.Height == payment.BlockHeight ? row : null;

        private static bool IsNative(string assetId) => string.Equals(assetId, ZanoAssets.NativeAssetId, StringComparison.OrdinalIgnoreCase);

        private static string Key(string transactionId, string paymentId) => $"{transactionId}#{paymentId}";
    }
}