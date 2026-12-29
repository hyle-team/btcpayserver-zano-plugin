using System.Net;

using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// What the wallet's list says about one payment of 1 ZANO that the daemon has in block 985.
public class ZanoWalletLedgerTests
{
    private const string Zano = ZanoAssets.NativeAssetId;
    private const decimal One = 1_000_000_000_000m;

    private static Payment Listed(decimal amount, long height = AnchorHeight, params PaymentSubtransfer[] assets) =>
        new() { TxHash = Tx(1), PaymentId = Pid(1), BlockHeight = height, Amount = amount, PaymentSubtransfers = assets.Length == 0 ? null : [.. assets] };

    private static PaymentSubtransfer Asset(decimal amount, string id = OtherAsset) => new() { AssetId = id, Amount = amount };

    private static ZanoTransfer Row(long height, string asset = Zano)
    {
        var row = Receipt(1, asset);
        row.Height = height;
        return row;
    }

    private static ZanoWalletLedger Ledger(long walletHeight, IEnumerable<Payment> payments, params ZanoTransfer[] rows) =>
        new(new GetWalletInfoResponse { CurrentHeight = walletHeight, IsWatchOnly = false }, [Pid(1)], payments, rows);

    private static (ZanoWalletAnswer, decimal) Ask(ZanoWalletLedger ledger, string asset = Zano, decimal amount = One, long block = AnchorHeight)
        => ledger.Ask(Tx(1), Pid(1), asset, amount, block);

    [Fact]
    public void TheSameBlockAndTheWholeAmountCount()
        => Assert.Equal((ZanoWalletAnswer.Counted, One), Ask(Ledger(AnchorHeight, [Listed(One)])));

    [Fact]
    public void HexIsComparedWithoutCase()
        => Assert.Equal(ZanoWalletAnswer.Counted, Ledger(AnchorHeight, [Listed(One)]).Ask(Tx(1).ToUpperInvariant(), Pid(1).ToUpperInvariant(), Zano.ToUpperInvariant(), One, AnchorHeight).Answer);

    [Fact]
    public void ASmallerAmountDoesNotCount()
        => Assert.Equal((ZanoWalletAnswer.NotCounted, One - 1), Ask(Ledger(AnchorHeight, [Listed(One - 1)])));

    [Fact]
    public void AnotherAssetDoesNotCount()
    {
        Assert.Equal((ZanoWalletAnswer.NotCounted, 0), Ask(Ledger(AnchorHeight, [Listed(0, AnchorHeight, Asset(One))])));
        Assert.Equal((ZanoWalletAnswer.NotCounted, 0), Ask(Ledger(AnchorHeight, [Listed(One, AnchorHeight, Asset(One, AssetId("OTHER")))]), OtherAsset));
    }

    [Fact]
    public void SeveralAssetsBehindOnePaymentIdAreComparedOneByOne()
    {
        var ledger = Ledger(AnchorHeight, [Listed(5, AnchorHeight, Asset(7), Asset(9, AssetId("OTHER")))]);
        Assert.Equal((ZanoWalletAnswer.Counted, 5), Ask(ledger, Zano, 5));
        Assert.Equal((ZanoWalletAnswer.Counted, 7), Ask(ledger, OtherAsset, 7));
        Assert.Equal((ZanoWalletAnswer.NotCounted, 9), Ask(ledger, AssetId("OTHER"), 10));
    }

    [Theory]
    [InlineData(AnchorHeight - 1)]
    [InlineData(0)]
    public void NothingIsSaidAboutABlockTheWalletHasNotRead(long walletHeight)
        => Assert.Equal(ZanoWalletAnswer.Open, Ask(Ledger(walletHeight, [])).Item1);

    [Fact]
    public void NotListedInABlockTheWalletHasReadDoesNotCount()
        => Assert.Equal((ZanoWalletAnswer.NotCounted, 0), Ask(Ledger(AnchorHeight, [])));

    // One of the two has not followed a reorganization yet.
    [Theory]
    [InlineData(AnchorHeight - 1)]
    [InlineData(AnchorHeight + 1)]
    public void ListedInAnotherBlockSaysNothing(long listedAt)
        => Assert.Equal(ZanoWalletAnswer.Open, Ask(Ledger(WalletHeight, [Listed(One, listedAt)])).Item1);

