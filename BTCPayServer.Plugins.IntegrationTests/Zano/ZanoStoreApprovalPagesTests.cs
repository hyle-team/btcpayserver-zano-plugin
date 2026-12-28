using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;

using Microsoft.Playwright;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoStoreApprovalPagesTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    [Fact]
    public async Task NoPageShowsAStoreAsEnabledBeforeItsApproval()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        string[] codes = ["ZANO", "ZANOQAASSET"];
        await SetUpWithoutApprovalAsync(s, codes);

        foreach (var code in codes)
        {
            await OpenAsync(s, code);
            Assert.Equal("Enable after approval", await EnabledLabelAsync(s));
            Assert.Contains($"offer no {code} until a server admin approves", await s.Page.Locator("#ZanoApprovalMissing").InnerTextAsync());
            await AssertDotAsync(s, code, "pending", "Not approved");
        }

        // Saving the page does not change that, and the page still remembers what the store wants.
        await s.Page.ClickAsync("#SaveButton");
        Assert.Equal("Enable after approval", await EnabledLabelAsync(s));
        Assert.True(await s.Page.IsCheckedAsync("#Enabled"));

        await s.Page.ClickAsync("#ZanoApprovalMissing a");
        Assert.EndsWith($"/stores/{s.StoreId}/zano/assets", s.Page.Url);
        Assert.Contains("New invoices offer no Zano asset until you approve it.", await s.Page.ContentAsync());
        Assert.Equal("Allowed", await s.Page.Locator("table th").First.InnerTextAsync());

        await IntegrationTestUtils.SetSharedWalletAccessAsync(s);
        Assert.DoesNotContain("until you approve it", await s.Page.ContentAsync());
        foreach (var code in codes)
        {
            await OpenAsync(s, code);
            Assert.Equal("Enabled", await EnabledLabelAsync(s));
            Assert.True(await s.Page.IsCheckedAsync("#Enabled"));
            Assert.Equal(0, await s.Page.Locator("#ZanoApprovalMissing").CountAsync());
            await AssertDotAsync(s, code, "enabled", null);
        }

        await IntegrationTestUtils.SetSharedWalletAccessAsync(s, approved: false);
        await AssertDotAsync(s, "ZANO", "pending", "Not approved");
    }

    [Fact]
    public async Task AnAdminWhoIsNoMemberFindsTheApprovalInTheMenu()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await s.StartAsync();
        var entry = s.Page.Locator("a.nav-link[href$='/zano/assets']");
        var admin = await s.RegisterNewUser(true);
        await s.CreateNewStore();
        Assert.Equal(1, await entry.CountAsync()); // a member finds it under "Wallets"
        await s.Logout();

        await s.GoToRegister();
        await s.RegisterNewUser();
        await s.CreateNewStore();
        Assert.Equal(0, await entry.CountAsync()); // a store owner without admin rights cannot approve
        await s.Logout();

        await s.LogIn(admin);
        await s.Page.Locator("#menu-item-Account").WaitForAsync();
        await s.GoToUrl($"/stores/{s.StoreId}/index");
        await entry.ClickAsync();
        await s.Page.ClickAsync("#ZanoWalletAccess");
        await Assertions.Expect(s.Page.Locator("#ZanoWalletAccess")).ToHaveTextAsync("Revoke shared wallet access");
        Assert.EndsWith($"/stores/{s.StoreId}/zano/assets", s.Page.Url);
    }

    // The state that a version without approvals leaves behind.
    private static async Task SetUpWithoutApprovalAsync(PlaywrightTester s, string[] codes)
    {
        var handlers = s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>();
        var store = await s.Server.PayTester.StoreRepository.FindStore(s.StoreId);
        Assert.NotNull(store);
        foreach (var code in codes)
        {
            store.SetPaymentMethodConfig(handlers[PaymentTypes.CHAIN.GetPaymentMethodId(code)], new ZanoPaymentPromptDetails());
        }
        await s.Server.PayTester.StoreRepository.UpdateStore(store);
    }

    private static Task OpenAsync(PlaywrightTester s, string code) =>
        s.Page.GotoAsync(new Uri(s.ServerUri, $"stores/{s.StoreId}/zano/{code}").AbsoluteUri);

    private static Task<string> EnabledLabelAsync(PlaywrightTester s) => s.Page.Locator("label[for='Enabled']").InnerTextAsync();

    private static async Task AssertDotAsync(PlaywrightTester s, string code, string status, string? title)
    {
        var entry = s.Page.Locator($"a.nav-link[href$='/zano/{code}']");
        Assert.Contains($"btcpay-status--{status}", await entry.Locator(".btcpay-status").GetAttributeAsync("class"));
        Assert.Equal(title, await entry.GetAttributeAsync("title"));
    }
}