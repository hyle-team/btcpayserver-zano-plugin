using System.Net;

using BTCPayServer.Logging;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

public class ZanoWalletHistoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeeingOnePaymentIdDoesNotHideAnOlderReceipt(bool wrongAsset)
    {
        using var transport = new HistoryTransport(
        [
            Row("newer", "invoice-pid", wrongAsset ? "other-asset" : "invoice-asset"),
            .. Enumerable.Range(1, 199).Select(i => Row($"other-{i}", "other-pid")),
            Row("older", "invoice-pid")
        ]);
        using var client = new HttpClient(transport);

        var (transfers, complete, _) = await ReadAsync(client, TestContext.Current.CancellationToken);

        Assert.Contains(transfers, tx => tx.TxHash == "older");
        Assert.Equal(2, transfers.Count(tx => tx.SubtransfersByPid.Any(p => p.PaymentId == "invoice-pid")));
        Assert.Equal(new[] { 0, 200 }, transport.Offsets);
        Assert.True(complete);
    }

    [Fact]
    public async Task FullPagesRespectTheScanCapAndRemainIncomplete()
    {
        using var transport = new HistoryTransport(Rows("tx", 2500));
        using var client = new HttpClient(transport);

        var (transfers, complete, _) = await ReadAsync(client, TestContext.Current.CancellationToken);

        Assert.Equal(2000, transfers.Count);
        Assert.Equal(Enumerable.Range(0, 10).Select(i => i * 200), transport.Offsets);
        Assert.False(complete);
    }

    [Fact]
    public async Task FailedLaterPagePreservesThePrefixWithoutClaimingCompletion()
    {
        using var transport = new HistoryTransport(Rows("tx", 450));
        transport.BeforePage = page => transport.Fails = page == 2;
        using var client = new HttpClient(transport);

        var (transfers, complete, _) = await ReadAsync(client, TestContext.Current.CancellationToken);

        Assert.Equal(200, transfers.Count);
        Assert.Equal(new[] { 0, 200 }, transport.Offsets);
        Assert.False(complete);
    }

    // They are on top of the first page and push its last rows off, without a trace in the
    // offset of the next one.
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(199)]
    [InlineData(200)]
    [InlineData(260)]
    public async Task EveryRowIsReadWhileTransfersWaitForABlock(int waiting)
    {
        using var transport = new HistoryTransport(Rows("tx", 450)) { Waiting = Rows("waiting", waiting) };
        using var client = new HttpClient(transport);

        var (transfers, complete, _) = await ReadAsync(client, TestContext.Current.CancellationToken);

        Assert.Equal(Hashes(transport), transfers.Select(tx => tx.TxHash).Order());
        Assert.True(complete);
    }

    // Between two pages transfers arrive, and waiting ones get their block. Both move the rows
    // of the second page down. Those that go on waiting do not.
    [Theory]
    [InlineData(5, 2, 0)]
    [InlineData(0, 3, 0)]
    [InlineData(5, 0, 5)]
    [InlineData(5, 2, 3)]
    [InlineData(5, 250, 5)]
    public async Task RowsThatArriveBetweenTwoPagesHideNothing(int waiting, int arrive, int getTheirBlock)
    {
        using var transport = new HistoryTransport(Rows("tx", 450)) { Waiting = Rows("waiting", waiting) };
        using var client = new HttpClient(transport);
        var before = Hashes(transport);
        transport.BeforePage = page =>
        {
            if (page == 2)
            {
                transport.History.InsertRange(0, [.. Rows("arrived", arrive), .. transport.Waiting.Take(getTheirBlock)]);
                transport.Waiting.RemoveRange(0, getTheirBlock);
            }
        };

        var (transfers, complete, _) = await ReadAsync(client, TestContext.Current.CancellationToken);

        Assert.Empty(before.Except(transfers.Select(tx => tx.TxHash)));
        Assert.Equal(transfers.Count, transfers.Select(tx => tx.TxHash).Distinct().Count());
        Assert.True(complete);
    }

    // A wallet that does not number its rows: the pages follow each other as before.
    [Fact]
    public async Task PagesWithoutAnIndexStillAdvance()
    {
        using var transport = new HistoryTransport(Rows("tx", 450)) { WithoutIndex = true };
        using var client = new HttpClient(transport);

        var (transfers, complete, _) = await ReadAsync(client, TestContext.Current.CancellationToken);

        Assert.Equal(Hashes(transport), transfers.Select(tx => tx.TxHash).Order());
        Assert.True(complete);
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var transport = new HistoryTransport([]);
        using var client = new HttpClient(transport);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(client, cancelled.Token));
    }

    private static Task<(List<ZanoTransfer> Transfers, bool Complete, bool Failed)> ReadAsync(
        HttpClient client, CancellationToken cancellationToken = default)
    {
        var listener = new ZanoListener(null, new EventAggregator(new Logs()), null, new ZanoConfiguration(),
            null, NullLogger<ZanoListener>.Instance, null, null, null);
        return listener.FetchWalletTransfersAsync(new JsonRpcClient(new Uri("http://wallet.invalid"), client),
            "ZANO", cancellationToken);
    }

    private static ZanoTransfer Row(string hash, string paymentId, string asset = "invoice-asset") => new()
    {
        TxHash = hash,
        Height = 1,
        SubtransfersByPid =
        [
            new()
            {
                PaymentId = paymentId,
                Subtransfers = [new() { Amount = 1, AssetId = asset, IsIncome = true }]
            }
        ]
    };

    private static List<ZanoTransfer> Rows(string name, int count) => Enumerable.Range(0, count).Select(i => Row($"{name}-{i}", "invoice-pid")).ToList();

    private static string[] Hashes(HistoryTransport wallet) => wallet.Waiting.Concat(wallet.History).Select(tx => tx.TxHash).Order().ToArray();

    // Newest transfer first.
    private sealed class HistoryTransport(List<ZanoTransfer> history) : HttpMessageHandler
    {
        public List<ZanoTransfer> History { get; } = history;
        public List<ZanoTransfer> Waiting { get; init; } = [];
        public Action<int> BeforePage { get; set; } = _ => { };
        public bool Fails { get; set; }
        public bool WithoutIndex { get; init; }
        public List<int> Offsets { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parameters = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))["params"]!;
            var offset = parameters.Value<int>("offset");
            Offsets.Add(offset);
            BeforePage(Offsets.Count);
            var page = ZanoPassFixture.HistoryPage(Waiting, History, offset, parameters.Value<int>("count"));
            if (WithoutIndex)
            {
                (page.TotalTransfers, page.LastItemIndex) = (0, 0);
            }
            object body = Fails ? new { error = new { code = -1, message = "Unavailable" } } : new { result = page };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body)) };
        }
    }
}