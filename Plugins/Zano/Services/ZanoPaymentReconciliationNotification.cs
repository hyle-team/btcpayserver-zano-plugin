using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Configuration;
using BTCPayServer.Controllers;
using BTCPayServer.Services.Notifications;

using Microsoft.AspNetCore.Routing;

namespace BTCPayServer.Plugins.Zano.Services
{
    // Merchant-facing signal for reconciliation events. BTCPay has no path out of Settled,
    // so a closed invoice keeps its status; without this the
    // only trace of a vanished payment would be an Unaccounted row (visible only on
    // explicit inspection) and a server log a hosted merchant never sees. Store-scoped
    // dashboard notifications are the channel BTCPay itself uses for "needs a human"
    // conditions such as external payout approvals.
    public class ZanoPaymentReconciliationNotification : BaseNotification
    {
        private const string TYPE = "zano-payment-reconciliation";

        public enum Kind
        {
            PaymentLost,
            ConfirmationsRegressed,
            PaymentRestored
        }

        internal class Handler : NotificationHandler<ZanoPaymentReconciliationNotification>
        {
            private readonly LinkGenerator _linkGenerator;
            private readonly BTCPayServerOptions _options;

            public Handler(LinkGenerator linkGenerator, BTCPayServerOptions options)
            {
                _linkGenerator = linkGenerator;
                _options = options;
            }

            public override string NotificationType => TYPE;

            public override (string identifier, string name)[] Meta
                => new[] { (TYPE, "Zano payment reconciliation") };

            protected override void FillViewModel(ZanoPaymentReconciliationNotification n, NotificationViewModel vm)
            {
                vm.Identifier = n.Identifier;
                vm.Type = n.NotificationType;
                vm.StoreId = n.StoreId;
                vm.Body = n.EventKind switch
                {
                    Kind.PaymentLost =>
                        $"Zano payment on {State(n)}invoice {n.InvoiceId} disappeared from the chain and mempool " +
                        $"(tx {Short(n.TransactionId)}). {AfterLoss(n.InvoiceStatus)}; review before fulfilling.",
                    Kind.ConfirmationsRegressed =>
                        $"Zano payment on {State(n)}invoice {n.InvoiceId} fell below its confirmation policy " +
                        $"(tx {Short(n.TransactionId)}, {n.Confirmations} conf) — likely a chain reorganization. Review before fulfilling.",
                    // At least one as soon as it is in a block. In the pool, BlockHeight can be the block it had.
                    Kind.PaymentRestored when n.Confirmations > 0 =>
                        $"Previously lost Zano payment on invoice {n.InvoiceId} is back on chain " +
                        $"(tx {Short(n.TransactionId)}, height {n.BlockHeight}, {n.Confirmations} conf) and is back in accounting as {n.RestoredStatus}.",
                    Kind.PaymentRestored =>
                        $"Previously lost Zano payment on invoice {n.InvoiceId} reappeared in the mempool " +
                        $"(tx {Short(n.TransactionId)}, unconfirmed) and is back in accounting as {n.RestoredStatus}.",
                    _ => $"Zano reconciliation event on invoice {n.InvoiceId}."
                };
                vm.ActionLink = _linkGenerator.GetPathByAction(
                    nameof(UIInvoiceController.Invoice), "UIInvoice",
                    new { invoiceId = n.InvoiceId }, _options.RootPath);
            }

            // Notifications of earlier versions do not have the status.
            private static string State(ZanoPaymentReconciliationNotification n)
                => string.IsNullOrEmpty(n.InvoiceStatus) ? "" : $"{n.InvoiceStatus.ToUpperInvariant()} ";

            private static string Short(string tx)
                => string.IsNullOrEmpty(tx) || tx.Length <= 12 ? tx : tx[..8] + "…" + tx[^4..];
        }

        // What a lost payment means for its invoice. BTCPay only takes back the status of an
        // open one (InvoiceWatcher), and not when other payments cover it.
        internal static string AfterLoss(string invoiceStatus) => invoiceStatus switch
        {
            null or "" => "A settled invoice stays settled, an open one can go back to New and expire",
            nameof(Client.Models.InvoiceStatus.New) => "The payment no longer counts, so the invoice can expire",
            nameof(Client.Models.InvoiceStatus.Processing) => "The payment no longer counts, so the invoice can go back to New and expire",
            _ => $"The invoice stays {invoiceStatus.ToLowerInvariant()}"
        };

        public string StoreId { get; set; }
        public string InvoiceId { get; set; }
        public string TransactionId { get; set; }
        public long Confirmations { get; set; }
        public long BlockHeight { get; set; }
        public string RestoredStatus { get; set; }
        public string InvoiceStatus { get; set; }
        public Kind EventKind { get; set; }

        // Distinguishes EPISODES of the same kind for the same payment (e.g. lost,
        // restored, lost again). Set from the persisted episode counters in the
        // payment blob (LossEpisode / RegressionEpisode), so a retried send of the
        // same episode de-duplicates while a genuinely new episode alerts again, and
        // the identifier is stable across crashes and retries.
        public string Episode { get; set; }

        // One per (kind, invoice, tx, episode). BTCPay stores a row for every send and
        // does not de-duplicate on this; repeats are prevented by the alert outbox in the
        // payment row, which removes a record once it is delivered.
        public override string Identifier => $"{TYPE}_{EventKind}_{InvoiceId}_{TransactionId}_{Episode}";
        public override string NotificationType => TYPE;
    }
}