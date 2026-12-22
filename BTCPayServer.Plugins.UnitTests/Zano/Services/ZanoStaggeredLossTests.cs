using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// The limit on losses without approval when the payments do not reach the last check in the
// same pass: warm caches, losses spread over time, restarts, a slow or failing daemon.
public class ZanoStaggeredLossTests
{
    // The daemon answer cache (5 minutes) plus the five checks.
    private const int PassesUntilMarked = 20 + 5;

    // Each payment's daemon answer was cached a minute after the one before it.
    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    public async Task PaymentsLostTogetherAreAllHeldWhateverTheirCaches(int count)
    {
        var logger = new CapturingLogger();
        var hold = new ZanoUnaccountingHold();
        var (listener, invoices) = await WarmCachesAsync(count, logger, hold);

        Lose(listener, invoices);
        await listener.PollAsync(PassesUntilMarked * 3, () => AssertStatus(PaymentStatus.Settled, invoices));

        Assert.Equal(count, hold.GetHeld(listener.UtcNow).Count);
        // The first notification already names all of them, not only the first to get there.
        Assert.Equal(count, Assert.IsType<ZanoReconciliationHeldNotification>(Assert.Single(listener.Sent).Notification).PaymentCount);
    }

    // A real loss within the limit needs no admin, and no longer than its own cache and checks.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ASmallLossIsMarkedWithoutApproval(int count)
    {
        var (listener, invoices) = await WarmCachesAsync(8);

        Lose(listener, invoices[..count]);
        await listener.PollAsync(PassesUntilMarked);

        AssertStatus(PaymentStatus.Unaccounted, invoices[..count]);
        AssertStatus(PaymentStatus.Settled, invoices[count..]);
        Assert.DoesNotContain(listener.Sent, s => s.Notification is ZanoReconciliationHeldNotification);
    }

    // The extra load is one lookup per payment and incident, not one per poll.
    [Fact]
    public async Task OtherPaymentsAreAskedOnceMoreWhenOneGoesMissing()
    {
        var (listener, invoices) = await WarmCachesAsync(6);
        // All cached within the same minute, so nothing expires during the checks.
        listener.ClockOffset += TimeSpan.FromMinutes(6);
        await listener.PollAsync(1);
        var lookups = listener.Endpoints.DaemonLookups;

        // Its cached answer is gone, as if it had run out first.
        var fresh = Invoice(7, InvoiceStatus.Settled, PaymentStatus.Settled);
        listener.Scanned = [.. invoices, fresh];
        lookups.Clear();
        await listener.PollAsync(4);

        Assert.Equal(4, lookups[Tx(7)]);
        Assert.All(invoices, i => Assert.Equal(1, lookups[TxOf(i)]));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, fresh);
        // Which invoices to scan was looked up again once as well.
        Assert.Equal(1, listener.SelectionRefreshes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LossesWithinAnHourCountTogetherAlsoAfterARestart(bool restart)
    {
        var (listener, invoices) = await WarmCachesAsync(8);
        Lose(listener, invoices[..3]);
        await listener.PollAsync(PassesUntilMarked);
        AssertStatus(PaymentStatus.Unaccounted, invoices[..3]);

        if (restart)
        {
            listener = Restart(listener);
        }
        Lose(listener, invoices[3..6]);
        await listener.PollAsync(PassesUntilMarked);

        AssertStatus(PaymentStatus.Settled, invoices[3..]);
        // The operator hears about the three that wait.
        Assert.Equal(3, Assert.Single(listener.Sent.Select(s => s.Notification).OfType<ZanoReconciliationHeldNotification>()).PaymentCount);
    }

    [Fact]
    public async Task ALossAfterTheWindowIsMarkedWithoutApproval()
    {
        var (listener, invoices) = await WarmCachesAsync(6);
        Lose(listener, invoices[..3]);
        await listener.PollAsync(PassesUntilMarked);

        listener.ClockOffset += ZanoUnaccountingHold.LossWindow;
        Lose(listener, invoices[3..]);
        await listener.PollAsync(PassesUntilMarked);

        AssertStatus(PaymentStatus.Unaccounted, invoices);
    }

    // The stored miss count survives a restart, the list of what else was missing does not.
    [Fact]
    public async Task ARestartDuringAStaggeredLossMarksNothing()
    {
        var invoices = Enumerable.Range(1, 4)
            .Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled, missingPolls: n == 1 ? 4 : 0)).ToArray();
        // One daemon answer per pass: the first payment is due before the others were asked.
        var listener = new PassListener(new FakeRpc { DaemonAnswersPerPass = 1 }, invoices) { Budget = TimeSpan.FromMilliseconds(50) };

