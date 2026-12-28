using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// One transaction can pay about 30 invoices. A slow daemon needs seconds for an answer, and there
// are about 20 of them per step of a poll, so it is asked once and not for each invoice.
public class ZanoSharedTransactionTests
{
    private const int Invoices = 30;

    [Theory]
    [InlineData(InvoiceStatus.New, null)]
    [InlineData(InvoiceStatus.Expired, null)]
    [InlineData(InvoiceStatus.New, PaymentStatus.Processing)]
    [InlineData(InvoiceStatus.Settled, PaymentStatus.Settled)]
    [InlineData(InvoiceStatus.Settled, PaymentStatus.Unaccounted)]
    public async Task TheDaemonIsAskedOncePerPoll(InvoiceStatus status, PaymentStatus? payment)
    {
        var listener = Listener(status, payment);

        await listener.PollAsync(1);

        AssertAskedOnce(listener);
        Assert.Equal(payment is null ? Invoices : 0, listener.Recorded.Count);
    }

    // Without an answer the others would fail as well.
    [Fact]
    public async Task ADaemonThatFailsIsAskedOnce()
    {
        var listener = Listener(InvoiceStatus.New, null);
        listener.Endpoints.DaemonFailsOn.Add(Tx(1));

        await listener.PollAsync(1);

        Assert.Equal(1, listener.Endpoints.DaemonLookups[Tx(1)]);
        Assert.Empty(listener.Recorded);
        listener.Endpoints.DaemonFailsOn.Clear();
        await listener.PollAsync(1);
        Assert.Equal(Invoices, listener.Recorded.Count);
    }

    [Fact]
    public async Task AnAnswerAboutAnotherTransactionProvesNothing()
    {
        // Still in the pool, where no block can tell the difference.
        var listener = Listener(InvoiceStatus.New, null, height: 0);
        listener.Endpoints.DaemonConfuses.Add(Tx(1));

        await listener.PollAsync(1);

        Assert.Empty(listener.Recorded);
        listener.Endpoints.DaemonConfuses.Clear();
        await listener.PollAsync(1);
        Assert.Equal(Invoices, listener.Recorded.Count);
    }

    // Gone from the daemon and the wallet, or only from its block.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALostTransactionIsAskedForOnce(bool gone)
    {
        var listener = Listener(InvoiceStatus.Settled, PaymentStatus.Settled);
        await listener.PollAsync(1);
        listener.Endpoints.WalletLostBlockOf.Add(Tx(1));
        listener.Endpoints.DaemonHeights[Tx(1)] = 0;
        if (gone)
        {
            listener.Endpoints.DaemonLacks.Add(Tx(1));
        }
        listener.Endpoints.DaemonLookups.Clear();
        listener.Endpoints.Calls.Clear();

        await listener.PollAsync(5);

        Assert.Equal(5, listener.Endpoints.DaemonLookups[Tx(1)]);
        // The block it was in, and whether the wallet has read that far.
        Assert.Equal((5, 5), (listener.Endpoints.Calls["get_blocks_details"], listener.Endpoints.Calls["get_wallet_info"]));
        AssertStatus(gone ? PaymentStatus.Unaccounted : PaymentStatus.Processing, listener.Scanned);
    }

