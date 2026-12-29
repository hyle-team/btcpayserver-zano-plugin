using System.Text;

using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.Services;

using Microsoft.Extensions.Hosting;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoWalletKindPageTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    [Fact]
    public async Task TheSettingsPagesNameTheKindOfWalletThatAnswers()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await s.StartAsync();
        await IntegrationTestUtils.WaitForZanoAsync(s);
        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        // The test sets what the last poll saw, so no other poll may run.
        await s.Server.PayTester.GetService<IEnumerable<IHostedService>>().OfType<ZanoSummaryUpdaterHostedService>()
            .Single().StopAsync(TestContext.Current.CancellationToken);
        var rpc = s.Server.PayTester.GetService<ZanoRpcProvider>();
        var real = rpc.WalletRpcClients;

        // The wallet of the test environment can send.
        Assert.StartsWith("Wallet type: Hot wallet.", await KindAsync("ZANO", null));
        try
        {
            foreach (var code in new[] { "ZANO", "ZANOQAASSET" })
            {
                Assert.StartsWith("Wallet type: Watch-only wallet.", await KindAsync(code, """{"result":{"is_whatch_only":true}}"""));
                Assert.StartsWith("Wallet type: Hot wallet.", await KindAsync(code, """{"result":{"is_whatch_only":false}}"""));
                Assert.Null(await KindAsync(code, """{"result":{"address":"Zx","current_height":7}}"""));
                Assert.Null(await KindAsync(code, """{"error":{"code":-1,"message":"Unavailable"}}"""));
                Assert.Null(await KindAsync(code, """{"result":{"is_whatch_only":false}}""", available: false));
            }
        }
        finally
        {
            rpc.WalletRpcClients = real;
        }

        async Task<string?> KindAsync(string code, string? answer, bool available = true)
        {
            using var http = new HttpClient(new Wallet(answer));
            if (answer != null)
            {
                rpc.WalletRpcClients = real.SetItem(code, new JsonRpcClient(new Uri("http://wallet.invalid"), http));
            }
            rpc.Summaries[code] = new ZanoRpcProvider.ZanoSummary { WalletAvailable = available };
            await s.Page.GotoAsync(new Uri(s.ServerUri, $"stores/{s.StoreId}/zano/{code}").AbsoluteUri);
            Assert.Contains($"Wallet RPC available: {available}", await s.Page.ContentAsync());
            var kind = s.Page.Locator("#ZanoWalletKind");
            return await kind.CountAsync() == 0 ? null : (await kind.InnerTextAsync()).Trim();
        }
    }

    private sealed class Wallet(string? answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(answer ?? "", Encoding.UTF8, "application/json") });
    }
}