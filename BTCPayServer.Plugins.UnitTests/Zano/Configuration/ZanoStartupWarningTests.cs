using BTCPayServer.Plugins.Zano;

using Microsoft.Extensions.Logging;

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
        var logger = new Log();

        ZanoPlugin.WarnAboutRemoteEndpoints(logger, new Uri(daemon), new Uri(wallet));

        Assert.All(logger.Entries, e => Assert.Equal(LogLevel.Warning, e.Level));
        Assert.Equal(expected.Length, logger.Entries.Count);
        Assert.All(expected.Zip(logger.Entries), pair => Assert.StartsWith(pair.First + " over plain HTTP.", pair.Second.Message));
        // With a watch-only wallet nobody can spend.
        Assert.All(logger.Entries.Where(e => e.Message.Contains("WALLET_DAEMON_URI")), e => Assert.Contains("can spend the coins unless it is a watch-only wallet.", e.Message));
    }

    private sealed class Log : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}