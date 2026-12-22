using System.Net;

using BTCPayServer.Client.Models;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

public class ZanoReconciliationGuardTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    // Late payments: an expired or invalid invoice is scanned only while its monitoring window is open.
    [Theory]
    [InlineData(InvoiceStatus.Expired, 60, true)]
    [InlineData(InvoiceStatus.Expired, -1, false)]
    [InlineData(InvoiceStatus.Expired, 0, false)]
    [InlineData(InvoiceStatus.New, 60, false)]
    [InlineData(InvoiceStatus.Settled, 60, false)]
    [InlineData(InvoiceStatus.Processing, 60, false)]
    [InlineData(InvoiceStatus.Invalid, 60, true)]
    [InlineData(InvoiceStatus.Invalid, 0, false)]
    public void AcceptsLatePayment_OnlyExpiredOrInvalidInsideMonitoringWindow(InvoiceStatus status, int monitoringSecondsLeft, bool expected)
    {
        Assert.Equal(expected, ZanoListener.AcceptsLatePayment(status, Now.AddSeconds(monitoringSecondsLeft), Now));
    }

    [Theory]
    [InlineData("1800000060", true)]
    [InlineData("1799999999", false)]
    [InlineData("1800000000", false)]
    [InlineData(null, true)]
    [InlineData("2026-12-21T19:00:00Z", true)]
    public void MayStillAcceptLatePayment_ReadsUnixSecondsAndKeepsUnparseableRows(string? raw, bool expected)
    {
        Assert.Equal(expected, ZanoListener.MayStillAcceptLatePayment(raw, Now));
    }

    // Chain anchor selection: newest confirmed transfer at least 10 blocks deep;
    // the oldest confirmed one when none is that deep; none without a confirmed row.
    [Fact]
    public void SelectChainAnchor_PicksNewestDeepConfirmedTransfer()
    {
        var transfers = new[] { Tx('a', 0), Tx('b', 950), Tx('c', 985), Tx('d', 995), Tx('e', 999) };
        Assert.Equal(985, ZanoListener.SelectChainAnchor(transfers, 1000).Height);
    }

    [Fact]
    public void SelectChainAnchor_FallsBackToOldestConfirmed_WhenNothingIsDeep()
    {
        var transfers = new[] { Tx('a', 998), Tx('b', 995), Tx('c', 0) };
        Assert.Equal(995, ZanoListener.SelectChainAnchor(transfers, 1000).Height);
    }

    [Fact]
    public void SelectChainAnchor_IgnoresPoolRowsAndMalformedHashes()
    {
        Assert.Null(ZanoListener.SelectChainAnchor(new[] { Tx('a', 0), new ZanoTransfer { TxHash = "not-a-hash", Height = 10 } }, 1000));
        Assert.Null(ZanoListener.SelectChainAnchor(Array.Empty<ZanoTransfer>(), 1000));
    }

    [Theory]
    [InlineData(false, null, 985L, false)]  // -14: the daemon does not have the wallet's tx
    [InlineData(true, 985L, 985L, true)]    // same block as the wallet reports
    [InlineData(true, 990L, 985L, false)]   // daemon placed it in another block
    [InlineData(true, -1L, 985L, null)]     // pool only: nothing provable
    [InlineData(true, null, 985L, null)]
    [InlineData(null, null, 985L, null)]    // no answer
    public void ClassifyChainAnchor(bool? exists, long? keeperBlock, long walletHeight, bool? expected)
    {
        Assert.Equal(expected, ZanoListener.ClassifyChainAnchor(exists, keeperBlock, walletHeight));
    }

    // Blast-radius cap: exactly the limit proceeds, one more holds the whole pass.
    [Fact]
    public void ShouldHoldUnaccounting_AboveLimitOnly()
    {
        Assert.False(ZanoListener.ShouldHoldUnaccounting(0));
        Assert.False(ZanoListener.ShouldHoldUnaccounting(1));
        Assert.False(ZanoListener.ShouldHoldUnaccounting(ZanoListener.MaxUnaccountedPerPass));
        Assert.True(ZanoListener.ShouldHoldUnaccounting(ZanoListener.MaxUnaccountedPerPass + 1));
        Assert.True(ZanoListener.ShouldHoldUnaccounting(500));
    }

    // End to end against a fake daemon: a daemon on another chain answers -14 for the
    // wallet's own confirmed transaction and is reported as not following the wallet.
    [Theory]
    [InlineData("missing", false)]
    [InlineData("same", true)]
    [InlineData("other", false)]
    public async Task CheckDaemonFollowsWalletChain_UsesTheDaemonsAnswerForTheAnchor(string daemonView, bool expected)
    {
        using var daemon = new TxDetailsTransport(daemonView, 985);
        using var http = new HttpClient(daemon);
        var listener = CreateListener(http, walletHeight: 1000);
        var transfers = new List<ZanoTransfer> { Tx('c', 985), Tx('e', 999) };

        var result = await listener.CheckDaemonFollowsWalletChainAsync("wallet", "ZANO", transfers,
            new ZanoReconciliationStats(), TestContext.Current.CancellationToken, TestContext.Current.CancellationToken);

        Assert.Equal(expected, result);
        Assert.Equal(1, daemon.Calls);
    }

    [Fact]
    public async Task CheckDaemonFollowsWalletChain_IsInconclusiveWithoutConfirmedTransfers()
    {
        using var daemon = new TxDetailsTransport("same", 985);
        using var http = new HttpClient(daemon);
        var listener = CreateListener(http, walletHeight: 1000);

        var result = await listener.CheckDaemonFollowsWalletChainAsync("wallet", "ZANO", new List<ZanoTransfer> { Tx('a', 0) },
            new ZanoReconciliationStats(), TestContext.Current.CancellationToken, TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.Equal(0, daemon.Calls);
    }

    [Theory]
    [InlineData("http://37.27.100.59:10505", true)]
    [InlineData("http://testnet.zano.org:10505", true)]
    [InlineData("http://127.0.0.1:11211", false)]
    [InlineData("http://localhost:11211", false)]
    [InlineData("http://[::1]:11211", false)]
    [InlineData("http://192.168.1.10:11211", false)]
    [InlineData("http://10.0.0.5:11211", false)]
    [InlineData("http://172.20.0.3:11211", false)]
    [InlineData("http://100.80.1.2:11211", false)]
    [InlineData("http://zanod:11211", false)]
    [InlineData("https://node.example.com:443", false)]
    public void IsRemotePlainHttp(string uri, bool expected)
    {
        Assert.Equal(expected, ZanoPlugin.IsRemotePlainHttp(new Uri(uri)));
    }

    // An empty body or a literal null must surface as a malformed reply, not a
    // NullReferenceException in the client.
    [Theory]
    [InlineData("null")]
    [InlineData("")]
    public async Task JsonRpcClient_EmptyResponse_IsAJsonException(string body)
    {
        using var handler = new FixedTransport(body);
        using var http = new HttpClient(handler);
        var client = new JsonRpcClient(new Uri("http://daemon.invalid"), http);
        await Assert.ThrowsAsync<Newtonsoft.Json.JsonException>(() =>
            client.SendCommandAsync<GetTxDetailsRequest, GetTxDetailsResponse>("get_tx_details",
                new GetTxDetailsRequest { TxHash = new string('a', 64) }, TestContext.Current.CancellationToken));
    }

    private static ZanoTransfer Tx(char hash, long height) => new() { TxHash = new string(hash, 64), Height = height };

    private static ZanoListener CreateListener(HttpClient http, long walletHeight)
    {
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
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(http);
        var rpc = new ZanoRpcProvider(configuration, new EventAggregator(new Logs()), factory.Object, NullLogger<JsonRpcClient>.Instance);
        rpc.Summaries["ZANO"] = new ZanoRpcProvider.ZanoSummary { Synced = true, WalletAvailable = true, WalletHeight = walletHeight };
        return new ZanoListener(null, new EventAggregator(new Logs()), rpc, configuration,
            null, NullLogger<ZanoListener>.Instance, null, null, null);
    }

    private sealed class TxDetailsTransport(string view, long walletHeight) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("get_tx_details", payload["method"]!.Value<string>());
            var hash = payload["params"]!["tx_hash"]!.Value<string>();
            object body = view switch
            {
                "missing" => new { error = new { code = -14, message = "tx is not found" } },
                "same" => new { result = new { status = "OK", tx_info = new { id = hash, keeper_block = walletHeight } } },
                _ => new { result = new { status = "OK", tx_info = new { id = hash, keeper_block = walletHeight + 5 } } }
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Newtonsoft.Json.JsonConvert.SerializeObject(body))
            };
        }
    }

    private sealed class FixedTransport(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}