    [Fact]
    public void NothingIsSaidAboutAPaymentThatWasNotAskedFor()
        => Assert.Equal(ZanoWalletAnswer.Open, Ledger(WalletHeight, []).Ask(Tx(2), Pid(2), Zano, One, AnchorHeight).Answer);

    [Fact]
    public void APaymentInAnyBlockCountsAgain()
    {
        Assert.True(Ledger(WalletHeight, [Listed(One, AnchorHeight + 1)]).CountsNow(Tx(1), Pid(1), Zano, One));
        Assert.False(Ledger(WalletHeight, [Listed(One, AnchorHeight + 1)]).CountsNow(Tx(1), Pid(1), Zano, One + 1));
        Assert.False(Ledger(WalletHeight, []).CountsNow(Tx(1), Pid(1), Zano, One));
    }

    // A watch-only wallet counts two outputs with the same key. So one that does not say what
    // it is has to show its outputs too, and they have to contain the whole payment.
    [Theory]
    [InlineData(true, ZanoWalletAnswer.Open)]
    [InlineData(null, ZanoWalletAnswer.Open)]
    [InlineData(false, ZanoWalletAnswer.Counted)]
    public async Task AWatchOnlyWalletHasToShowItsOutputs(bool? watchOnly, object withoutOutputs)
    {
        var ledger = new ZanoWalletLedger(new GetWalletInfoResponse { CurrentHeight = AnchorHeight, IsWatchOnly = watchOnly }, [Pid(1)],
            [Listed(One, assets: Asset(7))], []);
        Assert.Equal(withoutOutputs, Ask(ledger).Item1);
        Assert.Equal(watchOnly is not false, ledger.NeedsOutputs(Tx(1), Pid(1), 1));
        string[] notShown = watchOnly is false ? [] : [Tx(1)];
        foreach (var (zano, other) in new[] { (0m, 0m), (One - 1, 7m), (One, 6m) })
        {
            ledger.Outputs = await OutputsAsync(ledger, zano, other);
            Assert.Equal(withoutOutputs, Ask(ledger).Item1);
            Assert.Equal(notShown, ledger.NotShown);
        }
        ledger.Outputs = await OutputsAsync(ledger, One, 7);
        Assert.Equal(ZanoWalletAnswer.Counted, Ask(ledger).Item1);
        Assert.Empty(ledger.NotShown);
    }

    // An output is missing in the list a week after it was spent, not earlier. A gap in the
    // numbers says nothing about this payment.
    [Theory]
    [InlineData(ZanoWalletLedger.KeepsSpentOutputs, ZanoWalletAnswer.Open)]
    [InlineData(ZanoWalletLedger.KeepsSpentOutputs + 1, ZanoWalletAnswer.Counted)]
    public async Task OnlyAnOldPaymentMayBeMissingInTheList(int depth, object expected)
    {
        var ledger = new ZanoWalletLedger(new GetWalletInfoResponse { CurrentHeight = AnchorHeight + depth, IsWatchOnly = true }, [Pid(1)], [Listed(One)], []);
        ledger.Outputs = await OutputsAsync(ledger, 0, 0, firstId: 1);
        Assert.Equal(expected, Ask(ledger).Item1);
    }

    private static async Task<ZanoWalletOutputs> OutputsAsync(ZanoWalletLedger ledger, decimal zano, decimal other, int firstId = 0)
    {
        var outputs = new[] { (Zano, zano), (OtherAsset, other) }.Select((o, i) => new { out_id = firstId + i, amount = o.Item2, asset_id = o.Item1, pub_key = (i + 1).ToString("x64"), tx_id = Tx(1), tx_out_index = i });
        using var reader = new JsonTextReader(new StringReader(JsonConvert.SerializeObject(new { outputs })));
        await reader.ReadAsync(TestContext.Current.CancellationToken);
        return await ZanoWalletOutputs.ParseAsync(reader, ledger.Transactions, new Dictionary<string, string>(), TestContext.Current.CancellationToken);
    }

