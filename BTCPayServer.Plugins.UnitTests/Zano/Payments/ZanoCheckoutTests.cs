using BTCPayServer.Data;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services.Invoices;

using Newtonsoft.Json.Linq;

using Xunit;

using static BTCPayServer.Plugins.UnitTests.Zano.Services.ZanoPassFixture;

namespace BTCPayServer.Plugins.UnitTests.Zano.Payments;

// "Once your payment has received N confirmations on the ZANO blockchain, your invoice will be
// settled." The store asks for one confirmation, and for ten with ZANO.
public class ZanoCheckoutTests
{
    private static readonly PaymentMethodId Method = PaymentTypes.CHAIN.GetPaymentMethodId("ZANO");
    private static readonly ZanoPaymentMethodHandler Handler = new(
        new ZanoSpecificBtcPayNetwork { CryptoCode = "ZANO", Divisibility = 12, AssetId = ZanoAssets.NativeAssetId, IsNative = true }, null, null);

    [Theory]
    [InlineData("BTC", 1)]
    [InlineData("FUSD", 1)]
    [InlineData("FUSD", 50)]
    public void APaymentInAnotherCoinDoesNotCount(string firstPaidIn, int required)
    {
        object first = firstPaidIn == "BTC"
            ? new BitcoinLikePaymentData { ConfirmationCount = 6 }
            : new ZanoPaymentData { ConfirmationCount = 6, InvoiceSettledConfirmationThreshold = required };

        var model = Show((firstPaidIn, first), ("ZANO", new ZanoPaymentData { ConfirmationCount = 3, InvoiceSettledConfirmationThreshold = 10 }));

        Assert.Equal((3L, 10), (model.ReceivedConfirmations, model.RequiredConfirmations));
    }

    [Fact]
    public void ThePaymentThatHasToWaitLongestCounts()
    {
        var settled = new ZanoPaymentData { ConfirmationCount = 40, InvoiceSettledConfirmationThreshold = 10 };
        var waiting = new ZanoPaymentData { ConfirmationCount = 2, InvoiceSettledConfirmationThreshold = 10 };
        // It is locked for 60 blocks after its own.
        var locked = new ZanoPaymentData { ConfirmationCount = 5, InvoiceSettledConfirmationThreshold = 10, BlockHeight = 1000, LockTime = 1059 };

        Assert.Equal(2L, Show(("ZANO", settled), ("ZANO", waiting)).ReceivedConfirmations);
        Assert.Equal(60, Show(("ZANO", settled), ("ZANO", waiting), ("ZANO", locked)).RequiredConfirmations);
    }

    // The page then has no line about confirmations.
    [Fact]
    public void WithoutAPaymentInThisCoinNoNumberIsNamed()
        => Assert.Null(Show(("BTC", new BitcoinLikePaymentData { ConfirmationCount = 6 })).RequiredConfirmations);

    private static CheckoutModel Show(params (string Coin, object Details)[] payments)
    {
        var invoice = Invoice(1, Client.Models.InvoiceStatus.Processing, null);
#pragma warning disable CS0618
        invoice.Payments.AddRange(payments.Select((p, n) => new PaymentEntity
        {
            Id = $"payment-{n}",
            PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(p.Coin),
            Currency = p.Coin,
            Value = 0.1m,
            Status = PaymentStatus.Processing,
            ReceivedTime = DateTimeOffset.UnixEpoch.AddMinutes(n),
            Details = JToken.FromObject(p.Details, Handler.Serializer)
        }));
#pragma warning restore CS0618
        invoice.AddRate(new("BTC", "ZANO"), 1m);
        invoice.AddRate(new("FUSD", "ZANO"), 1m);
        invoice.UpdateTotals();
        var model = new CheckoutModel();
        var extension = new ZanoCheckoutModelExtension(Method, [new ZanoPaymentLinkExtension(Method, (ZanoSpecificBtcPayNetwork)Handler.Network)], Handler.Network,
            new PaymentMethodHandlerDictionary([Handler]));

        extension.ModifyCheckoutModel(new CheckoutModelContext(model, null, null, invoice, null, invoice.GetPaymentPrompt(Method), Handler));

        return model;
    }
}