        await listener.PollAsync(30, () => AssertStatus(PaymentStatus.Settled, invoices));

        Assert.Single(listener.Sent, s => s.Notification is ZanoReconciliationHeldNotification);
    }

    // A daemon that answers two or three payments per pass.
    [Theory]
    [InlineData(4, 2)]
    [InlineData(4, 3)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    public async Task ASlowDaemonDelaysTheDecisionButDoesNotChangeIt(int lost, int answersPerPass)
    {
        var (listener, invoices) = await WarmCachesAsync(7);
        listener.Endpoints.DaemonAnswersPerPass = answersPerPass;
        listener.Budget = TimeSpan.FromMilliseconds(50);

        Lose(listener, invoices[..lost]);
        await listener.PollAsync(45);

        AssertStatus(lost > ZanoListener.MaxUnapprovedLosses ? PaymentStatus.Settled : PaymentStatus.Unaccounted, invoices[..lost]);
        AssertStatus(PaymentStatus.Settled, invoices[lost..]);
    }

    // The budget ends at the same payment every time if the next pass resumes after it.
    [Fact]
    public async Task APaymentCutShortByTheBudgetGoesFirstInTheNextPass()
    {
        var invoices = LostPayments(3);
        var listener = new PassListener(new FakeRpc { DaemonAnswersPerPass = 2 }, invoices) { Budget = TimeSpan.FromMilliseconds(50) };

        await listener.PollAsync(2);

        AssertStatus(PaymentStatus.Unaccounted, invoices);
    }

    // Three lost and one the daemon never answers for: it could be the fourth, so its turns
    // are awaited, but not forever.
    [Fact]
    public async Task APaymentWithoutAnswersDoesNotBlockTheOthersForever()
    {
        var invoices = LostPayments(4);
        SetMissCount(invoices[3], 0);
        var rpc = new FakeRpc();
        rpc.DaemonFailsOn.Add(Tx(4));
        var listener = new PassListener(rpc, invoices);

        await listener.PollAsync(ZanoLossEvidence.MaxUnansweredTurns - 1);
        AssertStatus(PaymentStatus.Settled, invoices);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Unaccounted, invoices[..3]);
        AssertStatus(PaymentStatus.Settled, invoices[3]);
    }

    // Even if the silent one were lost too, the limit would hold.
    [Fact]
    public async Task ALossThatStaysWithinTheLimitInTheWorstCaseDoesNotWait()
    {
        var invoices = LostPayments(3);
        SetMissCount(invoices[2], 0);
        var rpc = new FakeRpc();
        rpc.DaemonFailsOn.Add(Tx(3));

        await new PassListener(rpc, invoices).PollAsync(1);

        AssertStatus(PaymentStatus.Unaccounted, invoices[..2]);
    }

    // A few of a large loss come back: the others do not pass because fewer are left.
    [Fact]
    public async Task APartialReturnDoesNotReleaseTheOthers()
    {
        var invoices = LostPayments(4);
        var listener = new PassListener(new FakeRpc(), invoices);
        await listener.PollAsync(1);

        listener.Endpoints.DaemonKnows.Add(Tx(1));
        await listener.PollAsync(20);
        AssertStatus(PaymentStatus.Settled, invoices);

        // An hour later it is an ordinary loss of three.
        listener.ClockOffset += ZanoUnaccountingHold.LossWindow;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoices[0]);
        AssertStatus(PaymentStatus.Unaccounted, invoices[1..]);
    }

    // The list shows payments that are missing but not due yet. Approving them early does
    // not shorten their checks.
    [Fact]
    public async Task AnApprovalGivenBeforeTheLastCheckWaitsForIt()
    {
        var hold = new ZanoUnaccountingHold();
        var invoices = LostPayments(4);
        SetMissCount(invoices[3], 2);
        var listener = new PassListener(new FakeRpc(), invoices, null, hold);
        await listener.PollAsync(1);
        var held = hold.GetHeld(listener.UtcNow);
        Assert.Equal(4, held.Count);
        hold.Approve(held.Select(h => h.Payment.Key), "admin", listener.UtcNow);

        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, invoices[..3]);
        AssertStatus(PaymentStatus.Settled, invoices[3]);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, invoices[3]);
    }

    // Payments the pass could not load may be missing too.
    [Fact]
    public async Task NothingIsMarkedWhileSomePaymentsCouldNotBeLoaded()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(1);
        var listener = new PassListener(new FakeRpc(), invoices, logger) { ScanIncomplete = true };

        await listener.PollAsync(3);
        AssertStatus(PaymentStatus.Settled, invoices);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("1 settled payments look lost", StringComparison.Ordinal));

        listener.ScanIncomplete = false;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, invoices);
    }

    [Fact]
    public async Task NothingIsMarkedWhileAnAssetOfTheWalletIsUnavailable()
    {
        var invoices = LostPayments(1);
        var listener = new PassListener(new FakeRpc(), invoices);
        var wallet = ZanoPassFixture.Configuration().GroupByWallet().Single();

        await listener.UpdateAllPaymentStatesForWalletGroupAsync(new ZanoWalletGroup(wallet.WalletKey, ["ZANO", "ZANOFUSD"]), TestContext.Current.CancellationToken);
        AssertStatus(PaymentStatus.Settled, invoices);

        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, invoices);
    }

    // The checks have to fail in a row. The wallet listing the payment breaks the row, also
    // while the daemon cannot place it.
    [Fact]
    public async Task APaymentTheWalletListsAgainStartsOver()
    {
        var invoices = LostPayments(1);
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1)] };
        rpc.DaemonLacks.Add(Tx(1));
        var listener = new PassListener(rpc, invoices);
        await listener.PollAsync(1);

        rpc.WalletReceipts.Clear();
        await listener.PollAsync(4);
        AssertStatus(PaymentStatus.Settled, invoices);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, invoices);
    }

    private static async Task<(PassListener Listener, InvoiceEntity[] Invoices)> WarmCachesAsync(
        int count, CapturingLogger? logger = null, ZanoUnaccountingHold? hold = null)
    {
        var invoices = Enumerable.Range(1, count).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        var rpc = new FakeRpc();
        rpc.DaemonKnows.UnionWith(invoices.Select(TxOf));
        var listener = new PassListener(rpc, invoices, logger, hold);
        for (var n = 1; n <= count; n++)
        {
            listener.Scanned = invoices[..n];
            await listener.PollAsync(1);
            listener.ClockOffset += TimeSpan.FromSeconds(45);
        }
        return (listener, invoices);
    }

    // A new process: same rows and endpoints, empty memory.
    private static PassListener Restart(PassListener old)
        => new(old.Endpoints, old.Scanned) { ClockOffset = old.ClockOffset };

    private static void Lose(PassListener listener, InvoiceEntity[] invoices)
        => listener.Endpoints.DaemonKnows.ExceptWith(invoices.Select(TxOf));

    private static string TxOf(InvoiceEntity invoice) => invoice.Payment().Id.Split('#')[0];

    private static void SetMissCount(InvoiceEntity invoice, int count) => invoice.Payment().Details["missingPollCount"] = count;

    private static void AssertStatus(PaymentStatus expected, params InvoiceEntity[] invoices)
        => Assert.All(invoices, i => Assert.Equal(expected, i.Payment().Status));
}