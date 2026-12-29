using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// How long a payment waits for a slow daemon. Every answer takes 1.75 simulated seconds and a
// lookup needs two, so the 20 seconds of a pass are enough for five lookups and cut the sixth short.
public class ZanoLookupOrderTests
{
    private const int LookupsPerPass = 5;

    // Wherever the re-checks of settled payments stand, and however many there are.
    [Theory]
    [InlineData(1, InvoiceStatus.New)]
    [InlineData(3, InvoiceStatus.New)]
    [InlineData(5, InvoiceStatus.New)]
    [InlineData(3, InvoiceStatus.Processing)]
    [InlineData(3, InvoiceStatus.Expired)]
    public async Task ANewPaymentIsLookedUpInTheFirstPassThatSeesIt(int passesBefore, InvoiceStatus status)
    {
        var listener = SlowDaemon(Settled(1, 40));
        await listener.PollAsync(passesBefore);

        Pay(listener, 100, status);
        await listener.PollAsync(1);

        Assert.Equal(Tx(100), listener.Endpoints.PassLookups[0]);
        Assert.Equal($"{Tx(100)}#{Pid(100)}", Assert.Single(listener.Recorded).Id);
    }

    [Fact]
    public async Task LookupsGoNewThenLateThenUnsettledThenSettled()
    {
        var listener = SlowDaemon([.. Settled(1, 2), .. Unsettled(3, 1)]);
        Miss(listener, 5);
        Pay(listener, 4, InvoiceStatus.New);

        await listener.PollAsync(1);

        Assert.Equal([Tx(4), Tx(5), Tx(3), Tx(2), Tx(1)], listener.Endpoints.PassLookups);
    }

    // The oldest first: its invoice is the first to expire.
    [Fact]
    public async Task NewPaymentsAreLookedUpInTheOrderTheyArrived()
    {
        var listener = SlowDaemon([]);
        foreach (var n in Enumerable.Range(1, 8).Reverse())
        {
            Pay(listener, n, InvoiceStatus.New);
        }

        await listener.PollAsync(2);

        Assert.Equal(Enumerable.Range(1, 8).Reverse().Select(Tx), listener.Recorded.Select(p => p.Id.Split('#')[0]));
    }

    // Also when more payments wait than one pass takes from the missed ones (10).
    [Theory]
    [InlineData("new")]
    [InlineData("late")]
    [InlineData("unsettled")]
    [InlineData("settled")]
    public async Task ALookupCutShortGoesFirstInTheNextPass(string kind)
    {
        const int count = 24;
        var listener = SlowDaemon(kind switch
        {
            "unsettled" => Unsettled(1, count),
            "settled" => Settled(1, count),
            _ => []
        });
        for (var n = 1; n <= count && kind is "new" or "late"; n++)
        {
            if (kind == "new")
            {
                Pay(listener, n, InvoiceStatus.New);
            }
            else
            {
                Miss(listener, n);
            }
        }

        await listener.PollAsync(1);
        Assert.Equal(LookupsPerPass + 1, listener.Endpoints.PassLookups.Count);
        var cutShort = listener.Endpoints.PassLookups[LookupsPerPass];
        await listener.PollAsync(1);

        Assert.Equal(cutShort, listener.Endpoints.PassLookups[0]);
    }

    // More payments come in than the daemon can answer for.
    [Fact]
    public async Task SettledPaymentsAreCheckedInEveryPassWhileNewOnesKeepComing()
    {
        var listener = SlowDaemon(Settled(1, 15));
        var next = 100;
        var recheckedAt = await RunAsync(listener, passes: 30, () =>
        {
            for (var i = 0; i < LookupsPerPass + 1; i++)
            {
                Pay(listener, next++, InvoiceStatus.New);
            }
        });

        Assert.All(recheckedAt, rechecked => Assert.NotEmpty(rechecked));
        Assert.Empty(Enumerable.Range(1, 15).Select(Tx).Except(recheckedAt.SelectMany(tx => tx)));
        // The new ones keep most of the time.
        Assert.True(listener.Recorded.Count >= 30 * LookupsPerPass * 2 / 3, $"{listener.Recorded.Count} recorded");
    }