    // Two wallets that were made for this test, one of them auditable, with an integrated
    // address of each.
    private const string Wallet = "ZxDuYr85QhiJT5kMVM8RQT9JwgCjzgkdkXPNTTqFko2vUQjJVQ4WMWgCDhJrbmZXYiHo8GX8oyCdScxz72To9u4t2yUnUEy37";
    private const string WalletIntegrated = "iZ3Pg9DdUm2JT5kMVM8RQT9JwgCjzgkdkXPNTTqFko2vUQjJVQ4WMWgCDhJrbmZXYiHo8GX8oyCdScxz72To9u4tfTEBFQEvfCy14W7M1vvy";
    private const string Auditable = "aZxb4sCGS4YG968tFpL131Uy5zfigkRv5CbpsyBo5AhZhoxUCyvbd1MdM3SwMwCU4bemwKFiFv8koRAfxWvPkR3eeatsiWE7gEX";
    private const string AuditableIntegrated = "aiZX9S6oTt4G968tFpL131Uy5zfigkRv5CbpsyBo5AhZhoxUCyvbd1MdM3SwMwCU4bemwKFiFv8koRAfxWvPkR3eeatsiUfM4m11qjcTRStYmF";

    [Theory]
    [InlineData(Wallet, WalletIntegrated, false)]
    [InlineData(Auditable, AuditableIntegrated, false)]
    [InlineData(Wallet, AuditableIntegrated, true)]
    [InlineData(Auditable, WalletIntegrated, true)]
    [InlineData(Wallet, Auditable, true)]
    [InlineData(Wallet, "iZshort", false)]
    [InlineData(Wallet, "", false)]
    [InlineData(Wallet, null, false)]
    [InlineData(null, WalletIntegrated, false)]
    public void AnAddressTellsItsWallet(string? wallet, string? address, bool another)
        => Assert.Equal(another, new ZanoWalletLedger(new GetWalletInfoResponse { Address = wallet }, [], [], []).IsAddressOfAnotherWallet(address!));

    [Fact]
    public void APaymentThatIsInNoBlockIsNotAskedFor()
        => Assert.Equal(ZanoWalletAnswer.Open, Ask(Ledger(WalletHeight, []), block: 0).Item1);

    // The wallet drops a waiting payment when it reads its block. So a waiting row means that the
    // wallet follows another chain. That ends when it reads on.
    [Theory]
    [InlineData(AnchorHeight, ZanoWalletAnswer.Open)]
    [InlineData(AnchorHeight + 9, ZanoWalletAnswer.Open)]
    [InlineData(AnchorHeight + 10, ZanoWalletAnswer.NotCounted)]
    public void AWaitingRowDelaysTheAnswerForTenBlocksAtMost(long walletHeight, object expected)
        => Assert.Equal(expected, Ask(Ledger(walletHeight, [], Row(0))).Item1);

    [Fact]
    public void TheWaitingRowOfAnotherTransactionDelaysNothing()
        => Assert.Equal(ZanoWalletAnswer.NotCounted, Ask(Ledger(AnchorHeight, [], new ZanoTransfer { TxHash = Tx(2) })).Item1);

    // Wallets before 2.2.2.513 list waiting payments with height 0 and never the amount of an asset.
    [Fact]
    public void AnOldWalletsWaitingEntryIsNoBlock()
        => Assert.Equal(ZanoWalletAnswer.NotCounted, Ask(Ledger(AnchorHeight, [Listed(One, 0)])).Item1);

    [Fact]
    public void AnOldWalletsHistoryTellsTheAmountOfAnAsset()
    {
        Assert.Equal((ZanoWalletAnswer.Counted, One), Ask(Ledger(AnchorHeight, [Listed(0)], Row(AnchorHeight, OtherAsset)), OtherAsset));
        Assert.Equal((ZanoWalletAnswer.NotCounted, One), Ask(Ledger(AnchorHeight, [Listed(0)], Row(AnchorHeight, OtherAsset)), OtherAsset, One + 1));
    }

