using System.Collections.Generic;
using System.Linq;

using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

namespace BTCPayServer.Plugins.Zano.Payments
{
    public class ZanoCheckoutModelExtension : ICheckoutModelExtension
    {
        private readonly BTCPayNetworkBase _network;
        private readonly PaymentMethodHandlerDictionary _handlers;
        private readonly IPaymentLinkExtension paymentLinkExtension;

        public ZanoCheckoutModelExtension(
            PaymentMethodId paymentMethodId,
            IEnumerable<IPaymentLinkExtension> paymentLinkExtensions,
            BTCPayNetworkBase network,
            PaymentMethodHandlerDictionary handlers)
        {
            PaymentMethodId = paymentMethodId;
            _network = network;
            _handlers = handlers;
            paymentLinkExtension = paymentLinkExtensions.Single(p => p.PaymentMethodId == PaymentMethodId);
        }
        public PaymentMethodId PaymentMethodId { get; }

        public string Image => _network.CryptoImagePath;
        public string Badge =>
            _network is ZanoSpecificBtcPayNetwork zn && !zn.IsNative
                ? zn.AssetTicker
                : "";

        public void ModifyCheckoutModel(CheckoutModelContext context)
        {
            if (context is not { Handler: ZanoPaymentMethodHandler handler })
            {
                return;
            }
            context.Model.CheckoutBodyComponentName = BitcoinCheckoutModelExtension.CheckoutBodyComponentName;
            // The invoice can have payments in other coins too. Of its own ones the page names
            // the confirmations of the one that has to wait longest.
            var details = context.InvoiceEntity.GetPayments(true)
                    .Where(p => p.PaymentMethodId == PaymentMethodId)
                    .Select(p => p.GetDetails<ZanoPaymentData>(handler))
                    .Where(p => p is not null)
                    .MaxBy(p => Required(p) - p.ConfirmationCount);
            if (details is not null)
            {
                context.Model.ReceivedConfirmations = details.ConfirmationCount;
                context.Model.RequiredConfirmations = (int)Required(details);
            }

            context.Model.InvoiceBitcoinUrl = paymentLinkExtension.GetPaymentLink(context.Prompt, context.UrlHelper);
            context.Model.InvoiceBitcoinUrlQR = context.Model.InvoiceBitcoinUrl;

            long Required(ZanoPaymentData payment) => ZanoListener.ConfirmationsRequired(payment, context.InvoiceEntity.SpeedPolicy);
        }
    }
}