using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;

using Microsoft.Extensions.DependencyInjection;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

// The asset and its 4 decimals are confirmed by the real node.
public class ZanoAssetDecimalsTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    private const string Code = "ZANOQAASSET";
    private static readonly PaymentMethodId Method = PaymentTypes.CHAIN.GetPaymentMethodId(Code);
    private static readonly PaymentMethodId ZanoMethod = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");

    [Fact]
    public async Task AnAssetWithWrongDecimalsIsNotOfferedAndTheOthersAre()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await ZanoReceiptTests.StartAsync(s);
        var token = TestContext.Current.CancellationToken;
        var client = await s.AsTestAccount().CreateClient();
        var network = await EnableAssetAsync(s, client);
        var repository = s.Server.PayTester.InvoiceRepository;
        var listed = network.Divisibility;
        try
        {
            network.Divisibility = 2;

            var invoice = await client.CreateInvoice(s.StoreId, Request("ZANO", 1m, ZanoMethod, Method), token);
            Assert.Equal(ZanoMethod, Assert.Single((await repository.GetInvoice(invoice.Id)).GetPaymentPrompts()).PaymentMethodId);
            var refusal = await Assert.ThrowsAsync<GreenfieldAPIException>(() => client.CreateInvoice(s.StoreId, Request("USD", 1.23m, Method), token));
            Assert.Contains("its number of decimals does not match the Zano chain. A server admin has to correct it.", refusal.Message);

            foreach (var page in new[] { "assets", Code })
            {
                await s.Page.GotoAsync(new Uri(s.ServerUri, $"stores/{s.StoreId}/zano/{page}").AbsoluteUri);
                Assert.Contains("BTCPAY_ZANO_EXTRA_ASSETS gives it 2 decimals, the Zano chain says 4. Write 4 into the list",
                    await s.Page.Locator($"#ZanoAssetNotice-{Code}").InnerTextAsync());
                Assert.Equal(1, await s.Page.Locator("[id^='ZanoAssetNotice-']").CountAsync());
            }

            // Corrected, it works without another step.
            network.Divisibility = listed;
            var created = await client.CreateInvoice(s.StoreId, Request("USD", 1.23m, Method), token);
            Assert.NotEmpty((await repository.GetInvoice(created.Id)).GetPaymentPrompt(Method)!.Destination);
            await s.Page.ReloadAsync();
            Assert.Equal(0, await s.Page.Locator("[id^='ZanoAssetNotice-']").CountAsync());
        }
        finally
        {
            network.Divisibility = listed;
        }
    }

    // The invoices look as if an earlier version had made them with 2 decimals in the list.
    [Fact]
    public async Task PaymentsToAnInvoiceWithWrongDecimalsAreLeftToTheStore()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var listener = await ZanoReceiptTests.StartAsync(s);
        var token = TestContext.Current.CancellationToken;
        var client = await s.AsTestAccount().CreateClient();
        var assetId = (await EnableAssetAsync(s, client)).AssetId;
        var repository = s.Server.PayTester.InvoiceRepository;
        var handler = (ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[Method];
        var rpc = s.Server.PayTester.GetService<ZanoRpcProvider>();
        var size = rpc.Summaries[Code].CurrentHeight;
        var group = s.Server.PayTester.GetService<ZanoConfiguration>().GroupByWallet().Single(g => g.CryptoCodes.Contains(Code));
        var (unpaid, waiting, partlyPaid) = (await NewInvoiceAsync(), await NewInvoiceAsync(), await NewInvoiceAsync());
        using var fixture = new ZanoProcessingReconciliationTests.ProbeFixture(rpc, size, ZanoProcessingReconciliationTests.Confirmed(size), Code);
        var (first, second, third, fourth) = (new string('d', 64), new string('e', 64), new string('f', 64), new string('c', 64));

        // One payment was recorded without a confirmation, and has left the history of the wallet since.
        fixture.Daemon.Reply = """{"result":{"status":"OK","tx_info":{"keeper_block":-1}}}""";
        fixture.Wallet.Receipts = [ZanoProcessingReconciliationTests.Receipt(first, waiting.PaymentId, 0, assetId, 12_300m)];
        await listener.UpdateAllPaymentStatesForWalletGroupAsync(group, token);
        var recorded = Assert.Single(await PaymentsAsync(waiting.Id));
        Assert.Equal(PaymentStatus.Processing, recorded.Status);
        await SaveDecimalsAsync(2, unpaid.Id, waiting.Id);
        fixture.Daemon.Reply = ZanoProcessingReconciliationTests.Confirmed(size);
        fixture.Wallet.Receipts = null;
        await PollTwiceAsync();
        var untouched = Assert.Single(await PaymentsAsync(waiting.Id));
        Assert.Equal(PaymentStatus.Processing, untouched.Status);
        Assert.True(JToken.DeepEquals(recorded.Details, untouched.Details));
        Assert.Single(await WarningsAsync(waiting.Id), text => text.Contains(first));

        // The other one is new.
        fixture.Wallet.Receipts = [ZanoProcessingReconciliationTests.Receipt(second, unpaid.PaymentId, size - 10, assetId, 123m)];
        await PollTwiceAsync();
        Assert.Empty(await PaymentsAsync(unpaid.Id));
        var text = $" of 0.0123 {Code} does not settle, because this invoice was made with 2 decimals for the asset and the Zano chain says 4. " +
                   "Check in the wallet that can spend whether the payment is confirmed and the amount is right, or ask the server admin to do it. Then mark the invoice as settled or invalid by hand.";
        Assert.Equal($"The payment {second}{text}", Assert.Single(await WarningsAsync(unpaid.Id)));

        // The store has one notification for each of the two. A new listener, as after a restart, repeats nothing.
        listener = ActivatorUtilities.CreateInstance<ZanoListener>(s.Server.PayTester.ServiceProvider);
        await PollTwiceAsync();
        Assert.Single(await WarningsAsync(waiting.Id));
        Assert.Single(await WarningsAsync(unpaid.Id));
        await s.Page.GotoAsync(new Uri(s.ServerUri, "notifications").AbsoluteUri);
        var notifications = s.Page.Locator(".notification-row", new() { HasText = "does not settle" });
        Assert.Equal(2, await notifications.CountAsync());
        var notification = notifications.Filter(new() { HasText = unpaid.Id });
        Assert.Contains($"Invoice {unpaid.Id}: The payment eeeeeeee…eeee{text}", await notification.InnerTextAsync());
        Assert.EndsWith($"/invoices/{unpaid.Id}", await notification.GetByText("Details").GetAttributeAsync("href"));

        // The page of the invoice shows the recorded amount, so it says what is wrong with it.
        await s.Page.GotoAsync(new Uri(s.ServerUri, $"invoices/{waiting.Id}").AbsoluteUri);
        Assert.Equal($"{Code}: this invoice was made with 2 decimals, the Zano chain says 4. The amounts in the table are wrong.",
            await s.Page.Locator(".zano-wrong-decimals").InnerTextAsync());

        // This one had settled under the earlier version, then its block was replaced. It is mined again.
        await SaveDecimalsAsync(2, partlyPaid.Id);
        await s.Server.PayTester.GetService<PaymentService>().AddPayment(new PaymentData
        {
            Id = $"{third}#{partlyPaid.PaymentId}",
            InvoiceDataId = partlyPaid.Id,
            Status = PaymentStatus.Processing,
            Currency = Code,
            Amount = 0.3m,
            Created = DateTimeOffset.UtcNow
        }.Set(await repository.GetInvoice(partlyPaid.Id), handler, new ZanoPaymentData
        {
            TransactionId = third,
            PaymentId = partlyPaid.PaymentId,
            AssetId = assetId,
            InvoiceSettledConfirmationThreshold = 1,
            SettledAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        }));
        fixture.Wallet.Receipts = [ZanoProcessingReconciliationTests.Receipt(third, partlyPaid.PaymentId, size - 10, assetId, 30m)];
        await PollTwiceAsync();
        var back = Assert.Single(await PaymentsAsync(partlyPaid.Id));
        Assert.Equal((PaymentStatus.Settled, 0.3m), (back.Status, back.Value));
        Assert.Empty(await WarningsAsync(partlyPaid.Id));

        // With the right number the same transfer is a payment.
        fixture.Wallet.Receipts = [ZanoProcessingReconciliationTests.Receipt(fourth, unpaid.PaymentId, size - 10, assetId, 123m)];
        await SaveDecimalsAsync(4, unpaid.Id);
        await PollTwiceAsync();
        Assert.Equal(0.0123m, Assert.Single(await PaymentsAsync(unpaid.Id)).Value);
        await s.Page.GotoAsync(new Uri(s.ServerUri, $"invoices/{unpaid.Id}").AbsoluteUri);
        Assert.Equal(1, await s.Page.Locator("h5", new() { HasText = "Zano Payments" }).CountAsync());
        Assert.Equal(0, await s.Page.Locator(".zano-wrong-decimals").CountAsync());

        async Task<(string Id, string PaymentId)> NewInvoiceAsync()
        {
            var id = (await client.CreateInvoice(s.StoreId, Request("USD", 1.23m, Method), token)).Id;
            return (id, handler.ParsePaymentPromptDetails((await repository.GetInvoice(id)).GetPaymentPrompt(Method)!.Details).PaymentId);
        }

        async Task SaveDecimalsAsync(int decimals, params string[] ids)
        {
            foreach (var id in ids)
            {
                var prompt = (await repository.GetInvoice(id)).GetPaymentPrompt(Method)!;
                prompt.Divisibility = decimals;
                await repository.UpdatePrompt(id, prompt);
            }
        }

        async Task PollTwiceAsync()
        {
            await listener.UpdateAllPaymentStatesForWalletGroupAsync(group, token);
            await listener.UpdateAllPaymentStatesForWalletGroupAsync(group, token);
        }

        async Task<List<PaymentEntity>> PaymentsAsync(string id) => (await repository.GetInvoice(id)).GetPayments(false);

        async Task<List<string>> WarningsAsync(string id) => (await repository.GetInvoiceLogs(id))
            .Where(log => log.Severity == InvoiceEventData.EventSeverity.Warning && log.Message.Contains("does not settle")).Select(log => log.Message).ToList();
    }

    private static async Task<ZanoSpecificBtcPayNetwork> EnableAssetAsync(PlaywrightTester s, BTCPayServerClient client)
    {
        var rpc = s.Server.PayTester.GetService<ZanoRpcProvider>();
        await rpc.UpdateSummary(Code);
        Assert.True(rpc.IsAvailable(Code));
        await client.UpdateStorePaymentMethod(s.StoreId, Method.ToString(),
            new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["invoiceSettledConfirmationThreshold"] = 1 } }, TestContext.Current.CancellationToken);
        var network = ((ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[Method]).Network;
        Assert.Equal(ZanoAssetState.Confirmed, rpc.Assets.StateOf(network));
        return network;
    }

    private static CreateInvoiceRequest Request(string currency, decimal amount, params PaymentMethodId[] methods) => new()
    {
        Currency = currency,
        Amount = amount,
        Checkout = new CreateInvoiceRequest.CheckoutOptions { LazyPaymentMethods = false, PaymentMethods = methods.Select(method => method.ToString()).ToArray() }
    };
}