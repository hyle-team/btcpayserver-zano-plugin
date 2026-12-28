using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services.Invoices;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Payments;

// The Zano desktop wallet opens a payment only if the link names address, amount and asset.
public class ZanoPaymentLinkTests
{
    // What an invoice has saved: early versions of the plugin wrote no asset, the later ones write it.
    [Trait("Category", "Unit")]
    [Theory]
    [InlineData("""{"paymentId":"00000000000000a1"}""")]
    [InlineData("""{"paymentId":"00000000000000a1","assetId":"d6329b5b1f7c0805b5c345f4957554002a2f557845f64d7645dae0e051a6498a"}""")]
    public void TheLinkOfAZanoInvoiceNamesZano(string saved)
    {
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        var link = new ZanoPaymentLinkExtension(method, new ZanoSpecificBtcPayNetwork
        {
            CryptoCode = "ZANO",
            Divisibility = 12,
            UriScheme = "zano",
            AssetId = ZanoAssets.NativeAssetId,
            IsNative = true
        });
        var invoice = new InvoiceEntity { Currency = "ZANO", Price = 2.5m };
        invoice.AddRate(new("ZANO", "ZANO"), 1m);
        invoice.SetPaymentPrompt(method, new PaymentPrompt { Currency = "ZANO", Divisibility = 12, Destination = "iZaddress", Details = JObject.Parse(saved) });

        Assert.Equal("zano:action=send&address=iZaddress&amount=2.5&asset_id=d6329b5b1f7c0805b5c345f4957554002a2f557845f64d7645dae0e051a6498a",
            link.GetPaymentLink(invoice.GetPaymentPrompt(method)!, null));
    }
}