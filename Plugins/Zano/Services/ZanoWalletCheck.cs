using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Data;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Zano.Services
{
    // A payment that the wallet still has to confirm. Confirmations is how many it has when the
    // outputs of a watch-only wallet decide about it. Told: the shop already heard that the
    // wallet does not count it.
    internal readonly record struct ZanoOpenPayment(
        string InvoiceId, string TransactionId, string PaymentId, string AssetId, long Confirmations, bool Told = false);

    // A recorded payment that the wallet does not count, or only Counted (atomic units) of it.
    // BlockHeight: where the daemon has it. SameKey: because an earlier output has the same key.
    internal sealed record ZanoRefusedPayment(
        string Key, string CryptoCode, InvoiceEntity Invoice, PaymentEntity Payment, long BlockHeight, decimal Counted, bool SameKey);

    // What is remembered about a wallet between polls. In memory only: a restart starts the
    // counting again, which delays a message by PollsToBeSure polls and changes nothing else.
    internal sealed class ZanoWalletMemory
    {
        // How many polls in a row the wallet has left out a payment.
        private readonly Dictionary<string, int> _notCounted = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _logged = new(StringComparer.OrdinalIgnoreCase);

        public int CountNotCounted(string key) => _notCounted[key] = _notCounted.GetValueOrDefault(key) + 1;
        public void Forget(string key) => _notCounted.Remove(key);

        public void Retain(IReadOnlySet<string> keys)
        {
            foreach (var gone in _notCounted.Keys.Where(k => !keys.Contains(k)).ToList())
            {
                _notCounted.Remove(gone);
            }
        }

        public bool IsFirst(string message) => _logged.Add(message);

        public DateTimeOffset OutputsReadAt { get; set; }
        public int OutputsFailures { get; set; }

        // Until then the outputs are not asked for, because they could not be read.
        public DateTimeOffset NoOutputsUntil { get; set; }

        // When payments that the shop was told about are looked at again, if there is no other reason.
        public DateTimeOffset NextToldPayments { get; set; }

        // When the wallet is asked again although no payment needs it.
        public DateTimeOffset NextRoutineRead { get; set; }

        // What ZanoWalletOutputs found spent. The only thing here that a restart must not forget.
        public Dictionary<string, string> SpentOutputs { get; set; }
    }

    // Asks the shop's wallet, once per poll, about every payment that it still has to confirm.
    // A payment that needs confirmations settles only when the wallet counts it too.
    //
    // No answer changes nothing and is asked again on the next poll. A payment counts as
    // refused after PollsToBeSure polls in which the daemon had it in a block, the wallet had
    // read that block, and did not count it. Polls without an answer are not counted and do not
    // start the count again.
    internal sealed class ZanoWalletCheck
    {
        internal const int PollsToBeSure = 5;

        // After this many failures in a row, payments to a watch-only wallet settle without the
        // comparison of its outputs, until it is tried again.
        internal const int MaxOutputsFailures = 3;
        internal static readonly TimeSpan OutputsRetryInterval = TimeSpan.FromHours(1);

        // A payment the shop was told about does not need the long list on every poll, and on a
        // closed invoice it does not need every poll.
        internal static readonly TimeSpan ToldPaymentsInterval = TimeSpan.FromMinutes(10);

        // Often enough to see every spent output of a watch-only wallet before it is removed.
        internal static readonly TimeSpan RoutineInterval = TimeSpan.FromDays(1);

        private const int MethodNotFoundRpcErrorCode = -32601;

        private readonly ZanoWalletMemory _memory;
        private readonly HashSet<string> _asked = new(StringComparer.OrdinalIgnoreCase);

        internal ZanoWalletCheck(ZanoWalletLedger ledger, ZanoWalletMemory memory, bool mayRefuse)
        {
            Ledger = ledger;
            _memory = memory;
            MayRefuse = mayRefuse;
        }

        // Null when nothing was asked, or the wallet did not answer.
        public ZanoWalletLedger Ledger { get; }
        public List<ZanoRefusedPayment> Refused { get; } = [];

        // False when this poll cannot tell that the wallet leaves out a payment.
        public bool MayRefuse { get; }

        // Whether the wallet's word on a payment in this block stands: nothing that comes before
        // it can change any more.
        public bool IsFinal(long blockHeight)
            => MayRefuse && Ledger.Height >= blockHeight + ZanoWalletLedger.SafeDepth && (!Ledger.WatchOnly || Ledger.Outputs != null);

        public static async Task<ZanoWalletCheck> StartAsync(
            JsonRpcClient walletRpcClient, ZanoWalletMemory memory, IReadOnlyCollection<ZanoOpenPayment> payments, IReadOnlyCollection<ZanoTransfer> rows, bool mayRefuse,
            DateTimeOffset now, ILogger logger, CancellationToken budget, CancellationToken cancellationToken)
        {
            foreach (var payment in payments.Where(p => !ZanoWalletLedger.IsPaymentId(p.PaymentId) && memory.IsFirst(p.TransactionId)))
            {
                logger.LogWarning(
                    "Zano: the payment {Tx} on invoice {InvoiceId} has no valid payment ID, so the wallet cannot be asked about it and it does not settle",
                    payment.TransactionId, payment.InvoiceId);
            }
            var paymentIds = payments.Select(p => p.PaymentId).Where(ZanoWalletLedger.IsPaymentId).ToList();
            var isRoutine = now >= memory.NextRoutineRead;
            if (paymentIds.Count == 0 && !isRoutine)
            {
                return new ZanoWalletCheck(null, memory, false);
            }
            if (isRoutine)
            {
                // Tried again then, if the wallet does not answer now.
                memory.NextRoutineRead = now + OutputsRetryInterval;
            }
            try
            {
                var ledger = await ZanoWalletLedger.ReadAsync(walletRpcClient, paymentIds, rows, budget);
                if (!ledger.WatchOnly)
                {
                    memory.NextRoutineRead = now + RoutineInterval;
                }
                else if (isRoutine
                         || payments.Any(p => ledger.NeedsOutputs(p.TransactionId, p.PaymentId, p.Confirmations)
                                              && (!p.Told || now - memory.OutputsReadAt >= ToldPaymentsInterval)))
                {
                    await ReadOutputsAsync(walletRpcClient, ledger, memory, now, logger, budget, cancellationToken);
                }
                // The last question, because all other payments have their answer without it.
                await ledger.ReadOlderRowsAsync(walletRpcClient, payments, logger, budget, cancellationToken);
                return new ZanoWalletCheck(ledger, memory, mayRefuse);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Zano: the wallet did not say which payments it counts ({ErrorType}). Payments that wait for it are checked again on the next poll", ex.GetType().Name);
                return new ZanoWalletCheck(null, memory, false);
            }
        }

        // The wallet's word on a payment that the daemon has in blockHeight. payment is null
        // while it is not recorded yet; amount is what is or will be recorded, in atomic units.
        public ZanoWalletAnswer Ask(
            string key, string cryptoCode, InvoiceEntity invoice, PaymentEntity payment, ZanoPaymentData details, string assetId, decimal amount, long blockHeight)
        {
            if (Ledger is null)
            {
                return ZanoWalletAnswer.Open;
            }
            var (answer, counted) = Ledger.Ask(details.TransactionId, details.PaymentId, assetId, amount, blockHeight);
            if (answer == ZanoWalletAnswer.Counted)
            {
                StartCountAgain(key);
            }
            // Once per poll, also for a payment that is looked at twice.
            else if (answer == ZanoWalletAnswer.NotCounted && MayRefuse && payment != null && _asked.Add(key)
                     && _memory.CountNotCounted(key) >= PollsToBeSure)
            {
                Refused.Add(new ZanoRefusedPayment(key, cryptoCode, invoice, payment, blockHeight, counted,
                    Ledger.Outputs?.RepeatedAmount(details.TransactionId, assetId) > 0));
            }
            return answer;
        }

        // The wallet counts the payment, so the polls before this one do not matter any more.
        public void StartCountAgain(string key) => _memory.Forget(key);

        // The shop has connected another wallet since. This one cannot know the payment, and
        // that says nothing against it.
        public bool IsSettledWithAnotherWallet(PaymentEntity payment)
            => payment is { Status: PaymentStatus.Settled } && Ledger?.IsAddressOfAnotherWallet(payment.Destination) is true;

        private static async Task ReadOutputsAsync(
            JsonRpcClient walletRpcClient, ZanoWalletLedger ledger, ZanoWalletMemory memory,
            DateTimeOffset now, ILogger logger, CancellationToken budget, CancellationToken cancellationToken)
        {
            if (now < memory.NoOutputsUntil)
            {
                ledger.WithoutOutputs = true;
                return;
            }
            try
            {
                ledger.Outputs = await ZanoWalletOutputs.ReadAsync(walletRpcClient, ledger.Transactions, memory.SpentOutputs, budget);
                memory.OutputsReadAt = now;
                memory.NextRoutineRead = now + RoutineInterval;
                memory.OutputsFailures = 0;
                memory.NoOutputsUntil = default;
                if (ledger.Outputs.RemovedUnseen > 0 && memory.IsFirst("removed"))
                {
                    logger.LogWarning(
                        "Zano: the watch-only wallet has removed spent outputs from its list before the plugin read it, at least {Count}. The plugin does not know them. Look at large payments in the wallet that can spend",
                        ledger.Outputs.RemovedUnseen);
                }
                foreach (var transactionId in ledger.NotShown.Where(tx => memory.IsFirst($"not shown {tx}")))
                {
                    logger.LogWarning("Zano: the watch-only wallet counts the payment {Tx}, but its list of outputs does not show it. It settles when it does", transactionId);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                memory.OutputsFailures++;
                if (memory.OutputsFailures < MaxOutputsFailures && ex is not JsonRpcClient.JsonRpcApiException { Error.Code: MethodNotFoundRpcErrorCode })
                {
                    return;
                }
                memory.NoOutputsUntil = now + OutputsRetryInterval;
                ledger.WithoutOutputs = true;
                logger.LogWarning(
                    "Zano: the watch-only wallet did not return its outputs ({ErrorType}). For the next {Minutes} minutes payments settle without the check whether another payment has the same key. Look at large payments in the wallet that can spend",
                    ex.GetType().Name, (int)OutputsRetryInterval.TotalMinutes);
            }
        }
    }
}