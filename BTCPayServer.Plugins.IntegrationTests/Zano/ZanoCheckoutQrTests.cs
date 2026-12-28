using System.Globalization;

using BTCPayServer.Client.Models;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoCheckoutQrTests(ITestOutputHelper output) : ZanoIntegrationTestBase(output)
{
    [Theory]
    [InlineData("ZANO", "ZANO", "2.5")]
    [InlineData("ZANOQAASSET", "USD", "1.23")]
    public async Task CheckoutQrMatchesOpenInWallet(string code, string invoiceCurrency, string amountText)
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await ZanoReceiptTests.StartAsync(s);
        var token = TestContext.Current.CancellationToken;
        var method = PaymentTypes.CHAIN.GetPaymentMethodId(code);
        var rpc = s.Server.PayTester.GetService<ZanoRpcProvider>();
        await rpc.UpdateSummary(code);
        Assert.True(rpc.IsAvailable(code));
        var client = await s.AsTestAccount().CreateClient();
        await client.UpdateStorePaymentMethod(s.StoreId, method.ToString(),
            new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject() }, token);

        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);
        var invoice = await client.CreateInvoice(s.StoreId, new CreateInvoiceRequest
        {
            Amount = amount,
            Currency = invoiceCurrency,
            Checkout = new CreateInvoiceRequest.CheckoutOptions
            {
                LazyPaymentMethods = false,
                PaymentMethods = [method.ToString()]
            }
        }, token);
        var repository = s.Server.PayTester.InvoiceRepository;
        var prompt = (await repository.GetInvoice(invoice.Id)).GetPaymentPrompt(method)!;
        var handler = (ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[method];
        var assetId = handler.ParsePaymentPromptDetails(prompt.Details).AssetId;
        var due = prompt.Calculate().Due;
        Assert.Equal(amount, due);
        var dueText = due.ToString(CultureInfo.InvariantCulture);
        var expected = $"zano:action=send&address={prompt.Destination}&amount={dueText}&asset_id={assetId}";

        await s.Page.GotoAsync(s.Link($"/i/{invoice.Id}"));
        var qr = s.Page.Locator(".qr-container[data-qr-value]");
        var qrValue = await qr.GetAttributeAsync("data-qr-value");
        Assert.Equal(expected, qrValue);
        Assert.Equal(qrValue, await s.Page.Locator("#PayInWallet").GetAttributeAsync("href"));
        Assert.Equal(qrValue, await qr.GetAttributeAsync("data-clipboard"));
        Assert.Equal(qrValue, Assert.Single(await client.GetInvoicePaymentMethods(invoice.Id, token: token)).PaymentLink);

        output.WriteLine("ZANO_QR_FIXTURE " + JsonConvert.SerializeObject(new { code, qr = qrValue, amount = amountText, assetId }));

        Assert.Equal(1, await s.Page.Locator("a[href^='zano:']").CountAsync());
    }
}