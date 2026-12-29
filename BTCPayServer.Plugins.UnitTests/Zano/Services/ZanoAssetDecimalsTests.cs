using System.Collections.Concurrent;
using System.Net;

using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using Xunit;

using StoreData = BTCPayServer.Data.StoreData;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// The node and the wallet are simulated, with the answers that a real node gives.
public class ZanoAssetDecimalsTests
{
    private const string Code = "ZANOUSDX";
    private static readonly string AssetId = new('a', 64);
    private static readonly string OtherAssetId = new('b', 64);

    // For an ID that it does not have, the node sends an empty descriptor along.
    private const string NotFound = """{"result":{"asset_descriptor":{"current_supply":0,"decimal_point":0,"full_name":"","ticker":""},"status":"NOT_FOUND"}}""";
    private static string Found(int decimals) => $$$"""{"result":{"asset_descriptor":{"decimal_point":{{{decimals}}},"ticker":"USDX"},"status":"OK"}}""";

    [Theory]
    [InlineData(4, 4, ZanoAssetState.Confirmed)]
    [InlineData(2, 4, ZanoAssetState.WrongDecimals)]
    [InlineData(4, 0, ZanoAssetState.WrongDecimals)]
    [InlineData(0, 0, ZanoAssetState.Confirmed)]
    public async Task TheChainDecidesWhetherTheNumberIsRight(int listed, int onChain, ZanoAssetState expected)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(onChain) } };
        var rpc = Rpc(node, listed);

        await rpc.UpdateSummary(Code);

        Assert.Equal(expected, StateOf(rpc));
        Assert.Equal(onChain, rpc.Assets.DecimalsOf(AssetId));
    }

    [Fact]
    public async Task AnUnknownIdIsNotConfirmedByTheZeroInItsEmptyDescriptor()
    {
        using var node = new FakeNode { Assets = { [AssetId] = NotFound } };
        var rpc = Rpc(node, listed: 0);

        await rpc.UpdateSummary(Code);

        Assert.Equal(ZanoAssetState.NotFound, StateOf(rpc));
        Assert.Null(rpc.Assets.DecimalsOf(AssetId));
    }

    [Theory]
    [InlineData("""{"error":{"code":-32601,"message":"Method not found"}}""")]
    [InlineData("""{"result":null}""")]
    [InlineData("""{"result":{"status":"BUSY"}}""")]
    [InlineData("""{"result":{"status":"OK"}}""")]
    [InlineData("""{"result":{"status":"OK","asset_descriptor":{}}}""")]
    [InlineData("no JSON")]
    [InlineData(null)]
    public async Task NoAnswerIsNotAWrongAnswer(string? reply)
    {
        using var node = new FakeNode { Assets = { [AssetId] = reply } };
        var rpc = Rpc(node, listed: 4);

        await rpc.UpdateSummary(Code);
        Assert.Equal(ZanoAssetState.Unchecked, StateOf(rpc));
        Assert.Equal(1, node.Asked(AssetId));

        node.Assets[AssetId] = Found(4);
        Clock(rpc).Now += TimeSpan.FromMinutes(1);
        await rpc.UpdateSummary(Code);
        Assert.Equal(ZanoAssetState.Confirmed, StateOf(rpc));
    }

    [Fact]
    public async Task AnAssetIsAskedForOnceAMinuteUntilItIsKnownAndThenNeverAgain()
    {
        using var node = new FakeNode { Assets = { [AssetId] = NotFound } };
        var rpc = Rpc(node, listed: 4);

        // The status is updated every ten seconds as long as the wallet is away.
        for (var i = 0; i < 12; i++)
        {
            await rpc.UpdateSummary(Code);
            Clock(rpc).Now += TimeSpan.FromSeconds(10);
        }
        Assert.Equal(2, node.Asked(AssetId));
        Assert.Equal(ZanoAssetState.NotFound, StateOf(rpc));

        // Its registration is in a block now.
        node.Assets[AssetId] = Found(4);
        for (var i = 0; i < 100; i++)
        {
            await rpc.UpdateSummary(Code);
            Clock(rpc).Now += TimeSpan.FromMinutes(1);
        }
        Assert.Equal(3, node.Asked(AssetId));
        Assert.Equal(ZanoAssetState.Confirmed, StateOf(rpc));
    }

    [Fact]
    public async Task ANodeThatIsStillSynchronizingIsNotAsked()
    {
        using var node = new FakeNode { NetworkState = 1, Assets = { [AssetId] = NotFound } };
        var rpc = Rpc(node, listed: 4);

        await rpc.UpdateSummary(Code);
        await rpc.AskForAssetAsync(Code, AssetId, TestContext.Current.CancellationToken);

        Assert.Equal(0, node.Asked(AssetId));
        Assert.Equal(ZanoAssetState.Unchecked, StateOf(rpc));
    }

    [Fact]
    public async Task ZanoItselfIsNeverAskedFor()
    {
        using var node = new FakeNode();
        var rpc = Rpc(node, listed: 4);

        await rpc.UpdateSummary("ZANO");

        Assert.Equal(0, node.Calls.GetValueOrDefault("get_asset_info"));
        Assert.Equal(ZanoAssetState.Confirmed, rpc.Assets.StateOf(Zano));
    }

    [Fact]
    public async Task TheAnswerIsThereBeforeThePaymentsAreRead()
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var events = new EventAggregator(new Logs());
        var rpc = Rpc(node, listed: 4, events);
        ZanoAssetState? whenAvailable = null;
        using var subscription = events.Subscribe<ZanoRpcProvider.ZanoDaemonStateChange>(_ => whenAvailable = StateOf(rpc));

        await rpc.UpdateSummary(Code);

        Assert.Equal(ZanoAssetState.Confirmed, whenAvailable);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(2)]
    public async Task AnAnswerStaysWhenTheNodeGoesAway(int listed)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed);
        await rpc.UpdateSummary(Code);
        var before = StateOf(rpc);

        node.IsDown = true;
        Clock(rpc).Now += TimeSpan.FromHours(1);
        await rpc.UpdateSummary(Code);

        Assert.False(rpc.IsAvailable(Code));
        Assert.Equal(before, StateOf(rpc));
    }

    [Fact]
    public async Task AWrongAssetDoesNotMakeTheServerLookUnsynchronized()
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 2);

        await rpc.UpdateSummary("ZANO");
        await rpc.UpdateSummary(Code);

        Assert.Equal(ZanoAssetState.WrongDecimals, StateOf(rpc));
        Assert.True(new ZanoSyncSummaryProvider(rpc).AllAvailable());
    }

    [Theory]
    [InlineData(false, 2, "This asset is switched off on this server, because its number of decimals does not match the Zano chain. A server admin has to correct it.")]
    [InlineData(true, 2, "This asset is switched off on this server, because its number of decimals does not match the Zano chain. A server admin has to correct it.")]
    [InlineData(false, null, "The Zano node has not confirmed this asset yet. Try again in a few minutes.")]
    public async Task ARefusedAssetGetsNoRateAndNoAddress(bool atTheCheckout, int? listed, string reason)
    {
        using var node = new FakeNode { Assets = { [AssetId] = listed is null ? null : Found(4) } };
        var rpc = Rpc(node, listed ?? 4);
        await rpc.UpdateSummary(Code);

        var (context, logs) = await CreatePromptAsync(rpc, NewInvoice(), listed ?? 4, atTheCheckout);

        Assert.Equal(PaymentMethodContext.ContextStatus.Failed, context.Status);
        Assert.Null(context.Prompt.Currency);
        Assert.Null(context.Prompt.Destination);
        Assert.Contains(logs, log => log.Contains(reason));
        Assert.Equal(0, node.Calls.GetValueOrDefault("make_integrated_address"));
    }

    [Fact]
    public async Task AnUnknownAssetIsRefusedAndAKnownOneGetsItsAddress()
    {
        using var node = new FakeNode { Assets = { [AssetId] = NotFound } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var (refused, logs) = await CreatePromptAsync(rpc, NewInvoice(), listed: 4);
        Assert.Equal(PaymentMethodContext.ContextStatus.Failed, refused.Status);
        Assert.Contains(logs, log => log.Contains("the Zano node does not know its asset ID"));

        node.Assets[AssetId] = Found(4);
        Clock(rpc).Now += TimeSpan.FromMinutes(1);
        await rpc.UpdateSummary(Code);
        var (created, _) = await CreatePromptAsync(rpc, NewInvoice(), listed: 4);

        Assert.Equal(PaymentMethodContext.ContextStatus.Created, created.Status);
        Assert.Equal(4, created.Prompt.Divisibility);
        Assert.StartsWith("iZ", created.Prompt.Destination);
    }

    [Fact]
    public async Task AnInvoiceThatIsActivatedAtTheCheckoutCanWaitForTheAnswer()
    {
        using var node = new FakeNode { Assets = { [AssetId] = null } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);

        var (context, _) = await CreatePromptAsync(rpc, NewInvoice(), listed: 4, atTheCheckout: true);

        Assert.Equal(PaymentMethodContext.ContextStatus.WaitingForActivation, context.Status);
        Assert.Equal(Code, context.Prompt.Currency);
    }

    // The list is right, or right again. The invoice keeps what it was made with.
    [Theory]
    [InlineData(4, null)]
    [InlineData(2, "This invoice was made with a wrong number of decimals for the asset. Create a new invoice.")]
    public async Task TheCheckoutLooksAtTheNumberOfTheInvoice(int saved, string? reason)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);

        var (context, logs) = await CreatePromptAsync(rpc, NewInvoice(saved, AssetId), listed: 4);

        Assert.Equal(reason is null ? PaymentMethodContext.ContextStatus.Created : PaymentMethodContext.ContextStatus.Failed, context.Status);
        Assert.Equal(reason is not null, logs.Any(log => log.Contains("Payment method unavailable")));
        Assert.True(reason is null || logs.Any(log => log.Contains(reason)));
    }

    // The ticker belongs to another asset in the list by now. Nobody else asks for the old one.
    [Theory]
    [InlineData(6, true)]
    [InlineData(4, false)]
    public async Task TheCheckoutAsksForTheAssetOfTheInvoice(int saved, bool offered)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4), [OtherAssetId] = Found(6) } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);

        var (context, _) = await CreatePromptAsync(rpc, NewInvoice(saved, OtherAssetId), listed: 4);

        Assert.Equal(offered ? PaymentMethodContext.ContextStatus.Created : PaymentMethodContext.ContextStatus.Failed, context.Status);
        Assert.Equal(1, node.Asked(OtherAssetId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PaymentStatus.Processing)]
    public async Task APaymentInWrongDecimalsIsHeldBackAndTheStoreIsToldOnce(PaymentStatus? recorded)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc);
        var invoice = NewInvoice(2, AssetId, recorded);
        async Task PollAsync(string tx)
        {
            for (var poll = 0; poll < 3; poll++)
            {
                Assert.True(await listener.IsHeldBackAsync(listener.Handler, invoice, AssetId, tx, "pid", 30m, TestContext.Current.CancellationToken));
            }
        }

        await PollAsync("tx");
        const string text = "The payment tx of 0.003 ZANOUSDX does not settle, because this invoice was made with 2 decimals for the asset and the Zano chain says 4. " +
                            "Check in the wallet that can spend whether the payment is confirmed and the amount is right, or ask the server admin to do it. Then mark the invoice as settled or invalid by hand.";
        Assert.Equal(("invoice", text), Assert.Single(listener.InvoiceLog));
        Assert.Contains(text, Assert.Single(listener.Warnings));
        var notification = Assert.Single(listener.Notifications);
        Assert.Equal(("store", "invoice", $"Invoice invoice: {text}"), (notification.StoreId, notification.InvoiceId, notification.Text));

        // After a restart, only a payment that the log of the invoice does not have yet is news.
        listener = new TestListener(rpc) { InvoiceLog = [("invoice", null!), .. listener.InvoiceLog] };
        await PollAsync("tx");
        Assert.Empty(listener.Warnings);
        Assert.Empty(listener.Notifications);
        await PollAsync("next");
        Assert.Contains("The payment next of", Assert.Single(listener.Notifications).Text);
        Assert.Equal(3, listener.InvoiceLog.Count);
    }

    // The other payments of the poll go on, and this one stays in the scan until the store knows it.
    [Theory]
    [InlineData(2, 0)]
    [InlineData(0, 2)]
    public async Task AStoreThatCannotBeToldIsToldWithALaterPoll(int failReading, int failTelling)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc) { FailReading = failReading, FailTelling = failTelling };
        var invoice = NewInvoice(2, AssetId, PaymentStatus.Processing);
        Task<bool> IsHeldBack(CancellationToken token) => listener.IsHeldBackAsync(listener.Handler, invoice, AssetId, "tx", "pid", 30m, token);

        for (var poll = 0; poll < 2; poll++)
        {
            Assert.True(await IsHeldBack(TestContext.Current.CancellationToken));
            Assert.Single(listener.LeaveOutHeldBack(listener.Handler, invoice.GetPayments(false)));
        }
        Assert.Empty(listener.InvoiceLog);
        Assert.Empty(listener.Warnings);
        Assert.Equal(2, listener.Errors.Count(line => line.Contains("The payment tx of 0.003 ZANOUSDX does not settle") && line.Contains("The store could not be told")));

        Assert.True(await IsHeldBack(TestContext.Current.CancellationToken));
        Assert.Single(listener.InvoiceLog);
        Assert.Empty(listener.LeaveOutHeldBack(listener.Handler, invoice.GetPayments(false)));

        // When BTCPay stops, the poll ends.
        listener = new TestListener(rpc) { FailReading = failReading, FailTelling = failTelling };
        await Assert.ThrowsAsync<InvalidOperationException>(() => IsHeldBack(new CancellationToken(true)));
    }

    // BTCPay has no button for an invoice that is settled.
    [Theory]
    [InlineData(InvoiceStatus.Expired, "Check in the wallet that can spend whether the payment is confirmed and the amount is right, or ask the server admin to do it. Then mark the invoice as settled or invalid by hand.")]
    [InlineData(InvoiceStatus.Settled, "the Zano chain says 4. Check the payment in the wallet that can spend, or ask the server admin to do it.")]
    public async Task TheStoreReadsWhatItCanDo(InvoiceStatus status, string expected)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc);
        var invoice = NewInvoice(2, AssetId);
        invoice.Status = status;

        Assert.True(await listener.IsHeldBackAsync(listener.Handler, invoice, AssetId, "tx", "pid", 30m, TestContext.Current.CancellationToken));

        Assert.EndsWith(expected, Assert.Single(listener.InvoiceLog).Message);
    }

    // The row says 0.3, which are the 30 atomic units above in 2 decimals.
    [Fact]
    public async Task ARecordedPaymentIsToldWithItsTrueAmount()
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc);
        var invoice = NewInvoice(2, AssetId, PaymentStatus.Processing);
        var payment = Assert.Single(invoice.GetPayments(false));

        Assert.True(await listener.IsHeldBackAsync(listener.Handler, invoice, payment, listener.Handler.ParsePaymentDetails(payment.Details), TestContext.Current.CancellationToken));

        Assert.Contains("The payment tx of 0.003 ZANOUSDX does not settle", Assert.Single(listener.InvoiceLog).Message);
    }

    // Its page shows the recorded amounts, also those that settled before the update.
    [Theory]
    [InlineData(2, PaymentStatus.Processing, "ZANOUSDX: this invoice was made with 2 decimals, the Zano chain says 4. The amounts in the table are wrong.")]
    [InlineData(6, PaymentStatus.Settled, "ZANOUSDX: this invoice was made with 6 decimals, the Zano chain says 4. The amounts in the table are wrong.")]
    [InlineData(4, PaymentStatus.Settled, null)]
    public async Task TheInvoiceSaysThatItsAmountsAreWrong(int saved, PaymentStatus recorded, string? expected)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 4);
        var handler = new TestListener(rpc).Handler;
        var payment = Assert.Single(NewInvoice(saved, AssetId, recorded).GetPayments(false));

        Assert.Null(ZanoListener.AmountProblem(handler, payment, rpc.Assets));
        await rpc.UpdateSummary(Code);
        Assert.Equal(expected, ZanoListener.AmountProblem(handler, payment, rpc.Assets));
    }

    // The answer comes a minute later. Only then is it clear whether the number of the invoice is right.
    [Theory]
    [InlineData(true, null, 4)]
    [InlineData(true, NotFound, 4)]
    [InlineData(true, null, 2)]
    [InlineData(true, NotFound, 2)]
    [InlineData(false, null, 4)]
    [InlineData(false, NotFound, 2)]
    public async Task APaymentWaitsForTheAnswerWithoutAWordToTheStore(bool inTheList, string? reply, int saved)
    {
        var assetId = inTheList ? AssetId : OtherAssetId;
        using var node = new FakeNode { Assets = { [AssetId] = Found(4), [assetId] = reply } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc);
        var invoice = NewInvoice(saved, assetId);
        Task<bool> IsHeldBack() => listener.IsHeldBackAsync(listener.Handler, invoice, assetId, "tx", "pid", 30m, TestContext.Current.CancellationToken);

        Assert.True(await IsHeldBack());
        Assert.True(await IsHeldBack());
        Assert.Empty(listener.InvoiceLog);
        Assert.Contains("the payment tx waits", Assert.Single(listener.Warnings));

        // The node takes its time. Nobody waits for it, because the other payments are next.
        var answer = new TaskCompletionSource();
        node.AnswersAfter = answer.Task;
        node.Assets[assetId] = Found(4);
        Clock(rpc).Now += TimeSpan.FromMinutes(1);
        Assert.True(await IsHeldBack().WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        answer.SetResult();
        for (var i = 0; i < 100 && rpc.Assets.DecimalsOf(assetId) is null; i++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(saved != 4, await IsHeldBack());
        Assert.Equal(saved != 4 ? 1 : 0, listener.InvoiceLog.Count);
    }

    // Every poll reads the history of the wallet and the recorded payments again. What was left to
    // the store is not looked up any more. What waits for the answer is.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APaymentThatWasLeftToTheStoreIsNotLookedUpAgain(bool answered)
    {
        static object Transfer(string tx, params string[] assets) => new
        {
            tx_hash = tx,
            height = 5,
            subtransfers_by_pid = new[] { new { payment_id = "pid", subtransfers = assets.Select(asset => new { asset_id = asset, amount = 30, is_income = true }) } }
        };
        using var node = new FakeNode
        {
            Assets = { [AssetId] = answered ? Found(4) : null },
            History = JsonConvert.SerializeObject(new { result = new { transfers = new[] { Transfer("tx", AssetId, ZanoAssets.NativeAssetId), Transfer("next", AssetId) } } })
        };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc);
        var invoice = NewInvoice(2, AssetId, PaymentStatus.Processing);
        List<string> all = [$"tx {AssetId}", $"tx {ZanoAssets.NativeAssetId}", $"next {AssetId}"];
        async Task<List<string>> HistoryAsync() => (await listener.FetchWalletTransfersAsync(rpc.WalletRpcClients[Code], Code, TestContext.Current.CancellationToken)).Transfers
            .SelectMany(transfer => transfer.SubtransfersByPid.SelectMany(received => received.Subtransfers).Select(sub => $"{transfer.TxHash} {sub.AssetId}")).ToList();

        Assert.Equal(all, await HistoryAsync());
        Assert.Single(listener.LeaveOutHeldBack(listener.Handler, invoice.GetPayments(false)));
        Assert.True(await listener.IsHeldBackAsync(listener.Handler, invoice, AssetId, "tx", "pid", 30m, TestContext.Current.CancellationToken));

        Assert.Equal(answered ? all[1..] : all, await HistoryAsync());
        Assert.Equal(answered ? 0 : 1, listener.LeaveOutHeldBack(listener.Handler, invoice.GetPayments(false)).Count());
    }

    // What had settled can lose its block or its transaction. When that comes back, the payment
    // settles again, and the store hears about it.
    [Theory]
    [InlineData(PaymentStatus.Settled, null)]
    [InlineData(PaymentStatus.Unaccounted, null)]
    [InlineData(PaymentStatus.Processing, "settledAt")]
    [InlineData(PaymentStatus.Processing, "regressionEpisode")]
    [InlineData(PaymentStatus.Processing, "lossEpisode")]
    public async Task APaymentThatHadSettledIsLeftAlone(PaymentStatus recorded, string? trace)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };
        var rpc = Rpc(node, listed: 4);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc);
        var invoice = NewInvoice(2, AssetId, recorded);
        var payment = Assert.Single(invoice.GetPayments(false));
        if (trace != null)
        {
            payment.Details[trace] = 1;
        }

        Assert.False(await listener.IsHeldBackAsync(listener.Handler, invoice, AssetId, "tx", "pid", 30m, TestContext.Current.CancellationToken));
        Assert.False(await listener.IsHeldBackAsync(listener.Handler, invoice, payment, listener.Handler.ParsePaymentDetails(payment.Details), TestContext.Current.CancellationToken));
        Assert.Empty(listener.InvoiceLog);
        Assert.Empty(listener.Warnings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PaymentStatus.Processing)]
    public async Task APaymentInTheRightDecimalsIsLeftAlone(PaymentStatus? recorded)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(4) } };

        // The number in the list does not matter for an open invoice.
        var rpc = Rpc(node, listed: 2);
        await rpc.UpdateSummary(Code);
        var listener = new TestListener(rpc);

        Assert.False(await listener.IsHeldBackAsync(listener.Handler, NewInvoice(4, AssetId, recorded), AssetId, "tx", "pid", 30m, TestContext.Current.CancellationToken));
        Assert.Empty(listener.InvoiceLog);
        Assert.Empty(listener.Warnings);
    }

    [Theory]
    [InlineData(2, 4, "gives it 2 decimals, the Zano chain says 4. Write 4 into the list and restart BTCPay Server. If the asset was already in use, its payments counted too much: compare its settled invoices with the wallet.")]
    [InlineData(6, 4, "gives it 6 decimals, the Zano chain says 4. Write 4 into the list and restart BTCPay Server. If the asset was already in use, its payments counted too little: compare its expired invoices with the wallet.")]
    [InlineData(2, 30, "gives it 2 decimals, the Zano chain says 30. The plugin supports at most 18, so remove the asset from the list.")]
    public async Task TheAdminReadsBothNumbersAndWhatToDo(int listed, int onChain, string expected)
    {
        using var node = new FakeNode { Assets = { [AssetId] = Found(onChain) } };
        var rpc = Rpc(node, listed);
        await rpc.UpdateSummary(Code);

        var text = ZanoAssetTexts.ForAdmin(Asset(listed), rpc.Assets);

        Assert.StartsWith("ZANOUSDX is switched off: ", text);
        Assert.Contains(expected, text);
        Assert.EndsWith(AssetId, text);
    }

    // The chain allows up to 255 decimals. No amount can be calculated with those.
    [Fact]
    public void APaymentInMoreDecimalsThanThePluginSupportsIsToldInAtomicUnits()
        => Assert.StartsWith("The payment tx of 30 atomic units of ZANOUSDX does not settle", ZanoAssetTexts.ForPayment("tx", 30m, Code, 2, 255));

    [Fact]
    public async Task TheServerLogSaysItOncePerChange()
    {
        using var node = new FakeNode { IsDown = true, Assets = { [AssetId] = NotFound } };
        var rpc = Rpc(node, listed: 2);
        var log = new CapturingLogger();
        var logs = new Logs();
        logs.Configure(new FuncLoggerFactory(_ => log));
        var updater = new ZanoSummaryUpdaterHostedService(rpc, Configuration(2), new EventAggregator(new Logs()), logs);
        ZanoAssetState? logged = null;
        async Task PollAsync()
        {
            Clock(rpc).Now += TimeSpan.FromMinutes(1);
            await rpc.UpdateSummary(Code);
            logged = updater.LogAsset(Code, logged);
        }

        await PollAsync();
        Assert.Empty(log.Entries);

        node.IsDown = false;
        await PollAsync();
        await PollAsync();
        node.Assets[AssetId] = Found(4);
        await PollAsync();
        await PollAsync();

        Assert.Collection(log.Entries,
            entry => Assert.Contains("the Zano node does not know its asset ID", entry.Message),
            entry => Assert.Contains("gives it 2 decimals, the Zano chain says 4", entry.Message));
        Assert.All(log.Entries, entry => Assert.Equal(LogLevel.Error, entry.Level));
    }

    private static readonly ZanoSpecificBtcPayNetwork Zano = new() { CryptoCode = "ZANO", Divisibility = 12, AssetId = ZanoAssets.NativeAssetId, IsNative = true };
    private static ZanoSpecificBtcPayNetwork Asset(int listed) => new() { CryptoCode = Code, Divisibility = listed, AssetId = AssetId };
    private static ZanoAssetState StateOf(ZanoRpcProvider rpc) => rpc.Assets.StateOf(((TestCheck)rpc.Assets).Network);
    private static TestCheck Clock(ZanoRpcProvider rpc) => (TestCheck)rpc.Assets;

    private static ZanoConfiguration Configuration(int listed) => new()
    {
        ZanoConfigurationItems = new[] { Zano, Asset(listed) }.ToDictionary(network => network.CryptoCode, network => new ZanoConfigurationItem
        {
            Network = network,
            DaemonRpcUri = new Uri("http://daemon.invalid"),
            InternalWalletRpcUri = new Uri("http://wallet.invalid")
        })
    };

    private static ZanoRpcProvider Rpc(FakeNode node, int listed, EventAggregator? events = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(node, false));
        return new ZanoRpcProvider(Configuration(listed), events ?? new EventAggregator(new Logs()), factory.Object, NullLogger<JsonRpcClient>.Instance)
        {
            Assets = new TestCheck(Asset(listed))
        };
    }

    // An invoice over 0.3, with a prompt if it was made before.
    private static InvoiceEntity NewInvoice(int? saved = null, string? assetId = null, PaymentStatus? recorded = null)
    {
        var serializer = BlobSerializer.CreateSerializer().Serializer;
        var method = PaymentTypes.CHAIN.GetPaymentMethodId(Code);
        var invoice = new InvoiceEntity { Id = "invoice", StoreId = "store", Status = InvoiceStatus.New, Currency = Code, Price = 0.3m };
        invoice.AddRate(new(Code, Code), 1m);
#pragma warning disable CS0618
        invoice.Payments = [];
        if (saved is { } decimals)
        {
            invoice.SetPaymentPrompt(method, new PaymentPrompt
            {
                Currency = Code,
                Divisibility = decimals,
                Details = JObject.FromObject(new ZanoOnChainPaymentMethodDetails { PaymentId = "pid", AssetId = assetId }, serializer)
            });
        }
        if (recorded is { } status)
        {
            invoice.Payments.Add(new PaymentEntity
            {
                Id = "tx#pid",
                PaymentMethodId = method,
                Currency = Code,
                Value = 0.3m,
                Status = status,
                InvoiceEntity = invoice,
                Details = JToken.FromObject(new ZanoPaymentData { TransactionId = "tx", PaymentId = "pid", AssetId = assetId }, serializer)
            });
        }
#pragma warning restore CS0618
        return invoice;
    }

    // As core does it for a new invoice, and for one that is activated at the checkout.
    private static async Task<(PaymentMethodContext Context, List<string> Logs)> CreatePromptAsync(ZanoRpcProvider rpc, InvoiceEntity invoice, int listed, bool atTheCheckout = false)
    {
        var logs = new InvoiceLogs();
        var handler = new ZanoPaymentMethodHandler(Asset(listed), rpc, new ZanoStoreWalletAccess(new Approved()));
        var context = new PaymentMethodContext(new StoreData { Id = "store" }, new StoreBlob(), new JObject(), handler, invoice, logs, null!);
        context.Prompt.Inactive = atTheCheckout;
        await context.BeforeFetchingRates();
        await context.CreatePaymentPrompt(false);
        return (context, logs.ToList().Select(log => log.Log).ToList());
    }

    private sealed class Approved : ISettingsRepository
    {
        public Task<T?> GetSettingAsync<T>(string? name = null) where T : class => Task.FromResult(JsonConvert.DeserializeObject<T>("""{"Allowed":true}"""));
        public Task UpdateSetting<T>(T obj, string? name = null) where T : class => throw new NotSupportedException();
        public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class => throw new NotSupportedException();
    }

    private sealed class TestCheck(ZanoSpecificBtcPayNetwork network) : ZanoAssetCheck
    {
        public ZanoSpecificBtcPayNetwork Network { get; } = network;
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        internal override DateTimeOffset UtcNow => Now;
    }

    private sealed class TestListener(ZanoRpcProvider rpc, CapturingLogger log)
        : ZanoListener(null, new EventAggregator(new Logs()), rpc, Configuration(4), null, log, null, null, null)
    {
        public TestListener(ZanoRpcProvider rpc) : this(rpc, new CapturingLogger())
        {
        }

        public ZanoPaymentMethodHandler Handler { get; } = new(Asset(4), rpc, null);
        public IEnumerable<string> Warnings => log.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message);
        public IEnumerable<string> Errors => log.Entries.Where(entry => entry.Level == LogLevel.Error).Select(entry => entry.Message);
        public int FailReading { get; set; }
        public int FailTelling { get; set; }
        public List<(string InvoiceId, string Message)> InvoiceLog { get; init; } = [];
        public List<ZanoPaymentNotCreditedNotification> Notifications { get; } = [];
        internal override Task<IEnumerable<string>> ReadInvoiceLogAsync(string invoiceId) => FailReading-- > 0
            ? throw new InvalidOperationException("The database is away.")
            : Task.FromResult(InvoiceLog.Where(line => line.InvoiceId == invoiceId).Select(line => line.Message));
        internal override Task TellStoreAsync(string text, ZanoPaymentNotCreditedNotification notification)
        {
            if (FailTelling-- > 0)
            {
                throw new InvalidOperationException("The database is away.");
            }
            Notifications.Add(notification);
            InvoiceLog.Add((notification.InvoiceId, text));
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLogger : ILogger<ZanoListener>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeNode : HttpMessageHandler
    {
        public bool IsDown { get; set; }
        public int NetworkState { get; init; } = 2;

        public string? History { get; init; }

        // When the node says something about an asset.
        public Task AnswersAfter { get; set; } = Task.CompletedTask;

        // The reply for each asset. Null: the call fails.
        public ConcurrentDictionary<string, string?> Assets { get; } = new();
        public ConcurrentDictionary<string, int> Calls { get; } = new();
        public int Asked(string assetId) => Calls.GetValueOrDefault(assetId);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (IsDown)
            {
                throw new HttpRequestException("Connection refused");
            }
            var payload = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var method = payload.Value<string>("method")!;
            Calls[method] = Calls.GetValueOrDefault(method) + 1;
            string? reply;
            switch (method)
            {
                case "getinfo":
                    reply = $$$"""{"result":{"height":1000,"daemon_network_state":{{{NetworkState}}}}}""";
                    break;
                case "get_wallet_info":
                    reply = """{"result":{"address":"Zx","current_height":999}}""";
                    break;
                case "make_integrated_address":
                    reply = $$$"""{"result":{"integrated_address":"iZ{{{payload["params"]!.Value<string>("payment_id")}}}"}}""";
                    break;
                case "get_recent_txs_and_info2":
                    reply = History;
                    break;
                case "get_asset_info":
                    var assetId = payload["params"]!.Value<string>("asset_id")!;
                    Calls[assetId] = Calls.GetValueOrDefault(assetId) + 1;
                    reply = Assets[assetId];
                    await AnswersAfter;
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected call {method}.");
            }
            return reply is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) };
        }
    }
}