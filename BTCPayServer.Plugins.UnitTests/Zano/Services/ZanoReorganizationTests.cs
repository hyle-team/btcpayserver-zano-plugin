using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// When a settled payment loses its confirmations: not because the daemon is behind, but when both
// the daemon and the wallet have another block in place of the payment's own.
public class ZanoReorganizationTests
{
    private const int Checks = 5;

    // BTCPay sends its webhook when a payment is saved as settled again, so nothing at all may be
    // written. Without the newest blocks the daemon has the payment with too few confirmations,
    // in the pool, or not at all.
    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(1, 1, 30)]
    [InlineData(1, 4, 30)]
    [InlineData(10, 1, 1)]
    [InlineData(10, 1, 30)]
    [InlineData(10, 9, 30)]
    [InlineData(10, 12, 30)]
    [InlineData(1, 1, 30, false)]
    [InlineData(10, 12, 30, false)]
    [InlineData(1, 1, 30, true, InvoiceStatus.Expired)]
    [InlineData(1, 1, 30, true, InvoiceStatus.Processing)]
    [InlineData(10, 9, 30, true, InvoiceStatus.Processing)]
    public async Task ADaemonThatIsBehindChangesNothing(int required, int blocksBehind, int polls, bool hasItInThePool = true, InvoiceStatus status = InvoiceStatus.Settled)
    {
        var (listener, invoice) = Settled(required, status);
        await listener.PollAsync(1);
        listener.Updated.Clear();

        listener.Endpoints.DaemonSize -= blocksBehind;
        if (!hasItInThePool)
        {
            listener.Endpoints.DaemonLacks.Add(Tx(1));
        }
        await listener.PollAsync(polls);
        Assert.Empty(listener.Updated);

        listener.Endpoints.DaemonSize = WalletHeight + 1;
        listener.Endpoints.DaemonLacks.Clear();
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);
    }

    [Theory]
    [InlineData(1, InvoiceStatus.Settled)]
    [InlineData(10, InvoiceStatus.Settled)]
    [InlineData(1, InvoiceStatus.Expired)]
    [InlineData(10, InvoiceStatus.Invalid)]
    public async Task APaymentWhoseBlockWasReplacedIsReportedAfterFiveChecks(int required, InvoiceStatus status)
    {
        var (listener, invoice) = Settled(required, status);

        ReplaceBlocks(listener);
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Updated);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Processing, invoice);
        await listener.PollAsync(10);
        var alert = Assert.IsType<ZanoPaymentReconciliationNotification>(Assert.Single(listener.Sent).Notification);
        Assert.Equal((ZanoPaymentReconciliationNotification.Kind.ConfirmationsRegressed, 0L), (alert.EventKind, alert.Confirmations));

        // It settles again in its new block, and is then watched like any other.
        var block = MineAgain(listener, required);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(block, Details(invoice).BlockHeight);
        ReplaceBlocks(listener);
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Equal(2, listener.Sent.Count);
    }

    // The block is not known, so nobody can say that it was replaced.
    [Fact]
    public async Task ASettledPaymentWithoutARecordedBlockIsNotTakenBack()
    {
        var (listener, invoice) = Settled(10);
        SetDetail(invoice, "blockHeight", 0);
        listener.Endpoints.DaemonSize -= 5;

        await listener.PollAsync(30);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Updated);
    }

    [Theory]
    [InlineData("the daemon is back on the old chain, with too few blocks")]
    [InlineData("the wallet is back on the old chain")]
    [InlineData("the wallet is back on the old chain, and the daemon does not know the payment")]
    [InlineData("the wallet is back on the old chain, and the daemon does not answer in time")]
    [InlineData("the daemon has it in a new block, with enough confirmations")]
    public async Task FiveChecksInARowMeansWithoutAnInterruption(string oneCheck)
    {
        var (listener, invoice) = Settled(10);
        ReplaceBlocks(listener);
        await listener.PollAsync(Checks - 1);
        if (oneCheck.StartsWith("the wallet", StringComparison.Ordinal))
        {
            listener.Endpoints.WalletLostBlockOf.Clear();
            if (oneCheck.EndsWith("payment", StringComparison.Ordinal))
            {
                listener.Endpoints.DaemonLacks.Add(Tx(1));
            }
            listener.Endpoints.DaemonAnswersPerPass = oneCheck.EndsWith("time", StringComparison.Ordinal) ? 0 : null;
        }
        else if (oneCheck.Contains("old chain", StringComparison.Ordinal))
        {
            listener.Endpoints.DaemonHeights.Clear();
            listener.Endpoints.DaemonSize = WalletHeight - 5;
        }
        else
        {
            listener.Endpoints.DaemonHeights[Tx(1)] = listener.Endpoints.DaemonSize;
            listener.Endpoints.DaemonSize += 10;
        }
        await listener.PollAsync(1);

        listener.Endpoints.DaemonLacks.Clear();
        listener.Endpoints.DaemonAnswersPerPass = null;
        ReplaceBlocks(listener);
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Processing, invoice);
    }

    // The database fails twice in the poll that takes the confirmations away: first for the new
    // state, then for the mark that the alert was sent. The next poll finds the old state and
    // tries again.
    [Fact]
    public async Task AnAlertIsSentOnceWhenTheDatabaseFails()
    {
        var (listener, invoice) = Settled(10);
        MineAgain(listener, 1);
        await listener.PollAsync(Checks - 1);
        var saved = invoice.Payment().Details.DeepClone();

        listener.FailUpdates = 2;
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Empty(listener.Updated);
        (invoice.Payment().Status, invoice.Payment().Details, listener.FailUpdates) = (PaymentStatus.Settled, saved, 0);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Processing, invoice);
        await listener.PollAsync(3);
        Assert.Single(listener.Sent);
    }

    // An open invoice: BTCPay counts the payment as unconfirmed again, and nobody is alerted.
    [Fact]
    public async Task AReplacedBlockOnAnOpenInvoiceIsNoAlert()
    {
        var (listener, invoice) = Settled(1, InvoiceStatus.Processing);

        ReplaceBlocks(listener);
        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Empty(listener.Sent);
    }

    // As after most reorganizations: the next blocks have the transaction too.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task APaymentThatIsMinedAgainInTimeStaysSettled(int checks)
    {
        var (listener, invoice) = Settled(1);
        ReplaceBlocks(listener);
        await listener.PollAsync(checks);

        var block = MineAgain(listener, 1);
        await listener.PollAsync(3);
        // One write, for the new block.
        Assert.Equal(block, Details(Assert.Single(listener.Updated)).BlockHeight);

        // That one can be behind, too, and be replaced. The checks start from zero.
        listener.Endpoints.DaemonSize = block;
        await listener.PollAsync(10);
        listener.Endpoints.DaemonSize = block + 1;
        ReplaceBlocks(listener);
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Processing, invoice);
    }

    // It has a new block, but not enough confirmations there. The alert names those it has.
    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    public async Task APaymentThatIsMinedAgainTooLateLosesItsConfirmations(int confirmations)
    {
        var (listener, invoice) = Settled(10);
        listener.Endpoints.WalletReceipts[0].Height = WalletHeight - confirmations;
        listener.Endpoints.WalletReadUpTo = WalletHeight - 1;
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);

        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Equal((WalletHeight - confirmations, (long)confirmations), (Details(invoice).BlockHeight, Details(invoice).ConfirmationCount));
        Assert.Equal(confirmations, Assert.IsType<ZanoPaymentReconciliationNotification>(Assert.Single(listener.Sent).Notification).Confirmations);
    }

    // Wallet and daemon can be connected to different nodes.
    [Theory]
    [InlineData("the wallet still has the payment in its block")]
    [InlineData("the daemon still has the payment in its block")]
    [InlineData("the daemon does not follow the wallet's chain")]
    public async Task OneSideAloneProvesNothing(string side)
    {
        var (listener, invoice) = Settled(10);
        ReplaceBlocks(listener);
        switch (side[..10])
        {
            case "the wallet":
                listener.Endpoints.WalletLostBlockOf.Clear();
                break;
            case "the daemon" when side.Contains("block", StringComparison.Ordinal):
                listener.Endpoints.DaemonHeights.Clear();
                listener.Endpoints.DaemonSize = WalletHeight - 5;
                break;
            default:
                listener.Endpoints.DaemonHasAnchor = false;
                break;
        }

        await listener.PollAsync(30);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Sent);
    }

    // The new chain can be shorter for a while, or a poll reaches a daemon that is behind.
    [Fact]
    public async Task AChainWithoutABlockAtThatHeightNeitherCountsNorEndsTheRow()
    {
        var (listener, invoice) = Settled(1);
        ReplaceBlocks(listener);
        for (var check = 1; check <= Checks; check++)
        {
            listener.Endpoints.DaemonSize = Details(invoice).BlockHeight;
            await listener.PollAsync(3);
            AssertStatus(PaymentStatus.Settled, invoice);
            listener.Endpoints.DaemonSize = WalletHeight + 1;
            await listener.PollAsync(1);
        }

        AssertStatus(PaymentStatus.Processing, invoice);
    }

    // The payment is mined again, and in the wallet it has enough confirmations in its new block.
    // The daemon ends before that block, has fewer on top of it, or has another one in its place.
    [Theory]
    [InlineData(1, 0)]
    [InlineData(10, 0)]
    [InlineData(10, 1)]
    [InlineData(10, 9)]
    [InlineData(1, null)]
    [InlineData(10, null)]
    public async Task EnoughConfirmationsInTheWalletNeitherCountNorEndTheRow(int required, int? inTheDaemon)
    {
        const long newBlock = WalletHeight + 20;
        var (listener, invoice) = Settled(required);
        ReplaceBlocks(listener);
        await listener.PollAsync(Checks - 1);
        listener.Endpoints.WalletLostBlockOf.Clear();
        listener.Endpoints.WalletReceipts[0].Height = newBlock;
        listener.Endpoints.WalletReadUpTo = newBlock + required - 1;
        listener.Endpoints.DaemonHeights[Tx(1)] = inTheDaemon is null ? 0 : newBlock;
        listener.Endpoints.DaemonSize = newBlock + (inTheDaemon ?? required);

        await listener.PollAsync(10);
        Assert.Empty(listener.Updated);

        listener.Endpoints.WalletLostBlockOf.Add(Tx(1));
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Processing, invoice);
    }

    // The daemon is on a short fork, and the wallet has not read the payment's block yet, or does
    // not say how far it is.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWalletThatIsBehindSaysNothingAboutTheBlock(bool saysHowFarItIs)
    {
        var (listener, invoice) = Settled(1);
        ReplaceBlocks(listener);
        var block = Details(invoice).BlockHeight;
        listener.Endpoints.WalletReadUpTo = saysHowFarItIs ? block - 1 : 0;
        await listener.PollAsync(30);
        Assert.Empty(listener.Updated);

        listener.Endpoints.WalletReadUpTo = block;
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Processing, invoice);
    }

    // Right after a new block a poll can reach a daemon that does not have it yet, and that never
    // heard of the transaction. A wallet that is behind too lists it as waiting, or not at all.
    [Theory]
    [InlineData(0, true, true)]
    [InlineData(1, true, true)]
    [InlineData(1, true, true, false)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    public async Task ASideThatHasNotReachedTheBlockProvesNoLoss(int required, bool walletBehind, bool daemonBehind, bool walletListsIt = true)
    {
        var (listener, invoice) = Settled(required);
        await listener.PollAsync(1);
        listener.Updated.Clear();
        listener.Endpoints.DaemonLacks.Add(Tx(1));
        listener.Endpoints.WalletLostBlockOf.Add(Tx(1));
        if (!walletListsIt)
        {
            listener.Endpoints.WalletReceipts.Clear();
        }
        var block = Details(invoice).BlockHeight;
        listener.Endpoints.WalletReadUpTo = walletBehind ? block - 1 : block;
        listener.Endpoints.DaemonSize = daemonBehind ? block : block + 1;
        await listener.PollAsync(30);
        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Sent);

        // Both have another block there now, so the payment is gone.
        listener.Endpoints.WalletReadUpTo = block;
        listener.Endpoints.DaemonSize = block + 1;
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, invoice);
    }

    // The time for the lookups runs out at this question.
    [Theory]
    [InlineData("wallet height", true)]
    [InlineData("block 999", true)]
    [InlineData("wallet height", false)]
    [InlineData("block 999", false)]
    public async Task AQuestionWithoutAnAnswerNeitherCountsNorEndsTheRow(string question, bool gone)
    {
        var (listener, invoice) = Settled(1);
        ReplaceBlocks(listener);
        listener.Endpoints.DaemonLacks.UnionWith(gone ? [Tx(1)] : []);
        await listener.PollAsync(Checks - 1);

        listener.Endpoints.DaemonHangsOnceOn.Add(question);
        await listener.PollAsync(1);
        Assert.Empty(listener.Endpoints.DaemonHangsOnceOn);
        AssertStatus(PaymentStatus.Settled, invoice);

        await listener.PollAsync(1);
        AssertStatus(gone ? PaymentStatus.Unaccounted : PaymentStatus.Processing, invoice);
    }

    // Two answers fit into a poll, and the third is cut off. Six payments take three polls, and a
    // replaced block takes five checks.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task ASlowDaemonDoesNotHideAReplacedBlock(int position)
    {
        var invoices = Enumerable.Range(1, 6).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        var listener = new PassListener(new FakeRpc { WalletReceipts = invoices.Select((_, i) => Receipt(i + 1)).ToList() }, invoices);
        listener.Endpoints.DaemonAnswersPerPass = 2;
        listener.Endpoints.WalletLostBlockOf.Add(Tx(position));
        listener.Endpoints.DaemonHeights[Tx(position)] = 0;

        await listener.PollAsync(3 * Checks);

        AssertStatus(PaymentStatus.Processing, invoices[position - 1]);
        AssertStatus(PaymentStatus.Settled, invoices.Where((_, i) => i != position - 1).ToArray());
    }

    // The rows before it used up the time. It could be cut short every time, if it did not go first.
    [Fact]
    public async Task ACheckThatWasCutShortGoesFirstInTheNextPoll()
    {
        var invoices = Enumerable.Range(1, 3).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        SetDetail(invoices[1], "blockHeight", AnchorHeight + 1);
        var listener = new PassListener(new FakeRpc(), invoices);
        listener.Endpoints.DaemonHangsOnceOn.Add($"block {AnchorHeight + 1}");
        await listener.PollAsync(1);
        Assert.Equal([1, 0, 0], invoices.Select(i => Details(i).MissingPollCount));

        listener.Endpoints.DaemonAnswersPerPass = 1;
        await listener.PollAsync(1);

        Assert.Equal([1, 1, 0], invoices.Select(i => Details(i).MissingPollCount));
    }

    // That is not kept as an answer. The search for lost payments has its own time.
    [Theory]
    [InlineData("wallet height")]
    [InlineData("block 985")]
    public async Task ALossIsCheckedAlsoWhenTheTimeForTheReplacedBlocksRanOut(string question)
    {
        var invoices = Enumerable.Range(1, 2).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1), Receipt(2)] }, invoices);
        listener.Endpoints.WalletLostBlockOf.UnionWith([Tx(1), Tx(2)]);
        listener.Endpoints.DaemonHeights[Tx(1)] = 0;
        listener.Endpoints.DaemonLacks.Add(Tx(2));
        listener.Endpoints.DaemonHangsOnceOn.Add(question);

        await listener.PollAsync(1);

        Assert.Empty(listener.Endpoints.DaemonHangsOnceOn);
        Assert.Equal((0, 1), (Details(invoices[0]).MissingPollCount, Details(invoices[1]).MissingPollCount));
    }

    // They are asked for in every poll, but nobody can say anything about them yet. The loss of
    // another payment does not wait for that.
    [Fact]
    public async Task PaymentsInABlockThatIsNotReachedDoNotHoldUpALoss()
    {
        var invoices = Enumerable.Range(1, 1 + ZanoListener.LossLimit).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        foreach (var invoice in invoices[1..])
        {
            SetDetail(invoice, "blockHeight", WalletHeight - 1);
        }
        var listener = new PassListener(new FakeRpc { DaemonSize = WalletHeight - 1 }, invoices);

        await listener.PollAsync(Checks);

        AssertStatus(PaymentStatus.Unaccounted, invoices[0]);
        AssertStatus(PaymentStatus.Settled, invoices[1..]);
        Assert.All(invoices[1..], i => Assert.Equal((0, (long?)null), (Details(i).MissingPollCount, Details(i).HeldAt)));
    }

    // The daemon's address leads to several nodes. One does not know the transaction, the other
    // one has it in its block.
    [Fact]
    public async Task ATransactionThatIsInItsBlockIsNotLost()
    {
        var (listener, invoice) = Settled(1);
        listener.Endpoints.WalletLostBlockOf.Add(Tx(1));
        listener.Endpoints.DaemonLacks.Add(Tx(1));
        await listener.PollAsync(Checks - 1);
        Assert.Equal(Checks - 1, Details(invoice).MissingPollCount);

        listener.Endpoints.DaemonLacks.Clear();
        listener.Endpoints.OtherNode[Tx(1)] = null;
        await listener.PollAsync(10);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Equal(0, Details(invoice).MissingPollCount);
        Assert.Empty(listener.Sent);
    }

    [Fact]
    public async Task ARestartBeginsTheChecksAgain()
    {
        var (listener, invoice) = Settled(1);
        ReplaceBlocks(listener);
        await listener.PollAsync(Checks - 1);

        listener = new PassListener(listener.Endpoints, listener.Scanned) { ClockOffset = listener.ClockOffset };
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoice);
        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Processing, invoice);
        Assert.Single(listener.Sent);
    }

    // Somebody spent the coins elsewhere. The wallet still lists the payment for days, with its
    // old height. That is not a block.
    [Theory]
    [InlineData(1, PaymentStatus.Unaccounted)]
    [InlineData(3, PaymentStatus.Unaccounted)]
    [InlineData(4, PaymentStatus.Settled)]
    public async Task APaymentLostInAReorganizationIsNoticed(int count, PaymentStatus expected)
    {
        var invoices = Enumerable.Range(1, count).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        var listener = new PassListener(new FakeRpc { WalletReceipts = invoices.Select((_, i) => Receipt(i + 1)).ToList() }, invoices);
        await listener.PollAsync(1);

        listener.Endpoints.WalletLostBlockOf.UnionWith(invoices.Select(TxOf));
        listener.Endpoints.DaemonLacks.UnionWith(invoices.Select(TxOf));
        await listener.PollAsync(Checks - 1);
        AssertStatus(PaymentStatus.Settled, invoices);
        Assert.Empty(listener.Sent);
        await listener.PollAsync(1);

        AssertStatus(expected, invoices);
        Assert.Equal(count <= ZanoListener.LossLimit ? count : 1, listener.Sent.Count);
        // The daemon follows the wallet's chain: the anchor is a transfer that is in a block.
        Assert.All(invoices, i => Assert.Equal(count > ZanoListener.LossLimit, Details(i).HeldAt.HasValue));
    }

    // Without confirmations there are none to lose. A payment that had a block and is gone for
    // good is noticed all the same.
    [Theory]
    [InlineData(InvoiceStatus.Settled)]
    [InlineData(InvoiceStatus.New)]
    public async Task WithoutConfirmationsOnlyALossCounts(InvoiceStatus status)
    {
        var (listener, invoice) = Settled(0, status);
        SetDetail(invoice, "blockHeight", 0);
        listener.Endpoints.DaemonHeights[Tx(1)] = 0;
        listener.Endpoints.WalletReceipts[0].Height = 0;
        await listener.PollAsync(10);

        // In a block, and that block replaced.
        listener.Endpoints.WalletReceipts[0].Height = WalletHeight - 1;
        listener.Endpoints.DaemonHeights.Clear();
        await listener.PollAsync(3);
        Assert.Equal(WalletHeight - 1, Details(invoice).BlockHeight);
        ReplaceBlocks(listener);
        await listener.PollAsync(10);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Sent);

        // Out of the pool for two checks, and back.
        listener.Endpoints.DaemonLacks.Add(Tx(1));
        await listener.PollAsync(2);
        Assert.Equal(2, Details(invoice).MissingPollCount);
        listener.Endpoints.DaemonLacks.Clear();
        await listener.PollAsync(1);
        Assert.Equal((0, WalletHeight - 1), (Details(invoice).MissingPollCount, Details(invoice).BlockHeight));

        listener.Endpoints.DaemonLacks.Add(Tx(1));
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, invoice);
        Assert.Single(listener.Sent);
    }

    // It was reported as lost and is back in the pool, which is enough without confirmations.
    // The wallet can list it at once or later. The store is told where the payment is now. The
    // block it had stays on record, or the wallet's waiting row would hide the next loss.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APaymentThatIsBackInThePoolCanBeLostAgain(bool walletListsItAtOnce)
    {
        var (listener, invoice) = Settled(0);
        var row = listener.Endpoints.WalletReceipts[0];
        ReplaceBlocks(listener);
        listener.Endpoints.DaemonLacks.Add(Tx(1));
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, invoice);

        listener.Endpoints.DaemonLacks.Clear();
        listener.Endpoints.DaemonKnows.Add(Tx(1));
        if (!walletListsItAtOnce)
        {
            listener.Endpoints.WalletReceipts.Clear();
        }
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Contains("reappeared in the mempool", ZanoStaggeredLossTests.Body((ZanoPaymentReconciliationNotification)listener.Sent[1].Notification));
        Assert.Equal((row.Height, 0L), (Details(invoice).BlockHeight, Details(invoice).ConfirmationCount));

        listener.Endpoints.WalletReceipts.Clear();
        listener.Endpoints.WalletReceipts.Add(row);
        listener.Endpoints.DaemonLacks.Add(Tx(1));
        await listener.PollAsync(Checks);
        AssertStatus(PaymentStatus.Unaccounted, invoice);
        Assert.Equal(3, listener.Sent.Count);
    }

    // It settled without confirmations and never had a block. The wallet lists it while it is
    // in the pool of its node. That is enough, whatever the daemon says.
    [Fact]
    public async Task APaymentInThePoolOfTheWalletIsNotLost()
    {
        var (listener, invoice) = Settled(0);
        SetDetail(invoice, "blockHeight", 0);
        listener.Endpoints.WalletReceipts[0].Height = 0;
        listener.Endpoints.DaemonLacks.Add(Tx(1));

        await listener.PollAsync(10);

        AssertStatus(PaymentStatus.Settled, invoice);
        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Sent);
    }

    // Until then no payment is recorded, and a recorded one stays as it is.
    [Theory]
    [InlineData(null)]
    [InlineData(PaymentStatus.Processing)]
    [InlineData(PaymentStatus.Settled)]
    public async Task WalletAndDaemonHaveToAgreeOnTheBlock(PaymentStatus? recorded)
    {
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)] }, [Invoice(1, InvoiceStatus.New, recorded)]);
        listener.Endpoints.DaemonHeights[Tx(1)] = AnchorHeight - 10;
        await listener.PollAsync(3);
        Assert.Empty(listener.Recorded);
        Assert.Empty(listener.Updated);

        listener.Endpoints.DaemonHeights.Clear();
        await listener.PollAsync(1);

        Assert.Equal(recorded is null ? (1, 0) : (0, 1), (listener.Recorded.Count, listener.Updated.Count));
    }

    // A payment with exactly the required confirmations.
    private static (PassListener Listener, InvoiceEntity Invoice) Settled(int required, InvoiceStatus status = InvoiceStatus.Settled)
    {
        var block = WalletHeight - Math.Max(1, required);
        var invoice = Invoice(1, status, PaymentStatus.Settled);
        // The prompt is a copy.
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        var prompt = invoice.GetPaymentPrompt(method)!;
        prompt.Details["invoiceSettledConfirmationThreshold"] = required;
        invoice.SetPaymentPrompt(method, prompt);
        SetDetail(invoice, "blockHeight", block);
        SetDetail(invoice, "walletHeight", block);
        SetDetail(invoice, "walletFinal", WalletHeight >= block + ZanoWalletLedger.SafeDepth);
        SetDetail(invoice, "confirmationCount", required);
        SetDetail(invoice, "invoiceSettledConfirmationThreshold", required);
        return (new PassListener(new FakeRpc { WalletReceipts = [Receipt(1, height: block)] }, [invoice]), invoice);
    }

    // Both sides follow a chain with another block at that height. The transaction is back in
    // the pool.
    private static void ReplaceBlocks(PassListener listener)
    {
        listener.Endpoints.WalletLostBlockOf.Add(Tx(1));
        listener.Endpoints.DaemonHeights[Tx(1)] = 0;
    }

    private static long MineAgain(PassListener listener, int confirmations)
    {
        var block = listener.Endpoints.DaemonSize;
        listener.Endpoints.DaemonSize += confirmations;
        listener.Endpoints.DaemonHeights.Remove(Tx(1));
        listener.Endpoints.WalletLostBlockOf.Remove(Tx(1));
        listener.Endpoints.WalletReceipts[0].Height = block;
        return block;
    }

    private static Plugins.Zano.Payments.ZanoPaymentData Details(PaymentEntity payment) => ZanoPassFixture.Details(payment.InvoiceEntity);
    private static Plugins.Zano.Payments.ZanoPaymentData Details(InvoiceEntity invoice) => ZanoPassFixture.Details(invoice);
}