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

        // Part of the time for the lookups, which keep the rest (see ProbeBudgetPerPass).
        internal static readonly TimeSpan WalletCheckBudget = TimeSpan.FromSeconds(10);

        private Task<ZanoWalletCheck> StartWalletCheckAsync(
            string walletKey, string walletCryptoCode, List<CryptoScanContext> perCrypto, List<MatchedTransfer> transfers,
            (List<ZanoTransfer> Transfers, bool Complete, bool Failed) history, bool? daemonFollowsWalletChain, CancellationToken budget, CancellationToken cancellationToken)
        {
            var memory = _walletMemory.GetOrAdd(walletKey, _ => new ZanoWalletMemory());
            var now = UtcNow;
            var walletHeight = _zanoRpcProvider.Summaries.TryGetValue(walletCryptoCode.ToUpperInvariant(), out var summary) ? summary.WalletHeight : 0;
            var recorded = perCrypto
                .SelectMany(ctx => ctx.ExpandedInvoices.SelectMany(i => i.ExistingPayments.Select(p =>
                    (Key: WorkKey(ctx.CryptoCode, i.Invoice.Id, p.Id), i.Invoice, Payment: p, Details: ctx.Handler.ParsePaymentDetails(p.Details)))))
                .Where(p => p.Details != null && NeedsWallet(p.Payment, p.Details, walletHeight, now))
                .ToList();
            memory.Retain(recorded.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));

            var payments = recorded
                .Select(p => new ZanoOpenPayment(p.Invoice.Id, p.Details.TransactionId, p.Details.PaymentId,
                    IsCountedInItsBlock(p.Details) ? null : ConfirmationsRequired(p.Details, p.Invoice.SpeedPolicy), p.Details.NotCounted != null))
                .Concat(transfers.Where(t => t.Kind is ZanoLookupKind.New or ZanoLookupKind.Late)
                    .Select(t => new ZanoOpenPayment(t.Match.Invoice.Id, t.Candidate.TxHash, t.Candidate.PaymentId, ConfirmationsRequired(new ZanoPaymentData
                    {
                        BlockHeight = t.Candidate.Height,
                        LockTime = t.Candidate.UnlockTime,
                        InvoiceSettledConfirmationThreshold = t.Match.ConfirmationThreshold
                    }, t.Match.Invoice.SpeedPolicy))))
                .ToList();
            // Without the history it is not known whether a payment still waits for the wallet, and
            // a wallet on another chain has read other blocks.
            return ZanoWalletCheck.StartAsync(_zanoRpcProvider.WalletRpcClients[walletCryptoCode], memory, payments, history.Transfers,
                !history.Failed && daemonFollowsWalletChain is not false, now, _logger, budget, cancellationToken);
        }

        // All payments that are not settled, and settled ones until the wallet has counted them
        // in a block that is deep enough to stay. That covers what settled without the wallet:
        // payments accepted without confirmations, and those of older versions.
        private static bool NeedsWallet(PaymentEntity payment, ZanoPaymentData details, long walletHeight, DateTimeOffset now)
            => payment.Status != PaymentStatus.Settled
               || (NeedsReconciliation(payment.Status, details, payment.ReceivedTime, now)
                   && (!IsCountedInItsBlock(details) || walletHeight < details.BlockHeight + ZanoWalletLedger.SafeDepth));

        private static bool IsCountedInItsBlock(ZanoPaymentData details)
            => details.BlockHeight > 0 && details.WalletHeight == details.BlockHeight;

        // Whether the daemon has to say in which block a settled payment is now: the wallet has not
        // counted it in the block on record, or no longer lists it there.
        private static bool IsPlacementOpen(ZanoWalletCheck wallet, PaymentEntity payment, ZanoPaymentData details, DateTimeOffset now)
            => wallet.Ledger is { } ledger && NeedsWallet(payment, details, ledger.Height, now) && !wallet.IsSettledWithAnotherWallet(payment)
               && !(IsCountedInItsBlock(details) && ledger.ListedAt(details.TransactionId, details.PaymentId) == details.BlockHeight);

        // Settled payments that the wallet counts in the block on record. The daemon proved that
        // block when they settled, so it is not asked for this. After an update that is every
        // payment of the last two days, because older versions did not ask the wallet.
        private void StoreCountedPayments(
            ZanoWalletCheck wallet, List<CryptoScanContext> perCrypto, List<(PaymentEntity Payment, InvoiceEntity Invoice)> updated, DateTimeOffset now)
        {
            if (wallet.Ledger is not { } ledger)
            {
                return;
            }
            foreach (var (ctx, invoice, payment) in perCrypto.SelectMany(ctx => ctx.ExpandedInvoices.SelectMany(i => i.ExistingPayments.Select(p => (ctx, i.Invoice, p)))))
            {
                if (payment.Status != PaymentStatus.Settled || ctx.Handler.ParsePaymentDetails(payment.Details) is not { } details
                    || !NeedsWallet(payment, details, ledger.Height, now))
                {
                    continue;
                }
                var assetId = ZanoOnChainPaymentMethodDetails.ResolveAssetId(ctx.Handler.Network, details.AssetId);
                var amount = AtomicAmount(ctx.Handler, invoice, payment);
                if (IsToldAndStillNotCounted(wallet, details, assetId, amount)
                    || ledger.Ask(details.TransactionId, details.PaymentId, assetId, amount, details.BlockHeight).Answer != ZanoWalletAnswer.Counted)
                {
                    continue;
                }
                wallet.StartCountAgain(WorkKey(ctx.CryptoCode, invoice.Id, payment.Id));
                if (IsCountedInItsBlock(details))
                {
                    continue;
                }
                ApplyWalletAnswer(invoice, details, ZanoWalletAnswer.Counted, payment.Status, now);
                RefreshReconciliationActive(details, payment.Status, payment.ReceivedTime, now);
                payment.Details = JToken.FromObject(details, ctx.Handler.Serializer);
                updated.Add((payment, invoice));
            }
        }

        // What BTCPay recorded, in the units of the wallet.
        private static decimal AtomicAmount(ZanoPaymentMethodHandler handler, InvoiceEntity invoice, PaymentEntity payment)
            => ZanoMoney.ToAtomic(payment.Value, invoice.GetPaymentPrompt(payment.PaymentMethodId)?.Divisibility ?? handler.Network.Divisibility);

        // The shop knows that the wallet does not count this payment. The daemon is not asked
        // about it any more. As soon as the wallet counts it, it goes on as usual.
        private static bool IsToldAndStillNotCounted(ZanoWalletCheck wallet, ZanoPaymentData details, string assetId, decimal amount)
            => details.NotCounted != null && wallet.Ledger?.CountsNow(details.TransactionId, details.PaymentId, assetId, amount) is not true;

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

        // Puts the wallet's word into the payment's row. True when the shop had been told that
        // the wallet does not count the payment, and now it does.
        private bool ApplyWalletAnswer(InvoiceEntity invoice, ZanoPaymentData details, ZanoWalletAnswer answer, PaymentStatus status, DateTimeOffset now)
        {
            if (answer != ZanoWalletAnswer.Counted)
            {
                return false;
            }
            details.WalletHeight = details.BlockHeight;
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
        // replaced. That is a settled payment lost, so LossLimit applies. Beyond it the status
        // stays, the shop is told all the same.
        private void TellAboutRefusedPayments(
            ZanoWalletCheck wallet, List<CryptoScanContext> perCrypto, bool allPaymentsLoaded, HashSet<string> unsaved,
            List<(PaymentEntity Payment, InvoiceEntity Invoice)> updated, ZanoReconciliationStats stats, DateTimeOffset now)
        {
            var handlers = perCrypto.ToDictionary(ctx => ctx.CryptoCode, ctx => ctx.Handler, StringComparer.OrdinalIgnoreCase);
            var recentlyLost = perCrypto
                .SelectMany(ctx => ctx.ExpandedInvoices.SelectMany(i => i.ExistingPayments).Select(p => ctx.Handler.ParsePaymentDetails(p.Details)))
                .Count(details => details != null && WentMissingRecently(details, now));
            foreach (var (key, cryptoCode, invoice, payment, counted, sameKey) in wallet.Refused)
            {
                // A payment this pass did not load could be lost too.
                if (unsaved.Contains(key) || (payment.Status == PaymentStatus.Settled && !allPaymentsLoaded))
                {
                    continue;
                }
                var handler = handlers[cryptoCode];
                var details = handler.ParsePaymentDetails(payment.Details);
                if (payment.Status == PaymentStatus.Settled && recentlyLost < LossLimit)
                {
                    recentlyLost++;
                    stats.Unaccounted++;
                    payment.Status = PaymentStatus.Unaccounted;
                    details.UnaccountedAt = now.ToUnixTimeSeconds();
                }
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