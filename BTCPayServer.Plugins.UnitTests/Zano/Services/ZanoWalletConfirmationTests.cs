using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;

using Newtonsoft.Json.Linq;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

using Kind = BTCPayServer.Plugins.Zano.Services.ZanoPaymentReconciliationNotification.Kind;
using Reason = BTCPayServer.Plugins.Zano.Services.ZanoPaymentReconciliationNotification.Reason;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// A payment settles only with coins that the connected wallet counts. Whole polls.
public class ZanoWalletConfirmationTests
{
    private const int Checks = ZanoWalletCheck.PollsToBeSure;
    private const decimal One = 1_000_000_000_000m;

    // Every way that ends in a settled payment, and what the wallet makes of the payment when it
    // reads its block.
    public enum Way { Open, Late, Recorded, OutsideHistory, Lost, LostOutsideHistory }

    public enum Wallet { Counts, LeavesOut, CountsLess, DoesNotAnswer }

    public static TheoryData<Way, Wallet> Cases()
    {
        var cases = new TheoryData<Way, Wallet>();
        foreach (var way in Enum.GetValues<Way>())
        {
            foreach (var wallet in Enum.GetValues<Wallet>())
            {
                cases.Add(way, wallet);
            }
        }
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task APaymentSettlesOnlyWhenTheWalletCountsIt(Way way, Wallet wallet)
    {
        var (listener, invoice) = Start(way);
        var rpc = listener.Endpoints;
        var before = way is Way.Lost or Way.LostOutsideHistory ? PaymentStatus.Unaccounted : PaymentStatus.Processing;

        // The daemon has it in a block with 15 confirmations, the wallet has not read that block.
        rpc.WalletReadUpTo = AnchorHeight - 1;
        await listener.PollAsync(Checks * 2);
        AssertStatus(before, invoice);
        Assert.Empty(listener.Sent);

        WalletReadsTheBlock(rpc, way, wallet);
        await listener.PollAsync(Checks - 1);
        AssertStatus(wallet == Wallet.Counts ? PaymentStatus.Settled : before, invoice);
        await listener.PollAsync(Checks * 3);
        var told = wallet is Wallet.LeavesOut or Wallet.CountsLess;
        if (told)
        {
            AssertStatus(before, invoice);
            var alert = Alert(Assert.Single(listener.Sent));
            Assert.Equal((Kind.NotCounted, null, "1 ZANO", wallet == Wallet.CountsLess ? "0.001 ZANO" : null, before.ToString()),
                (alert.EventKind, alert.NotCountedReason, alert.Amount, alert.Counted, alert.RestoredStatus));
            Assert.Equal((invoice.Id, Text(alert)), Assert.Single(listener.InvoiceLog));
            AssertThePageSaysTheSame(alert, invoice);
        }
        else if (wallet == Wallet.DoesNotAnswer)
        {
            AssertStatus(before, invoice);
            Assert.Empty(listener.Sent);
        }

        // It settles by itself as soon as the wallet counts it.
        WalletReadsTheBlock(rpc, way, Wallet.Counts);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal((AnchorHeight, null), (Details(invoice).WalletHeight, Details(invoice).NotCounted));
        await listener.PollAsync(Checks);
        Kind[] expected = told ? [Kind.NotCounted, Kind.CountedLater] : before == PaymentStatus.Unaccounted ? [Kind.PaymentRestored] : [];
        Assert.Equal(expected, listener.Sent.Select(s => Alert(s).EventKind));
        Assert.Equal(1m, invoice.Payment().Value);
    }

    private static (PassListener Listener, InvoiceEntity Invoice) Start(Way way, ILogger<ZanoListener>? logger = null)
    {
        var invoice = way switch
        {
            Way.Open => Invoice(1, InvoiceStatus.New, null),
            Way.Late => OldInvoice(1),
            Way.Recorded or Way.OutsideHistory => Invoice(1, InvoiceStatus.Processing, PaymentStatus.Processing),
            _ => Invoice(1, InvoiceStatus.Settled, PaymentStatus.Unaccounted)
        };
        var listener = new PassListener(new FakeRpc(), way == Way.Late ? [] : [invoice], logger);
        if (way == Way.Late)
        {
            listener.Database.Add(invoice);
            listener.Endpoints.WalletReceipts.Add(Receipt(1, height: 0));
            // Core lists the invoice as long as its payment waits.
            listener.OnRecorded = () => listener.Scanned = [invoice];
        }
        else if (way is Way.OutsideHistory or Way.LostOutsideHistory)
        {
            listener.Endpoints.DaemonKnows.Add(Tx(1));
        }
        else
        {
            listener.Endpoints.WalletReceipts.Add(Receipt(1, height: 0));
        }
        listener.Endpoints.DaemonHeights[Tx(1)] = AnchorHeight;
        return (listener, invoice);
    }

    private static void WalletReadsTheBlock(FakeRpc rpc, Way way, Wallet wallet)
    {
        rpc.WalletReadUpTo = WalletHeight;
        rpc.WalletReceipts.ForEach(row => row.Height = AnchorHeight);
        rpc.WalletFailsOn.Clear();
        rpc.WalletLeavesOut.Clear();
        rpc.WalletCounts.Clear();
        if (way is Way.OutsideHistory or Way.LostOutsideHistory)
        {
            rpc.WalletStillLists.Add(Tx(1));
        }
        switch (wallet)
        {
            case Wallet.LeavesOut:
                rpc.WalletLeavesOut.Add(Tx(1));
                rpc.WalletStillLists.Clear();
                break;
            case Wallet.CountsLess:
                rpc.WalletCounts[Tx(1)] = One / 1000;
                break;
            case Wallet.DoesNotAnswer:
                rpc.WalletFailsOn.Add("get_bulk_payments");
                break;
        }
    }

    private static ZanoPaymentReconciliationNotification Alert((object, object Notification) sent) => Assert.IsType<ZanoPaymentReconciliationNotification>(sent.Notification);
    private static string Text(ZanoPaymentReconciliationNotification alert) => ZanoPaymentReconciliationNotification.Handler.TextOf(alert);

    // Without the invoice, which is the page itself.
    private static void AssertThePageSaysTheSame(ZanoPaymentReconciliationNotification alert, InvoiceEntity invoice)
        => Assert.Equal(Text(alert).Replace($" on invoice {invoice.Id}", "").Replace($" The invoice is {alert.InvoiceStatus}, the payment {alert.RestoredStatus}.", ""),
            ZanoPaymentReconciliationNotification.Handler.NoticeOf(invoice.Payment(), Details(invoice)));

    private static PassListener Restart(PassListener old) => new(old.Endpoints, old.Scanned) { ClockOffset = old.ClockOffset, FailSends = old.FailSends, SpentOutputs = old.SpentOutputs };

    // How many confirmations the shop asks for.
    private static InvoiceEntity Requires(int confirmations, InvoiceEntity invoice)
    {
        // The prompt is a copy.
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        var prompt = invoice.GetPaymentPrompt(method)!;
        prompt.Details["invoiceSettledConfirmationThreshold"] = confirmations;
        invoice.SetPaymentPrompt(method, prompt);
        foreach (var payment in invoice.GetPayments(false))
        {
            payment.Details["invoiceSettledConfirmationThreshold"] = confirmations;
        }
        return invoice;
    }

    // Settled and counted, but its block can still be replaced.
    private static InvoiceEntity InAYoungBlock(int n)
    {
        var invoice = Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled);
        SetDetail(invoice, "walletFinal", false);
        return invoice;
    }

