using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Tests;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public static class IntegrationTestUtils
{
    public static async Task SetSharedWalletAccessAsync(PlaywrightTester tester, string? storeId = null, bool approved = true)
    {
        storeId ??= tester.StoreId;
        await tester.Page.GotoAsync(new Uri(tester.ServerUri, $"stores/{storeId}/zano/assets").AbsoluteUri);
        var button = tester.Page.Locator("#ZanoWalletAccess");
        var action = await button.EvaluateAsync<string>("e => e.form.action");
        Assert.EndsWith("/zano/wallet-access", action, StringComparison.OrdinalIgnoreCase);
        var post = await tester.Page.RunAndWaitForResponseAsync(() => button.ClickAsync(),
            response => response.Request.Method == "POST" && response.Url == action);
        var location = post.Headers.GetValueOrDefault("location");
        Assert.True(post.Status == 302 && location?.Contains("/zano/assets", StringComparison.OrdinalIgnoreCase) == true,
            $"Wallet approval POST returned {post.Status}, redirect path {location?.Split('?')[0]}.");
        var label = await button.InnerTextAsync(new() { Timeout = 3000 });
        Assert.Contains(approved ? "Revoke" : "Approve", label);
    }

    public static async Task WaitForZanoAsync(PlaywrightTester tester)
    {
        var rpc = tester.Server.PayTester.GetService<ZanoRpcProvider>();
        await TestUtils.EventuallyAsync(async () =>
        {
            await rpc.UpdateSummary("ZANO");
            Assert.True(rpc.IsAvailable("ZANO"), "Zano daemon and pre-opened wallet must be synchronized.");
        }, delay: 120_000);
    }
}