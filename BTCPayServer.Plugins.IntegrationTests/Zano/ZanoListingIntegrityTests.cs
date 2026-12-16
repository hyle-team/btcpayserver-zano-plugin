using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;

using Newtonsoft.Json.Linq;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Zano;

public class ZanoListingIntegrityTests(ITestOutputHelper helper) : ZanoIntegrationTestBase(helper)
{
    [Fact]
    public async Task GreenfieldStoreAccessRequiresServerOperatorApproval()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        await s.StartAsync();
        await IntegrationTestUtils.WaitForZanoAsync(s);

        // Register the operator first, then create an ordinary store owner.
        await s.RegisterNewUser(true);
        var token = TestContext.Current.CancellationToken;
        var merchant = s.Server.NewAccount();
        await merchant.RegisterAsync();
        await merchant.CreateStoreAsync();
        var client = await merchant.CreateClient(
            Permission.Create(Policies.CanModifyStoreSettings, merchant.StoreId).ToString(),
            Permission.Create(Policies.CanCreateInvoice, merchant.StoreId).ToString());
        var method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
        var request = new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject() };
        await AssertEx.AssertPermissionError(Policies.CanModifyServerSettings,
            () => client.UpdateStorePaymentMethod(merchant.StoreId, method.ToString(), request, token));

        await IntegrationTestUtils.SetSharedWalletAccessAsync(s, merchant.StoreId);
        Assert.Equal(0, await s.Page.Locator("#SaveAssetWhitelist").CountAsync());
        await client.UpdateStorePaymentMethod(merchant.StoreId, method.ToString(), request, token);
        var approved = await client.CreateInvoice(merchant.StoreId, Invoice("ZANO", method, false), token);
        var lazy = await client.CreateInvoice(merchant.StoreId, Invoice("ZANO", method, true), token);
        var repository = s.Server.PayTester.InvoiceRepository;
        var realPrompt = (await repository.GetInvoice(approved.Id)).GetPaymentPrompt(method);
        Assert.False(string.IsNullOrWhiteSpace(realPrompt?.Destination));
        Assert.True((await repository.GetInvoice(lazy.Id)).GetPaymentPrompt(method)?.Inactive);

        await IntegrationTestUtils.SetSharedWalletAccessAsync(s, merchant.StoreId, approved: false);
        // Core accepts an Enabled-only update without validating the config. This
        // cannot grant wallet access, including for an already quoted lazy prompt.
        await client.SendHttpRequest($"api/v1/stores/{merchant.StoreId}/payment-methods/{method}",
            bodyPayload: new { enabled = true }, method: HttpMethod.Put, cancellationToken: token);
        await AssertEx.AssertHttpError(400, () => client.CreateInvoice(merchant.StoreId, Invoice("ZANO", method, false), token));
        Assert.False(await s.Server.PayTester.GetService<InvoiceActivator>().ActivateInvoicePaymentMethod(lazy.Id, method));
        Assert.Null((await repository.GetInvoice(lazy.Id)).GetPaymentPrompt(method)?.Destination);
        Assert.Equal(realPrompt!.Destination, (await repository.GetInvoice(approved.Id)).GetPaymentPrompt(method)?.Destination);
    }

    [Fact]
    public async Task OpenAssetInvoiceKeepsOriginalCheckoutAndCreditAfterReconfiguration()
    {
        await using var s = CreatePlaywrightTester(newDb: true);
        var listener = await ZanoReceiptTests.StartAsync(s);
        var token = TestContext.Current.CancellationToken;
        const string code = "ZANOQAASSET";
        var method = PaymentTypes.CHAIN.GetPaymentMethodId(code);
        var client = await s.AsTestAccount().CreateClient();
        var rpc = s.Server.PayTester.GetService<ZanoRpcProvider>();
        await rpc.UpdateSummary(code);
        Assert.True(rpc.IsAvailable(code));
        await client.UpdateStorePaymentMethod(s.StoreId, method.ToString(),
            new UpdatePaymentMethodRequest { Enabled = true, Config = new JObject { ["invoiceSettledConfirmationThreshold"] = 1 } }, token);
        var issued = await client.CreateInvoice(s.StoreId, Invoice("USD", method, false, 1.23m), token);
        var repository = s.Server.PayTester.InvoiceRepository;
        var handler = (ZanoPaymentMethodHandler)s.Server.PayTester.GetService<PaymentMethodHandlerDictionary>()[method];
        var prompt = (await repository.GetInvoice(issued.Id)).GetPaymentPrompt(method)!;
        var details = handler.ParsePaymentPromptDetails(prompt.Details);
        var originalId = details.AssetId;
        Assert.Equal(3, prompt.Divisibility);
        var changedAsset = new string('b', 64);
        var network = handler.Network;
        var originalNetworkAsset = network.AssetId;
        var originalDivisibility = network.Divisibility;
        try
        {
            network.AssetId = changedAsset;
            network.Divisibility = 6;

            var link = Assert.IsType<ZanoPaymentLinkExtension>(s.Server.PayTester.GetService<IEnumerable<IPaymentLinkExtension>>()
                .Single(x => x.PaymentMethodId == method));
            Assert.Contains($"&asset_id={originalId}", link.GetPaymentLink(prompt, null));

            var size = rpc.Summaries[code].CurrentHeight;
            using var rpcFixture = new ZanoProcessingReconciliationTests.ProbeFixture(
                rpc, size, ZanoProcessingReconciliationTests.Confirmed(size), code);
            var txId = new string('c', 64);
            var group = s.Server.PayTester.GetService<ZanoConfiguration>().GroupByWallet().Single(g => g.CryptoCodes.Contains(code));
            rpcFixture.Wallet.Receipts = [ZanoProcessingReconciliationTests.Receipt(txId, details.PaymentId, size - 10, changedAsset, 1_230_000m)];
            await listener.UpdateAllPaymentStatesForWalletGroupAsync(group, token);
            Assert.Empty((await repository.GetInvoice(issued.Id)).GetPayments(false));

            rpcFixture.Wallet.Receipts = [ZanoProcessingReconciliationTests.Receipt(txId, details.PaymentId, size - 10, originalId, 1_230m)];
            await listener.UpdateAllPaymentStatesForWalletGroupAsync(group, token);
            var payment = Assert.Single((await repository.GetInvoice(issued.Id)).GetPayments(false));
            Assert.Equal(1.23m, payment.Value);
            Assert.Equal(PaymentStatus.Settled, payment.Status);
            Assert.Equal(originalId, handler.ParsePaymentDetails(payment.Details).AssetId);
        }
        finally
        {
            network.AssetId = originalNetworkAsset;
            network.Divisibility = originalDivisibility;
        }
    }

    private static CreateInvoiceRequest Invoice(string currency, PaymentMethodId method, bool lazy, decimal amount = 1m) => new()
    {
        Currency = currency,
        Amount = amount,
        Checkout = new CreateInvoiceRequest.CheckoutOptions
        {
            LazyPaymentMethods = lazy,
            PaymentMethods = [method.ToString()]
        }
    };
}