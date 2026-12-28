using System.Globalization;

using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services.Invoices;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoPaymentsTableTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    // BTCPay's summary above the table counts the payments that are Processing or Settled.
    [Fact]
    public async Task ALostPaymentLooksLostUntilItComesBack()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await ZanoReceiptTests.StartAsync(s);
        var id = await s.CreateInvoice(amount: 7, currency: "ZANO");
        var invoice = await s.Server.PayTester.InvoiceRepository.GetInvoice(id);
        var payments = s.Server.PayTester.GetService<PaymentService>();
        var handler = (ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PaymentTypes.CHAIN.GetPaymentMethodId("ZANO")];
        PaymentEntity? lost = null;
        foreach (var (amount, status, confirmations) in new[] { (1, PaymentStatus.Processing, 3), (2, PaymentStatus.Settled, 12), (4, PaymentStatus.Unaccounted, 12) })
        {
            lost = await payments.AddPayment(new PaymentData
            {
                Id = $"tx{amount}#pid",
                InvoiceDataId = id,
                Currency = "ZANO",
                Amount = amount,
                Created = DateTimeOffset.UtcNow.AddMinutes(amount),
                Status = status
            }.Set(invoice, handler, new ZanoPaymentData
            {
                TransactionId = $"tx{amount}",
                PaymentId = "pid",
                AssetId = ZanoAssets.NativeAssetId,
                ConfirmationCount = confirmations,
                InvoiceSettledConfirmationThreshold = 10
            }));
        }

        await s.GoToInvoice(id);
        Assert.Equal(3, Amount(await s.Page.Locator(".invoice-payments tbody tr td").Last.TextContentAsync()));
        await AssertRow(0, "3 / 10", 1, counts: true);
        await AssertRow(1, "10 / 10", 2, counts: true);
        await AssertRow(2, "No longer counted", 4, counts: false);

        // The list of invoices has the same table, folded up.
        await s.GoToInvoices(s.StoreId);
        await AssertRow(2, "No longer counted", 4, counts: false);

        lost!.Status = PaymentStatus.Settled;
        await payments.UpdatePayments([lost]);
        await s.GoToInvoice(id);
        await AssertRow(2, "10 / 10", 4, counts: true);

        async Task AssertRow(int n, string confirmations, int amount, bool counts)
        {
            var row = s.Page.Locator("section:has(> h5:text-is('Zano Payments')) tbody tr").Nth(n);
            var paid = row.Locator(".payment-value span");
            Assert.Equal(confirmations, (await row.Locator("td").Nth(3).TextContentAsync())?.Trim());
            Assert.Equal(amount, Amount(await paid.TextContentAsync()));
            Assert.Equal(counts, await paid.GetAttributeAsync("class") == "text-success");
            Assert.Equal(!counts, (await row.GetAttributeAsync("style"))?.Contains("line-through") is true);
        }

        static decimal Amount(string? text) => decimal.Parse(text!.Trim().Split(' ')[0], CultureInfo.InvariantCulture);
    }
}