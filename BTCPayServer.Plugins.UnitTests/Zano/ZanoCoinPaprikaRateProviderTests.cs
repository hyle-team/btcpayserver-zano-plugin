using System.Net;

using BTCPayServer.Plugins.UnitTests.Zano.Services;
using BTCPayServer.Plugins.Zano.Services;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano;

public class ZanoCoinPaprikaRateProviderTests
{
    private readonly TestClock _clock = new();
    private readonly FakePriceServices _services;
    private readonly ZanoCoinPaprikaRateProvider _provider;

    public ZanoCoinPaprikaRateProviderTests()
    {
        _services = new FakePriceServices(_clock);
        _provider = _services.CoinPaprikaProvider();
    }

    private async Task HasNoPriceAsync(string problem)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.GetRatesAsync(TestContext.Current.CancellationToken));
        Assert.Equal($"No usable ZANO price ({problem}).", error.Message);
    }

    [Fact]
    public async Task ReturnsNativeUsdQuote()
    {
        _services.CoinPaprika = () => _services.CoinPaprikaSays(4.25m, TimeSpan.FromMinutes(30));
        var rate = Assert.Single(await _provider.GetRatesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("ZANO_USD", rate.CurrencyPair.ToString());
        Assert.Equal(4.25m, rate.BidAsk.Bid);
        Assert.Equal(4.25m, rate.BidAsk.Ask);
        Assert.Equal(0, _services.ExplorerCalls);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{ \"quotes\": { \"USD\": { \"price\": null } } }")]
    [InlineData("{ \"quotes\": { \"USD\": { \"price\": 0 } } }")]
    [InlineData("{ \"quotes\": { \"USD\": { \"price\": -1 } } }")]
    public async Task RejectsMissingOrNonPositivePrices(string json)
    {
        _services.CoinPaprika = () => FakePriceServices.Json(json);
        await HasNoPriceAsync("an answer without a ZANO price");
    }

    [Fact]
    public async Task RejectsUnsuccessfulResponses()
    {
        _services.CoinPaprika = () => FakePriceServices.Json("{}", HttpStatusCode.TooManyRequests);
        await HasNoPriceAsync("HTTP 429");
    }

    [Theory]
    [InlineData("""{ "quotes": { "USD": { "price": 4.25 } } }""")]
    [InlineData("""{ "last_updated": null, "quotes": { "USD": { "price": 4.25 } } }""")]
    [InlineData("""{ "last_updated": "2026-12-28T13:29:59Z", "quotes": { "USD": { "price": 4.25 } } }""")]
    [InlineData("""{ "last_updated": "2026-12-27T14:00:00Z", "quotes": { "USD": { "price": 4.25 } } }""")]
    public async Task RejectsAPriceThatIsOldOrHasNoTime(string json)
    {
        _services.CoinPaprika = () => FakePriceServices.Json(json);
        await HasNoPriceAsync("a price that is no longer renewed");
    }

    [Fact(Timeout = 30_000)]
    public async Task ACallerWhoGivesUpDoesNotEndTheCallOfTheOthers()
    {
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = _provider.GetRatesAsync(impatient.Token);
        var second = HasNoPriceAsync("no answer");
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(5));
        await second;
        Assert.Equal(1, _services.CoinPaprikaCalls);
    }
}