    // More payments come in than the daemon can answer for, and two others wait: one that was
    // paid late, and one for its confirmations.
    [Fact]
    public async Task LateAndUnsettledPaymentsGetTheirTurnWhileNewOnesKeepComing()
    {
        var listener = SlowDaemon([.. Settled(1, 15), .. Unsettled(20, 1)]);
        Miss(listener, 30);
        var next = 100;

        await RunAsync(listener, passes: 5, () =>
        {
            for (var i = 0; i < 10; i++)
            {
                Pay(listener, next++, InvoiceStatus.New);
            }
        });

        AssertStatus(PaymentStatus.Settled, listener.Scanned.Single(i => i.Id == "invoice-20"));
        Assert.Contains(listener.Recorded, p => p.Id.StartsWith(Tx(30), StringComparison.Ordinal));
    }

    // Somebody keeps paying a closed invoice, faster than the daemon answers. Another customer's
    // late payment gets its turn all the same.
    [Fact]
    public async Task LatePaymentsAreLookedUpInTheOrderTheyArrived()
    {
        var listener = SlowDaemon([]);
        listener.Database.Add(OldInvoice(1));
        var next = 100;
        await RunAsync(listener, passes: 3, PayInvoiceOneAgain);

        Miss(listener, 2);
        await RunAsync(listener, passes: 4, PayInvoiceOneAgain);

        Assert.Contains(listener.Recorded, p => p.Id == $"{Tx(2)}#{Pid(2)}");

        void PayInvoiceOneAgain()
        {
            for (var i = 0; i < 8; i++)
            {
                var transfer = Receipt(next++);
                transfer.SubtransfersByPid[0].PaymentId = Pid(1);
                listener.Endpoints.WalletReceipts.Insert(0, transfer);
            }
        }
    }

    // Ten can join a pass, and five get their turn. There are always more transfers to look up,
    // newer and older ones, that belong to no invoice.
    [Fact]
    public async Task ALatePaymentThatAPassHadNoTimeForGoesFirstInTheNext()
    {
        var listener = SlowDaemon([]);
        listener.Endpoints.WalletReceipts.AddRange(Enumerable.Range(1000, 400).Select(n => Receipt(n)));
        for (var n = 1; n <= 10; n++)
        {
            Miss(listener, n);
        }
        await listener.PollAsync(1);
        Assert.Equal(Enumerable.Range(1, LookupsPerPass).Select(Tx), listener.Endpoints.PassLookups.Take(LookupsPerPass));

        listener.Endpoints.WalletReceipts.InsertRange(0, Enumerable.Range(2000, 150).Select(n => Receipt(n)));
        await listener.PollAsync(1);

        Assert.Equal(Enumerable.Range(6, LookupsPerPass).Select(Tx), listener.Endpoints.PassLookups.Take(LookupsPerPass));
    }

