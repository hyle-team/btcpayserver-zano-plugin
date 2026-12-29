using System.Globalization;

using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;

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
        await AddPaymentAsync(s, invoice, 1, PaymentStatus.Processing, 3);
        await AddPaymentAsync(s, invoice, 2, PaymentStatus.Settled, 12);
        var lost = await AddPaymentAsync(s, invoice, 4, PaymentStatus.Unaccounted, 12);

        await s.GoToInvoice(id);
        Assert.Equal(3, await SummaryAsync(s));
        await AssertRowAsync(s, 0, "3 / 10", 1);
        await AssertRowAsync(s, 1, "10 / 10", 2);
        await AssertRowAsync(s, 2, "No longer counted", 4, green: false, struck: true);

        // The list of invoices has the same table, folded up.
        await s.GoToInvoices(s.StoreId);
        await AssertRowAsync(s, 2, "No longer counted", 4, green: false, struck: true);

        lost.Status = PaymentStatus.Settled;
        await s.Server.PayTester.GetService<PaymentService>().UpdatePayments([lost]);
        await s.GoToInvoice(id);
        await AssertRowAsync(s, 2, "10 / 10", 4);
    }

    // The notice above the table says that the wallet does not count these payments. The summary
    // goes on counting the one that waits, and a settled one that is one too many for the limit.
    // So their rows are not struck through, but they must not look like good ones.
    [Fact]
    public async Task APaymentThatTheWalletDoesNotCountDoesNotLookGood()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await ZanoReceiptTests.StartAsync(s);
        var id = await s.CreateInvoice(amount: 15, currency: "ZANO");
        var invoice = await s.Server.PayTester.InvoiceRepository.GetInvoice(id);
        var told = new ZanoNotCounted { At = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        await AddPaymentAsync(s, invoice, 1, PaymentStatus.Processing, 12, told);
        await AddPaymentAsync(s, invoice, 2, PaymentStatus.Settled, 12, told);
        await AddPaymentAsync(s, invoice, 4, PaymentStatus.Unaccounted, 12, told);
        await AddPaymentAsync(s, invoice, 8, PaymentStatus.Settled, 12);

        await s.GoToInvoice(id);
        Assert.Equal(3, await s.Page.Locator(".zano-not-counted").CountAsync());
        Assert.Equal(11, await SummaryAsync(s));
        await AssertRowAsync(s, 0, "Not counted by the wallet", 1, green: false);
        await AssertRowAsync(s, 1, "Not counted by the wallet", 2, green: false);
        await AssertRowAsync(s, 2, "No longer counted", 4, green: false, struck: true);
        await AssertRowAsync(s, 3, "10 / 10", 8);
    }

    private static async Task<PaymentEntity> AddPaymentAsync(PlaywrightTester s, InvoiceEntity invoice, int amount, PaymentStatus status, int confirmations, ZanoNotCounted? notCounted = null)
    {
        var handler = (ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[PaymentTypes.CHAIN.GetPaymentMethodId("ZANO")];
        return await s.Server.PayTester.GetService<PaymentService>().AddPayment(new PaymentData
        {
            Id = $"tx{amount}#pid",
            InvoiceDataId = invoice.Id,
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
            InvoiceSettledConfirmationThreshold = 10,
            NotCounted = notCounted
        }));
    }

    private static async Task<decimal> SummaryAsync(PlaywrightTester s)
        => Amount(await s.Page.Locator(".invoice-payments tbody tr td").Last.TextContentAsync());

    private static async Task AssertRowAsync(PlaywrightTester s, int n, string confirmations, int amount, bool green = true, bool struck = false)
    {
        var row = s.Page.Locator("section:has(> h5:text-is('Zano Payments')) tbody tr").Nth(n);
        var paid = row.Locator(".payment-value span");
        Assert.Equal(confirmations, (await row.Locator("td").Nth(3).TextContentAsync())?.Trim());
        Assert.Equal(amount, Amount(await paid.TextContentAsync()));
        Assert.Equal(green, await paid.GetAttributeAsync("class") == "text-success");
        Assert.Equal(struck, (await row.GetAttributeAsync("style"))?.Contains("line-through") is true);
    }

    private static decimal Amount(string? text) => decimal.Parse(text!.Trim().Split(' ')[0], CultureInfo.InvariantCulture);
}