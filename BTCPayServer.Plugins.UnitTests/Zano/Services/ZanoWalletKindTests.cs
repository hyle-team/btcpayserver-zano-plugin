using System.Diagnostics;
using System.Text;

using BTCPayServer.Logging;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

public class ZanoWalletKindTests
{
    [Theory]
    [InlineData("""{"result":{"address":"Zx","current_height":7,"is_whatch_only":true}}""", true)]
    [InlineData("""{"result":{"address":"Zx","current_height":7,"is_whatch_only":false}}""", false)]
    [InlineData("""{"result":{"address":"Zx","current_height":7}}""", null)]
    [InlineData("""{"error":{"code":-32601,"message":"Method not found"}}""", null)]
    [InlineData("""{"id":0}""", null)]
    [InlineData("not json", null)]
    public async Task OnlyAWalletThatSaysItHasAKind(string answer, bool? expected)
    {
        using var http = new HttpClient(new Wallet((_, _) => Task.FromResult(answer)));

        Assert.Equal(expected, await CreateRpc(http).IsWatchOnlyWallet("ZANO", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnExchangedWalletIsSeenWithoutWaitingForAPoll()
    {
        var watchOnly = "false";
        using var http = new HttpClient(new Wallet((_, _) => Task.FromResult("{\"result\":{\"is_whatch_only\":" + watchOnly + "}}")));
        var rpc = CreateRpc(http);
        await rpc.UpdateSummary("ZANO");

        Assert.False(await rpc.IsWatchOnlyWallet("ZANO", TestContext.Current.CancellationToken));
        watchOnly = "true";
        Assert.True(await rpc.IsWatchOnlyWallet("ZANO", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ASilentWalletDoesNotHoldUpThePage()
    {
        using var http = new HttpClient(new Wallet(async (_, cancellation) =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            return "";
        }));
        var watch = Stopwatch.StartNew();

        Assert.Null(await CreateRpc(http).IsWatchOnlyWallet("ZANO", TestContext.Current.CancellationToken));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"took {watch.Elapsed}");
    }

    private static ZanoRpcProvider CreateRpc(HttpClient http)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(http);
        var configuration = new ZanoConfiguration
        {
            ZanoConfigurationItems = new()
            {
                ["ZANO"] = new()
                {
                    DaemonRpcUri = new Uri("http://daemon.invalid"),
                    InternalWalletRpcUri = new Uri("http://wallet.invalid")
                }
            }
        };
        return new ZanoRpcProvider(configuration, new EventAggregator(new Logs()), factory.Object, NullLogger<JsonRpcClient>.Instance);
    }

    private sealed class Wallet(Func<HttpRequestMessage, CancellationToken, Task<string>> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new() { Content = new StringContent(await answer(request, cancellationToken), Encoding.UTF8, "application/json") };
    }
}