    // Up to ten can join a pass, but the daemon has time for one, and a new late payment arrives
    // every time. The oldest and one whose first try failed must not wait for the newest for ever.
    // Those that join once more because there was no time for them use up no turn. If they did, the
    // turn would come back to the same kind in every pass that nine or three can join.
    [Theory]
    [InlineData(10)]
    [InlineData(9)]
    [InlineData(3)]
    public void WithLittleTimeNewestOldestAndTriedStillTakeTurns(int canJoin)
    {
        var receipts = new ZanoUnmatchedReceipts();
        var transfers = Enumerable.Range(1, 100).Select(n => Receipt(n)).ToList();
        var joined = new List<string>();
        var turns = new List<string>();
        for (var pass = 0; pass < 60; pass++)
        {
            transfers.Insert(0, Receipt(1000 + pass));
            var pending = receipts.Pending(transfers, new HashSet<string>()).Take(canJoin).ToList();
            pending.ForEach(receipts.Attempted);
            joined.AddRange(pending.Select(r => r.Id).Except(joined));
            var turn = joined.First(id => pending.Any(r => r.Id == id));
            joined.Remove(turn);
            turns.Add(turn);
            if (turn != Id(100))
            {
                receipts.Done(turn);
            }
            pending.Where(r => r.Id != turn).ToList().ForEach(r => receipts.NotReached(r.Id));
        }

        Assert.InRange(turns.Count(id => id == Id(100)), 2, 60);
        Assert.InRange(turns.Count(id => Enumerable.Range(85, 15).Select(Id).Contains(id)), 14, 15);
        Assert.InRange(turns.Count(id => Enumerable.Range(1000, 60).Select(Id).Contains(id)), 14, 60);

        static string Id(int n) => $"{Tx(n)}#{Pid(n)}";
    }

    // One transaction pays ten open invoices, or ten that are settled. That is one lookup, so the
    // others wait for one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATransactionHasOneTurnHoweverManyInvoicesItPays(bool settled)
    {
        var listener = SlowDaemon(settled ? Settled(1, 10) : []);
        var many = Enumerable.Range(1, 10).Select(n => Invoice(n, settled ? InvoiceStatus.Settled : InvoiceStatus.New, settled ? PaymentStatus.Settled : null)).ToArray();
        foreach (var invoice in many.Where(_ => settled))
        {
            SetDetail(invoice, "transactionId", Tx(1));
            invoice.Payment().Id = $"{Tx(1)}#{Details(invoice).PaymentId}";
        }
        listener.Scanned = many;
        listener.Endpoints.WalletReceipts.Clear();
        listener.Endpoints.WalletReceipts.Add(new()
        {
            TxHash = Tx(1),
            Height = AnchorHeight,
            SubtransfersByPid = many.Select((_, i) => Receipt(i + 1).SubtransfersByPid.Single()).ToList()
        });
        for (var n = 21; n <= 24; n++)
        {
            Pay(listener, n, InvoiceStatus.New);
        }

        await listener.PollAsync(1);

        Assert.Equal(settled ? [Tx(21), Tx(22), Tx(23), Tx(1), Tx(24)] : [Tx(1), Tx(21), Tx(22), Tx(23), Tx(24)], listener.Endpoints.PassLookups);
        Assert.Equal(settled ? 4 : 14, listener.Recorded.Count);
    }

    // It has paid an invoice before that has settled, and now pays an open one as well.
    [Fact]
    public async Task ATransactionIsAsUrgentAsItsMostUrgentPayment()
    {
        var listener = SlowDaemon([.. Settled(1, 1), .. Unsettled(20, 3)]);
        listener.Scanned = [.. listener.Scanned, Invoice(2, InvoiceStatus.New, null)];
        var transaction = listener.Endpoints.WalletReceipts[0];
        transaction.SubtransfersByPid = [.. transaction.SubtransfersByPid, .. Receipt(2).SubtransfersByPid];

        await listener.PollAsync(1);

        Assert.Equal(Tx(1), listener.Endpoints.PassLookups[0]);
        Assert.Equal($"{Tx(1)}#{Pid(2)}", Assert.Single(listener.Recorded).Id);
    }

    // The re-checks of 40 settled payments take eight passes. One that is no longer in its block
    // does not wait for them.
    [Fact]
    public async Task APaymentThatLostItsBlockIsCheckedInEveryPass()
    {
        var listener = SlowDaemon(Settled(1, 40));
        await listener.PollAsync(1);

        listener.Endpoints.WalletLostBlockOf.Add(Tx(30));
        listener.Endpoints.DaemonHeights[Tx(30)] = 0;
        await listener.PollAsync(5);

        AssertStatus(PaymentStatus.Processing, listener.Scanned[29]);
        Assert.Single(listener.Sent);
    }

