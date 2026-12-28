using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;

using Microsoft.Extensions.Logging;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// More payments lost than the limit allows: they go on hold, are never marked unless they came
// back first, and the server admins are told once. All of it is read from the payment rows.
public class ZanoLossHoldTests
{
    // The daemon answer cache (5 minutes) plus the five checks.
    private const int PassesUntilMarked = 20 + 5;

    [Fact]
    public async Task EveryMissingPaymentGoesOnHoldNotOnlyThoseThatAreDue()
    {
        var invoices = LostPayments(5);
        SetDetail(invoices[3], "missingPollCount", 1);
        SetDetail(invoices[4], "missingPollCount", 0);
        var listener = new PassListener(new FakeRpc(), invoices);

        await listener.PollAsync(1);

        Assert.All(invoices, i => Assert.True(IsHeld(i)));
        AssertStatus(PaymentStatus.Settled, invoices);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task TheRestStaysOnHoldWhenSomeComeBack(int back, bool restart)
    {
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices);

        listener.Endpoints.DaemonKnows.UnionWith(invoices[..back].Select(TxOf));
        await listener.PollAsync(1);
        Assert.All(invoices[..back], i => Assert.False(IsHeld(i)));
        if (restart)
        {
            listener = Restart(listener);
        }

        await listener.PollAsync(PassesUntilMarked);
        AssertStatus(PaymentStatus.Settled, invoices);
        // The ones that came back do not count any more either.
        listener.ClockOffset += ZanoListener.LossWindow;
        await listener.PollAsync(PassesUntilMarked);

        AssertStatus(PaymentStatus.Settled, invoices);
        Assert.All(invoices[back..], i => Assert.True(IsHeld(i)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRestStaysOnHoldWhenOthersLeaveTheWindow(bool stillScanned)
    {
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices);
        foreach (var invoice in invoices[..3])
        {
            SetDetail(invoice, "settledAt", listener.UtcNow.AddHours(-47).ToUnixTimeSeconds());
        }

        listener.ClockOffset += TimeSpan.FromHours(2);
        await listener.PollAsync(1);
        if (!stillScanned)
        {
            listener.Scanned = invoices[3..];
        }
        await listener.PollAsync(PassesUntilMarked);

        AssertStatus(PaymentStatus.Settled, invoices);
    }

    // A hold is no reason to look for ever: BTCPay checks no other coin's settled payment at all.
    [Fact]
    public async Task HeldPaymentsAreCheckedUntilTheir48HoursAreOver()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices, logger);
        listener.ClockOffset += TimeSpan.FromHours(47);
        listener.Endpoints.DaemonLookups.Clear();
        await listener.PollAsync(1);
        Assert.All(invoices, i => Assert.Equal(1, listener.Endpoints.DaemonLookups[TxOf(i)]));
        Assert.All(invoices, i => Assert.True(NeedsReconciliation(i, listener.UtcNow)));

        listener.ClockOffset += TimeSpan.FromHours(1);
        // One last write takes them out of the selection.
        await listener.PollAsync(1);
        Assert.All(invoices, i => Assert.Null(i.Payment().Details["reconciliationActive"]));
        Assert.All(invoices, i => Assert.False(NeedsReconciliation(i, listener.UtcNow)));

        // Their invoices may still be scanned for another payment.
        listener.Endpoints.DaemonLookups.Clear();
        listener.Updated.Clear();
        logger.Entries.Clear();
        await listener.PollAsync(PassesUntilMarked);
        Assert.DoesNotContain(invoices, i => listener.Endpoints.DaemonLookups.ContainsKey(TxOf(i)));
        Assert.Empty(listener.Updated);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Single(listener.Sent);
        AssertStatus(PaymentStatus.Settled, invoices);

        // Nor do they count against a payment that is lost now, or show up in the next alert.
        var later = LostPayments(9)[4..];
        Assert.All(later, i => SetDetail(i, "settledAt", listener.UtcNow.ToUnixTimeSeconds()));
        listener.Scanned = [.. invoices, later[0]];
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, later[0]);
        AssertStatus(PaymentStatus.Settled, invoices);
        listener.Scanned = [.. invoices, .. later[1..]];
        await listener.PollAsync(1);
        Assert.Equal(later[1..].Select(i => i.Id), Assert.IsType<ZanoReconciliationHeldNotification>(listener.Sent[^1].Notification).InvoiceIds);
    }

    // The 48 hours of a payment can end during an incident. It counts until the hour is over.
    [Theory]
    [InlineData("on hold", 4, false)]
    [InlineData("on hold", 4, true)]
    [InlineData("back from hold", 4, false)]
    [InlineData("back from hold", 4, true)]
    [InlineData("marked and restored", 3, false)]
    [InlineData("marked and restored", 3, true)]
    public async Task APaymentWhoseWindowEndsStillCountsForTheHour(string state, int count, bool anHourLater)
    {
        var invoices = LostPayments(count);
        Assert.All(invoices, i => SetDetail(i, "settledAt", DateTimeOffset.UtcNow.AddHours(-48).AddMinutes(1).ToUnixTimeSeconds()));
        var listener = new PassListener(new FakeRpc(), invoices);
        await listener.PollAsync(1);
        if (state != "on hold")
        {
            listener.Endpoints.WalletReceipts.AddRange(Enumerable.Range(1, count).Select(n => Receipt(n)));
            await listener.PollAsync(1);
        }
        AssertStatus(PaymentStatus.Settled, invoices);

        listener.ClockOffset += anHourLater ? ZanoListener.LossWindow : TimeSpan.FromMinutes(5);
        var next = Invoice(5, InvoiceStatus.Settled, PaymentStatus.Settled);
        // As the database query selects them.
        listener.Scanned = invoices.Append(next).Where(i => NeedsReconciliation(i, listener.UtcNow)).ToArray();
        await listener.PollAsync(5);

        AssertStatus(anHourLater ? PaymentStatus.Unaccounted : PaymentStatus.Settled, next);
        Assert.Equal(!anHourLater, IsHeld(next));
        AssertStatus(PaymentStatus.Settled, invoices);
    }

    // Whoever lists it: then it is an ordinary payment again.
    [Theory]
    [InlineData("wallet history")]
    [InlineData("wallet lookup")]
    [InlineData("daemon")]
    public async Task APaymentThatCameBackIsCheckedLikeAnyOther(string source)
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices, logger);
        var rpc = listener.Endpoints;
        switch (source)
        {
            case "wallet history":
                rpc.WalletReceipts.AddRange(Enumerable.Range(1, 4).Select(n => Receipt(n)));
                break;
            case "wallet lookup":
                rpc.WalletStillLists.UnionWith(invoices.Select(TxOf));
                break;
            default:
                rpc.DaemonKnows.UnionWith(invoices.Select(TxOf));
                break;
        }

        await listener.PollAsync(1);

        Assert.All(invoices, i => Assert.False(IsHeld(i)));
        Assert.All(invoices, i => Assert.Null(i.Payment().Details["missingPollCount"]));
        Assert.All(invoices, i => Assert.Single(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains($"{i.Id} was found again", StringComparison.Ordinal)));
        // Later polls have nothing to write.
        listener.Updated.Clear();
        await listener.PollAsync(3);
        Assert.Empty(listener.Updated);

        listener.ClockOffset += ZanoListener.LossWindow;
        rpc.WalletReceipts.RemoveAll(r => r.TxHash == Tx(1));
        rpc.WalletStillLists.Remove(Tx(1));
        rpc.DaemonKnows.Remove(Tx(1));
        await listener.PollAsync(PassesUntilMarked);
        AssertStatus(PaymentStatus.Unaccounted, invoices[0]);
        AssertStatus(PaymentStatus.Settled, invoices[1..]);
    }

    // For an hour the ones that came back still count, also after a restart.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task APaymentLostSoonAfterAHoldGoesOnHoldToo(bool restart, bool anHourLater)
    {
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices);
        // A long hold: its start and its alert are not what counts.
        listener.ClockOffset += TimeSpan.FromHours(3);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        await listener.PollAsync(1);
        if (restart)
        {
            listener = Restart(listener);
        }
        if (anHourLater)
        {
            listener.ClockOffset += ZanoListener.LossWindow;
        }

        var fifth = Invoice(5, InvoiceStatus.Settled, PaymentStatus.Settled);
        listener.Scanned = [.. invoices, fifth];
        await listener.PollAsync(PassesUntilMarked);

        AssertStatus(anHourLater ? PaymentStatus.Unaccounted : PaymentStatus.Settled, fifth);
        Assert.Equal(!anHourLater, IsHeld(fifth));
    }

    // The wallet's history is read again and again: that rewrites the row, not what it recorded.
    [Fact]
    public async Task AMissedPollAfterAHoldKeepsItsTimes()
    {
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices);
        listener.Endpoints.WalletReceipts.AddRange(Enumerable.Range(1, 4).Select(n => Receipt(n)));
        await listener.PollAsync(1);
        var before = invoices.Select(Times).ToArray();
        Assert.All(before, t => Assert.True(t is { HoldEndedAt: not null, HoldAlertedAt: not null }));

        Assert.All(invoices, i => SetDetail(i, "missingPollCount", 1));
        await listener.PollAsync(1);

        Assert.Equal(before, invoices.Select(Times));
        Assert.All(invoices, i => Assert.Equal(0, Details(i).MissingPollCount));

        static (long? HeldAt, long? HoldEndedAt, long? HoldAlertedAt) Times(InvoiceEntity invoice)
            => (Details(invoice).HeldAt, Details(invoice).HoldEndedAt, Details(invoice).HoldAlertedAt);
    }

    [Fact]
    public async Task APaymentThatGoesMissingDuringAHoldJoinsItAtItsFirstMiss()
    {
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices);
        listener.ClockOffset += TimeSpan.FromHours(3);
        var fifth = Invoice(5, InvoiceStatus.Settled, PaymentStatus.Settled);
        listener.Scanned = [.. invoices, fifth];

        await listener.PollAsync(1);

        Assert.True(IsHeld(fifth));
        AssertStatus(PaymentStatus.Settled, [.. invoices, fifth]);
    }

    // A pass that reaches only part of an incident must not mark that part because it is
    // small enough on its own.
    [Fact]
    public async Task APassCutShortDoesNotSlipUnderTheLimit()
    {
        var invoices = LostPayments(4);
        var rpc = new FakeRpc();
        // The third daemon answer is unusable: the pass stops after two payments.
        rpc.DaemonFailsOn.Add(Tx(3));
        var listener = new PassListener(rpc, invoices);

        await listener.PollAsync(6);

        AssertStatus(PaymentStatus.Settled, invoices);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheAdminsGetOneAlertAndTheLogListsEveryPayment(bool restart)
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(4);
        invoices[3].StoreId = "other-store";
        var listener = await HoldAsync(invoices, logger);

        var (scope, notification) = Assert.Single(listener.Sent);
        Assert.IsType<AdminScope>(scope);
        var alert = Assert.IsType<ZanoReconciliationHeldNotification>(notification);
        Assert.Equal((4, 4), (alert.PaymentCount, alert.InvoiceCount));
        Assert.Equal(invoices.Select(i => i.Id), alert.InvoiceIds.Order());
        var line = Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical).Message;
        Assert.All(invoices, i => Assert.Contains($"invoice {i.Id}, store {i.StoreId}, 1 ZANO, tx {TxOf(i)}", line));
        Assert.Contains("the wallet at BTCPAY_ZANO_WALLET_DAEMON_URI", line);
        Assert.Contains("The stores were not notified.", line);

        // An unchanged list is no news, however long it stays and whoever asks.
        if (restart)
        {
            listener = Restart(listener, logger);
        }
        await listener.PollAsync(5);
        listener.ClockOffset += ZanoListener.HoldAlertInterval * 7;
        await listener.PollAsync(5);
        Assert.Equal(restart ? 0 : 1, listener.Sent.Count);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical);
    }

    // Thirteen payments on twelve invoices.
    [Fact]
    public async Task ALongListIsCutInTheAlertButNotInTheLog()
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(13);
#pragma warning disable CS0618
        invoices[0].Payments.Add(invoices[12].Payment());