    [Fact]
    public void WithoutItsRowTheAmountIsNotKnown()
    {
        Assert.Equal(ZanoWalletAnswer.Open, Ask(Ledger(AnchorHeight, [Listed(0)]), OtherAsset).Item1);
        Assert.Equal(ZanoWalletAnswer.Open, Ask(Ledger(WalletHeight, [Listed(0)], Row(AnchorHeight - 1, OtherAsset)), OtherAsset).Item1);
    }

    [Fact]
    public async Task OnePaymentIdThatIsNotHexDoesNotSpoilTheOthers()
    {
        var wallet = new FakeWallet([Listed(One)]);

        var ledger = await ZanoWalletLedger.ReadAsync(wallet.Client, ["xyz", Pid(1), "", " ", null!, Pid(1) + "\n", "-1"], [], TestContext.Current.CancellationToken);

        Assert.Equal(ZanoWalletAnswer.Counted, Ask(ledger).Item1);
        Assert.Equal([[Pid(1)]], wallet.Asked);
        Assert.Equal(ZanoWalletAnswer.Open, ledger.Ask(Tx(1), "xyz", Zano, One, AnchorHeight).Answer);
    }

    [Fact]
    public async Task ManyPaymentsAreAskedInPartsAndEachOnlyOnce()
    {
        var wallet = new FakeWallet([Listed(One)]);
        var ids = Enumerable.Range(1, 1201).Select(Pid).ToList();

        var ledger = await ZanoWalletLedger.ReadAsync(wallet.Client, ids.Concat(ids.Select(id => id.ToUpperInvariant())), [], TestContext.Current.CancellationToken);

        Assert.Equal([500, 500, 201], wallet.Asked.Select(a => a.Count));
        Assert.Equal(ZanoWalletAnswer.Counted, Ask(ledger).Item1);
        Assert.Equal(["get_wallet_info", "get_bulk_payments", "get_bulk_payments", "get_bulk_payments"], wallet.Methods);
    }

    [Fact]
    public async Task AnEmptyListIsAnAnswer()
    {
        var ledger = await ZanoWalletLedger.ReadAsync(new FakeWallet([]).Client, [Pid(1)], [], TestContext.Current.CancellationToken);

        Assert.Equal(ZanoWalletAnswer.NotCounted, Ask(ledger).Item1);
    }

    [Theory]
    [InlineData("get_wallet_info")]
    [InlineData("get_bulk_payments")]
    public async Task ANullResultIsNoAnswer(string method)
        => await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ZanoWalletLedger.ReadAsync(new FakeWallet([]) { NullFor = method }.Client, [Pid(1)], [], TestContext.Current.CancellationToken));

    // Answers like the real wallet (2.2.3.608): it refuses the whole call for one ID that is not
    // hex, and leaves out an empty list.
    private sealed class FakeWallet(IReadOnlyList<Payment> payments) : HttpMessageHandler
    {
        public List<List<string>> Asked { get; } = [];
        public List<string> Methods { get; } = [];
        public string? NullFor { get; init; }
        public JsonRpcClient Client => new(new Uri("http://wallet.invalid/"), new HttpClient(this, false));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var method = payload.Value<string>("method")!;
            Methods.Add(method);
            object body = method switch
            {
                _ when method == NullFor => new { result = (object?)null },
                "get_wallet_info" => new { result = new { address = "ZxWallet", current_height = AnchorHeight, is_whatch_only = false } },
                "get_bulk_payments" => Bulk(payload["params"]!["payment_ids"]!.ToObject<List<string>>()!),
                _ => throw new InvalidOperationException(method)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonConvert.SerializeObject(body)) };
        }

        private object Bulk(List<string> ids)
        {
            Asked.Add(ids);
            if (ids.FirstOrDefault(id => id is null || id.Any(c => !char.IsAsciiHexDigit(c))) is { } bad)
            {
                return new { error = new { code = -5, message = $"invalid payment id given: '{bad}', hex-encoded string was expected" } };
            }
            var found = payments.Where(p => ids.Contains(p.PaymentId)).ToList();
            return found.Count == 0 ? new { result = new { } } : new { result = new { payments = found } };
        }
    }
}