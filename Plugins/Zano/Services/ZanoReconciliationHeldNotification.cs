using System.Collections.Generic;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Services.Notifications;

namespace BTCPayServer.Plugins.Zano.Services
{
    // Operator-facing signal that more transactions with settled payments went missing than
    // ZanoListener.LossLimit allows, and that they are on hold. Sent to server admins, not to stores:
    // the hold spans every store on the wallet, and only the operator can fix the daemon or
    // wallet endpoint. It names the invoices, because if the loss is real nobody else tells
    // their merchants.
    public class ZanoReconciliationHeldNotification : BaseNotification
    {
        private const string TYPE = "zano-reconciliation-held";
        internal const int MaxInvoiceIds = 10;

        internal class Handler : NotificationHandler<ZanoReconciliationHeldNotification>
        {
            public override string NotificationType => TYPE;

            public override (string identifier, string name)[] Meta
                => new[] { (TYPE, "Zano payments on hold") };

            protected override void FillViewModel(ZanoReconciliationHeldNotification n, NotificationViewModel vm)
            {
                var one = n.PaymentCount == 1;
                var more = n.InvoiceCount - n.InvoiceIds.Count;
                vm.Identifier = n.Identifier;
                vm.Type = n.NotificationType;
                vm.Body =
                    $"{n.PaymentCount} settled Zano {(one ? "payment is" : "payments are")} missing from the daemon and the wallet. " +
                    $"More than {ZanoListener.LossLimit} transactions went missing within an hour, which usually means a faulty or wrong node, so {(one ? "it stays" : "they stay")} settled. " +
                    "Check that the daemon and the wallet are healthy and on the same chain. " +
                    $"{(n.InvoiceCount == 1 ? "Invoice" : "Invoices")}: {string.Join(", ", n.InvoiceIds)}{(more > 0 ? $" and {more} more" : "")}. " +
                    "The stores were not notified. If the loss is real, tell them: the server log lists each payment with its store, amount and transaction.";
            }
        }

        public int PaymentCount { get; set; }
        public int InvoiceCount { get; set; }
        public List<string> InvoiceIds { get; set; } = [];

        public override string Identifier => TYPE;
        public override string NotificationType => TYPE;
    }
}