    // It is one loss, although 30 payments are gone with it. The limit is there for a faulty node,
    // and the payer decides how many invoices a transaction pays.
    [Fact]
    public async Task ALostTransactionCountsOnce()
    {
        var listener = Listener(InvoiceStatus.Settled, PaymentStatus.Settled);
        var shared = listener.Scanned;
        var others = Enumerable.Range(101, ZanoListener.LossLimit).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)).ToArray();
        listener.Scanned = [.. shared, .. others];
        listener.Endpoints.WalletReceipts.AddRange(others.Select((_, i) => Receipt(101 + i)));
        await listener.PollAsync(1);

        await LoseAsync(Tx(1));
        AssertStatus(PaymentStatus.Unaccounted, shared);
        await LoseAsync([.. others[1..].Select(TxOf)]);
        AssertStatus(PaymentStatus.Unaccounted, others[1..]);

        // The fourth within the hour.
        await LoseAsync(TxOf(others[0]));
        AssertStatus(PaymentStatus.Settled, others[0]);
        Assert.NotNull(Details(others[0]).HeldAt);

        async Task LoseAsync(params string[] transactions)
        {
            listener.Endpoints.WalletLostBlockOf.UnionWith(transactions);
            listener.Endpoints.DaemonLacks.UnionWith(transactions);
            // An answer that a transaction exists is kept for 5 minutes.
            await listener.PollAsync(28);
        }
    }

    [Fact]
    public async Task ItsPaymentsNeedNotHaveMissedTheSameChecks()
    {
        var listener = Listener(InvoiceStatus.Settled, PaymentStatus.Settled);
        listener.Endpoints.WalletReceipts.Clear();
        foreach (var invoice in listener.Scanned)
        {
            SetDetail(invoice, "missingPollCount", invoice == listener.Scanned[0] ? 4 : 3);
        }

        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, listener.Scanned[0]);
        AssertStatus(PaymentStatus.Settled, listener.Scanned[1..]);
        await listener.PollAsync(1);
        AssertStatus(PaymentStatus.Unaccounted, listener.Scanned);
    }

    // The other 30 payments are not checked again before the loss is marked: the daemon has not
    // reached their block. They could be lost as well, but that would be one more transaction.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATransactionThatCouldBeLostCountsOnce(bool withOneOfItsPayments)
    {
        var listener = Listener(InvoiceStatus.Settled, PaymentStatus.Settled);
        foreach (var invoice in listener.Scanned)
        {
            SetDetail(invoice, "blockHeight", WalletHeight - 1);
        }
        listener.Endpoints.WalletReceipts.Clear();
        listener.Endpoints.DaemonSize = WalletHeight - 1;
        // One check short of being marked.
        var lost = Enumerable.Range(101, ZanoListener.LossLimit).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled, missingPolls: 4)).ToArray();
        if (withOneOfItsPayments)
        {
            // Then the transaction is lost anyway, and the other 30 make no difference.
            SetDetail(lost[0], "transactionId", Tx(1));
        }
        else
        {
            lost = lost[1..];
        }
        listener.Scanned = [.. listener.Scanned, .. lost];

        await listener.PollAsync(1);

        AssertStatus(PaymentStatus.Unaccounted, lost);
    }

    // The check of the chain asks for the wallet's newest transfer that is 10 blocks deep.
    [Fact]
    public async Task TheAnswerOfTheChainCheckIsUsedToo()
    {
        var listener = Listener(InvoiceStatus.New, null, height: AnchorHeight + 1);

        await listener.PollAsync(1);

        AssertAskedOnce(listener);
        Assert.False(listener.Endpoints.DaemonLookups.ContainsKey(AnchorTx));
        Assert.Equal(Invoices, listener.Recorded.Count);
    }

    // As many blocks are counted as the invoice with the highest number needs, in requests of
    // 32. More than four requests take several polls, which is no reason for the others to wait.
    [Theory]
    [InlineData(1, 14, 1, 2)]
    [InlineData(14, 1, 1, 2)]
    [InlineData(1, 60, 2, 2)]
    [InlineData(200, 1, 4, 1)]
    [InlineData(1, 200, 4, 1)]
    public async Task EachInvoiceKeepsItsOwnNumberOfConfirmations(int first, int second, int requests, int recorded)
    {
        var listener = Listener(InvoiceStatus.New, null, invoices: 2, height: 500);
        Require(listener.Scanned[0], first);
        Require(listener.Scanned[1], second);

        await listener.PollAsync(1);

        Assert.Equal(1, listener.Endpoints.DaemonLookups[Tx(1)]);
        Assert.Equal(requests, listener.Endpoints.Calls["get_blocks_details"]);
        Assert.Equal(recorded, listener.Recorded.Count);
        Assert.All(listener.Recorded, p => Assert.Equal(PaymentStatus.Settled, p.Status));
    }

    [Fact]
    public async Task AnInvoiceThatNeedsMoreConfirmationsWaitsForThem()
    {
        var listener = Listener(InvoiceStatus.New, null, invoices: 2, height: WalletHeight - 12);
        Require(listener.Scanned[1], 13);

        await listener.PollAsync(1);

        Assert.Equal([PaymentStatus.Settled, PaymentStatus.Processing], listener.Recorded.OrderBy(p => p.Id).Select(p => p.Status));
    }

    // Two answers per poll are enough for the 30 invoices and for the customer behind them.
    [Fact]
    public async Task ASlowDaemonDoesNotKeepTheNextCustomerWaiting()
    {
        var listener = Listener(InvoiceStatus.New, null);
        listener.Scanned = [.. listener.Scanned, Invoice(99, InvoiceStatus.New, null)];
        listener.Endpoints.WalletReceipts.Add(Receipt(99));
        listener.Endpoints.DaemonAnswersPerPass = 2;

        await listener.PollAsync(1);

        Assert.Equal(Invoices + 1, listener.Recorded.Count);
    }

    // The search for lost payments has its own time.
    [Fact]
    public async Task AQuestionThatRanOutOfTimeIsNoAnswer()
    {
        var listener = Listener(InvoiceStatus.Settled, PaymentStatus.Settled, invoices: 1);
        await listener.PollAsync(1);
        listener.Endpoints.WalletLostBlockOf.Add(Tx(1));
        listener.Endpoints.DaemonLacks.Add(Tx(1));
        listener.Endpoints.DaemonHangsOnceOn.Add(Tx(1));
        // Longer than an answer is kept across polls.
        listener.ClockOffset += TimeSpan.FromMinutes(10);

        await listener.PollAsync(1);

        Assert.Equal(1, Details(listener.Scanned[0]).MissingPollCount);
    }

    private static void AssertAskedOnce(PassListener listener)
    {
        Assert.Equal(1, listener.Endpoints.DaemonLookups[Tx(1)]);
        Assert.Equal(1, listener.Endpoints.Calls["get_blocks_details"]);
    }

    private static void Require(InvoiceEntity invoice, int confirmations)
    {
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        var prompt = invoice.GetPaymentPrompt(method)!;
        prompt.Details["invoiceSettledConfirmationThreshold"] = confirmations;
        invoice.SetPaymentPrompt(method, prompt);
    }

    // Tx(1) pays all of them.
    private static PassListener Listener(InvoiceStatus status, PaymentStatus? payment, int invoices = Invoices, long height = AnchorHeight)
    {
        var paid = Enumerable.Range(1, invoices).Select(n => Invoice(n, status, payment)).ToArray();
        foreach (var invoice in paid.Where(_ => payment != null))
        {
            SetDetail(invoice, "transactionId", Tx(1));
            invoice.Payment().Id = $"{Tx(1)}#{Details(invoice).PaymentId}";
        }
        var transaction = new ZanoTransfer
        {
            TxHash = Tx(1),
            Height = height,
            SubtransfersByPid = Enumerable.Range(1, invoices).Select(n => Receipt(n).SubtransfersByPid.Single()).ToList()
        };
        return new PassListener(new FakeRpc { WalletReceipts = [transaction] }, paid);
    }
}