#pragma warning restore CS0618
        var listener = new PassListener(new FakeRpc(), invoices[..12], logger);

        await listener.PollAsync(1);

        var alert = Assert.IsType<ZanoReconciliationHeldNotification>(Assert.Single(listener.Sent).Notification);
        Assert.Equal((13, 12), (alert.PaymentCount, alert.InvoiceCount));
        Assert.Equal(ZanoReconciliationHeldNotification.MaxInvoiceIds, alert.InvoiceIds.Distinct().Count());
        var line = Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical).Message;
        Assert.All(Enumerable.Range(1, 13), n => Assert.Contains(Tx(n), line));
    }

    // The log names an added payment at once, the alert when the last one is an hour old.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddedPaymentsAreAlertedAtMostOncePerHour(bool restart)
    {
        var logger = new CapturingLogger();
        var invoices = LostPayments(6);
        var listener = await HoldAsync(invoices[..4], logger);
        listener.ClockOffset += TimeSpan.FromMinutes(5);
        listener.Scanned = invoices[..5];
        await listener.PollAsync(1);
        listener.ClockOffset += TimeSpan.FromMinutes(5);
        listener.Scanned = invoices;
        await listener.PollAsync(1);
        Assert.Equal([4, 1, 1], logger.Entries.Where(e => e.Level == LogLevel.Critical).Select(e => e.Message.Split("\n  invoice ").Length - 1));
        Assert.Single(listener.Sent);

        if (restart)
        {
            listener = Restart(listener);
        }
        listener.Sent.Clear();
        listener.ClockOffset += TimeSpan.FromMinutes(49);
        await listener.PollAsync(1);
        Assert.Empty(listener.Sent);
        listener.ClockOffset += TimeSpan.FromMinutes(1);
        await listener.PollAsync(1);

        // It lists all that are on hold, the added ones first.
        var alert = Assert.IsType<ZanoReconciliationHeldNotification>(Assert.Single(listener.Sent).Notification);
        Assert.Equal((6, 6), (alert.PaymentCount, alert.InvoiceCount));
        Assert.Equal(["invoice-5", "invoice-6"], alert.InvoiceIds[..2]);
        listener.ClockOffset += ZanoListener.HoldAlertInterval;
        await listener.PollAsync(5);
        Assert.Single(listener.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedAlertIsSentAgain(bool restart)
    {
        var invoices = LostPayments(4);
        var listener = new PassListener(new FakeRpc(), invoices) { FailSends = 2 };
        await listener.PollAsync(2);
        Assert.Empty(listener.Sent);
        Assert.All(invoices, i => Assert.True(IsHeld(i)));

        if (restart)
        {
            listener = Restart(listener);
        }
        // Also when their 48 hours are over by then.
        listener.ClockOffset += TimeSpan.FromHours(49);
        Assert.All(invoices, i => Assert.True(NeedsReconciliation(i, listener.UtcNow)));
        await listener.PollAsync(3);

        Assert.Equal(4, Assert.IsType<ZanoReconciliationHeldNotification>(Assert.Single(listener.Sent).Notification).PaymentCount);
        Assert.All(invoices, i => Assert.False(NeedsReconciliation(i, listener.UtcNow + ZanoListener.HoldAlertInterval)));
    }

    // Payments that come and go: one alert, not one for each time.
    [Fact]
    public async Task ANewHoldWithinTheHourWaitsForItsAlert()
    {
        var invoices = LostPayments(4);
        var listener = await HoldAsync(invoices);
        for (var i = 0; i < 3; i++)
        {
            listener.Endpoints.WalletReceipts.AddRange(Enumerable.Range(1, 4).Select(n => Receipt(n)));
            await listener.PollAsync(1);
            Assert.All(invoices, invoice => Assert.False(IsHeld(invoice)));
            listener.Endpoints.WalletReceipts.Clear();
            await listener.PollAsync(PassesUntilMarked);
            Assert.All(invoices, invoice => Assert.True(IsHeld(invoice)));
        }
        Assert.Single(listener.Sent);

        listener.ClockOffset += ZanoListener.HoldAlertInterval;
        await listener.PollAsync(2);
        Assert.Equal(2, listener.Sent.Count);
    }

    // An alert that had to wait can go out when the 48 hours of its payments are over.
    [Fact]
    public async Task TheHourlyLimitOutlastsTheWindowOfTheAlertedPayments()
    {
        var alerted = LostPayments(4);
        var now = DateTimeOffset.UtcNow;
        Assert.All(alerted, i =>
        {
            SetDetail(i, "settledAt", now.AddHours(-49).ToUnixTimeSeconds());
            SetDetail(i, "heldAt", now.AddMinutes(-70).ToUnixTimeSeconds());
            SetDetail(i, "holdAlertedAt", now.AddMinutes(-10).ToUnixTimeSeconds());
        });
        var added = LostPayments(8)[4..];
        var listener = new PassListener(new FakeRpc(), []);

        await PollSelectedAsync();
        Assert.All(added, i => Assert.True(IsHeld(i)));
        Assert.Empty(listener.Sent);

        listener.ClockOffset += TimeSpan.FromMinutes(50);
        await PollSelectedAsync();
        Assert.Equal(added.Select(i => i.Id), Assert.IsType<ZanoReconciliationHeldNotification>(Assert.Single(listener.Sent).Notification).InvoiceIds);

        // As the database query selects them.
        Task PollSelectedAsync()
        {
            listener.Scanned = alerted.Concat(added).Where(i => NeedsReconciliation(i, listener.UtcNow)).ToArray();
            return listener.PollAsync(1);
        }
    }

    [Fact]
    public async Task NothingIsAlertedWhenTheHoldCouldNotBeSaved()
    {
        var listener = new PassListener(new FakeRpc(), LostPayments(4)) { FailUpdates = 1 };
        await Assert.ThrowsAsync<InvalidOperationException>(listener.RunAsync);
        Assert.Empty(listener.Sent);

        // The next pass reads the rows from the database, where nothing changed.
        listener.Scanned = LostPayments(4);
        await listener.RunAsync();

        Assert.All(listener.Scanned, i => Assert.True(IsHeld(i)));
        Assert.Single(listener.Sent);
    }

    [Theory]
    [InlineData(1, 1, "1 settled Zano payment is missing from the daemon and the wallet.", "so it stays settled.", "Invoice: i1. The")]
    [InlineData(4, 3, "4 settled Zano payments are missing from the daemon and the wallet.", "so they stay settled.", "Invoices: i1, i2, i3. The")]
    [InlineData(12, 12, "12 settled Zano payments are", "More than 3 transactions went missing within an hour", "Invoices: i1, i2, i3, i4, i5, i6, i7, i8, i9, i10 and 2 more. The")]
    public void TheAlertNamesTheInvoicesAndLinksNowhere(int payments, int invoices, string count, string reason, string list)
    {
        var vm = new NotificationViewModel();

        ((INotificationHandler)new ZanoReconciliationHeldNotification.Handler()).FillViewModel(new ZanoReconciliationHeldNotification
        {
            PaymentCount = payments,
            InvoiceCount = invoices,
            InvoiceIds = Enumerable.Range(1, invoices).Select(n => $"i{n}").Take(ZanoReconciliationHeldNotification.MaxInvoiceIds).ToList()
        }, vm);

        Assert.StartsWith(count, vm.Body);
        Assert.Contains(reason, vm.Body);
        Assert.Contains(list, vm.Body);
        Assert.Contains("The stores were not notified. If the loss is real, tell them", vm.Body);
        Assert.Equal("zano-reconciliation-held", vm.Type);
        Assert.Null(vm.ActionLink);
    }

    private static async Task<PassListener> HoldAsync(InvoiceEntity[] invoices, CapturingLogger? logger = null)
    {
        var listener = new PassListener(new FakeRpc(), invoices, logger);
        await listener.PollAsync(1);
        Assert.All(invoices, i => Assert.True(IsHeld(i)));
        return listener;
    }

    // A new process: same rows and endpoints, empty memory.
    private static PassListener Restart(PassListener old, CapturingLogger? logger = null)
        => new(old.Endpoints, old.Scanned, logger) { ClockOffset = old.ClockOffset };

    private static bool IsHeld(InvoiceEntity invoice) => invoice.Payment().Details["heldAt"] != null;

    private static bool NeedsReconciliation(InvoiceEntity invoice, DateTimeOffset now)
        => ZanoListener.NeedsReconciliation(invoice.Payment().Status, Details(invoice), invoice.Payment().ReceivedTime, now);
}