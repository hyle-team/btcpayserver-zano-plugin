using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client;
using BTCPayServer.Configuration;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Zano.Controllers;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using Moq;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// The server admin's override for the blast-radius cap: it covers the payments it names,
// once, and never the checks of a pass.
public class ZanoUnaccountingHoldTests
{
    private const string Wallet = "w";
    private const int Limit = ZanoListener.MaxUnapprovedLosses;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public async Task OnlyTheApprovedPaymentsAreMarkedAndOnlyByTheNextPass()
    {
        var logger = new CapturingLogger();
        var hold = new ZanoUnaccountingHold();
        var invoices = LostPayments(6);
        var listener = new PassListener(new FakeRpc(), invoices, logger, hold);

        await listener.RunAsync();
        Assert.Equal(6, hold.GetHeld(DateTimeOffset.UtcNow).Count);
        Assert.Equal(new ZanoUnaccountingHold.ApprovalResult(4, 0, 0, 2), hold.Approve(Keys(1, 2, 3, 4), "admin@example.com", DateTimeOffset.UtcNow));
        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Settled, i.Payment().Status));

        await listener.RunAsync();
        Assert.All(invoices[..4], i => Assert.Equal(PaymentStatus.Unaccounted, i.Payment().Status));
        Assert.All(invoices[4..], i => Assert.Equal(PaymentStatus.Settled, i.Payment().Status));
        Assert.Equal(4, logger.Entries.Count(e => e.Message.Contains("loss approved by admin@example.com", StringComparison.Ordinal)));

        // The two others are within the limit on their own. The approval must not let them pass.
        await listener.RunAsync();
        Assert.All(invoices[4..], i => Assert.Equal(PaymentStatus.Settled, i.Payment().Status));
        Assert.Equal(["invoice-5", "invoice-6"], hold.GetHeld(DateTimeOffset.UtcNow).Select(h => h.Payment.InvoiceId));
        // The stores hear about the marked ones, the operator about what is still held.
        Assert.Equal(4, listener.Sent.Count(s => s.Notification is ZanoPaymentReconciliationNotification));
        Assert.Equal([6, 2], listener.Sent.Select(s => s.Notification).OfType<ZanoReconciliationHeldNotification>().Select(n => n.PaymentCount));
    }

    [Fact]
    public async Task APaymentThatJoinsAfterTheApprovalStaysOnHold()
    {
        var hold = new ZanoUnaccountingHold();
        var invoices = LostPayments(5);
        var listener = new PassListener(new FakeRpc(), invoices[..4], null, hold);
        await listener.RunAsync();
        hold.Approve(Keys(1, 2, 3, 4), "admin", DateTimeOffset.UtcNow);

        listener.Scanned = invoices;
        await listener.RunAsync();
        await listener.RunAsync();

        Assert.All(invoices[..4], i => Assert.Equal(PaymentStatus.Unaccounted, i.Payment().Status));
        Assert.Equal(PaymentStatus.Settled, invoices[4].Payment().Status);
    }

    // Every check of the pass still applies to an approved payment.
    [Theory]
    [InlineData("wallet history")]
    [InlineData("wallet lookup")]
    [InlineData("daemon")]
    public async Task AnApprovedPaymentThatReappearsIsNotTouched(string source)
    {
        var hold = new ZanoUnaccountingHold();
        var rpc = new FakeRpc();
        var invoices = LostPayments(4);
        var listener = new PassListener(rpc, invoices, null, hold);
        await listener.RunAsync();
        hold.Approve(Keys(1, 2, 3, 4), "admin", DateTimeOffset.UtcNow);

        switch (source)
        {
            case "wallet history":
                rpc.WalletReceipts.Add(Receipt(1));
                break;
            case "wallet lookup":
                rpc.WalletStillLists.Add(Tx(1));
                break;
            default:
                // Known to the daemon, under a payment ID the wallet history does not show.
                var elsewhere = Receipt(1);
                elsewhere.SubtransfersByPid[0].PaymentId = Pid(99);
                rpc.WalletReceipts.Add(elsewhere);
                break;
        }
        await listener.RunAsync();

        Assert.Equal(PaymentStatus.Settled, invoices[0].Payment().Status);
        Assert.All(invoices[1..], i => Assert.Equal(PaymentStatus.Unaccounted, i.Payment().Status));

        // Its approval is gone: lost again, it needs a new decision.
        rpc.WalletReceipts.Clear();
        rpc.WalletStillLists.Clear();
        SetMissCount(invoices[0], 4);
        // A new listener, because this one remembers for five minutes that the daemon has it.
        await new PassListener(rpc, invoices, null, hold).RunAsync();
        Assert.Equal(PaymentStatus.Settled, invoices[0].Payment().Status);
        Assert.Equal("invoice-1", Assert.Single(hold.GetHeld(DateTimeOffset.UtcNow)).Payment.InvoiceId);
    }

    [Fact]
    public async Task AnApprovalDoesNothingWhileTheDaemonIsOnAnotherChain()
    {
        var hold = new ZanoUnaccountingHold();
        var rpc = new FakeRpc();
        var invoices = LostPayments(4);
        var listener = new PassListener(rpc, invoices, null, hold);
        await listener.RunAsync();
        hold.Approve(Keys(1, 2, 3, 4), "admin", DateTimeOffset.UtcNow);

        rpc.DaemonHasAnchor = false;
        await listener.RunAsync();
        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Settled, i.Payment().Status));

        rpc.DaemonHasAnchor = true;
        await listener.RunAsync();
        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Unaccounted, i.Payment().Status));
    }

    // A pass that reaches only part of an incident must not mark that part because it is
    // small enough on its own.
    [Fact]
    public async Task APassCutShortDoesNotSlipUnderTheLimit()
    {
        var rpc = new FakeRpc();
        var invoices = LostPayments(4);
        var listener = new PassListener(rpc, invoices);
        await listener.RunAsync();

        // The third daemon answer is unusable: the pass stops after two payments.
        rpc.DaemonFailsOn.Add(Tx(3));
        for (var pass = 0; pass < 6; pass++)
        {
            await listener.RunAsync();
        }

        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Settled, i.Payment().Status));
        Assert.Empty(listener.Updated);
    }

    // Decided: approvals live in memory. A restart forgets them, and nothing is marked
    // until the admin decides again on the list the new process builds.
    [Fact]
    public async Task ARestartForgetsTheApprovalAndRebuildsTheList()
    {
        var hold = new ZanoUnaccountingHold();
        var invoices = LostPayments(4);
        await new PassListener(new FakeRpc(), invoices, null, hold).RunAsync();
        hold.Approve(Keys(1, 2, 3, 4), "admin", DateTimeOffset.UtcNow);

        var afterRestart = new ZanoUnaccountingHold();
        Assert.Empty(afterRestart.GetHeld(DateTimeOffset.UtcNow));
        await new PassListener(new FakeRpc(), invoices, null, afterRestart).RunAsync();

        Assert.All(invoices, i => Assert.Equal(PaymentStatus.Settled, i.Payment().Status));
        Assert.Equal(4, afterRestart.GetHeld(DateTimeOffset.UtcNow).Count(h => !h.Approved));
    }

    [Fact]
    public async Task AFailedWriteDoesNotUseUpTheApproval()
    {
        var hold = new ZanoUnaccountingHold();
        var listener = new PassListener(new FakeRpc(), LostPayments(4), null, hold);
        await listener.RunAsync();
        hold.Approve(Keys(1, 2, 3, 4), "admin", DateTimeOffset.UtcNow);

        listener.FailUpdates = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(listener.RunAsync);
        // The next pass reads the rows from the database, where nothing changed.
        listener.Scanned = LostPayments(4);
        await listener.RunAsync();

        Assert.All(listener.Scanned, i => Assert.Equal(PaymentStatus.Unaccounted, i.Payment().Status));
    }

    [Fact]
    public void ADoubleClickApprovesOnce()
    {
        var hold = Held(4);
        Assert.Equal(new ZanoUnaccountingHold.ApprovalResult(4, 0, 0, 0), hold.Approve(Keys(1, 2, 3, 4), "first", Now));
        Assert.Equal(new ZanoUnaccountingHold.ApprovalResult(0, 4, 0, 0), hold.Approve(Keys(1, 2, 3, 4), "second", Now.AddMinutes(30)));

        // It neither renews the hour nor replaces the name.
        Assert.All(Decide(hold, Now.AddMinutes(59), 1, 2, 3, 4).ApprovedBy.Values, by => Assert.Equal("first", by));
        Assert.Empty(Decide(hold, Now.AddMinutes(60), 1, 2, 3, 4).Apply);

        // And after the payments were marked there is nothing left to approve.
        hold = Held(4);
        hold.Approve(Keys(1, 2, 3, 4), "first", Now);
        hold.Applied(Wallet, Decide(hold, Now, 1, 2, 3, 4).Apply, Now);
        Assert.Equal(new ZanoUnaccountingHold.ApprovalResult(0, 0, 4, 0), hold.Approve(Keys(1, 2, 3, 4), "first", Now));
    }

    [Fact]
    public void OnlyPaymentsOnHoldCanBeApproved()
    {
        var hold = Held(4);
        Assert.Equal(new ZanoUnaccountingHold.ApprovalResult(1, 0, 1, 3), hold.Approve(Keys(1, 9), "admin", Now));
        Assert.Equal(Keys(1), Decide(hold, Now, 1, 2, 3, 4, 9).Apply);
    }

    // The list changed between the page and the click.
    [Fact]
    public void AChangedListApprovesWhatWasShownAndIsStillHeld()
    {
        var hold = Held(4);
        hold.Seen(Wallet, Key(2));
        Decide(hold, Now, 1, 3, 4, 5, 6);

        Assert.Equal(new ZanoUnaccountingHold.ApprovalResult(3, 0, 1, 2), hold.Approve(Keys(1, 2, 3, 4), "admin", Now));
        var decision = Decide(hold, Now, 1, 3, 4, 5, 6);
        Assert.Equal(Keys(1, 3, 4), decision.Apply.Order());
        Assert.Equal((2, 2), (decision.HeldNow, decision.HeldTotal));
    }

    [Fact]
    public void AnApprovalWorksOncePerPayment()
    {
        var hold = Held(4);
        hold.Approve(Keys(1, 2, 3, 4), "admin", Now);
        hold.Applied(Wallet, Decide(hold, Now, 1, 2, 3, 4).Apply, Now);

        // Recovered in the meantime and lost again: held, not marked.
        var again = Decide(hold, Now.AddMinutes(10), 1);
        Assert.Empty(again.Apply);
        Assert.Equal(1, again.HeldNow);
    }

    // For the hour an approval lives, what it marked still counts toward the limit. After
    // that the ordinary rule applies again.
    [Fact]
    public void ALaterLossIsHeldForAnHourThenFollowsTheOrdinaryRule()
    {
        var hold = Held(4);
        hold.Approve(Keys(1, 2, 3, 4), "admin", Now);
        hold.Applied(Wallet, Decide(hold, Now, 1, 2, 3, 4).Apply, Now);

        Assert.Empty(Decide(hold, Now.AddMinutes(59), 5).Apply);
        Assert.Equal(Keys(5), Decide(hold, Now.AddMinutes(60), 5).Apply);
    }

    [Fact]
    public void ExactlyTheLimitProceedsOneMoreIsHeld()
    {
        var hold = new ZanoUnaccountingHold();
        Assert.Equal(Limit, Decide(hold, Now, 1, 2, 3).Apply.Count);
        var above = Decide(hold, Now, 1, 2, 3, 4);
        Assert.Empty(above.Apply);
        Assert.Equal((4, 4), (above.HeldNow, above.HeldTotal));

        // Wallets do not add up.
        Assert.Single(hold.Decide("other", [Payment(9)], Limit, Now).Apply);
    }

    [Fact]
    public void AHeldPaymentNoPassConfirmsLeavesTheList()
    {
        var hold = Held(4);
        Assert.Equal(4, hold.GetHeld(Now + ZanoUnaccountingHold.HeldLifetime - TimeSpan.FromSeconds(1)).Count);
        Assert.Empty(hold.GetHeld(Now + ZanoUnaccountingHold.HeldLifetime));
    }

    // HTTP behaviour (403 for others, refused without a token) is in the integration tests.
    [Fact]
    public void ThePageIsForServerAdminsAndThePostNeedsAToken()
    {
        var authorize = Assert.Single(typeof(UIZanoServerController).GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>());
        Assert.Equal(Policies.CanModifyServerSettings, authorize.Policy);
        var post = typeof(UIZanoServerController).GetMethod(nameof(UIZanoServerController.ApproveHeldPayments))!;
        Assert.Single(post.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false));
        Assert.Single(post.GetCustomAttributes(typeof(HttpPostAttribute), false));
    }

    [Fact]
    public void TheAnswerNamesEveryGroup()
    {
        Assert.Equal(
            "Loss accepted for 3 payments. Each is checked again on the next poll and marked only if it is still missing. " +
            "Already accepted: 1 payment. No longer on hold, nothing done: 1 payment. Not part of this approval and still on hold: 2 payments.",
            UIZanoServerController.Describe(new(3, 1, 1, 2)));
    }

    [Theory]
    [InlineData(7, "7 settled payments look lost. They were not changed, because more than 3 went missing within an hour.")]
    [InlineData(1, "1 settled payment looks lost. It was not changed, because more than 3 went missing within an hour.")]
    public void TheNotificationNamesTheCountAndLeadsToThePage(int count, string expected)
    {
        var links = new Mock<LinkGenerator>();
        links.Setup(l => l.GetPathByAddress(It.IsAny<RouteValuesAddress>(), It.IsAny<RouteValueDictionary>(),
                It.IsAny<PathString>(), It.IsAny<FragmentString>(), It.IsAny<LinkOptions>()))
            .Returns((RouteValuesAddress address, RouteValueDictionary _, PathString _, FragmentString _, LinkOptions _) =>
                $"{address.ExplicitValues["controller"]}/{address.ExplicitValues["action"]}");
        var vm = new NotificationViewModel();

        ((INotificationHandler)new ZanoReconciliationHeldNotification.Handler(links.Object, new BTCPayServerOptions { RootPath = "/" })).FillViewModel(
            new ZanoReconciliationHeldNotification { PaymentCount = count, Limit = Limit }, vm);

        Assert.Contains(expected, vm.Body);
        Assert.Equal("zano-reconciliation-held", vm.Type);
        Assert.Equal($"UIZanoServer/{nameof(UIZanoServerController.HeldPayments)}", vm.ActionLink);
    }

    private static string Key(int n) => $"ZANO/{Tx(n)}#{Pid(n)}";
    private static string[] Keys(params int[] numbers) => numbers.Select(Key).ToArray();
    private static ZanoHeldPayment Payment(int n) => new("ZANO", $"{Tx(n)}#{Pid(n)}", $"invoice-{n}", "Settled", Tx(n), 1m, "ZANO");

    private static ZanoUnaccountingHold.Decision Decide(ZanoUnaccountingHold hold, DateTimeOffset now, params int[] missing)
        => hold.Decide(Wallet, missing.Select(Payment).ToList(), Limit, now);

    private static ZanoUnaccountingHold Held(int count)
    {
        var hold = new ZanoUnaccountingHold();
        Decide(hold, Now, Enumerable.Range(1, count).ToArray());
        return hold;
    }

    private static void SetMissCount(InvoiceEntity invoice, int count) => invoice.Payment().Details["missingPollCount"] = count;
}