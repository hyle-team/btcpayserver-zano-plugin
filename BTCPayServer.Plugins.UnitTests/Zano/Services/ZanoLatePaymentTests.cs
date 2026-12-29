using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// Payments to invoices the listener no longer scans: found by address, as core does for
// Bitcoin, without a query per poll for transfers that belong to no invoice.
public class ZanoLatePaymentTests
{
    [Theory]
    [InlineData(InvoiceStatus.Expired)]
    [InlineData(InvoiceStatus.Invalid)]
    [InlineData(InvoiceStatus.Settled)]
    public async Task APaymentAfterTheMonitoringDateIsRecordedOnce(InvoiceStatus status)
    {
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)] }, []);
        listener.Database.Add(OldInvoice(1, status));

        for (var pass = 0; pass < 4; pass++)
        {
            await listener.RunAsync();
        }

        var payment = Assert.Single(listener.Recorded);
        Assert.Equal(($"{Tx(1)}#{Pid(1)}", "invoice-1", 1m), (payment.Id, payment.InvoiceDataId, payment.Amount));
        Assert.Equal(PaymentStatus.Settled, payment.Status);
        // One lookup to find it, one that sees it recorded, then nothing.
        Assert.Equal((2, 1), (listener.RecordedQueries, listener.AddressQueries));
    }

    // Core's address lookup has no archived filter either.
    [Fact]
    public async Task APaymentToAnArchivedInvoiceIsRecorded()
    {
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)] }, []);
        var invoice = OldInvoice(1);
        invoice.Archived = true;
        listener.Database.Add(invoice);

        await listener.RunAsync();

        Assert.Single(listener.Recorded);
    }

    // Settled invoices paid a second time: the new payment is recorded, the old one kept.
    [Fact]
    public async Task ASecondPaymentToASettledInvoiceIsRecordedBesideTheFirst()
    {
        var second = Receipt(1);
        second.TxHash = Tx(2);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1), second] }, []);
        var invoice = Invoice(1, InvoiceStatus.Settled, PaymentStatus.Settled);
        listener.Database.Add(invoice);

        await listener.RunAsync();
        await listener.RunAsync();

        Assert.Equal($"{Tx(2)}#{Pid(1)}", Assert.Single(listener.Recorded).Id);
        Assert.Empty(listener.Updated);
    }

    // BTCPay stopped after it had saved the payment and before it looked at the invoice. The
    // payment is worth 1 ZANO.
    [Theory]
    [InlineData(InvoiceStatus.Expired, InvoiceExceptionStatus.None, 1, true)]
    [InlineData(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidPartial, 1, true)]
    [InlineData(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidLate, 1, false)]
    [InlineData(InvoiceStatus.Expired, InvoiceExceptionStatus.None, 2, true)]
    [InlineData(InvoiceStatus.Expired, InvoiceExceptionStatus.PaidPartial, 2, false)]
    [InlineData(InvoiceStatus.Invalid, InvoiceExceptionStatus.None, 1, false)]
    [InlineData(InvoiceStatus.Settled, InvoiceExceptionStatus.None, 1, false)]
    public async Task AnExpiredInvoiceCatchesUpWithItsSavedPayment(InvoiceStatus status, InvoiceExceptionStatus exception, int price, bool needsUpdate)
    {
        var invoice = Invoice(1, status, PaymentStatus.Settled);
        (invoice.ExceptionStatus, invoice.Price) = (exception, price);
        invoice.UpdateTotals();
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1)] }, [invoice]);
        var updates = new List<string>();
        using var subscription = listener.Events.Subscribe<InvoiceNeedUpdateEvent>(e => updates.Add(e.InvoiceId));

        await listener.PollAsync(1);

        Assert.Equal(needsUpdate ? [invoice.Id] : [], updates);
        Assert.Empty(listener.Updated);
        Assert.Empty(listener.Recorded);
    }

    [Fact]
    public async Task AnUnknownTransferIsLookedUpOnceNotOnEveryPoll()
    {
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1), Receipt(2)] };
        var listener = new PassListener(rpc, []);

        for (var pass = 0; pass < 20; pass++)
        {
            await listener.RunAsync();
        }
        Assert.Equal((1, 1, 2), (listener.RecordedQueries, listener.AddressQueries, rpc.Calls["make_integrated_address"]));
        Assert.Equal(20, rpc.Calls["get_recent_txs_and_info2"]);
        Assert.False(rpc.Calls.ContainsKey("get_tx_details"));

        // A new transfer costs one more lookup, and only for itself.
        rpc.WalletReceipts.Insert(0, Receipt(3));
        await listener.RunAsync();
        await listener.RunAsync();
        Assert.Equal((2, 2, 3), (listener.RecordedQueries, listener.AddressQueries, rpc.Calls["make_integrated_address"]));
    }

    // The first pass after an upgrade or restart sees the whole history window. Recorded
    // payments cost one query together and are not touched.
    [Fact]
    public async Task RecordedHistoryIsRecognisedInOneQuery()
    {
        var rpc = new FakeRpc { WalletReceipts = Enumerable.Range(1, 300).Select(n => Receipt(n)).ToList() };
        var listener = new PassListener(rpc, []);
        listener.Database.AddRange(Enumerable.Range(1, 300).Select(n => Invoice(n, InvoiceStatus.Settled, PaymentStatus.Settled)));

        await listener.RunAsync();
        await listener.RunAsync();

        Assert.Equal((1, 0), (listener.RecordedQueries, listener.AddressQueries));
        Assert.False(rpc.Calls.ContainsKey("make_integrated_address"));
        Assert.Empty(listener.Recorded);
        Assert.Empty(listener.Updated);
    }

    // Old payments nobody recorded are taken in small groups, each exactly once.
    [Fact]
    public async Task AnUpgradeBacklogIsRecordedInBoundedStepsWithoutDuplicates()
    {
        const int Count = 25;
        var listener = new PassListener(new FakeRpc { WalletReceipts = Enumerable.Range(1, Count).Select(n => Receipt(n)).ToList() }, []);
        listener.Database.AddRange(Enumerable.Range(1, Count).Select(n => OldInvoice(n)));

        await listener.RunAsync();
        Assert.Equal(ZanoListener.MaxLateInvoicesPerPass, listener.Recorded.Count);
        for (var pass = 0; pass < 5; pass++)
        {
            await listener.RunAsync();
        }

        Assert.Equal(Count, listener.Recorded.Count);
        Assert.Equal(Count, listener.Recorded.Select(p => p.Id).Distinct().Count());
        var queries = (listener.RecordedQueries, listener.AddressQueries);
        await listener.RunAsync();
        Assert.Equal(queries, (listener.RecordedQueries, listener.AddressQueries));
    }

    [Fact]
    public async Task APaymentInAnotherAssetIsNotRecordedAndNotLookedUpAgain()
    {
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1, OtherAsset)] }, []);
        listener.Database.Add(OldInvoice(1));

        for (var pass = 0; pass < 5; pass++)
        {
            await listener.RunAsync();
        }

        Assert.Empty(listener.Recorded);
        Assert.Equal((1, 1), (listener.RecordedQueries, listener.AddressQueries));
    }

    // The daemon proof applies: no placement, no payment, and the receipt is not given up.
    [Fact]
    public async Task ALatePaymentWaitsUntilTheDaemonProvesIt()
    {
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1)] };
        rpc.DaemonLacks.Add(Tx(1));
        var listener = new PassListener(rpc, []);
        listener.Database.Add(OldInvoice(1));

        await listener.RunAsync();
        await listener.RunAsync();
        Assert.Empty(listener.Recorded);

        rpc.DaemonLacks.Clear();
        await listener.RunAsync();
        Assert.Single(listener.Recorded);
    }

    // Ten receipts the daemon cannot prove must not keep the others from their turn. A pass
    // takes ten, from both ends.
    [Fact]
    public async Task UnprovableReceiptsDoNotStarveTheRest()
    {
        var rpc = new FakeRpc { WalletReceipts = Enumerable.Range(1, 15).Select(n => Receipt(n)).ToList() };
        rpc.DaemonLacks.UnionWith(Enumerable.Range(1, 5).Concat(Enumerable.Range(11, 5)).Select(Tx));
        var listener = new PassListener(rpc, []);
        listener.Database.AddRange(Enumerable.Range(1, 15).Select(n => OldInvoice(n)));

        await listener.RunAsync();
        Assert.Empty(listener.Recorded);
        await listener.RunAsync();
        Assert.Equal(5, listener.Recorded.Count);

        rpc.DaemonLacks.Clear();
        for (var pass = 0; pass < 4; pass++)
        {
            await listener.RunAsync();
        }
        Assert.Equal(15, listener.Recorded.Select(p => p.Id).Distinct().Count());
        Assert.Equal(15, listener.Recorded.Count);
    }

    // 25 of them, and ten per pass. A second try can come before the last first one.
    [Fact]
    public async Task ReceiptsThatCannotBeProvenTakeTurns()
    {
        var receipts = Enumerable.Range(1, 25).ToArray();
        var rpc = new FakeRpc { WalletReceipts = receipts.Select(n => Receipt(n)).ToList() };
        rpc.DaemonLacks.UnionWith(receipts.Select(Tx));
        var listener = new PassListener(rpc, []);
        listener.Database.AddRange(receipts.Select(n => OldInvoice(n)));

        await listener.PollAsync(10);

        Assert.All(receipts, n => Assert.InRange(rpc.DaemonLookups[Tx(n)], 3, 5));
    }

    // More transfers arrive than a pass looks up (100, or 10 invoices), for as long as it takes.
    // An older payment has to be found all the same, also when its first try failed.
    [Theory]
    [InlineData(150, false, false)]
    [InlineData(150, false, true)]
    [InlineData(20, true, false)]
    [InlineData(20, true, true)]
    public async Task NewTransfersDoNotKeepAnOlderPaymentWaiting(int perPoll, bool toInvoices, bool firstTryFails)
    {
        var rpc = new FakeRpc();
        var listener = new PassListener(rpc, []);
        listener.Database.Add(OldInvoice(1));
        Arrive(2, 20);
        rpc.WalletReceipts.Insert(0, Receipt(1));
        if (firstTryFails)
        {
            rpc.DaemonLacks.Add(Tx(1));
        }

        for (var poll = 1; poll <= 12 && listener.Recorded.All(p => p.InvoiceDataId != "invoice-1"); poll++)
        {
            Arrive(poll * 1000, perPoll);
            await listener.PollAsync(1);
            if (rpc.DaemonLookups.ContainsKey(Tx(1)))
            {
                rpc.DaemonLacks.Clear();
            }
        }

        Assert.Contains(listener.Recorded, p => p.InvoiceDataId == "invoice-1");

        void Arrive(int first, int count)
        {
            rpc.WalletReceipts.InsertRange(0, Enumerable.Range(first, count).Select(n => Receipt(n)));
            if (toInvoices)
            {
                listener.Database.AddRange(Enumerable.Range(first, count).Select(n => OldInvoice(n)));
            }
        }
    }

    // With no invoice to scan, only a page that holds something new leads to the next one.
    [Fact]
    public async Task AnIdleWalletIsReadOnePageAtATime()
    {
        var rpc = new FakeRpc { WalletReceipts = Enumerable.Range(1, 450).Select(n => Receipt(n)).ToList() };
        var listener = new PassListener(rpc, []);

        // 100 lookups per pass: five full reads of three pages work off the backlog.
        for (var pass = 0; pass < 5; pass++)
        {
            await listener.RunAsync();
        }
        Assert.Equal(450, rpc.Calls["make_integrated_address"]);
        Assert.Equal(15, rpc.Calls["get_recent_txs_and_info2"]);

        // The last full read left nothing waiting, so one page is enough from here on.
        await listener.RunAsync();
        var pages = rpc.Calls["get_recent_txs_and_info2"];
        await listener.RunAsync();
        Assert.Equal(pages + 1, rpc.Calls["get_recent_txs_and_info2"]);
    }

    [Theory]
    [InlineData("{\"error\":{\"code\":-1,\"message\":\"busy\"}}", true)]
    [InlineData("{\"result\":{}}", true)]
    [InlineData("{\"error\":{\"code\":-5,\"message\":\"invalid payment id given\"}}", false)]
    public async Task AWalletErrorIsRetriedUnlessThePaymentIdIsImpossible(string error, bool retried)
    {
        var rpc = new FakeRpc { WalletReceipts = [Receipt(1)], AddressError = error };
        var listener = new PassListener(rpc, []);
        listener.Database.Add(OldInvoice(1));

        await listener.RunAsync();
        rpc.AddressError = null;
        await listener.RunAsync();

        Assert.Equal(retried ? 1 : 0, listener.Recorded.Count);
    }

    // A failing lookup must not stop detection for open invoices, and is tried again.
    [Fact]
    public async Task AFailedLookupLeavesOpenInvoicesWorking()
    {
        var logger = new CapturingLogger();
        var open = Invoice(1, InvoiceStatus.New, null);
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1), Receipt(2)] }, [open], logger) { FailQueries = 1 };
        listener.Database.Add(OldInvoice(2));

        await listener.RunAsync();
        Assert.Equal("invoice-1", Assert.Single(listener.Recorded).InvoiceDataId);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Error);

        listener.Scanned = [];
        await listener.RunAsync();
        Assert.Equal(["invoice-1", "invoice-2"], listener.Recorded.Select(p => p.InvoiceDataId));
    }

    // A receipt at an address the scanned invoice had earlier: one entry, one payment each.
    [Fact]
    public async Task AReceiptAtAnEarlierAddressJoinsTheScannedInvoice()
    {
        var invoice = Invoice(1, InvoiceStatus.New, PaymentStatus.Processing);
        var earlier = OldInvoice(2, InvoiceStatus.New);
        earlier.Id = invoice.Id;
        var listener = new PassListener(new FakeRpc { WalletReceipts = [Receipt(1), Receipt(2)] }, [invoice]);
        listener.Database.Add(earlier);

        await listener.RunAsync();

        Assert.Equal($"{Tx(2)}#{Pid(2)}", Assert.Single(listener.Recorded).Id);
        Assert.Single(listener.Updated);
    }

    // A recorded late payment gets the same drop detection as any settled payment.
    [Theory]
    [InlineData(InvoiceStatus.Expired)]
    [InlineData(InvoiceStatus.Invalid)]
    public async Task ALostLatePaymentIsMarkedAndTheStoreIsTold(InvoiceStatus status)
    {
        var invoice = LostPayments(1, status).Single();
        var listener = new PassListener(new FakeRpc(), [invoice]);

        await listener.RunAsync();

        Assert.Equal(PaymentStatus.Unaccounted, invoice.Payment().Status);
        Assert.Equal(status, invoice.Status);
        var alert = Assert.IsType<ZanoPaymentReconciliationNotification>(Assert.Single(listener.Sent).Notification);
        Assert.Equal((ZanoPaymentReconciliationNotification.Kind.PaymentLost, status.ToString()), (alert.EventKind, alert.InvoiceStatus));
    }

    [Theory]
    [InlineData(InvoiceStatus.Expired)]
    [InlineData(InvoiceStatus.Settled)]
    public async Task AClosedInvoicesPaymentThatLosesItsConfirmationsIsReported(InvoiceStatus status)
    {
        var invoice = Invoice(1, status, PaymentStatus.Settled);
        var listener = new PassListener(new FakeRpc(), []);
        var updates = new List<(PaymentEntity Payment, InvoiceEntity invoice)>();

        await listener.HandlePaymentData("ZANO", 1_000_000_000_000m, Pid(1), Tx(1), 0, 0, 0,
            ZanoAssets.NativeAssetId, invoice, new ZanoWalletCheck(null, new ZanoWalletMemory(), false), updates, TestContext.Current.CancellationToken);

        Assert.Equal(PaymentStatus.Processing, Assert.Single(updates).Payment.Status);
        Assert.Contains("ConfirmationsRegressed", updates[0].Payment.Details.ToString());
    }

    [Fact]
    public void ReceiptsWithoutAPaymentIdOrIncomeAreIgnored()
    {
        var receipts = new ZanoUnmatchedReceipts();
        var outgoing = Receipt(1);
        outgoing.SubtransfersByPid[0].Subtransfers[0].IsIncome = false;
        var anonymous = Receipt(2);
        anonymous.SubtransfersByPid[0].PaymentId = "";

        Assert.Empty(receipts.Pending([outgoing, anonymous, new ZanoTransfer { TxHash = Tx(3) }], new HashSet<string>()));
        Assert.False(receipts.HasNew(outgoing));
        Assert.True(receipts.HasNew(Receipt(4)));
    }
}