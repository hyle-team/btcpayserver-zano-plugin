using System;
using System.Linq;

namespace BTCPayServer.Plugins.Zano.Payments
{
    public class ZanoOnChainPaymentMethodDetails
    {
        public string PaymentId { get; set; }
        public long? InvoiceSettledConfirmationThreshold { get; set; }
        public string AssetId { get; set; }

        public static string ResolveAssetId(ZanoSpecificBtcPayNetwork network, string savedAssetId)
        {
            if (network.IsNative)
            {
                return string.IsNullOrEmpty(savedAssetId) || string.Equals(savedAssetId, ZanoAssets.NativeAssetId, StringComparison.OrdinalIgnoreCase)
                    ? ZanoAssets.NativeAssetId
                    : null;
            }

            return savedAssetId is { Length: 64 } && savedAssetId.All(Uri.IsHexDigit)
                   && !string.Equals(savedAssetId, ZanoAssets.NativeAssetId, StringComparison.OrdinalIgnoreCase)
                ? savedAssetId.ToLowerInvariant()
                : null;
        }
    }
}