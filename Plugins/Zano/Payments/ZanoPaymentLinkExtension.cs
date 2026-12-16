#nullable enable
using System.Globalization;

using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;

using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Zano.Payments
{
    public class ZanoPaymentLinkExtension : IPaymentLinkExtension
    {
        private readonly ZanoSpecificBtcPayNetwork _network;
        private string? SavedAssetId(PaymentPrompt prompt)
        {
            var details = prompt.Details?.Type == Newtonsoft.Json.Linq.JTokenType.Object
                ? prompt.Details.ToObject<ZanoOnChainPaymentMethodDetails>(BlobSerializer.CreateSerializer().Serializer)
                : null;
            return ZanoOnChainPaymentMethodDetails.ResolveAssetId(_network, details?.AssetId);
        }

        public ZanoPaymentLinkExtension(PaymentMethodId paymentMethodId, ZanoSpecificBtcPayNetwork network)
        {
            PaymentMethodId = paymentMethodId;
            _network = network;
        }
        public PaymentMethodId PaymentMethodId { get; }

        public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper)
        {
            // Canonical Zano deeplink (https://docs.zano.org/docs/use/deeplinks/)
            // accepted by both the desktop wallet (qt-daemon) and the mobile wallet.
            var assetId = SavedAssetId(prompt);
            if (assetId is null)
                return null;

            var due = prompt.Calculate().Due.ToString(CultureInfo.InvariantCulture);
            var uri = $"{_network.UriScheme}:action=send&address={prompt.Destination}&amount={due}";
            if (!_network.IsNative)
            {
                uri += $"&asset_id={assetId}";
            }
            return uri;
        }
    }
}