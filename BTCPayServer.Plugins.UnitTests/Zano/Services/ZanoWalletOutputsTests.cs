using System.Net;

using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.Services;

using Newtonsoft.Json;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// A watch-only wallet lists two outputs with one key as if both could be spent.
public class ZanoWalletOutputsTests
{
    private const string Zano = ZanoAssets.NativeAssetId;

    // The fields and the format of a real answer (wallet 2.2.3.608).
    private static string Output(long id, int key, int tx, string amount = "5", string asset = Zano, int spentHeight = 0, int index = 0) => $$"""
        {
              "amount": {{amount}}, "asset_id": "{{asset}}", "block_height": 1159, "block_timestamp": 1798468011, "flags": 0,
              "global_index": 4711, "key_image": "{{new string('0', 64)}}", "native_coin": {{(asset == Zano ? "true" : "false")}}, "out_id": {{id}},
              "pub_key": "{{key:x64}}", "spendable": true, "spent": {{(spentHeight > 0 ? "true" : "false")}}, "spent_height": {{spentHeight}}, "tx_id": "{{Tx(tx)}}", "tx_out_index": {{index}}
            }
        """;

    private static string Answer(params string[] outputs) => $$"""{ "id": 0, "jsonrpc": "2.0", "result": { "outputs": [{{string.Join(",", outputs)}}] } }""";

    private static Task<ZanoWalletOutputs> ReadAsync(string answer, params int[] transactions) => ReadAsync(answer, [], transactions);

    private static Task<ZanoWalletOutputs> ReadAsync(string answer, Dictionary<string, string> spent, params int[] transactions)
        => ZanoWalletOutputs.ReadAsync(new JsonRpcClient(new Uri("http://wallet.invalid/"), new HttpClient(new Canned(answer))),
            transactions.Select(Tx).ToHashSet(StringComparer.OrdinalIgnoreCase), spent, TestContext.Current.CancellationToken);

    [Fact]
    public async Task OnlyTheLaterOfTwoOutputsWithOneKeyIsRepeated()
    {
        var outputs = await ReadAsync(Answer(Output(0, key: 1, tx: 1), Output(1, key: 2, tx: 2, "7"), Output(2, key: 1, tx: 3, "9"), Output(3, key: 3, tx: 3, "11")));

        Assert.Equal([0m, 0m, 9m], new[] { 1, 2, 3 }.Select(tx => outputs.RepeatedAmount(Tx(tx), Zano)));
        Assert.Equal((4, 0L), (outputs.Count, outputs.RemovedUnseen));
        Assert.Empty(outputs.NewlySpent);
    }

    [Fact]
    public async Task TheFirstOneMayBeSpentOrOfAnotherAsset()
    {
        var outputs = await ReadAsync(Answer(Output(0, key: 1, tx: 1, spentHeight: 1160), Output(1, key: 2, tx: 2, asset: OtherAsset), Output(2, key: 1, tx: 3), Output(3, key: 2, tx: 4)));

        Assert.Equal(5, outputs.RepeatedAmount(Tx(3), Zano));
        Assert.Equal(5, outputs.RepeatedAmount(Tx(4), Zano));
        Assert.Equal(0, outputs.RepeatedAmount(Tx(4), OtherAsset));
    }

    [Fact]
    public async Task SeveralRepeatedOutputsOfOneTransactionAddUp()
    {
        var outputs = await ReadAsync(Answer(Output(0, 1, 1), Output(1, 2, 1), Output(2, 1, 2, "18446744073709551615"), Output(3, 2, 2, "1"), Output(4, 1, 3)));

        Assert.Equal(18446744073709551616m, outputs.RepeatedAmount(Tx(2).ToUpperInvariant(), Zano));
        Assert.Equal(5, outputs.RepeatedAmount(Tx(3), Zano));
    }

    [Fact]
    public async Task TheAmountsOfTheNamedTransactionsAreAddedUp()
    {
        var outputs = await ReadAsync(Answer(Output(0, 1, 1), Output(1, 2, 2), Output(2, 3, 2, "7"), Output(3, 1, 2, "9"), Output(4, 4, 2, "11", OtherAsset)), 2);

        Assert.Equal((21, 9, 11, 0), (outputs.AmountOf(Tx(2), Zano), outputs.RepeatedAmount(Tx(2), Zano), outputs.AmountOf(Tx(2).ToUpperInvariant(), OtherAsset), outputs.AmountOf(Tx(1), Zano)));
    }

    // The wallet gives every output its own number and keeps it when others are removed.
    [Fact]
    public async Task RemovedOutputsAreNoticed()
        => Assert.Equal(6, (await ReadAsync(Answer(Output(2, 1, 1), Output(3, 2, 2), Output(8, 3, 3)))).RemovedUnseen);