    // The daemon is asked for the transaction and then for the block. The time runs out between
    // the two answers.
    [Fact]
    public async Task ALookupCutShortAtTheReplacedBlockGoesFirstToo()
    {
        var listener = SlowDaemon([.. Settled(1, 6), .. Unsettled(20, 8)]);
        await listener.PollAsync(1);
        SetDetail(listener.Scanned[2], "blockHeight", AnchorHeight - 3);
        listener.Endpoints.WalletReceipts.Single(r => r.TxHash == Tx(3)).Height = 0;
        listener.Endpoints.DaemonHangsOnceOn.Add($"block {AnchorHeight - 3}");
        while (listener.Endpoints.DaemonHangsOnceOn.Count > 0)
        {
            await listener.PollAsync(1);
        }
        Assert.Equal(Tx(3), listener.Endpoints.PassLookups[^1]);

        await listener.PollAsync(1);

        Assert.Equal(Tx(3), listener.Endpoints.PassLookups[0]);
    }

    [Fact]
    public async Task SettledPaymentsAreCheckedInEveryPassBesideOnesTheDaemonCannotProve()
    {
        var listener = SlowDaemon([.. Settled(1, 15), .. Unsettled(20, 5)]);
        for (var n = 100; n < 140; n++)
        {
            Pay(listener, n, InvoiceStatus.New);
        }
        listener.Endpoints.DaemonLacks.UnionWith(Enumerable.Range(20, 5).Concat(Enumerable.Range(100, 40)).Select(Tx));

        var recheckedAt = await RunAsync(listener, passes: 30);

        Assert.All(recheckedAt, rechecked => Assert.NotEmpty(rechecked));
        Assert.Equal(15, recheckedAt.SelectMany(tx => tx).Distinct().Count());
        // Nor do they keep each other from their turn, or a new payment.
        Assert.All(listener.Endpoints.DaemonLacks, tx => Assert.True(listener.Endpoints.DaemonLookups.ContainsKey(tx), tx));
        Pay(listener, 200, InvoiceStatus.New);
        await listener.PollAsync(1);
        Assert.Single(listener.Recorded);
    }

    // Not even when the daemon never answers for it.
    [Theory]
    [InlineData(InvoiceStatus.New)]
    [InlineData(InvoiceStatus.Expired)]
    public async Task APaymentTheDaemonHangsOnDoesNotBlockTheOthers(InvoiceStatus status)
    {
        var listener = SlowDaemon([.. Settled(1, 6), .. Unsettled(10, 2)]);
        Pay(listener, 100, status);
        listener.Endpoints.DaemonHangsOn.Add(Tx(100));

        for (var n = 101; n < 110; n++)
        {
            Pay(listener, n, InvoiceStatus.New);
            await listener.PollAsync(2);
            Assert.Contains(listener.Recorded, p => p.Id.StartsWith(Tx(n), StringComparison.Ordinal));
        }

        Assert.All(Enumerable.Range(1, 6).Concat([10, 11]), n => Assert.True(listener.Endpoints.DaemonLookups.ContainsKey(Tx(n)), $"payment {n}"));
        Assert.True(listener.Endpoints.DaemonLookups[Tx(100)] > 1);
    }

    [Fact]
    public async Task APaymentThatCannotBeSavedDoesNotStopTheOthers()
    {
        var logger = new CapturingLogger();
        var lost = LostPayments(1);
        var listener = SlowDaemon(Settled(20, 2), logger);
        listener.Scanned = [.. listener.Scanned, .. lost];
        Pay(listener, 100, InvoiceStatus.New);
        Pay(listener, 101, InvoiceStatus.New);
        listener.CannotSave.Add(Tx(100));

        await listener.PollAsync(1);

        Assert.Equal($"{Tx(101)}#{Pid(101)}", Assert.Single(listener.Recorded).Id);
        Assert.Equal([Tx(100), Tx(101), Tx(21), Tx(20)], listener.Endpoints.PassLookups[..4]);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(Tx(100), StringComparison.Ordinal));
        // The search for lost payments comes after it.
        Assert.Equal(PaymentStatus.Unaccounted, lost[0].Payment().Status);

