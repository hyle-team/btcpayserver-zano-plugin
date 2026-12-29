using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Configuration;
using BTCPayServer.Controllers;
using BTCPayServer.Services.Notifications;

using Microsoft.AspNetCore.Routing;

namespace BTCPayServer.Plugins.Zano.Services
{
    // For the store: a payment has arrived, but the plugin cannot credit it.
    public class ZanoPaymentNotCreditedNotification : BaseNotification
    {
        private const string TYPE = "zano-payment-not-credited";

        internal class Handler(LinkGenerator linkGenerator, BTCPayServerOptions options) : NotificationHandler<ZanoPaymentNotCreditedNotification>
        {
            public override string NotificationType => TYPE;

            public override (string identifier, string name)[] Meta => [(TYPE, "Zano payment not credited")];

            protected override void FillViewModel(ZanoPaymentNotCreditedNotification notification, NotificationViewModel vm)
            {
                vm.Identifier = notification.Identifier;
                vm.Type = notification.NotificationType;
                vm.StoreId = notification.StoreId;
                vm.Body = notification.Text;
                vm.ActionLink = linkGenerator.GetPathByAction(nameof(UIInvoiceController.Invoice), "UIInvoice",
                    new { invoiceId = notification.InvoiceId }, options.RootPath);
            }
        }

        public string StoreId { get; set; }
        public string InvoiceId { get; set; }
        public string Text { get; set; }
        public override string Identifier => TYPE;
        public override string NotificationType => TYPE;
    }
}