    // The key of a spent output is used up. Another output with it never counts, wherever it is
    // in the list, and whether the spent one is still there or not.
    [Fact]
    public async Task SpentOutputsAreRemembered()
    {
        var spent = (await ReadAsync(Answer(Output(0, 1, 1, spentHeight: 1160, index: 3), Output(1, 2, 2)))).NewlySpent;
        Assert.Equal(("0000000000000001", $"{Tx(1)[^16..]}:3"), (Assert.Single(spent).Key, Assert.Single(spent).Value));

        var stillListed = await ReadAsync(Answer(Output(0, 1, 1, spentHeight: 1160, index: 3), Output(1, 2, 2), Output(2, 1, 3)), spent);
        Assert.Equal([0m, 0m, 5m], new[] { 1, 2, 3 }.Select(tx => stillListed.RepeatedAmount(Tx(tx), Zano)));
        Assert.Equal((0, 0L), (stillListed.NewlySpent.Count, stillListed.RemovedUnseen));

        var removed = await ReadAsync(Answer(Output(1, 2, 2), Output(2, 1, 3), Output(3, 1, 4), Output(4, 1, 1, index: 4)), spent);
        Assert.Equal([5m, 0m, 5m, 5m], new[] { 1, 2, 3, 4 }.Select(tx => removed.RepeatedAmount(Tx(tx), Zano)));
        Assert.Equal((0, 0L), (removed.NewlySpent.Count, removed.RemovedUnseen));

        // Two are missing, and neither of them is the one that is remembered.
        var others = await ReadAsync(Answer(Output(2, 1, 1, spentHeight: 1160, index: 3), Output(3, 2, 2)), spent);
        Assert.Equal(2, others.RemovedUnseen);
    }

    // When the last outputs are removed, the wallet uses their numbers again.
    [Fact]
    public async Task TheNumbersOfRemovedOutputsCanComeBack()
    {
        var spent = (await ReadAsync(Answer(Output(0, 1, 1, spentHeight: 1160), Output(1, 2, 2, spentHeight: 1161)))).NewlySpent;

        var outputs = await ReadAsync(Answer(Output(0, 1, 3), Output(1, 4, 4)), spent);

        Assert.Equal((5, 0, 0L), (outputs.RepeatedAmount(Tx(3), Zano), outputs.RepeatedAmount(Tx(4), Zano), outputs.RemovedUnseen));
    }

    [Fact]
    public async Task AnOutputWithoutAKeyIsNotRepeated()
        => Assert.Equal(0, (await ReadAsync(Answer(Output(0, 0, 1), Output(1, 0, 2)))).RepeatedAmount(Tx(2), Zano));

    // The wallet leaves out an empty list.
    [Theory]
    [InlineData("""{ "id": 0, "jsonrpc": "2.0", "result": { } }""")]
    [InlineData("""{ "id": 0, "jsonrpc": "2.0", "result": { "outputs": [] } }""")]
    [InlineData("""{ "result": { "more": { "outputs": [1, { }] }, "outputs": [] }, "error": null, "id": 0 }""")]
    public async Task AWalletWithoutOutputsIsAnAnswer(string answer)
        => Assert.Equal((0, 0L), await ReadAsync(answer) is { } outputs ? (outputs.Count, outputs.RemovedUnseen) : (-1, -1));

    [Fact]
    public async Task AnErrorOfTheWalletIsPassedOn()
    {
        var error = await Assert.ThrowsAsync<JsonRpcClient.JsonRpcApiException>(() => ReadAsync("""{ "id": 0, "jsonrpc": "2.0", "error": { "code": -32601, "message": "Method not found" } }"""));

        Assert.Equal(-32601, error.Error.Code);
    }

    public static TheoryData<string> Unusable => new()
    {
        "", "null", "[]", "{ }", """{ "result": null }""", """{ "result": [] }""", """{ "result": { "outputs": null } }""", """{ "result": { "outputs": [ 1 ] } }""",
        // cut off
        Answer(Output(0, 1, 1), Output(1, 2, 2))[..^400], Answer(Output(0, 1, 1))[..^6], Answer(Output(0, 1, 1), Output(1, 2, 2)).Replace("] } }", ""),
        // no order, or an entry that says too little
        Answer(Output(1, 1, 1), Output(0, 1, 2)), Answer(Output(1, 1, 1), Output(1, 1, 2)), Answer(Output(0, 1, 1).Replace("out_id", "id")), Answer(Output(0, 1, 1).Replace("tx_id", "tx")),
        Answer(Output(0, 1, 1).Replace("\"amount\"", "\"sum\"")), Answer(Output(0, 1, 1).Replace("asset_id", "asset")), Answer(Output(0, 1, 1).Replace(Tx(1), "1")), Answer(Output(0, 1, 1).Replace("pub_key", "key")), Answer(Output(0, 1, 1).Replace(1.ToString("x64"), "12"))
    };

    // Half a list must not pass for a whole one.
    [Theory]
    [MemberData(nameof(Unusable))]
    public async Task AnythingElseIsNoAnswer(string answer)
        => await Assert.ThrowsAnyAsync<JsonException>(() => ReadAsync(answer));

    private sealed class Canned(string answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });
    }
}