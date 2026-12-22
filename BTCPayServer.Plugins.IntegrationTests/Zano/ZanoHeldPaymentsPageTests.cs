using System.Net;

using BTCPayServer.Plugins.Zano.Services;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoHeldPaymentsPageTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    [Fact]
    public async Task OnlyAServerAdminCanReviewAndApproveHeldPayments()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await s.StartAsync();
        var hold = s.Server.PayTester.GetService<ZanoUnaccountingHold>();
        var page = ZanoUnaccountingHold.ReviewPath;

        await s.RegisterNewUser(true);
        await s.GoToUrl(page);
        Assert.Contains("No payments are on hold", await s.Page.InnerTextAsync("#ZanoNothingHeld"));

        Hold(hold, 1, 2, 3, 4);
        await s.GoToUrl(page);
        var table = await s.Page.InnerTextAsync("#ZanoHeldPayments");
        Assert.Contains("invoice-1", table);
        Assert.Contains("1.5 ZANO", table);
        Assert.Contains("tx-4", table);

        // One more joins while the page is open. It is not covered by the click.
        Hold(hold, 1, 2, 3, 4, 5);
        await s.Page.ClickAsync("#ZanoAcceptLoss");
        var message = await (await s.FindAlertMessage()).InnerTextAsync();
        Assert.Contains("Loss accepted for 4 payments", message);
        Assert.Contains("still on hold: 1 payment", message);
        Assert.Contains("invoice-5", await s.Page.InnerTextAsync("#ZanoHeldPayments"));
        Assert.DoesNotContain("invoice-1", await s.Page.InnerTextAsync("#ZanoHeldPayments"));
        Assert.Contains("invoice-1", await s.Page.InnerTextAsync("#ZanoApprovedPayments"));
        Assert.Equal(4, hold.GetHeld(DateTimeOffset.UtcNow).Count(h => h.Approved));

        // Without the antiforgery token the admin's own session is refused.
        var url = new Uri(s.ServerUri, page).AbsoluteUri;
        var form = s.Page.Context.APIRequest.CreateFormData();
        form.Set("paymentKeys", "ZANO/tx-5#pid");
        var forged = await s.Page.Context.APIRequest.PostAsync(url, new() { Form = form, MaxRedirects = 0 });
        Assert.Equal((int)HttpStatusCode.BadRequest, forged.Status);

        await s.Logout();
        await s.GoToRegister();
        await s.RegisterNewUser();
        await s.AssertPageAccess(false, page);
        form = s.Page.Context.APIRequest.CreateFormData();
        form.Set("paymentKeys", "ZANO/tx-5#pid");
        var refused = await s.Page.Context.APIRequest.PostAsync(url, new() { Form = form, MaxRedirects = 0 });
        Assert.NotInRange(refused.Status, 200, 299);
        Assert.Equal(4, hold.GetHeld(DateTimeOffset.UtcNow).Count(h => h.Approved));
    }

    private static void Hold(ZanoUnaccountingHold hold, params int[] payments) =>
        hold.Decide("wallet", payments.Select(n => new ZanoHeldPayment("ZANO", $"tx-{n}#pid", $"invoice-{n}", "Settled", $"tx-{n}", 1.5m, "ZANO")).ToList(),
            ZanoListener.MaxUnaccountedPerPass, DateTimeOffset.UtcNow);
}