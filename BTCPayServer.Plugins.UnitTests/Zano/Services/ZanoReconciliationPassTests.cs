using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Notifications;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// Poll coalescing, pass counters, the on-hold notification, and whole passes against a
// fake wallet and daemon.
public class ZanoReconciliationPassTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    // Twenty ticks during one slow pass leave one waiting pass, not twenty.
    [Fact]
    public async Task TicksDuringASlowPassCollapseIntoOne()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events);
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            for (var i = 0; i < 20; i++)
            {
                events.Publish(Poll("wallet-1"));
            }

            listener.Release();
            await listener.PassStarted(2);
            // A marker queued behind everything else shows nothing more was waiting.
            events.Publish(Poll("marker"));
            await listener.PassStarted(3);
            Assert.Equal(["wallet-1", "wallet-1", "marker"], listener.Passes);

            // The slot is free again: later ticks still run.
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(4);
        }
        finally
        {
            listener.Release();
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task EachWalletKeepsItsOwnWaitingTick()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events);
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            for (var i = 0; i < 5; i++)
            {
                events.Publish(Poll("wallet-1"));
                events.Publish(Poll("wallet-2"));
            }

            listener.Release();
            await listener.PassStarted(3);
            Assert.Equal(["wallet-1", "wallet-1", "wallet-2"], listener.Passes);
        }
        finally
        {
            listener.Release();
            await listener.StopAsync(CancellationToken.None);
        }
    }

    // Every state change runs its own pass, even with a poll for the same wallet waiting.
    [Fact]
    public async Task StateChangesAreNeverMerged()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events);
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            for (var i = 0; i < 3; i++)
            {
                events.Publish(Poll("wallet-1"));
                events.Publish(new ZanoRpcProvider.ZanoDaemonStateChange { CryptoCode = "ZANO" });
            }

            listener.Release();
            // The running pass, one merged tick, three state changes.
            await listener.PassStarted(5);
            Assert.Equal(["wallet-1", "wallet-1"], listener.Passes.Where(p => p == "wallet-1"));
            Assert.Equal(3, listener.Passes.Count(p => p == ConfiguredWallet));
        }
        finally
        {
            listener.Release();
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedPassDoesNotBlockLaterTicks()
    {
        var events = new EventAggregator(new Logs());
        var listener = new GatedListener(events) { FailFirstPass = true };
        listener.Release();
        await listener.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(1);
            events.Publish(Poll("wallet-1"));
            await listener.PassStarted(2);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void StatsAreSummarisedOnceAtStartThenOncePerInterval()
    {
        var log = new ZanoReconciliationStatsLog();
        var pass = new ZanoReconciliationStats { Lookups = 3, Inconclusive = 1, Unaccounted = 1 };

        Assert.Equal(3, log.RecordPass("w", pass, Now)!.Value.Totals.Lookups);
        log.RecordCoalescedPoll("w", Now.AddMinutes(1));
        Assert.Null(log.RecordPass("w", pass, Now.AddMinutes(1)));
        Assert.Null(log.RecordPass("w", pass, Now.AddMinutes(59)));

        var (totals, period) = log.RecordPass("w", pass, Now.AddMinutes(60))!.Value;
        Assert.Equal(TimeSpan.FromHours(1), period);
        Assert.Equal((3, 1, 9, 3, 3), (totals.Passes, totals.CoalescedPolls, totals.Lookups, totals.Inconclusive, totals.Unaccounted));

        // The next interval starts from zero, and another wallet has its own totals.
        Assert.Null(log.RecordPass("w", pass, Now.AddMinutes(61)));
        Assert.Equal(1, log.RecordPass("other", pass, Now.AddMinutes(61))!.Value.Totals.Passes);
    }

    [Theory]
    [InlineData(4, 4, LogLevel.Warning)]      // nothing proven for a whole interval
    [InlineData(4, 3, LogLevel.Information)]
    [InlineData(0, 0, LogLevel.Information)]  // nothing to look up is not a fault
    public void TheSummaryWarnsWhenNoLookupProvedAnything(int lookups, int inconclusive, LogLevel expected)
    {
        var logger = new CapturingLogger();
        var listener = new PassListener(new FakeRpc(), [], logger);
        var group = new ZanoWalletGroup("w", ["ZANO"]);
        var pass = new ZanoReconciliationStats { Lookups = lookups, Inconclusive = inconclusive };

        listener.LogStats(group, pass, Now);
        listener.LogStats(group, pass, Now.AddSeconds(15));

        var summary = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Information);
        Assert.Equal(expected, summary.Level);
        Assert.Contains($"lookups={lookups} inconclusive={inconclusive}", summary.Message);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Debug));
    }

    // One pass that would mark more than the limit changes nothing and tells the operator.
    [Fact]
    public async Task APassAboveTheLimitChangesNothingAndNotifiesOnce()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(ZanoListener.MaxUnaccountedPerPass + 1);
        var before = invoices.Select(i => i.GetPayments(false).Single().Details.ToString()).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices, logger);

        await listener.RunAsync();
        await listener.RunAsync();

        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Settled, i.GetPayments(false).Single().Status));
        Assert.Equal(before, invoices.Select(i => i.GetPayments(false).Single().Details.ToString()));
        Assert.Empty(listener.Updated);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical);

        var (scope, notification) = Assert.Single(listener.Sent);
        Assert.IsType<AdminScope>(scope);
        var held = Assert.IsType<ZanoReconciliationHeldNotification>(notification);
        Assert.Equal((4, 3), (held.PaymentCount, held.Limit));

        // Anchor + four daemon lookups + four wallet lookups.
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug
            && e.Message.EndsWith("lookups=9 inconclusive=0 notFound=4 unaccounted=0 held=4", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APassAtTheLimitProceeds()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(ZanoListener.MaxUnaccountedPerPass);
        var listener = new PassListener(new FakeRpc(), invoices, logger);

        await listener.RunAsync();

        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Unaccounted, i.GetPayments(false).Single().Status));
        Assert.DoesNotContain(listener.Sent, s => s.Notification is ZanoReconciliationHeldNotification);
        // The merchant alert goes to the store, as before.
        Assert.Equal(3, listener.Sent.Count(s => s is { Scope: StoreScope, Notification: ZanoPaymentReconciliationNotification }));
        Assert.Contains(logger.Entries, e => e.Message.EndsWith("unaccounted=3 held=0", StringComparison.Ordinal));
    }

    // "Not found" from a daemon that does not hold the wallet's own chain proves nothing.
    [Fact]
    public async Task NotFoundOnAnotherChainCountsAsInconclusive()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(4);
        var listener = new PassListener(new FakeRpc { DaemonHasAnchor = false }, invoices, logger);

        await listener.RunAsync();

        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Sent);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains("lookups=5 inconclusive=5 notFound=0 unaccounted=0 held=0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheHoldNotificationIsRateLimitedAndRetriedAfterAFailure()
    {
        var listener = new PassListener(new FakeRpc(), [], new CapturingLogger()) { FailSends = 1 };

        await listener.NotifyUnaccountingHeldAsync("w", 4, Now);
        Assert.Empty(listener.Sent);
        await listener.NotifyUnaccountingHeldAsync("w", 4, Now.AddSeconds(15));
        Assert.Single(listener.Sent);

        var sentAt = Now.AddSeconds(15);
        await listener.NotifyUnaccountingHeldAsync("w", 9, sentAt + ZanoListener.HoldNotificationInterval - TimeSpan.FromSeconds(1));
        Assert.Single(listener.Sent);
        await listener.NotifyUnaccountingHeldAsync("w", 9, sentAt + ZanoListener.HoldNotificationInterval);
        Assert.Equal(2, listener.Sent.Count);
        await listener.NotifyUnaccountingHeldAsync("other wallet", 5, sentAt);
        Assert.Equal(3, listener.Sent.Count);
    }

    [Fact]
    public void TheHoldNotificationTextNamesTheCountAndTheLimit()
    {
        var vm = new NotificationViewModel();
        ((INotificationHandler)new ZanoReconciliationHeldNotification.Handler()).FillViewModel(
            new ZanoReconciliationHeldNotification { PaymentCount = 7, Limit = 3 }, vm);

        Assert.Contains("7 settled payments look lost at once (limit 3)", vm.Body);
        Assert.Equal("zano-reconciliation-held", vm.Type);
    }

    // An ordinary poll with a matched payment, and one cut short by the pass budget,
    // must not put a payment id or transaction hash in Information output.
    [Fact]
    public async Task AnOrdinaryPollLogsNoPaymentIdOrHashAtInformation()
    {
        var logger = new CapturingLogger();
        var invoice = Invoice(1, InvoiceStatus.Settled, PaymentStatus.Settled, missingPolls: 0);
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1)] };
        var listener = new PassListener(rpc, [invoice], logger);

        await listener.RunAsync();
        var stats = new ZanoReconciliationStats();
        using var spent = new CancellationTokenSource();
        await spent.CancelAsync();
        Assert.Null(await listener.CheckDaemonFollowsWalletChainAsync("w", "ZANO", [new ZanoTransfer { TxHash = AnchorTx, Height = AnchorHeight }],
            stats, spent.Token, TestContext.Current.CancellationToken));

        Assert.Equal((1, 1), (stats.Lookups, stats.Inconclusive));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("probe budget exhausted", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Information &&
            (e.Message.Contains(AnchorTx, StringComparison.Ordinal) || e.Message.Contains(Tx(1), StringComparison.Ordinal) || e.Message.Contains(Pid(1), StringComparison.Ordinal)));
    }

    // A payment on an expired or invalid invoice advances once, then is left alone.
    [Theory]
    [InlineData(InvoiceStatus.Expired, PaymentStatus.Processing, 1)]
    [InlineData(InvoiceStatus.Invalid, PaymentStatus.Processing, 1)]
    [InlineData(InvoiceStatus.Expired, PaymentStatus.Settled, 0)]
    [InlineData(InvoiceStatus.Invalid, PaymentStatus.Settled, 0)]
    public async Task APaymentOnAClosedInvoiceIsWrittenOnlyWhenItChanges(InvoiceStatus status, PaymentStatus payment, int writes)
    {
        var invoice = Invoice(1, status, payment, missingPolls: 0);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)] }, [invoice], new CapturingLogger());

        await listener.RunAsync();

        Assert.Equal(writes, listener.Updated.Count);
        Assert.Equal(PaymentStatus.Settled, invoice.GetPayments(false).Single().Status);
        Assert.Equal(status, invoice.Status);
    }

    private static ZanoWalletPollEvent Poll(string walletKey) => new() { WalletKey = walletKey, CryptoCodes = ["ZANO"] };

    // Records which passes start and holds them until released.
    private sealed class GatedListener(EventAggregator events) : ZanoListener(null, events, Rpc(new FakeRpc()), ZanoPassFixture.Configuration(),
        null, NullLogger<ZanoListener>.Instance, null, null, null)
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _passes = [];

        public bool FailFirstPass { get; init; }
        public string[] Passes
        {
            get
            {
                lock (_passes)
                {
                    return _passes.ToArray();
                }
            }
        }

        public void Release() => _gate.TrySetResult();

        public async Task PassStarted(int count)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (Passes.Length < count)
            {
                await Task.Delay(5, timeout.Token);
            }
        }

        internal override async Task UpdateAllPaymentStatesForWalletGroupAsync(ZanoWalletGroup walletGroup, CancellationToken cancellationToken)
        {
            int number;
            lock (_passes)
            {
                _passes.Add(walletGroup.WalletKey);
                number = _passes.Count;
            }
            await _gate.Task.WaitAsync(cancellationToken);
            if (FailFirstPass && number == 1)
            {
                throw new InvalidOperationException("pass failed");
            }
        }
    }
}