        listener.CannotSave.Clear();
        await listener.PollAsync(1);
        Assert.Equal(2, listener.Recorded.Count);
    }

    // Five assets of one wallet: a fifth of the time is less than one lookup takes.
    [Fact]
    public async Task AllAssetsOfAWalletShareTheTimeOfAPass()
    {
        string[] assets = ["ZANO", "ZANOA", "ZANOB", "ZANOC", "ZANOD"];
        var rpc = new FakeRpc { DaemonCallTime = TimeSpan.FromSeconds(2.5) };
        var listener = new PassListener(rpc, [], null, assets[1..]);
        for (var n = 0; n < assets.Length; n++)
        {
            Pay(listener, 100 + n, InvoiceStatus.New, assets[n]);
        }

        await listener.PollAsync(2);

        Assert.Equal(assets, listener.Recorded.Select(p => p.Currency).Order());
    }

    [Fact]
    public async Task APaymentThatSettlesIsSavedBeforeTheNextLookup()
    {
        var listener = SlowDaemon([.. Settled(1, 20), .. Unsettled(30, 1)]);
        var savedAfter = new List<int>();
        listener.OnUpdate = () => savedAfter.Add(listener.Endpoints.PassLookups.Count);

        await listener.PollAsync(1);

        Assert.Equal(PaymentStatus.Settled, Assert.Single(listener.Updated).Status);
        Assert.Equal([1], savedAfter);
        Assert.Equal(LookupsPerPass + 1, listener.Endpoints.PassLookups.Count);
    }

    private static PassListener SlowDaemon(InvoiceEntity[] invoices, CapturingLogger? logger = null)
    {
        var receipts = invoices.Select(i => Receipt(int.Parse(i.Id.Split('-')[1]))).ToList();
        return new PassListener(new FakeRpc { DaemonCallTime = TimeSpan.FromSeconds(1.75), WalletReceipts = receipts }, invoices, logger);
    }

    private static InvoiceEntity[] Settled(int first, int count)
        => Enumerable.Range(first, count).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();

    private static InvoiceEntity[] Unsettled(int first, int count)
        => Enumerable.Range(first, count).Select(n => Invoice(n, InvoiceStatus.Processing, PaymentStatus.Processing)).ToArray();

    // The wallet lists its newest transfer first.
    private static void Pay(PassListener listener, int n, InvoiceStatus status, string cryptoCode = "ZANO")
    {
        listener.Scanned = [.. listener.Scanned, Invoice(n, status, null, cryptoCode: cryptoCode)];
        listener.Endpoints.WalletReceipts.Insert(0, Receipt(n, AssetId(cryptoCode)));
    }

    // Paid to an invoice that closed long ago: found by its address only.
    private static void Miss(PassListener listener, int n)
    {
        listener.Database.Add(OldInvoice(n));
        listener.Endpoints.WalletReceipts.Insert(0, Receipt(n));
    }

    // The settled payments that got an answer, per pass.
    private static async Task<List<string[]>> RunAsync(PassListener listener, int passes, Action? beforeEach = null)
    {
        var result = new List<string[]>();
        for (var i = 0; i < passes; i++)
        {
            beforeEach?.Invoke();
            var settled = listener.Scanned.SelectMany(invoice => invoice.GetPayments(false))
                .Where(p => p.Status == PaymentStatus.Settled).Select(p => p.Id.Split('#')[0]).ToHashSet();
            await listener.PollAsync(1);
            result.Add(listener.Endpoints.PassLookups.Take(LookupsPerPass).Where(settled.Contains).ToArray());
        }
        return result;
    }
}