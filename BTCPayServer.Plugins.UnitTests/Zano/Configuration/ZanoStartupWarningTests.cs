using System.Net;

using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.Services;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Configuration;

public class ZanoStartupWarningTests
{
    [Theory]
    [InlineData("http://127.0.0.1:11211", "http://127.0.0.1:11212")]
    [InlineData("http://zanod:11211", "http://zano_wallet:11212")]
    [InlineData("https://node.example.com", "https://wallet.example.com")]
    [InlineData("http://203.0.113.5:11211", "http://127.0.0.1:11212", "BTCPAY_ZANO_DAEMON_URI points at 203.0.113.5")]
    [InlineData("http://127.0.0.1:11211", "http://203.0.113.5:11212", "BTCPAY_ZANO_WALLET_DAEMON_URI points at 203.0.113.5")]
    [InlineData("http://node.example.com", "http://wallet.example.com", "BTCPAY_ZANO_DAEMON_URI points at node.example.com", "BTCPAY_ZANO_WALLET_DAEMON_URI points at wallet.example.com")]
    public void EachRemoteEndpointOverPlainHttpIsNamed(string daemon, string wallet, params string[] expected)
    {
        var logger = new Log<ZanoPlugin>();

        ZanoPlugin.WarnAboutRemoteEndpoints(logger, new Uri(daemon), new Uri(wallet));

        Assert.All(logger.Entries, e => Assert.Equal(LogLevel.Warning, e.Level));
        Assert.Equal(expected.Length, logger.Entries.Count);
        Assert.All(expected.Zip(logger.Entries), pair => Assert.StartsWith(pair.First + " over plain HTTP.", pair.Second.Message));
    }

    [Theory]
    [InlineData(null, 1, "")]
    [InlineData(" secret\n", 0, "secret")]
    public async Task AMissingPasswordFileIsAWarning(string? content, int warnings, string password)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            if (content != null)
            {
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, "password"), content, TestContext.Current.CancellationToken);
            }
            var wallet = new Wallet();
            var logger = new Log<ZanoLoadUpService>();
            var configuration = new ZanoConfiguration
            {
                ZanoConfigurationItems = { ["ZANO"] = new ZanoConfigurationItem { DaemonRpcUri = new Uri("http://daemon.invalid"), InternalWalletRpcUri = new Uri("http://wallet.invalid"), WalletDirectory = directory.FullName } }
            };
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(wallet, false));
            var rpc = new ZanoRpcProvider(configuration, new EventAggregator(new BTCPayServer.Logging.Logs()), factory.Object, NullLogger<JsonRpcClient>.Instance);

            await new ZanoLoadUpService(logger, rpc, configuration).StartAsync(TestContext.Current.CancellationToken);

            Assert.Equal(warnings, logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("empty password")));
            Assert.DoesNotContain(logger.Entries, e => e.Level > LogLevel.Warning);
            Assert.Contains($"\"password\":\"{password}\"", wallet.Requests.Single(r => r.Contains("open_wallet")));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class Wallet : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "result": { } }""") };
        }
    }

    private sealed class Log<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}