    // A settled payment of an older version of the plugin, which did not ask the wallet.
    private static InvoiceEntity OfAnOlderVersion(int n)
    {
        var invoice = Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled);
        SetDetail(invoice, "walletHeight", JValue.CreateNull());
        return invoice;
    }

    // --- shops that accept payments without confirmations

    [Fact]
    public async Task AnUnconfirmedPaymentThatTheWalletDoesNotCountIsTakenBack()
    {
        var invoice = Requires(0, Invoice(1, InvoiceStatus.New, null));
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1, height: 0)] }, [invoice]);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        invoice.Status = InvoiceStatus.Settled;
        await listener.PollAsync(Checks * 2);
        Assert.Empty(listener.Sent);

        listener.Endpoints.WalletReceipts[0].Height = AnchorHeight;
        listener.Endpoints.WalletLeavesOut.Add(Tx(1));
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Unaccounted, invoice);
        Assert.Contains("The invoice is Settled, the payment Unaccounted.", Text(Alert(Assert.Single(listener.Sent))));
        listener.ClockOffset += TimeSpan.FromDays(30);
        await listener.PollAsync(Checks);
        Assert.Single(listener.Sent);

        listener.Endpoints.WalletLeavesOut.Clear();
        listener.ClockOffset += ZanoWalletCheck.ToldPaymentsInterval;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(Kind.CountedLater, Alert(listener.Sent[^1]).EventKind);
    }

    // The wallet counts it after all, while the daemon is behind and has it in the pool. Without
    // the alert it would settle from there.
    [Fact]
    public async Task AfterTheAlertAnUnconfirmedPaymentNeedsItsBlock()
    {
        var invoice = Requires(0, OfAnOlderVersion(1));
        var listener = new PassListener(new FakeRpc(), [invoice]);
        listener.Endpoints.DaemonKnows.Add(Tx(1));
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, invoice);

        listener.Endpoints.WalletStillLists.Add(Tx(1));
        listener.Endpoints.DaemonHeights[Tx(1)] = 0;
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, invoice);
        Assert.Single(listener.Sent);

        listener.Endpoints.DaemonHeights.Clear();
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(Kind.CountedLater, Alert(listener.Sent[^1]).EventKind);
    }

    // It can wait for its block for days, beyond the 48 hours after which nobody looks at a
    // settled payment any more.
    [Fact]
    public async Task AnUnconfirmedPaymentIsWatchedUntilItIsInABlock()
    {
        var invoice = Requires(0, OfAnOlderVersion(1));
        SetDetail(invoice, "blockHeight", 0);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1, height: 0)] }, [invoice]);
        await listener.PollAsync(1);
        listener.ClockOffset += TimeSpan.FromDays(4);
        await listener.PollAsync(1);
        Assert.True(ZanoListener.NeedsReconciliation(PaymentStatus.Settled, Details(invoice), invoice.Payment().ReceivedTime, listener.UtcNow));

        listener.Endpoints.WalletReceipts[0].Height = AnchorHeight;
        await listener.PollAsync(1);

        Assert.Equal((AnchorHeight, AnchorHeight), (Details(invoice).BlockHeight, Details(invoice).WalletHeight));
        Assert.False(ZanoListener.NeedsReconciliation(PaymentStatus.Settled, Details(invoice), invoice.Payment().ReceivedTime, listener.UtcNow));
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);
    }

    // Then the daemon has the block before the wallet has read it, and the wallet leaves the
    // payment out. Each poll reads the database, so what is stored after the first one matters.
    // The payment had no block, or one that was replaced before the wallet read it.
    [Theory]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(AnchorHeight - 5, true)]
    [InlineData(AnchorHeight - 5, false)]
    public async Task AnUnconfirmedPaymentIsCheckedInItsBlockAlsoAfterDays(long blockItHad, bool counted)
    {
        var invoice = Requires(0, OfAnOlderVersion(1));
        SetDetail(invoice, "blockHeight", blockItHad);
        SetDetail(invoice, "confirmationCount", 0);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1, height: 0)], WalletReadUpTo = AnchorHeight - 1 }, [invoice]);
        var rpc = listener.Endpoints;
        listener.ClockOffset += TimeSpan.FromDays(3);
        await PollAsync(3);
        Assert.Equal((blockItHad, 0), (Details(invoice).BlockHeight, listener.Updated.Count));

        rpc.WalletReadUpTo = AnchorHeight;
        rpc.WalletReceipts[0].Height = AnchorHeight;
        rpc.DaemonHeights.Clear();
        if (!counted)
        {
            rpc.WalletLeavesOut.Add(Tx(1));
        }
        await PollAsync(Checks);

        AssertStatus(counted ? PaymentStatus.Settled : PaymentStatus.Unaccounted, invoice);
        Assert.Equal(AnchorHeight, Details(invoice).BlockHeight);
        Assert.Equal(counted ? 0 : 1, listener.Sent.Count);

        async Task PollAsync(int polls)
        {
            for (var i = 0; i < polls; i++)
            {
                rpc.DaemonHeights[Tx(1)] = AnchorHeight;
                listener.Scanned = ZanoListener.NeedsReconciliation(invoice.Payment().Status, Details(invoice), invoice.Payment().ReceivedTime, listener.UtcNow) ? [invoice] : [];
                await listener.PollAsync(1);
            }
        }
    }

    // Its block is replaced, and it waits in the pool for days. What the wallet said was about
    // the old block, however deep it was.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ASettledPaymentThatIsBackInThePoolIsCheckedInItsNextBlock(bool countedBefore, bool counted)
    {
        var invoice = Requires(0, countedBefore ? Invoice(1, InvoiceStatus.Settled, PaymentStatus.Settled) : OfAnOlderVersion(1));
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1, height: 0)] }, [invoice]);
        var rpc = listener.Endpoints;
        rpc.DaemonHeights[Tx(1)] = 0;
        await listener.PollAsync(3);
        Assert.Single(listener.Updated);
        Assert.Equal((AnchorHeight, 0, null), (Details(invoice).BlockHeight, Details(invoice).ConfirmationCount, Details(invoice).WalletHeight));

        listener.ClockOffset += TimeSpan.FromDays(3);
        Assert.True(ZanoListener.NeedsReconciliation(PaymentStatus.Settled, Details(invoice), invoice.Payment().ReceivedTime, listener.UtcNow));
        const long next = AnchorHeight + 2;
        rpc.WalletReceipts[0].Height = rpc.DaemonHeights[Tx(1)] = next;
        if (!counted)
        {
            rpc.WalletLeavesOut.Add(Tx(1));
        }
        await listener.PollAsync(Checks);

        AssertStatus(counted ? PaymentStatus.Settled : PaymentStatus.Unaccounted, invoice);
        Assert.Equal((next, counted ? next : null), (Details(invoice).BlockHeight, Details(invoice).WalletHeight));
        Assert.Equal(counted ? 0 : 1, listener.Sent.Count);
    }

    // The wallet had counted the payment in a block that was ten deep, and is normally not asked
    // about it any more. Then the payment is lost, comes back without a block, and settles from
    // there. The next block is a new question, also days later, and also when the wallet has not
    // listed the payment in between.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ALostPaymentThatComesBackIsCheckedInItsNextBlock(bool listedInThePool, bool counted)
    {
        var invoice = Requires(0, Invoice(1, InvoiceStatus.Settled, PaymentStatus.Settled));
        Assert.True(Details(invoice).WalletFinal);
        var listener = new PassListener(new FakeRpc(), [invoice]);
        var rpc = listener.Endpoints;
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, invoice);
        var receipt = Receipt(1, height: 0);
        if (listedInThePool)
        {
            rpc.WalletReceipts.Add(receipt);
        }
        rpc.DaemonKnows.Add(Tx(1));
        rpc.DaemonHeights[Tx(1)] = 0;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        listener.ClockOffset += TimeSpan.FromDays(3);
        Assert.True(ZanoListener.NeedsReconciliation(PaymentStatus.Settled, Details(invoice), invoice.Payment().ReceivedTime, listener.UtcNow));

        const long next = AnchorHeight + 2;
        receipt.Height = rpc.DaemonHeights[Tx(1)] = next;
        if (!listedInThePool)
        {
            rpc.WalletReceipts.Add(receipt);
        }
        if (!counted)
        {
            rpc.WalletLeavesOut.Add(Tx(1));
        }
        await listener.PollAsync(Checks);

        AssertStatus(counted ? PaymentStatus.Settled : PaymentStatus.Unaccounted, invoice);
        Assert.Equal((next, counted ? next : null), (Details(invoice).BlockHeight, Details(invoice).WalletHeight));
        Kind[] expected = counted ? [Kind.PaymentLost, Kind.PaymentRestored] : [Kind.PaymentLost, Kind.PaymentRestored, Kind.NotCounted];
        Assert.Equal(expected, listener.Sent.Select(s => Alert(s).EventKind));
    }

    // --- after an upgrade

    // Outside the history without a single question to the daemon.
    [Theory]
    [InlineData(true, 20, 1)]
    [InlineData(false, 600, 2)]
    public async Task APaymentOfAnOlderVersionIsConfirmedOnce(bool inTheHistory, int count, int bulkCalls)
    {
        var invoices = Enumerable.Range(1, count).Select(OfAnOlderVersion).ToArray();
        var listener = new PassListener(new FakeRpc { DaemonAnswersPerPass = inTheHistory ? null : 0 }, invoices);
        if (inTheHistory)
        {
            listener.Endpoints.WalletReceipts.AddRange(invoices.Select((_, i) => Receipt(i + 1)));
        }
        else
        {
            listener.Endpoints.WalletStillLists.UnionWith(invoices.Select(TxOf));
        }

        await listener.PollAsync(1);

        Assert.All(invoices, i => Assert.Equal(AnchorHeight, Details(i).WalletHeight));
        AssertStatus(PaymentStatus.Settled, invoices);
        Assert.Empty(listener.Sent);
        var calls = listener.Endpoints.Calls;
        Assert.Equal((1, bulkCalls), (calls["get_wallet_info"], calls["get_bulk_payments"]));
        await listener.PollAsync(1);
        Assert.Equal((1, bulkCalls, count), (calls["get_wallet_info"], calls["get_bulk_payments"], listener.Updated.Count));
    }

    [Fact]
    public async Task ASettledPaymentThatTheWalletDoesNotCountIsReportedWithAnOrdinaryReason()
    {
        var invoice = OfAnOlderVersion(1);
        var listener = new PassListener(new FakeRpc(), [invoice]);
        listener.Endpoints.DaemonKnows.Add(Tx(1));

        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Unaccounted, invoice);
        var text = Text(Alert(Assert.Single(listener.Sent)));
        Assert.Contains("An ordinary reason is that the wallet was exchanged or restored recently: then connect the one that received the payment.", text);
        Assert.DoesNotContain("lost", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disappeared", text, StringComparison.OrdinalIgnoreCase);
    }

    private const string ThisWallet = "ZxDuYr85QhiJT5kMVM8RQT9JwgCjzgkdkXPNTTqFko2vUQjJVQ4WMWgCDhJrbmZXYiHo8GX8oyCdScxz72To9u4t2yUnUEy37";
    private const string OtherWallet = "aZxb4sCGS4YG968tFpL131Uy5zfigkRv5CbpsyBo5AhZhoxUCyvbd1MdM3SwMwCU4bemwKFiFv8koRAfxWvPkR3eeatsiWE7gEX";
    private const string ToThisWallet = "iZ3Pg9DdUm2JT5kMVM8RQT9JwgCjzgkdkXPNTTqFko2vUQjJVQ4WMWgCDhJrbmZXYiHo8GX8oyCdScxz72To9u4tfTEBFQEvfCy14W7M1vvy";
    private const string ToAnotherWallet = "aiZX9S6oTt4G968tFpL131Uy5zfigkRv5CbpsyBo5AhZhoxUCyvbd1MdM3SwMwCU4bemwKFiFv8koRAfxWvPkR3eeatsiUfM4m11qjcTRStYmF";

    // The shop connected another wallet in the meantime. That says nothing against a payment that
    // settled before.
    [Theory]
    [InlineData(PaymentStatus.Settled, ToAnotherWallet, PaymentStatus.Settled, null)]
    [InlineData(PaymentStatus.Settled, ToThisWallet, PaymentStatus.Unaccounted, "An ordinary reason is that the wallet was exchanged or restored recently")]
    [InlineData(PaymentStatus.Processing, ToAnotherWallet, PaymentStatus.Processing, "went to another wallet than the one that is connected now, so it cannot be confirmed.")]
    [InlineData(PaymentStatus.Processing, ToThisWallet, PaymentStatus.Processing, "An ordinary reason is that the wallet was exchanged or restored recently")]
    public async Task AnotherWalletIsRecognizedByTheAddress(PaymentStatus recorded, string destination, PaymentStatus expected, string? message)
    {
        var invoice = recorded == PaymentStatus.Settled ? OfAnOlderVersion(1) : Invoice(1, InvoiceStatus.Processing, recorded);
        invoice.Payment().Destination = destination;
        var listener = new PassListener(new FakeRpc { WalletAddress = ThisWallet }, [invoice]);
        listener.Endpoints.DaemonKnows.Add(Tx(1));

        await listener.PollAsync(Checks * 4);

        AssertStatus(expected, invoice);
        if (message is null)
        {
            Assert.Empty(listener.Sent);
            Assert.Empty(listener.Updated);
            // Watched for a loss as before, with one lookup in five minutes.
            Assert.Equal(1, listener.Endpoints.DaemonLookups[Tx(1)]);
        }
        else
        {
            var alert = Alert(Assert.Single(listener.Sent));
            Assert.Contains(message, Text(alert));
            AssertThePageSaysTheSame(alert, invoice);
        }
    }

    // --- no false alarm

    [Theory]
    [InlineData("the wallet has not read the block")]
    [InlineData("the wallet does not answer")]
    [InlineData("the wallet does not tell its height")]
    [InlineData("the wallet has another chain")]
    [InlineData("the wallet's history cannot be read")]
    [InlineData("the daemon does not answer")]
    [InlineData("the daemon has it in the pool")]
    [InlineData("the daemon does not know it")]
    [InlineData("the wallet has it in another block")]
    public async Task NothingIsConcludedWhile(string reason)
    {
        var logger = new CapturingLogger();
        var (listener, invoice) = Start(Way.OutsideHistory, logger);
        var rpc = listener.Endpoints;
        switch (reason)
        {
            case "the wallet has not read the block": rpc.WalletReadUpTo = AnchorHeight - 1; break;
            case "the wallet does not answer": rpc.WalletFailsOn.Add("get_bulk_payments"); break;
            case "the wallet does not tell its height": rpc.WalletFailsOn.Add("get_wallet_info"); break;
            case "the wallet has another chain": rpc.DaemonHasAnchor = false; break;
            case "the wallet's history cannot be read": rpc.WalletFailsOn.Add("get_recent_txs_and_info2"); break;
            case "the daemon does not answer": rpc.DaemonFailsOn.Add(Tx(1)); break;
            case "the daemon has it in the pool": rpc.DaemonHeights[Tx(1)] = 0; break;
            case "the daemon does not know it": rpc.DaemonLacks.Add(Tx(1)); break;
            default:
                rpc.WalletStillLists.Add(Tx(1));
                rpc.DaemonHeights[Tx(1)] = AnchorHeight - 1;
                break;
        }

        await listener.PollAsync(Checks * 6);

        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Empty(listener.Sent);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Critical && e.Message.Contains("does not count", StringComparison.Ordinal));
    }

    // Such polls are not counted, and do not start the count again.
    [Theory]
    [InlineData("get_bulk_payments")]
    [InlineData("get_recent_txs_and_info2")]
    public async Task APollWithoutAnAnswerDoesNotCount(string command)
    {
        var (listener, _) = Start(Way.OutsideHistory);
        await listener.PollAsync(Checks - 1);
        listener.Endpoints.WalletFailsOn.Add(command);
        await listener.PollAsync(Checks);
        Assert.Empty(listener.Sent);

        listener.Endpoints.WalletFailsOn.Clear();
        await listener.PollAsync(1);

        Assert.Single(listener.Sent);
    }

    // A wallet that lists it once has read the block after all.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCountStartsAgainOnceTheWalletCountsThePayment(bool inTheHistory)
    {
        var invoice = OfAnOlderVersion(1);
        var listener = new PassListener(new FakeRpc { WalletReadUpTo = AnchorHeight + 5 }, [invoice]);
        listener.Endpoints.DaemonKnows.Add(Tx(1));
        for (var i = 0; i < 3; i++)
        {
            Show(false);
            await listener.PollAsync(Checks - 1);
            Show(true);
            await listener.PollAsync(1);
        }

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);

        void Show(bool counted)
        {
            listener.Endpoints.WalletReceipts.Clear();
            listener.Endpoints.WalletStillLists.Clear();
            if (counted && inTheHistory)
            {
                listener.Endpoints.WalletReceipts.Add(Receipt(1));
            }
            else if (counted)
            {
                listener.Endpoints.WalletStillLists.Add(Tx(1));
            }
        }
    }

    // Also while the payment needs more confirmations than it has, and when the daemon says
    // nothing about it in the same poll.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCountStartsAgainForAPaymentThatIsStillConfirming(bool daemonAnswers)
    {
        var (listener, invoice) = Start(Way.OutsideHistory);
        Requires(30, invoice);
        for (var i = 0; i < 3; i++)
        {
            listener.Endpoints.WalletStillLists.Clear();
            listener.Endpoints.DaemonFailsOn.Clear();
            await listener.PollAsync(Checks - 1);
            listener.Endpoints.WalletStillLists.Add(Tx(1));
            if (!daemonAnswers)
            {
                listener.Endpoints.DaemonFailsOn.Add(Tx(1));
            }
            await listener.PollAsync(1);
        }

        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Empty(listener.Sent);
    }

    [Fact]
    public async Task TheCountEndsWithTheScanOfTheInvoice()
    {
        var (listener, invoice) = Start(Way.OutsideHistory);
        var other = Invoice(2, InvoiceStatus.Processing, PaymentStatus.Processing);
        await listener.PollAsync(Checks - 1);
        listener.Scanned = [other];
        await listener.PollAsync(1);
        listener.Scanned = [invoice, other];
        await listener.PollAsync(Checks - 1);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(1);
        Assert.Single(listener.Sent);
    }

    // After a reorganization the wallet lists the payment as waiting, for days and with its old
    // height. While the wallet catches up that means nothing. A wallet that has read ten blocks
    // more would have found it.
    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    public async Task ARowThatWaitsForeverHidesNothing(int blocksRead, bool told)
    {
        var invoice = Invoice(1, InvoiceStatus.Settled, PaymentStatus.Settled);
        SetDetail(invoice, "walletHeight", JValue.CreateNull());
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)], WalletReadUpTo = AnchorHeight + blocksRead }, [invoice]);
        listener.Endpoints.WalletLostBlockOf.Add(Tx(1));

        await listener.PollAsync(Checks - 1);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(Checks * 4);

        AssertStatus(told ? PaymentStatus.Unaccounted : PaymentStatus.Settled, invoice);
        Assert.Equal(told ? 1 : 0, listener.Sent.Count);
    }

    // The block of a settled payment is replaced, and in its new block the wallet does not count
    // it any more.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASettledPaymentIsConfirmedAgainInItsNewBlock(bool counted)
    {
        var invoice = InAYoungBlock(1);
        SetDetail(invoice, "blockHeight", WalletHeight - 1);
        SetDetail(invoice, "walletHeight", WalletHeight - 1);
        var row = Receipt(1, height: WalletHeight - 1);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [row] }, [invoice]);
        await listener.PollAsync(1);

        row.Height = WalletHeight;
        listener.Endpoints.DaemonSize = WalletHeight + 3;
        listener.Endpoints.WalletReadUpTo = WalletHeight + 2;
        if (!counted)
        {
            listener.Endpoints.WalletLeavesOut.Add(Tx(1));
        }
        await listener.PollAsync(Checks);

        AssertStatus(counted ? PaymentStatus.Settled : PaymentStatus.Unaccounted, invoice);
        Assert.Equal(counted ? 0 : 1, listener.Sent.Count);
        Assert.Equal(counted ? WalletHeight : null, Details(invoice).WalletHeight);
    }

    // Another block of the same height replaces it. Then nothing in the payment's row says that
    // something changed, and the wallet counts less. The alert comes too when the block is deep
    // before the five polls are over.
    [Theory]
    [InlineData(true, 9)]
    [InlineData(false, 9)]
    [InlineData(true, 30)]
    [InlineData(false, 30)]
    public async Task ASettledPaymentIsWatchedUntilItsBlockIsDeep(bool inTheHistory, int blocksUntilTheNextPoll)
    {
        var invoice = InAYoungBlock(1);
        var listener = new PassListener(new FakeRpc { WalletReadUpTo = AnchorHeight }, [invoice]);
        var rpc = listener.Endpoints;
        if (inTheHistory)
        {
            rpc.WalletReceipts.Add(Receipt(1));
        }
        else
        {
            rpc.DaemonKnows.Add(Tx(1));
            rpc.WalletStillLists.Add(Tx(1));
        }
        await listener.PollAsync(1);
        Assert.Equal(AnchorHeight, Details(invoice).WalletHeight);

        rpc.WalletCounts[Tx(1)] = One / 1000;
        rpc.WalletReadUpTo = AnchorHeight + blocksUntilTheNextPoll;
        await listener.PollAsync(1);
        rpc.WalletReadUpTo = AnchorHeight + 30;
        await listener.PollAsync(Checks - 2);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Unaccounted, invoice);
        Assert.Equal("0.001 ZANO", Alert(Assert.Single(listener.Sent)).Counted);
    }

    // A poll that could not compare it does not count as a look at it.
    [Theory]
    [InlineData("the payment could not be loaded")]
    [InlineData("the wallet's history cannot be read")]
    [InlineData("the wallet does not answer")]
    public async Task ASettledPaymentIsStillLookedAtWhenTheBlockGotDeepWhile(string reason)
    {
        var (invoice, other) = (InAYoungBlock(1), Invoice(2, InvoiceStatus.Processing, PaymentStatus.Processing));
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)], WalletReadUpTo = AnchorHeight + 1 }, [invoice, other]);
        var rpc = listener.Endpoints;
        await listener.PollAsync(1);

        rpc.WalletReadUpTo = AnchorHeight + 12;
        switch (reason)
        {
            case "the payment could not be loaded": (listener.Scanned, listener.ScanIncomplete) = ([other], true); break;
            case "the wallet's history cannot be read": rpc.WalletFailsOn.Add("get_recent_txs_and_info2"); break;
            default: rpc.WalletFailsOn.Add("get_bulk_payments"); break;
        }
        await listener.PollAsync(2);
        (listener.Scanned, listener.ScanIncomplete) = ([invoice, other], false);
        rpc.WalletFailsOn.Clear();
        rpc.WalletLeavesOut.Add(Tx(1));
        rpc.DaemonKnows.Add(Tx(1));
        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Unaccounted, invoice);
    }

    // The wallet's word is taken back only by a wallet that can know better.
    [Theory]
    [InlineData("the wallet's history cannot be read")]
    [InlineData("the wallet has another chain")]
    [InlineData("the shop connected another wallet")]
    public async Task ACountedPaymentStaysCountedWhile(string reason)
    {
        var invoice = InAYoungBlock(1);
        invoice.Payment().Destination = reason == "the shop connected another wallet" ? ToAnotherWallet : ToThisWallet;
        var listener = new PassListener(new FakeRpc { WalletAddress = ThisWallet, WalletReadUpTo = AnchorHeight + 5 }, [invoice]);
        var rpc = listener.Endpoints;
        rpc.DaemonKnows.Add(Tx(1));
        if (reason == "the wallet's history cannot be read")
        {
            rpc.WalletFailsOn.Add("get_recent_txs_and_info2");
        }
        rpc.DaemonHasAnchor = reason != "the wallet has another chain";

        await listener.PollAsync(Checks * 2);

        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Sent);
    }

    // What the wallet counted in a deep block is left alone, also after a restart. A wallet that
    // was restored to a later date does not know it any more, and that says nothing against it.
    [Fact]
    public async Task APaymentThatWasCountedInADeepBlockIsNotLookedAtAgain()
    {
        var invoice = InAYoungBlock(1);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)] }, [invoice]);
        await listener.PollAsync(3);
        Assert.Equal((1, 1), (listener.Endpoints.Calls["get_bulk_payments"], listener.Updated.Count));

        listener.Endpoints.WalletReceipts.Clear();
        listener.Endpoints.DaemonKnows.Add(Tx(1));
        listener = Restart(listener);
        await listener.PollAsync(Checks * 2);

        Assert.Equal(1, listener.Endpoints.Calls["get_bulk_payments"]);
        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Sent);
    }

    // --- one alert

    [Fact]
    public async Task TheStoreIsToldOnceAlsoWhenTheAlertFailsAtFirstAndAfterARestart()
    {
        var logger = new CapturingLogger();
        var (listener, invoice) = Start(Way.OutsideHistory, logger);
        listener.FailSends = 3;
        await listener.PollAsync(Checks + 1);
        Assert.Empty(listener.Sent);
        var line = Assert.Single(logger.Entries, e => e.Level == LogLevel.Critical).Message;
        Assert.All([invoice.Id, invoice.StoreId, "1 ZANO", Tx(1), "Processing"], part => Assert.Contains(part, line));

        listener = Restart(listener);
        await listener.PollAsync(1);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(Checks * 2);
        Assert.Single(listener.Sent);
        Assert.Single(listener.InvoiceLog);

        listener = Restart(listener);
        await listener.PollAsync(Checks * 4);
        Assert.Empty(listener.Sent);
        // Nobody asks the daemon about it any more.
        listener.Endpoints.DaemonLookups.Clear();
        await listener.PollAsync(Checks);
        Assert.DoesNotContain(Tx(1), listener.Endpoints.DaemonLookups.Keys);
    }

    [Fact]
    public async Task ARestartDelaysTheAlertByFivePolls()
    {
        var (listener, _) = Start(Way.OutsideHistory);
        await listener.PollAsync(Checks - 1);
        listener = Restart(listener);
        await listener.PollAsync(Checks - 1);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(1);
        Assert.Single(listener.Sent);
    }

    // The database fails while the state is written. No alert without its state, and none is lost.
    [Fact]
    public async Task AnAlertWaitsForItsState()
    {
        var (listener, invoice) = Start(Way.OutsideHistory);
        await listener.PollAsync(Checks - 1);
        var saved = invoice.Payment().Details.DeepClone();
        listener.FailUpdates = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => listener.PollAsync(1));
        Assert.Empty(listener.Sent);

        invoice.Payment().Details = saved;
        await listener.PollAsync(3);

        Assert.Single(listener.Sent);
    }

    // Its state in memory is ahead of the database. The next poll reads it again.
    [Fact]
    public async Task APaymentThatCouldNotBeSavedIsToldAboutInTheNextPoll()
    {
        var (listener, _) = Start(Way.Recorded);
        WalletReadsTheBlock(listener.Endpoints, Way.Recorded, Wallet.CountsLess);
        await listener.PollAsync(Checks - 1);
        listener.FailUpdates = 1;
        await listener.PollAsync(1);
        Assert.Empty(listener.Sent);

        await listener.PollAsync(1);

        Assert.Single(listener.Sent);
    }

    // All changes of a poll are saved together. The database does not take one of them, and the
    // store still hears about the others.
    [Fact]
    public async Task APaymentThatCannotBeSavedHoldsUpNoOtherMessage()
    {
        var invoices = new[] { 1, 2 }.Select(n => Invoice(n, InvoiceStatus.Processing, PaymentStatus.Processing)).ToArray();
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1), Receipt(2)], WalletCounts = { [Tx(1)] = 1, [Tx(2)] = 1 } };
        var listener = new PassListener(rpc, invoices) { CannotSave = { Tx(1) } };
        await listener.PollAsync(Checks * 2);
        Assert.Equal(invoices[1].Id, Alert(Assert.Single(listener.Sent)).InvoiceId);

        listener.CannotSave.Clear();
        await listener.PollAsync(1);
        Assert.Equal(invoices[0].Id, Alert(listener.Sent[^1]).InvoiceId);
        Assert.Equal(2, listener.Sent.Count);
    }

    // Three settled payments an hour at most lose their status, whatever the reason. The store
    // hears about all of them.
    [Fact]
    public async Task TheLimitOnLossesCoversThisToo()
    {
        var invoices = Enumerable.Range(1, 5).Select(OfAnOlderVersion).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));

        await listener.PollAsync(Checks * 2);
        Assert.Equal((3, 2), (invoices.Count(i => i.Payment().Status == PaymentStatus.Unaccounted), invoices.Count(i => i.Payment().Status == PaymentStatus.Settled)));
        Assert.Equal(invoices.Select(i => i.Id), listener.Sent.Select(s => Alert(s).InvoiceId).Order());

        // It is a limit of its own: payments that vanish now are found as always, and those do
        // not count here.
        var gone = Enumerable.Range(6, 3).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        listener.Scanned = [.. invoices, .. gone];
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, gone);
        Assert.Equal(gone.Length, listener.Sent.Count(s => Alert(s).EventKind == Kind.PaymentLost));

        var other = OfAnOlderVersion(9);
        listener.Endpoints.DaemonKnows.Add(TxOf(other));
        listener.Scanned = [.. gone, other];
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, other);
        Assert.NotNull(Details(other).NotCounted);
    }

    // Beyond the limit a payment stays Settled, so it cannot settle by itself later.
    [Fact]
    public async Task TheMessageFitsAPaymentThatStaysSettled()
    {
        var invoices = Enumerable.Range(1, ZanoListener.LossLimit + 1).Select(OfAnOlderVersion).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        await listener.PollAsync(Checks);

        Assert.Single(invoices, i => i.Payment().Status == PaymentStatus.Settled);
        Assert.All(invoices, invoice =>
        {
            var alert = listener.Sent.Select(s => Alert(s)).Single(a => a.InvoiceId == invoice.Id);
            Assert.EndsWith(invoice.Payment().Status == PaymentStatus.Settled
                ? "The payment stays Settled, because the wallet leaves out more than 3 payments. You are told when it counts this one."
                : "As soon as the wallet counts the payment, it settles by itself.", Text(alert));
            AssertThePageSaysTheSame(alert, invoice);
        });

        // Both are true.
        listener.Endpoints.WalletStillLists.UnionWith(invoices.Select(TxOf));
        listener.Sent.Clear();
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoices);
        Assert.Equal(invoices.Select(i => (i.Id, Kind.CountedLater)), listener.Sent.Select(s => (Alert(s).InvoiceId, Alert(s).EventKind)).Order());
    }

    [Fact]
    public async Task ATransactionCountsOnceTowardTheLimit()
    {
        // The first transaction pays three more invoices. They come when the limit is reached.
        var invoices = Enumerable.Range(1, ZanoListener.LossLimit + 3).Select(OfAnOlderVersion).ToArray();
        foreach (var invoice in invoices[ZanoListener.LossLimit..].Prepend(invoices[0]))
        {
            SetDetail(invoice, "transactionId", Tx(50));
        }
        var listener = new PassListener(new FakeRpc(), invoices);
        listener.Endpoints.DaemonKnows.UnionWith([.. invoices.Select(TxOf), Tx(50)]);

        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Unaccounted, invoices);
        Assert.Equal(invoices.Length, listener.Sent.Count);
    }

    // The right wallet is connected again and counts them. That makes no room for others within
    // the hour, and it does not turn them into losses.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefusalCountsForAnHourAlsoWhenTheWalletCountsThePaymentSince(bool inTheHistory)
    {
        var invoices = Enumerable.Range(1, ZanoListener.LossLimit + 1).Select(OfAnOlderVersion).ToArray();
        var (first, last) = (invoices[..^1], invoices[^1]);
        var listener = new PassListener(new FakeRpc(), first);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        for (var n = 1; inTheHistory && n <= first.Length; n++)
        {
            listener.Endpoints.WalletReceipts.Add(Receipt(n));
            listener.Endpoints.WalletCounts[Tx(n)] = 1;
        }
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, first);
        listener.Endpoints.WalletCounts.Clear();
        listener.Endpoints.WalletStillLists.UnionWith(first.Select(TxOf));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, first);
        Assert.All(first, i => Assert.Null(Details(i).NotCounted));

        listener.Scanned = invoices;
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Settled, invoices);
        Assert.NotNull(Details(last).NotCounted);

        var gone = Enumerable.Range(invoices.Length + 1, ZanoListener.LossLimit).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        listener.Scanned = [.. invoices, .. gone];
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, gone);
    }

    // The notice on the page of the invoice goes away whenever the wallet counts the payment.
    // Beyond the limit that is a settled payment, which is watched for 48 hours otherwise.
    [Fact]
    public async Task APaymentTheShopWasToldAboutIsWatchedUntilTheWalletCountsIt()
    {
        var invoices = Enumerable.Range(1, ZanoListener.LossLimit + 1).Select(OfAnOlderVersion).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        await listener.PollAsync(Checks);
        Assert.Single(invoices, i => i.Payment().Status == PaymentStatus.Settled);

        listener.ClockOffset += TimeSpan.FromDays(30);
        listener.Endpoints.WalletStillLists.UnionWith(invoices.Select(TxOf));
        listener.Scanned = invoices.Where(i => ZanoListener.NeedsReconciliation(i.Payment().Status, Details(i), i.Payment().ReceivedTime, listener.UtcNow)).ToArray();
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Settled, invoices);
        Assert.All(invoices, i => Assert.Null(Details(i).NotCounted));
        Assert.Equal(invoices.Length, listener.Sent.Count(s => Alert(s).EventKind == Kind.CountedLater));
    }

    // Beyond the limit a payment keeps its status on a settled invoice. Another invoice, on which
    // more is to come, must not be completed with it: there it waits for the wallet.
    [Theory]
    [InlineData(InvoiceStatus.New)]
    [InlineData(InvoiceStatus.Processing)]
    [InlineData(InvoiceStatus.Expired)]
    [InlineData(InvoiceStatus.Invalid)]
    public async Task BeyondTheLimitARefusedPaymentCompletesNoOtherInvoice(InvoiceStatus status)
    {
        var invoices = Enumerable.Range(1, ZanoListener.LossLimit + 2).Select(n => Requires(0, OfAnOlderVersion(n))).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices[..ZanoListener.LossLimit]);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, listener.Scanned);

        listener.Scanned = invoices;
        var (settled, open) = (invoices[^2], invoices[^1]);
        open.Status = status;
        await listener.PollAsync(Checks * 2);
        AssertStatus(PaymentStatus.Settled, settled);
        AssertStatus(PaymentStatus.Processing, open);
        Assert.Equal(invoices.Select(i => i.Id), listener.Sent.Select(s => Alert(s).InvoiceId).Order());
        Assert.Contains($"The invoice is {status}, the payment Processing.", Text(listener.Sent.Select(s => Alert(s)).Single(a => a.InvoiceId == open.Id)));

        listener.Endpoints.WalletStillLists.Add(TxOf(open));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, open);
    }

    [Fact]
    public async Task TheLimitCountsTheLossesOfTheLastHour()
    {
        var invoices = Enumerable.Range(1, 5).Select(OfAnOlderVersion).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices[..3]);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, invoices[..3]);

        listener.Scanned = invoices[..4];
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Settled, invoices[3]);
        Assert.Equal(4, listener.Sent.Count);

        listener.ClockOffset += TimeSpan.FromHours(1);
        listener.Scanned = invoices;
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Settled, invoices[3]);
        AssertStatus(PaymentStatus.Unaccounted, invoices[4]);
    }

    // Those beyond the limit stay settled, and nobody asks the daemon about them any more. The
    // search for lost payments does not wait for them.
    [Fact]
    public async Task PaymentsTheStoreWasToldAboutDoNotHideALoss()
    {
        var invoices = Enumerable.Range(1, 2 * ZanoListener.LossLimit + 1).Select(OfAnOlderVersion).ToArray();
        var listener = new PassListener(new FakeRpc(), invoices);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        await listener.PollAsync(Checks);
        Assert.Equal(ZanoListener.LossLimit + 1, invoices.Count(i => i.Payment().Status == PaymentStatus.Settled));

        listener.ClockOffset += TimeSpan.FromHours(1);
        var gone = Invoice(100, InvoiceStatus.Settled, PaymentStatus.Settled);
        listener.Scanned = [.. invoices, gone];
        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Unaccounted, gone);
        Assert.Equal(Kind.PaymentLost, Alert(listener.Sent[^1]).EventKind);
    }

    [Fact]
    public async Task ASettledPaymentKeepsItsStatusWhileOthersCouldNotBeLoaded()
    {
        var invoice = OfAnOlderVersion(1);
        var listener = new PassListener(new FakeRpc(), [invoice]) { ScanIncomplete = true };
        listener.Endpoints.DaemonKnows.Add(Tx(1));
        await listener.PollAsync(Checks * 2);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);

        listener.ScanIncomplete = false;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, invoice);
    }

    // --- one row, several payments

    // The wallet refuses the whole list for one payment ID that is not hex.
    [Theory]
    [InlineData("not hex")]
    [InlineData("")]
    [InlineData(null)]
    public async Task OneBadRowKeepsNoOtherPaymentWaiting(string? paymentId)
    {
        var logger = new CapturingLogger();
        var invoices = Enumerable.Range(1, 3).Select(n => Invoice(n, InvoiceStatus.Processing, PaymentStatus.Processing)).ToArray();
        SetDetail(invoices[1], "paymentId", paymentId is null ? JValue.CreateNull() : paymentId);
        var listener = new PassListener(new FakeRpc(), invoices, logger);
        listener.Endpoints.DaemonKnows.UnionWith(invoices.Select(TxOf));
        listener.Endpoints.WalletStillLists.UnionWith(invoices.Select(TxOf));

        await listener.PollAsync(Checks * 2);

        AssertStatus(PaymentStatus.Settled, invoices[0], invoices[2]);
        AssertStatus(PaymentStatus.Processing, invoices[1]);
        Assert.Empty(listener.Sent);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("no valid payment ID", StringComparison.Ordinal) && e.Message.Contains("invoice-2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EachPaymentOfAnInvoiceIsCheckedForItself()
    {
        var invoice = Invoice(1, InvoiceStatus.New, null);
        var second = Receipt(1);
        second.TxHash = Tx(2);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1), second] }, [invoice]);
        listener.Endpoints.WalletReceipts.ForEach(r => r.Height = 0);
        await listener.PollAsync(1);
        listener.Endpoints.WalletReceipts.ForEach(r => r.Height = AnchorHeight);
        listener.Endpoints.WalletLeavesOut.Add(Tx(2));

        await listener.PollAsync(Checks);

        var payments = invoice.GetPayments(false).ToDictionary(p => p.Id.Split('#')[0], p => p.Status);
        Assert.Equal((PaymentStatus.Settled, PaymentStatus.Processing), (payments[Tx(1)], payments[Tx(2)]));
        Assert.Equal(Tx(2), Alert(Assert.Single(listener.Sent)).TransactionId);
    }

    // Two assets in one transaction to one payment ID, and only one of them counts.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AssetsBehindOnePaymentIdAreCheckedOneByOne(bool zanoCounts)
    {
        const string code = "ZANOFUSD";
        var zano = Invoice(1, InvoiceStatus.New, null);
        var fusd = Invoice(1, InvoiceStatus.New, null, cryptoCode: code);
        var row = Receipt(1, height: 0);
        row.SubtransfersByPid[0].Subtransfers.Add(new ZanoSubtransfer { Amount = 5 * One, AssetId = AssetId(code), IsIncome = true });
        var listener = new PassListener(new FakeRpc { WalletReceipts = [row] }, [zano], null, code) { ScannedByCode = { [code] = [fusd] } };
        await listener.PollAsync(1);

        row.Height = AnchorHeight;
        row.SubtransfersByPid[0].Subtransfers.RemoveAt(zanoCounts ? 1 : 0);
        await listener.PollAsync(Checks);

        AssertStatus(zanoCounts ? PaymentStatus.Settled : PaymentStatus.Processing, zano);
        AssertStatus(zanoCounts ? PaymentStatus.Processing : PaymentStatus.Settled, fusd);
        Assert.Equal(zanoCounts ? "5 ZANOFUSD" : "1 ZANO", Alert(Assert.Single(listener.Sent)).Amount);
    }

    // The wallet does not say how much of an asset came in: it is older than 2.2.2.513, or counts
    // only the ZANO of the payment. The payment's row says it, and it is asked for when it is
    // older than the history that is read.
    [Theory]
    [InlineData(PaymentStatus.Processing, true, false)]
    [InlineData(PaymentStatus.Settled, true, false)]
    [InlineData(PaymentStatus.Processing, true, true)]
    [InlineData(PaymentStatus.Processing, false, false)]
    public async Task AnAssetPaymentOlderThanTheHistoryIsConfirmed(PaymentStatus recorded, bool counts, bool shopPaidItself)
    {
        const string code = "ZANOFUSD";
        var invoice = Invoice(1, recorded == PaymentStatus.Settled ? InvoiceStatus.Settled : InvoiceStatus.Processing, recorded, cryptoCode: code);
        SetDetail(invoice, "assetId", AssetId(code));
        SetDetail(invoice, "walletHeight", JValue.CreateNull());
        var rpc = new FakeRpc { StillListedAsset = counts ? AssetId(code) : null, WalletAmountsOfAssetsMissing = counts };
        rpc.DaemonKnows.Add(Tx(1));
        rpc.WalletStillLists.Add(Tx(1));
        if (shopPaidItself)
        {
            rpc.WalletPaidItself.Add(Tx(1));
        }
        var listener = new PassListener(rpc, [], null, code) { ScannedByCode = { [code] = [invoice] } };

        await listener.PollAsync(1);
        Assert.Equal(1, rpc.Calls["search_for_transactions2"]);
        AssertStatus(counts ? PaymentStatus.Settled : PaymentStatus.Processing, invoice);
        await listener.PollAsync(Checks);

        Assert.Equal(counts ? AnchorHeight : null, Details(invoice).WalletHeight);
        Assert.Equal(counts ? 0 : 1, listener.Sent.Count);
    }

    // The history is read anyway, so a payment in it costs no question.
    [Fact]
    public async Task TheRowInTheHistoryIsEnoughForAnAssetPayment()
    {
        const string code = "ZANOFUSD";
        var invoice = Invoice(1, InvoiceStatus.Processing, PaymentStatus.Processing, cryptoCode: code);
        SetDetail(invoice, "assetId", AssetId(code));
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1, AssetId(code))], WalletAmountsOfAssetsMissing = true };
        var listener = new PassListener(rpc, [], null, code) { ScannedByCode = { [code] = [invoice] } };

        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(AnchorHeight, Details(invoice).WalletHeight);
        Assert.DoesNotContain("search_for_transactions2", rpc.Calls.Keys);
    }

    // Each of these questions is about one payment, so there are at most twenty in a poll. The
    // others follow in the next one. A wallet that refuses them or takes too long keeps only the
    // payments waiting that it is asked about.
    [Theory]
    [InlineData("answers", ZanoWalletLedger.MaxOlderRowsPerPoll)]
    [InlineData("refuses", ZanoWalletLedger.MaxOlderRowsPerPoll)]
    [InlineData("hangs", 1)]
    public async Task RowsAreAskedForInPortions(string wallet, int calls)
    {
        const string code = "ZANOFUSD";
        var invoices = Enumerable.Range(1, ZanoWalletLedger.MaxOlderRowsPerPoll + 5).Select(n =>
        {
            var invoice = Invoice(n, InvoiceStatus.Processing, PaymentStatus.Processing, cryptoCode: code);
            SetDetail(invoice, "assetId", AssetId(code));
            return invoice;
        }).ToArray();
        var zano = Invoice(100, InvoiceStatus.Processing, PaymentStatus.Processing);
        var rpc = new FakeRpc
        {
            StillListedAsset = AssetId(code),
            WalletAmountsOfAssetsMissing = true,
            WalletReceipts = [Receipt(100)],
            WatchOnly = true,
            WalletOutputs = [(0, 1, Tx(100), One)]
        };
        rpc.DaemonKnows.UnionWith(invoices.Select(TxOf));
        rpc.WalletStillLists.UnionWith(invoices.Select(TxOf));
        if (wallet == "refuses")
        {
            rpc.WalletFailsOn.Add("search_for_transactions2");
        }
        if (wallet == "hangs")
        {
            rpc.WalletHangsOn.Add("search_for_transactions2");
        }
        var listener = new PassListener(rpc, [zano], null, code) { ScannedByCode = { [code] = invoices } };

        await listener.PollAsync(1);
        Assert.Equal(calls, rpc.Calls["search_for_transactions2"]);
        Assert.Equal(wallet == "answers" ? 0 : 1, ((CapturingLogger)listener.Log).Entries.Count(e => e.Message.Contains("did not say how much", StringComparison.Ordinal)));
        AssertStatus(PaymentStatus.Settled, zano);
        await listener.PollAsync(1);
        AssertStatus(wallet == "answers" ? PaymentStatus.Settled : PaymentStatus.Processing, invoices);
    }

    // --- watch-only wallets

    private static (PassListener Listener, InvoiceEntity Invoice) WatchOnly(params (int Id, int Key, string Tx, decimal Amount)[] outputs)
    {
        var invoice = Invoice(1, InvoiceStatus.Processing, PaymentStatus.Processing);
        return (new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)], WatchOnly = true, WalletOutputs = [.. outputs] }, [invoice], new CapturingLogger()), invoice);
    }

    [Fact]
    public async Task AnHonestPaymentToAWatchOnlyWalletSettlesAtOnce()
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), One), (1, 2, Tx(1), One / 2), (2, 3, Tx(1), One / 2));

        await listener.PollAsync(3);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);
        Assert.Equal(1, listener.Endpoints.Calls["get_outputs"]);
    }

    // The earlier output need not be a payment that BTCPay knows.
    [Theory]
    [InlineData(1, null)]
    [InlineData(2, "0.25 ZANO")]
    public async Task AnOutputWithTheKeyOfAnEarlierOneDoesNotCount(int repeatedKey, string? counted)
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), 5), (1, 2, Tx(8), 5), (2, repeatedKey == 1 ? 1 : 3, Tx(1), One / 4), (3, repeatedKey, Tx(1), One * 3 / 4));
        if (repeatedKey == 1)
        {
            listener.Endpoints.WalletOutputs[3] = (3, 1, Tx(1), One * 3 / 4);
        }

        await listener.PollAsync(Checks - 1);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(Checks * 3);

        AssertStatus(PaymentStatus.Processing, invoice);
        var alert = Alert(Assert.Single(listener.Sent));
        Assert.Equal((Reason.SameKey, counted), (alert.NotCountedReason, alert.Counted));
        Assert.Contains("has the same key as an earlier one. Only one of the two can be spent, and a watch-only wallet shows both.", Text(alert));
        AssertThePageSaysTheSame(alert, invoice);

        // It is not asked for on every poll any more, and does not settle when it cannot be asked.
        var calls = listener.Endpoints.Calls["get_outputs"];
        await listener.PollAsync(20);
        Assert.Equal(calls, listener.Endpoints.Calls["get_outputs"]);
        listener.Endpoints.WalletHangsOn.Add("get_outputs");
        listener.ClockOffset += TimeSpan.FromMinutes(10);
        for (var i = 0; i < 5; i++)
        {
            await listener.PollAsync(1);
            listener.ClockOffset += TimeSpan.FromMinutes(30);
        }
        AssertStatus(PaymentStatus.Processing, invoice);

        // A wallet with the spend key counts it.
        listener.Endpoints.WatchOnly = false;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
    }

    // The shop had connected another wallet. The right one is a watch-only wallet that does not
    // return its outputs. Then it is like any other payment: it settles without them.
    //
    // A wallet that can spend does not say why it leaves out a payment. If the shop connects its
    // watch-only copy after that, the outputs have to show that the key was not the reason.
    [Theory]
    [InlineData(ToThisWallet, true)]
    [InlineData(ToAnotherWallet, false)]
    public async Task TheRightWalletMayComeBackWithoutItsOutputs(string destination, bool settles)
    {
        var invoice = Invoice(1, InvoiceStatus.Processing, PaymentStatus.Processing);
        invoice.Payment().Destination = destination;
        var listener = new PassListener(new FakeRpc { WalletAddress = OtherWallet }, [invoice]);
        listener.Endpoints.DaemonKnows.Add(Tx(1));
        await listener.PollAsync(Checks);
        Assert.Equal(settles ? Reason.OtherWallet : null, Alert(Assert.Single(listener.Sent)).NotCountedReason);

        listener.Endpoints.WalletAddress = settles ? ThisWallet : OtherWallet;
        listener.Endpoints.WatchOnly = true;
        listener.Endpoints.WalletReceipts.Add(Receipt(1));
        listener.Endpoints.WalletDoesNotKnow.Add("get_outputs");
        await listener.PollAsync(3);

        AssertStatus(settles ? PaymentStatus.Settled : PaymentStatus.Processing, invoice);
        Assert.Equal(settles ? 2 : 1, listener.Sent.Count);
    }

    // The fourth stays settled because of the limit on losses. That the outputs cannot be read
    // does not mean that the wallet counts it now.
    [Fact]
    public async Task APaymentTheShopWasToldAboutIsNotTakenBackWithoutTheOutputs()
    {
        var invoices = Enumerable.Range(1, 4).Select(OfAnOlderVersion).ToArray();
        var listener = new PassListener(new FakeRpc { WatchOnly = true, WalletReceipts = invoices.Select((_, i) => Receipt(i + 1)).ToList() }, invoices);
        listener.Endpoints.WalletOutputs = [(0, 1, Tx(9), One), .. invoices.Select((invoice, i) => (i + 1, 1, TxOf(invoice), One))];
        await listener.PollAsync(Checks);
        Assert.Equal(4, listener.Sent.Count);
        Assert.Equal(1, invoices.Count(i => i.Payment().Status == PaymentStatus.Settled));

        listener.Endpoints.WalletHangsOn.Add("get_outputs");
        for (var i = 0; i < 5; i++)
        {
            listener.ClockOffset += TimeSpan.FromMinutes(11);
            await listener.PollAsync(1);
        }

        Assert.Equal(4, listener.Sent.Count);
        Assert.All(invoices, i => Assert.NotNull(Details(i).NotCounted));
    }

    // An output is removed from the list a week after it was spent. Its key is used up for good,
    // so the plugin remembers it, also when no invoice belongs to it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheKeyOfARemovedOutputIsRemembered(bool restart, bool sameKey)
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), One), (1, 3, Tx(8), One));
        var rpc = listener.Endpoints;
        var payment = rpc.WalletReceipts.Single();
        rpc.WalletReceipts.Clear();
        rpc.WalletSpent.Add(0);
        listener.Scanned = [];
        await listener.PollAsync(1);

        rpc.WalletOutputs = [(1, 3, Tx(8), One), (2, sameKey ? 1 : 2, Tx(1), One)];
        rpc.WalletReceipts.Add(payment);
        listener.Scanned = [invoice];
        listener.ClockOffset += TimeSpan.FromDays(8);
        if (restart)
        {
            listener = Restart(listener);
        }
        await listener.PollAsync(Checks);

        AssertStatus(sameKey ? PaymentStatus.Processing : PaymentStatus.Settled, invoice);
        Reason?[] expected = sameKey ? [Reason.SameKey] : [];
        Assert.Equal(expected, listener.Sent.Select(s => Alert(s).NotCountedReason));
        Assert.DoesNotContain(((CapturingLogger)listener.Log).Entries, e => e.Message.Contains("has removed spent outputs", StringComparison.Ordinal));
    }

    // To see every spent output in time, the list is read once a day, also in a shop without
    // open invoices. A wallet that can spend compares the keys itself.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOutputsOfAWatchOnlyWalletAreReadOnceADay(bool watchOnly)
    {
        var rpc = new FakeRpc { WatchOnly = watchOnly };
        var listener = new PassListener(rpc, []);
        for (var day = 1; day <= 3; day++)
        {
            await listener.PollAsync(3);
            listener.ClockOffset += TimeSpan.FromHours(23);
            await listener.PollAsync(3);
            Assert.Equal((day, watchOnly ? day : 0), (rpc.Calls["get_wallet_info"], rpc.Calls.GetValueOrDefault("get_outputs")));
            listener.ClockOffset += TimeSpan.FromHours(1);
        }
    }

    // Often BTCPay starts before its wallet does. Then it does not wait for a day.
    [Theory]
    [InlineData("get_wallet_info")]
    [InlineData("get_outputs")]
    public async Task ADailyReadThatFailedIsTriedAgainAfterAnHour(string command)
    {
        var rpc = new FakeRpc { WatchOnly = true, WalletFailsOn = { command }, WalletOutputs = [(0, 1, Tx(7), One)], WalletSpent = { 0 } };
        var listener = new PassListener(rpc, []);
        await listener.PollAsync(3);
        Assert.Equal(1, rpc.Calls[command]);

        rpc.WalletFailsOn.Clear();
        listener.ClockOffset += TimeSpan.FromHours(1);
        await listener.PollAsync(3);
        Assert.Equal(2, rpc.Calls[command]);
        Assert.Single(listener.SpentOutputs);
    }

    // The shop may spend a payment before its invoice has all confirmations.
    [Fact]
    public async Task APaymentThatIsAlreadySpentSettles()
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(1), One));
        Requires(16, invoice);
        listener.Endpoints.WalletSpent.Add(0);
        listener.Endpoints.WalletReadUpTo = AnchorHeight + 14;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Single(listener.SpentOutputs);

        listener.Endpoints.WalletReadUpTo = AnchorHeight + 15;
        listener.Endpoints.DaemonSize = AnchorHeight + 16;
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);
    }

    // Saving can fail. That stops no payment, and the next time saves it.
    [Fact]
    public async Task SavingTheSpentOutputsIsTriedAgain()
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), One), (1, 2, Tx(1), One));
        listener.Endpoints.WalletSpent.Add(0);
        listener.FailSettings = 1;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.SpentOutputs);

        listener.ClockOffset += TimeSpan.FromDays(1);
        await listener.PollAsync(1);
        Assert.Single(listener.SpentOutputs);

        listener.Endpoints.WalletSpent.Add(1);
        listener.ClockOffset += TimeSpan.FromDays(1);
        await listener.PollAsync(1);
        Assert.Equal(2, listener.SpentOutputs.Count);
    }

    // The earlier output was spent and removed while BTCPay was off. Its key is not known, but
    // the later one was refused because of it. After a reorganization the numbers have no gap.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatedKeyStaysRefusedWhenTheWalletHasRemovedTheEarlierOutput(bool otherWalletBefore)
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), One), (1, 1, Tx(1), One));
        if (otherWalletBefore)
        {
            listener.SpentOutputs = new() { ["aa"] = "bb:0", ["cc"] = "dd:1" };
        }
        await listener.PollAsync(Checks);
        Assert.Equal(Reason.SameKey, Alert(Assert.Single(listener.Sent)).NotCountedReason);

        listener.Endpoints.WalletOutputs = [(1, 1, Tx(1), One)];
        listener.ClockOffset += TimeSpan.FromDays(8);
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Single(listener.Sent);

        listener.Endpoints.WalletOutputs = [(0, 1, Tx(1), One)];
        listener.ClockOffset += TimeSpan.FromMinutes(10);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(Kind.CountedLater, Alert(listener.Sent[^1]).EventKind);
    }

    // Two payments with one key in one block, and another block of the same height has them the
    // other way round. The one that counted does not count any more, the other one does.
    [Fact]
    public async Task TheOrderOfTwoPaymentsWithOneKeyCanChange()
    {
        var (listener, first) = WatchOnly((0, 1, Tx(1), One), (1, 1, Tx(2), One));
        var second = Invoice(2, InvoiceStatus.Processing, PaymentStatus.Processing);
        var rpc = listener.Endpoints;
        rpc.WalletReceipts.Add(Receipt(2));
        rpc.WalletReadUpTo = AnchorHeight + 1;
        listener.Scanned = [first, second];
        await listener.PollAsync(2);
        AssertStatus(PaymentStatus.Settled, first);
        AssertStatus(PaymentStatus.Processing, second);

        rpc.WalletOutputs = [(0, 1, Tx(2), One), (1, 1, Tx(1), One)];
        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Settled, second);
        AssertStatus(PaymentStatus.Unaccounted, first);
        var alert = Alert(Assert.Single(listener.Sent));
        Assert.Equal((first.Id, Reason.SameKey), (alert.InvoiceId, alert.NotCountedReason));
    }

    // A list that does not show the payment says nothing about it.
    [Fact]
    public async Task TheOutputsHaveToShowThePayment()
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), One), (1, 2, Tx(1), One - 1));
        await listener.PollAsync(Checks * 2);
        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Empty(listener.Sent);
        Assert.Single(((CapturingLogger)listener.Log).Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("does not show it", StringComparison.Ordinal));

        listener.Endpoints.WalletOutputs[1] = (1, 2, Tx(1), One);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
    }

    // The list is long, so it is read when it decides something: when the payment has its
    // confirmations.
    [Fact]
    public async Task TheOutputsAreReadWhenThePaymentHasItsConfirmations()
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(1), One));
        Requires(16, invoice);
        listener.Endpoints.WalletReadUpTo = AnchorHeight + 14;
        await listener.PollAsync(1);
        var routine = listener.Endpoints.Calls["get_outputs"];
        await listener.PollAsync(4);
        Assert.Equal((1, 1), (routine, listener.Endpoints.Calls["get_outputs"]));
        AssertStatus(PaymentStatus.Processing, invoice);

        listener.Endpoints.WalletReadUpTo = AnchorHeight + 15;
        listener.Endpoints.DaemonSize = AnchorHeight + 16;
        await listener.PollAsync(3);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(2, listener.Endpoints.Calls["get_outputs"]);
    }

    // Another payment has them read before this one has its confirmations. It still settles as
    // soon as it has them.
    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    public async Task OutputsThatWereReadEarlierDoNotKeepAPaymentWaiting(int required)
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(1), One), (1, 2, Tx(2), One));
        Requires(required, invoice);
        var other = Invoice(2, InvoiceStatus.Processing, PaymentStatus.Processing);
        var rpc = listener.Endpoints;
        rpc.WalletReceipts.Add(Receipt(2));
        listener.Scanned = [invoice, other];
        Confirmations(1);
        await listener.PollAsync(2);
        AssertStatus(PaymentStatus.Settled, other);
        Assert.Equal((AnchorHeight, 1), (Details(invoice).WalletHeight, rpc.Calls["get_outputs"]));

        Confirmations(required - 1);
        await listener.PollAsync(2);
        AssertStatus(PaymentStatus.Processing, invoice);
        Confirmations(required);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(2, rpc.Calls["get_outputs"]);

        void Confirmations(int count) => (rpc.WalletReadUpTo, rpc.DaemonSize) = (AnchorHeight + count - 1, AnchorHeight + count);
    }

    // A wallet with a history that is too long, or one that does not know the command: an honest
    // payment waits for three polls at most, and the operator can read why nothing was compared.
    [Theory]
    [InlineData("hangs", 3)]
    [InlineData("fails", 3)]
    [InlineData("does not know it", 1)]
    public async Task WithoutTheOutputsAPaymentSettlesAllTheSame(string wallet, int polls)
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(1), One));
        var rpc = listener.Endpoints;
        (wallet switch { "hangs" => rpc.WalletHangsOn, "fails" => rpc.WalletFailsOn, _ => rpc.WalletDoesNotKnow }).Add("get_outputs");
        await listener.PollAsync(polls - 1);
        AssertStatus(PaymentStatus.Processing, invoice);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);

        // The others within the hour do not wait at all. Then it is tried again.
        var (next, afterAnHour) = (Invoice(2, InvoiceStatus.Processing, PaymentStatus.Processing), Invoice(3, InvoiceStatus.Processing, PaymentStatus.Processing));
        listener.Scanned = [invoice, next];
        rpc.WalletReceipts.Add(Receipt(2));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, next);
        Assert.Equal(polls, rpc.Calls["get_outputs"]);
        rpc.WalletHangsOn.Clear();
        rpc.WalletFailsOn.Clear();
        rpc.WalletDoesNotKnow.Clear();
        rpc.WalletReceipts.Add(Receipt(3));
        rpc.WalletOutputs.Add((1, 1, Tx(3), One));
        listener.ClockOffset += TimeSpan.FromHours(1);
        listener.Scanned = [invoice, next, afterAnHour];
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Processing, afterAnHour);
        Assert.Equal(Reason.SameKey, Alert(Assert.Single(listener.Sent)).NotCountedReason);
        Assert.Single(((CapturingLogger)listener.Log).Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("did not return its outputs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyFailuresInARowGiveUpOnTheOutputs()
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), One), (1, 1, Tx(1), One));
        for (var i = 0; i < 3; i++)
        {
            listener.Endpoints.WalletFailsOn.Add("get_outputs");
            await listener.PollAsync(ZanoWalletCheck.MaxOutputsFailures - 1);
            listener.Endpoints.WalletFailsOn.Clear();
            await listener.PollAsync(1);
        }

        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.DoesNotContain(((CapturingLogger)listener.Log).Entries, e => e.Message.Contains("did not return its outputs", StringComparison.Ordinal));
    }

    // It settled while the outputs could not be read. They are compared when they can be.
    [Fact]
    public async Task APaymentThatSettledWithoutTheOutputsIsComparedLater()
    {
        var (listener, invoice) = WatchOnly((0, 1, Tx(7), 1), (1, 1, Tx(1), One));
        listener.Endpoints.WalletHangsOn.Add("get_outputs");
        await listener.PollAsync(3);
        AssertStatus(PaymentStatus.Settled, invoice);

        listener.Endpoints.WalletHangsOn.Clear();
        listener.ClockOffset += TimeSpan.FromHours(1);
        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Unaccounted, invoice);
        Assert.Equal(Reason.SameKey, Alert(Assert.Single(listener.Sent)).NotCountedReason);
    }

    // As long as the block can be replaced, another output with the key can still come first,
    // also in a block of the same height. So the outputs are compared once more when it is deep.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOutputsAreComparedOnceMoreWhenTheBlockIsDeep(bool replaced)
    {
        var (listener, invoice) = WatchOnly((0, 2, Tx(7), One), (1, 1, Tx(1), One));
        var rpc = listener.Endpoints;
        rpc.WalletReadUpTo = AnchorHeight + 1;
        await listener.PollAsync(2);
        AssertStatus(PaymentStatus.Settled, invoice);
        if (replaced)
        {
            rpc.WalletOutputs = [(0, 2, Tx(7), One), (1, 1, Tx(8), 1), (2, 1, Tx(1), One)];
        }
        rpc.WalletReadUpTo = AnchorHeight + 9;
        await listener.PollAsync(2);
        Assert.Equal(1, rpc.Calls["get_outputs"]);

        rpc.WalletReadUpTo = AnchorHeight + 10;
        await listener.PollAsync(Checks);

        AssertStatus(replaced ? PaymentStatus.Unaccounted : PaymentStatus.Settled, invoice);
        Reason?[] expected = replaced ? [Reason.SameKey] : [];
        Assert.Equal(expected, listener.Sent.Select(s => Alert(s).NotCountedReason));
        Assert.Equal(replaced ? 1 + Checks : 2, rpc.Calls["get_outputs"]);
    }

    // Outputs that were removed before the plugin read the list for the first time.
    [Fact]
    public async Task RemovedOutputsAreReportedOnce()
    {
        var (listener, invoice) = WatchOnly((3, 4, Tx(7), One), (4, 1, Tx(1), One));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        listener.Scanned = [Invoice(2, InvoiceStatus.Processing, PaymentStatus.Processing)];
        listener.Endpoints.WalletReceipts.Add(Receipt(2));
        await listener.PollAsync(1);

        Assert.Equal(2, listener.Endpoints.Calls["get_outputs"]);
        Assert.Single(((CapturingLogger)listener.Log).Entries, e => e.Message.Contains("has removed spent outputs from its list before the plugin read it, at least 3.", StringComparison.Ordinal));
    }

    // --- the cost

    [Fact]
    public async Task TheWalletIsAskedOncePerPollForAllPayments()
    {
        var invoices = Enumerable.Range(1, 1200).Select(n => Invoice(n, InvoiceStatus.Processing, PaymentStatus.Processing)).ToArray();
        var rpc = new FakeRpc { WalletReceipts = invoices.Select((_, i) => Receipt(i + 1)).ToList(), DaemonAnswersPerPass = 0, WatchOnly = true };
        var listener = new PassListener(rpc, invoices);
        for (var poll = 1; poll <= 3; poll++)
        {
            rpc.Calls.Clear();
            await listener.PollAsync(1);
            Assert.Equal((1, 3, 1), (rpc.Calls["get_wallet_info"], rpc.Calls["get_bulk_payments"], rpc.Calls["get_outputs"]));
        }
    }

    // The shop knows about these payments, and their invoices are closed. That can stay so for
    // years. The other transfers in the wallet fill three pages. One payment too many for the
    // limit stays Settled. If it had settled from the pool, it had no confirmation on record.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedPaymentsAloneAreLookedAtEveryTenMinutes(bool settledFromThePool)
    {
        var refused = Enumerable.Range(1, ZanoListener.LossLimit + 1).Select(OfAnOlderVersion).Append(Invoice(9, InvoiceStatus.Invalid, PaymentStatus.Processing)).ToArray();
        foreach (var invoice in refused.Where(_ => settledFromThePool))
        {
            Requires(0, invoice);
            SetDetail(invoice, "blockHeight", 0);
            SetDetail(invoice, "confirmationCount", 0);
        }
        var rpc = new FakeRpc { WalletReceipts = Enumerable.Range(100, 500).Select(n => Receipt(n)).ToList() };
        var listener = new PassListener(rpc, refused);
        rpc.DaemonKnows.UnionWith(refused.Select(TxOf));
        await listener.PollAsync(Checks);
        Assert.Equal(refused.Length, listener.Sent.Count);

        // For two days on every poll, like all settled payments.
        rpc.Calls.Clear();
        await listener.PollAsync(4);
        Assert.Equal((12, 4, 4), (rpc.Calls["get_recent_txs_and_info2"], rpc.Calls["get_wallet_info"], rpc.Calls["get_bulk_payments"]));

        listener.ClockOffset += TimeSpan.FromDays(2);
        await listener.PollAsync(1);
        rpc.Calls.Clear();
        await listener.PollAsync(39);
        Assert.Equal(("get_recent_txs_and_info2", 39), Assert.Single(rpc.Calls.Select(c => (c.Key, c.Value))));

        rpc.WalletStillLists.UnionWith(refused.Select(TxOf));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, refused);
    }

    // Nothing else waits because of them: no open invoice, no payment that still needs
    // confirmations on a closed one, none that settled lately, no late payment that has just
    // arrived, and no undelivered message.
    [Theory]
    [InlineData("open invoice")]
    [InlineData("payment that waits")]
    [InlineData("settled payment")]
    [InlineData("late payment")]
    [InlineData("undelivered message")]
    public async Task RefusedPaymentsDoNotKeepOthersWaiting(string other)
    {
        var refused = Invoice(1, InvoiceStatus.Invalid, PaymentStatus.Processing);
        var listener = new PassListener(new FakeRpc(), [refused]) { Database = { refused } };
        var rpc = listener.Endpoints;
        rpc.DaemonKnows.Add(Tx(1));
        await listener.PollAsync(Checks);
        listener.ClockOffset += TimeSpan.FromDays(3);
        await listener.PollAsync(1);

        // Not looked at in this poll.
        rpc.WalletStillLists.Add(Tx(1));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Processing, refused);

        switch (other)
        {
            case "open invoice":
                rpc.WalletReceipts.Add(Receipt(2));
                listener.Scanned = [refused, Invoice(2, InvoiceStatus.New, null)];
                break;
            case "payment that waits":
                rpc.WalletReceipts.Add(Receipt(2));
                listener.Scanned = [refused, Invoice(2, InvoiceStatus.Expired, PaymentStatus.Processing)];
                break;
            case "settled payment":
                rpc.WalletReceipts.Add(Receipt(2));
                listener.Scanned = [refused, OfAnOlderVersion(2)];
                SetDetail(listener.Scanned[1], "settledAt", listener.UtcNow.ToUnixTimeSeconds());
                break;
            case "late payment":
                var late = Receipt(1);
                late.TxHash = Tx(2);
                rpc.WalletReceipts.Add(late);
                break;
            default:
                SetDetail(refused, "pendingAlerts", new JArray(new JObject { ["kind"] = "NotCounted", ["episode"] = "N1", ["status"] = "Processing" }));
                break;
        }
        await listener.PollAsync(1);

        var payments = listener.Scanned.SelectMany(i => i.GetPayments(false)).ToList();
        Assert.Equal(other == "undelivered message" ? 1 : 2, payments.Count);
        Assert.All(payments, p => Assert.Equal((PaymentStatus.Settled, AnchorHeight), (p.Status, p.Details["walletHeight"]?.Value<long>())));
    }

    // The check for lost payments needs the height of the wallet too.
    [Fact]
    public async Task TheHeightOfTheWalletIsAskedOncePerPoll()
    {
        var invoice = InAYoungBlock(1);
        var listener = new PassListener(new FakeRpc(), [invoice]);
        for (var poll = 1; poll <= 3; poll++)
        {
            listener.Endpoints.Calls.Clear();
            await listener.PollAsync(1);
            Assert.Equal((poll, 1), (Details(invoice).MissingPollCount, listener.Endpoints.Calls["get_wallet_info"]));
        }
    }

    [Fact]
    public async Task TheWalletIsNotAskedOnceEverythingIsSettledAndDeep()
    {
        var invoices = Enumerable.Range(1, 3).Select(n => Invoice(n, InvoiceStatus.Processing, PaymentStatus.Processing)).ToArray();
        var rpc = new FakeRpc { WalletReceipts = invoices.Select((_, i) => Receipt(i + 1)).ToList(), WatchOnly = true };
        rpc.WalletOutputs = invoices.Select((invoice, i) => (i, i + 1, TxOf(invoice), One)).ToList();
        var listener = new PassListener(rpc, invoices);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoices);

        rpc.Calls.Clear();
        await listener.PollAsync(10);

        Assert.DoesNotContain(rpc.Calls.Keys, k => k is "get_wallet_info" or "get_bulk_payments" or "get_outputs");
    }

    // A wallet that hangs costs its own part of the poll. New payments are still recorded.
    [Fact]
    public async Task AWalletThatHangsDoesNotKeepNewPaymentsWaiting()
    {
        var invoice = Invoice(1, InvoiceStatus.New, null);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)], WalletHangsOn = { "get_bulk_payments" } }, [invoice]);

        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Processing, invoice);
        listener.Endpoints.WalletHangsOn.Clear();
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
    }
}