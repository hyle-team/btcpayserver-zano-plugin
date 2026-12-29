using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Utils;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;

using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zano.Services
{
    // The wallet's part in settling a payment (see ZanoWalletLedger and ZanoWalletCheck).
    public partial class ZanoListener
    {
        private readonly ConcurrentDictionary<string, ZanoWalletMemory> _walletMemory = new(StringComparer.Ordinal);

        private ZanoWalletMemory MemoryOf(string walletKey) => _walletMemory.GetOrAdd(walletKey, _ => new ZanoWalletMemory());

        // Part of the time for the lookups, which keep the rest (see ProbeBudgetPerPass).
        internal static readonly TimeSpan WalletCheckBudget = TimeSpan.FromSeconds(10);

        private async Task<ZanoWalletCheck> StartWalletCheckAsync(
            string walletKey, string walletCryptoCode, List<CryptoScanContext> perCrypto, List<MatchedTransfer> transfers,
            (List<ZanoTransfer> Transfers, bool Complete, bool Failed) history, bool? daemonFollowsWalletChain, CancellationToken budget, CancellationToken cancellationToken)
        {
            var memory = MemoryOf(walletKey);
            memory.SpentOutputs ??= await LoadSpentOutputsAsync();
            var now = UtcNow;
            var recorded = perCrypto
                .SelectMany(ctx => ctx.ExpandedInvoices.SelectMany(i => i.ExistingPayments.Select(p =>
                    (Key: WorkKey(ctx.CryptoCode, i.Invoice.Id, p.Id), i.Invoice, Payment: p, Details: ctx.Handler.ParsePaymentDetails(p.Details), ctx.Handler.Network))))
                .Where(p => p.Details != null && NeedsWallet(p.Payment, p.Details, now))
                .ToList();
            memory.Retain(recorded.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));

            // The outputs of a watch-only wallet decide twice: when a payment has its confirmations,
            // and when nothing can come before it any more. They may have been read earlier, for
            // another payment. That does not replace either of the two.
            var payments = recorded
                .Select(p => new ZanoOpenPayment(p.Invoice.Id, p.Details.TransactionId, p.Details.PaymentId,
                    ZanoOnChainPaymentMethodDetails.ResolveAssetId(p.Network, p.Details.AssetId),
                    p.Payment.Status == PaymentStatus.Settled && IsCountedInItsBlock(p.Details)
                        ? ZanoWalletLedger.SafeDepth + 1
                        : ConfirmationsRequired(p.Details, p.Invoice.SpeedPolicy),
                    p.Details.NotCounted != null))
                .Concat(transfers.Where(t => t.Kind is ZanoLookupKind.New or ZanoLookupKind.Late)
                    .Select(t => new ZanoOpenPayment(t.Match.Invoice.Id, t.Candidate.TxHash, t.Candidate.PaymentId, t.Candidate.AssetId, ConfirmationsRequired(new ZanoPaymentData
                    {
                        BlockHeight = t.Candidate.Height,
                        LockTime = t.Candidate.UnlockTime,
                        InvoiceSettledConfirmationThreshold = t.Match.ConfirmationThreshold
                    }, t.Match.Invoice.SpeedPolicy))))
                .ToList();
            // Without the history it is not known whether a payment still waits for the wallet, and
            // a wallet on another chain has read other blocks.
            var wallet = await ZanoWalletCheck.StartAsync(_zanoRpcProvider.WalletRpcClients[walletCryptoCode], memory, payments, history.Transfers,
                !history.Failed && daemonFollowsWalletChain is not false, now, _logger, budget, cancellationToken);
            if (wallet.Ledger?.Outputs?.NewlySpent is { Count: > 0 } newlySpent)
            {
                await RememberSpentOutputsAsync(memory, newlySpent);
            }
            return wallet;
        }

        // The list has them for a week and is read every day. So if this fails, there is another
        // time, and no payment has to wait for it.
        private async Task RememberSpentOutputsAsync(ZanoWalletMemory memory, Dictionary<string, string> newlySpent)
        {
            try
            {
                var all = memory.SpentOutputs.Concat(newlySpent).ToDictionary();
                await SaveSpentOutputsAsync(all);
                memory.SpentOutputs = all;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Zano: saving the spent outputs of the watch-only wallet failed. It is tried again when they are read the next time");
            }
        }

        // One list for all wallets: a key belongs to one wallet only.
        private const string SpentOutputsSetting = "Zano.SpentOutputs";

        internal virtual async Task<Dictionary<string, string>> LoadSpentOutputsAsync()
            => await _settingsRepository.GetSettingAsync<Dictionary<string, string>>(SpentOutputsSetting) ?? [];

        internal virtual Task SaveSpentOutputsAsync(Dictionary<string, string> outputs)
            => _settingsRepository.UpdateSetting(outputs, SpentOutputsSetting);

        // All payments that are not settled, and settled ones until the wallet has counted them
        // in a block that is deep enough to stay. That covers what settled without the wallet:
        // payments accepted without confirmations, and those of older versions.
        private static bool NeedsWallet(PaymentEntity payment, ZanoPaymentData details, DateTimeOffset now)
            => payment.Status != PaymentStatus.Settled
               || (!(details.WalletFinal && IsCountedInItsBlock(details)) && NeedsReconciliation(payment.Status, details, payment.ReceivedTime, now));

        private static bool IsCountedInItsBlock(ZanoPaymentData details)
            => details.BlockHeight > 0 && details.WalletHeight == details.BlockHeight;

        // A settled payment that waits in the pool, or that the wallet has not counted in a block
        // since. BlockHeight can be the block that it had before a reorganization.
        private static bool WaitsForItsBlock(ZanoPaymentData details)
            => details is { BlockHeight: 0 } or { ConfirmationCount: 0, WalletHeight: null };

        // Whether the daemon has to say in which block a settled payment is now: the wallet has not
        // counted it in the block on record, or no longer lists it there.
        private static bool IsPlacementOpen(ZanoWalletCheck wallet, PaymentEntity payment, ZanoPaymentData details, DateTimeOffset now)
            => wallet.Ledger is { } ledger && NeedsWallet(payment, details, now) && !wallet.IsSettledWithAnotherWallet(payment)
               && !(IsCountedInItsBlock(details) && ledger.ListedAt(details.TransactionId, details.PaymentId) == details.BlockHeight);

        // The wallet's word on settled payments in the block on record. The daemon proved that
        // block when they settled, so it is not asked for this. After an update that is every
        // payment of the last two days, because older versions did not ask the wallet.
        private void StoreWalletAnswers(
            ZanoWalletCheck wallet, List<CryptoScanContext> perCrypto, List<(PaymentEntity Payment, InvoiceEntity Invoice)> updated, DateTimeOffset now)
        {
            if (wallet.Ledger is not { } ledger)
            {
                return;
            }
            foreach (var (ctx, invoice, payment) in perCrypto.SelectMany(ctx => ctx.ExpandedInvoices.SelectMany(i => i.ExistingPayments.Select(p => (ctx, i.Invoice, p)))))
            {
                if (ctx.Handler.ParsePaymentDetails(payment.Details) is not { } details || !NeedsWallet(payment, details, now))
                {
                    continue;
                }
                var assetId = ZanoOnChainPaymentMethodDetails.ResolveAssetId(ctx.Handler.Network, details.AssetId);
                var amount = AtomicAmount(ctx.Handler, invoice, payment);
                if (ledger.CountsNow(details.TransactionId, details.PaymentId, assetId, amount))
                {
                    // Also when the daemon says nothing about the payment in this poll.
                    wallet.StartCountAgain(WorkKey(ctx.CryptoCode, invoice.Id, payment.Id));
                }
                if (payment.Status != PaymentStatus.Settled || IsToldAndStillNotCounted(wallet, details, assetId, amount))
                {
                    continue;
                }
                var answer = ledger.Ask(details.TransactionId, details.PaymentId, assetId, amount, details.BlockHeight).Answer;
                if (answer == ZanoWalletAnswer.Counted)
                {
                    if (IsCountedInItsBlock(details) && !wallet.IsFinal(details.BlockHeight))
                    {
                        continue;
                    }
                    ApplyWalletAnswer(wallet, invoice, details, answer, payment.Status, now);
                }
                else if (answer == ZanoWalletAnswer.NotCounted && IsTakenBack(wallet, payment, details))
                {
                    // The daemon has to say now where the payment is, and the wallet decides again.
                    details.WalletHeight = null;
                }
                else
                {
                    continue;
                }
                RefreshReconciliationActive(details, payment.Status, payment.ReceivedTime, now);
                payment.Details = JToken.FromObject(details, ctx.Handler.Serializer);
                updated.Add((payment, invoice));
            }
        }

        // Whether the wallet counted this payment and does not any more, because another block of
        // the same height has replaced the one on record.
        private static bool IsTakenBack(ZanoWalletCheck wallet, PaymentEntity payment, ZanoPaymentData details)
            => wallet.MayRefuse && IsCountedInItsBlock(details) && !wallet.IsSettledWithAnotherWallet(payment);

        // What BTCPay recorded, in the units of the wallet.
        private static decimal AtomicAmount(ZanoPaymentMethodHandler handler, InvoiceEntity invoice, PaymentEntity payment)
            => ZanoMoney.ToAtomic(payment.Value, invoice.GetPaymentPrompt(payment.PaymentMethodId)?.Divisibility ?? handler.Network.Divisibility);

        // The shop knows that the wallet does not count this payment. The daemon is not asked
        // about it any more. As soon as the wallet counts it, it goes on as usual.
        private static bool IsToldAndStillNotCounted(ZanoWalletCheck wallet, ZanoPaymentData details, string assetId, decimal amount)
            => details.NotCounted != null
               && wallet.Ledger?.CountsAgain(details.TransactionId, details.PaymentId, assetId, amount,
                   ZanoPaymentReconciliationNotification.ReasonOf(details.NotCounted)) is not true;

        private static bool IsToldAndStillNotCounted(ZanoWalletCheck wallet, MatchedTransfer transfer)
            => transfer.Match.ExistingPayments.FirstOrDefault(payment =>
                   string.Equals(payment.Id, $"{transfer.Candidate.TxHash}#{transfer.Candidate.PaymentId}", StringComparison.OrdinalIgnoreCase)) is { } payment
               && transfer.Ctx.Handler.ParsePaymentDetails(payment.Details) is { } details
               && IsToldAndStillNotCounted(wallet, details, transfer.Candidate.AssetId, AtomicAmount(transfer.Ctx.Handler, transfer.Match.Invoice, payment));

        // Whether a payment that the daemon has proven is settled now. It needs its confirmations,
        // and the wallet has to count it in this block. A settled payment stays settled until the
        // shop is told otherwise. A payment in no block has its confirmations only if the shop
        // accepts it without any.
        private bool MaySettle(ZanoPaymentData details, SpeedPolicy speedPolicy, PaymentStatus? current, ZanoWalletAnswer answer)
            => GetStatus(details, speedPolicy)
               && (answer == ZanoWalletAnswer.Counted
                   || current == PaymentStatus.Settled
                   || (details.BlockHeight == 0 && details.NotCounted is null));

        // A payment that the shop was told about can stay like that for good. When nothing else is
        // open any more, it is looked at every ten minutes. A poll in between costs what it costs
        // without the payment.
        private bool IsEarlyForToldPayments(string walletKey, List<CryptoScanContext> perCrypto)
        {
            var now = UtcNow;
            if (perCrypto.Count == 0 || perCrypto.Any(ctx => ctx.ExpandedInvoices.Any(i => i.Invoice.Status is InvoiceStatus.New or InvoiceStatus.Processing
                    || i.ExistingPayments.Any(p => NeedsEveryPoll(p, ctx.Handler.ParsePaymentDetails(p.Details), now)))))
            {
                return false;
            }
            var memory = MemoryOf(walletKey);
            if (now < memory.NextToldPayments)
            {
                return true;
            }
            memory.NextToldPayments = now + ZanoWalletCheck.ToldPaymentsInterval;
            return false;
        }

        // Whether there is another reason to look at this payment of a closed invoice.
        private static bool NeedsEveryPoll(PaymentEntity payment, ZanoPaymentData details, DateTimeOffset now)
        {
            if (details?.NotCounted is null)
            {
                return payment.Status == PaymentStatus.Processing || NeedsReconciliation(payment.Status, details, payment.ReceivedTime, now);
            }
            details.NotCounted = null;
            return NeedsReconciliation(payment.Status, details, payment.ReceivedTime, now);
        }

        // Puts the wallet's word into the payment's row. True when the shop had been told that
        // the wallet does not count the payment, and now it does.
        private bool ApplyWalletAnswer(
            ZanoWalletCheck wallet, InvoiceEntity invoice, ZanoPaymentData details, ZanoWalletAnswer answer, PaymentStatus status, DateTimeOffset now)
        {
            if (answer != ZanoWalletAnswer.Counted)
            {
                return false;
            }
            details.WalletHeight = details.BlockHeight;
            details.WalletFinal = wallet.IsFinal(details.BlockHeight);
            if (details.NotCounted is null)
            {
                return false;
            }
            QueueAlertLogged(invoice, details, ZanoPaymentReconciliationNotification.Kind.CountedLater, status, now);
            details.NotCounted = null;
            _logger.LogInformation("Zano: the wallet now counts the payment {Tx} on invoice {InvoiceId}, the payment is {Status}",
                details.TransactionId, invoice.Id, status);
            return true;
        }

        // The daemon has these payments in a block, the wallet has read it and does not count
        // them. Their status changes only when they had settled before: then they become
        // Unaccounted, as a Bitcoin payment does that was accepted without confirmations and is
        // replaced. LossLimit applies here too, because a wrong wallet counts none of them. A
        // transaction counts once, however many invoices it pays. Lost payments have a limit of
        // their own: there the reason is a wrong daemon, and the one must not use up the other.
        // Beyond the limit the status stays, unless the invoice is still open: there the payment
        // waits for the wallet, so that it cannot complete the invoice. The shop is told in any
        // case.
        private void TellAboutRefusedPayments(
            ZanoWalletCheck wallet, List<CryptoScanContext> perCrypto, bool allPaymentsLoaded, HashSet<string> unsaved,
            List<(PaymentEntity Payment, InvoiceEntity Invoice)> updated, ZanoReconciliationStats stats, DateTimeOffset now)
        {
            if (wallet.Refused.Count == 0)
            {
                return;
            }
            var handlers = perCrypto.ToDictionary(ctx => ctx.CryptoCode, ctx => ctx.Handler, StringComparer.OrdinalIgnoreCase);
            var recentlyRefused = perCrypto
                .SelectMany(ctx => ctx.ExpandedInvoices.SelectMany(i => i.ExistingPayments).Select(p => ctx.Handler.ParsePaymentDetails(p.Details)))
                .Where(details => details != null && WasRefusedRecently(details, now))
                .Select(details => details.TransactionId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, cryptoCode, invoice, payment, blockHeight, counted, sameKey) in wallet.Refused)
            {
                // One that could not be saved must not keep the others from being saved. And a
                // payment this pass did not load could be lost too.
                if (unsaved.Contains(key) || (payment.Status == PaymentStatus.Settled && !allPaymentsLoaded))
                {
                    continue;
                }
                var handler = handlers[cryptoCode];
                var details = handler.ParsePaymentDetails(payment.Details);
                if (payment.Status == PaymentStatus.Settled && (recentlyRefused.Count < LossLimit || recentlyRefused.Contains(details.TransactionId)))
                {
                    recentlyRefused.Add(details.TransactionId);
                    stats.Unaccounted++;
                    payment.Status = PaymentStatus.Unaccounted;
                    details.RefusedAt = now.ToUnixTimeSeconds();
                }
                else if (payment.Status == PaymentStatus.Settled && invoice.Status != InvoiceStatus.Settled)
                {
                    payment.Status = PaymentStatus.Processing;
                }
                // It has its block (see WaitsForItsBlock).
                details.BlockHeight = blockHeight;
                details.ConfirmationCount = Math.Max(1, details.ConfirmationCount);
                details.WalletHeight = null;
                details.NotCounted = new ZanoNotCounted
                {
                    At = now.ToUnixTimeSeconds(),
                    Counted = counted > 0 ? ZanoMoney.FromAtomic(counted, invoice.GetPaymentPrompt(payment.PaymentMethodId)?.Divisibility ?? handler.Network.Divisibility) : null,
                    Reason = sameKey ? ZanoPaymentReconciliationNotification.Reason.SameKey.ToString()
                        : wallet.Ledger.IsAddressOfAnotherWallet(payment.Destination) ? ZanoPaymentReconciliationNotification.Reason.OtherWallet.ToString()
                        : null
                };
                QueueAlertLogged(invoice, details, ZanoPaymentReconciliationNotification.Kind.NotCounted, payment.Status, now);
                _logger.LogCritical(
                    "Zano: the wallet does not count a payment that is in a block. Invoice {InvoiceId}, store {StoreId}, {Amount}, counted {Counted}, tx {Tx}, reason {Reason}. The invoice is {InvoiceStatus}, the payment {Status}. The store is told",
                    invoice.Id, invoice.StoreId, FormatAmount(payment.Value, payment.Currency), FormatAmount(details.NotCounted.Counted ?? 0, payment.Currency),
                    details.TransactionId, details.NotCounted.Reason ?? "not known", invoice.Status, payment.Status);
                RefreshReconciliationActive(details, payment.Status, payment.ReceivedTime, now);
                payment.Details = JToken.FromObject(details, handler.Serializer);
                updated.Add((payment, invoice));
            }
        }

        // The invoice's own log says it too, as for a replaced Bitcoin payment. The notification
        // is the message that must arrive, so a failure here is not repeated.
        private async Task AddInvoiceWarningAsync(ZanoPaymentReconciliationNotification notification)
        {
            try
            {
                await AddInvoiceLogAsync(notification.InvoiceId, ZanoPaymentReconciliationNotification.Handler.TextOf(notification));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Zano: writing to the log of invoice {InvoiceId} failed", notification.InvoiceId);
            }
        }

        internal virtual Task AddInvoiceLogAsync(string invoiceId, string message)
        {
            var logs = new InvoiceLogs();
            logs.Write(message, InvoiceEventData.EventSeverity.Warning);
            return _invoiceRepository.AddInvoiceLogs(invoiceId, logs);
        }

        internal static string FormatAmount(decimal amount, string currency)
            => FormattableString.Invariant($"{amount:0.##################} {currency}");
    }
}