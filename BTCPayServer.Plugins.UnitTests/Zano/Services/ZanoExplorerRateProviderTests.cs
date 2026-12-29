using System.Net;

using BTCPayServer.Plugins.Zano.Services;
using BTCPayServer.Services.Rates;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

public class ZanoExplorerRateProviderTests
{
    private const string NoAnswer = "no answer";
    private readonly TestClock _clock = new();
    private readonly FakePriceServices _services;
    private readonly ZanoCoinPaprikaRateProvider _coinPaprika;
    private readonly ZanoExplorerRateProvider _provider;

    public ZanoExplorerRateProviderTests()
    {
        _services = new FakePriceServices(_clock) { Explorer = () => FakePriceServices.ExplorerSays(2.33m, 4.79) };
        _services.CoinPaprika = () => _services.CoinPaprikaSays(2.28m);
        _coinPaprika = _services.CoinPaprikaProvider();
        _provider = _services.ExplorerProvider(_coinPaprika);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static HttpResponseMessage Status(HttpStatusCode status) => FakePriceServices.Json("{}", status);

    private async Task<decimal> PriceAsync(CancellationToken? token = null)
    {
        var rate = Assert.Single(await _provider.GetRatesAsync(token ?? Token));
        Assert.Equal("ZANO_USD", rate.CurrencyPair.ToString());
        Assert.Equal(rate.BidAsk.Bid, rate.BidAsk.Ask);
        return rate.BidAsk.Bid;
    }

    private async Task ThereIsNoPriceAsync(string explorer, string coinPaprika)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PriceAsync());
        Assert.Equal($"No usable ZANO price (Zano's explorer: {explorer}, CoinPaprika: {coinPaprika}).", error.Message);
    }

    [Fact]
    public async Task ThePriceComesFromTheExplorer()
    {
        Assert.Equal(2.33m, await PriceAsync());
    }

    public static TheoryData<string, string> UnusableAnswersOfTheExplorer => new()
    {
        { """{"success":false,"data":{"usd":2.33,"usd_24h_change":4.79}}""", "an answer without a ZANO price" },
        { """{"data":{"usd":2.33,"usd_24h_change":4.79}}""", "an answer without a ZANO price" },
        { """{"success":true}""", "an answer without a ZANO price" },
        { """{"success":true,"data":{"usd":null,"usd_24h_change":4.79}}""", "an answer without a ZANO price" },
        { """{"success":true,"data":{"usd":0,"usd_24h_change":4.79}}""", "an answer without a ZANO price" },
        { """{"success":true,"data":{"usd":-2.33,"usd_24h_change":4.79}}""", "an answer without a ZANO price" },
        { """{"success":true,"data":{"usd":2.33,"usd_24h_change":null}}""", "an answer without a ZANO price" },
        { """{"success":true,"data":{"usd":2.33}}""", "an answer without a ZANO price" },
        { """{"success":true,"data":{"usd":2.33,"usd_24h_change":4.79,"zano_price":1,"fiat_prices":{"usd":2.27}}}""", "an answer that contradicts itself" },
        { """{"success":true,"data":{"usd":0.999,"usd_24h_change":-0.02,"zano_price":0.43,"fiat_prices":{"usd":0.999}}}""", "an answer that contradicts itself" },
        { """{"success":false,"data":"Asset not found"}""", "an answer that the plugin cannot read" },
        { """{"success":true,"data":{"usd":1e40,"usd_24h_change":4.79}}""", "an answer that the plugin cannot read" },
        { """{"success":true,"data":{"usd":"soon","usd_24h_change":4.79}}""", "an answer that the plugin cannot read" },
        { """[2.33]""", "an answer that the plugin cannot read" },
        { """<html>Just a moment...</html>""", "an answer that the plugin cannot read" },
        { "", "an answer that the plugin cannot read" }
    };

    [Theory]
    [MemberData(nameof(UnusableAnswersOfTheExplorer))]
    public async Task AnUnusableAnswerOfTheExplorerIsReplacedAtOnce(string answer, string problem)
    {
        _services.Explorer = () => FakePriceServices.Json(answer);
        Assert.Equal(2.28m, await PriceAsync());

        _services.CoinPaprika = () => Status(HttpStatusCode.TooManyRequests);
        _clock.Advance(TimeSpan.FromMinutes(31));
        await ThereIsNoPriceAsync(problem, "HTTP 429");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task AnErrorOfTheExplorerIsReplacedAtOnce(HttpStatusCode status)
    {
        _services.Explorer = () => FakePriceServices.Json("""{"success":true,"data":{"usd":2.33,"usd_24h_change":4.79}}""", status);
        Assert.Equal(2.28m, await PriceAsync());
    }

    [Fact]
    public async Task AnExplorerThatCannotBeReachedIsReplacedAtOnce()
    {
        _services.Explorer = () => throw new HttpRequestException("Connection refused");
        Assert.Equal(2.28m, await PriceAsync());
    }

    [Fact]
    public async Task FieldsThatThePluginDoesNotNeedMayBeMissing()
    {
        _services.Explorer = () => FakePriceServices.Json("""{"success":true,"data":{"usd":2.33,"usd_24h_change":0}}""");
        Assert.Equal(2.33m, await PriceAsync());
    }

    [Fact]
    public async Task APriceOfCoinPaprikaCountsUntilItIsHalfAnHourOld()
    {
        _services.Explorer = () => Status(HttpStatusCode.BadGateway);
        _services.CoinPaprika = () => _services.CoinPaprikaSays(2.28m, TimeSpan.FromMinutes(8));
        Assert.Equal(2.28m, await PriceAsync());

        // Its calls fail from now on. BTCPay goes on asking for a price.
        _services.CoinPaprika = () => Status(HttpStatusCode.TooManyRequests);
        for (var minute = 1; minute <= 22; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(2.28m, await PriceAsync());
        }
        _clock.Advance(TimeSpan.FromMinutes(1));
        await ThereIsNoPriceAsync("HTTP 502", "HTTP 429");
        Assert.Equal(5, _services.CoinPaprikaCalls);
    }

    [Fact(Timeout = 30_000)]
    public async Task AHangingServiceLeavesTimeForTheOther()
    {
        _services.Explorer = null;
        var price = PriceAsync(TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromSeconds(4.9));
        Assert.False(price.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(0.1));
        Assert.Equal(2.28m, await price);

        // From now on both are asked at the same time. BTCPay gives all its sources together 20 seconds.
        _services.CoinPaprika = null;
        _clock.Advance(TimeSpan.FromMinutes(31));
        var none = ThereIsNoPriceAsync(NoAnswer, NoAnswer);
        _clock.Advance(TimeSpan.FromSeconds(5));
        await none;
    }

    [Fact]
    public async Task APriceThatIsNoLongerRenewedIsReplacedAndComesBackWithTheFirstNewOne()
    {
        Assert.Equal(2.33m, await PriceAsync());
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(2.33m, await PriceAsync());
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2.28m, await PriceAsync());

        // In a long fault BTCPay asks only every five and a half minutes. That must be enough to come back.
        _clock.Advance(TimeSpan.FromMinutes(5.5));
        Assert.Equal(2.28m, await PriceAsync());
        _clock.Advance(TimeSpan.FromMinutes(5.5));
        _services.Explorer = () => FakePriceServices.ExplorerSays(2.33m, 4.81);
        Assert.Equal(2.33m, await PriceAsync());
        _clock.Advance(TimeSpan.FromMinutes(5.5));
        Assert.Equal(2.33m, await PriceAsync());
    }

    [Fact]
    public async Task APriceInWholeCentsMayStandStillAsLongAsItsChangeMoves()
    {
        for (var minute = 0; minute < 600; minute++)
        {
            var change = 4.79 + (minute / 1000.0);
            _services.Explorer = () => FakePriceServices.ExplorerSays(2.33m, change);
            Assert.Equal(2.33m, await PriceAsync());
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task APriceThatIsStuckAtItsOriginEndsWhenItsChangeOfTheDayReachesZero()
    {
        // The change moves on for a day, because the price of the day before does. After that it is zero and stays zero.
        for (var minute = 0; minute < 24 * 60; minute += 5)
        {
            var change = 4.79 * (1 - (minute / 1440.0));
            _services.Explorer = () => FakePriceServices.ExplorerSays(2.33m, change);
            Assert.Equal(2.33m, await PriceAsync());
            _clock.Advance(TimeSpan.FromMinutes(5));
        }
        _services.Explorer = () => FakePriceServices.ExplorerSays(2.33m, 0);
        Assert.Equal(2.33m, await PriceAsync());
        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(2.28m, await PriceAsync());
    }

    [Fact]
    public async Task AWrongClockOfTheServerChangesNothing()
    {
        Assert.Equal(2.33m, await PriceAsync());
        _clock.WallClockError = TimeSpan.FromDays(3);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2.33m, await PriceAsync());

        // CoinPaprika's price is three days old by the clock of the server, and new by its own.
        _services.Explorer = () => FakePriceServices.Json("{}");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2.28m, await PriceAsync());

        // A clock that goes back must not keep a stuck price alive.
        _services.Explorer = () => FakePriceServices.ExplorerSays(2.33m, 4.79);
        _clock.WallClockError = TimeSpan.FromDays(-3);
        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(2.28m, await PriceAsync());
    }

    [Fact(Timeout = 30_000)]
    public async Task ACallerWhoGivesUpDoesNotEndTheRoundOfTheOthers()
    {
        _services.Explorer = null;
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var first = PriceAsync(impatient.Token);
        var second = PriceAsync();
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);

        // Somebody who comes later joins the same round, and everybody gets its price.
        var third = PriceAsync();
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2.28m, await second);
        Assert.Equal(2.28m, await third);
        Assert.Equal((1, 1), (_services.ExplorerCalls, _services.CoinPaprikaCalls));
    }

    [Fact(Timeout = 30_000)]
    public async Task ARoundGoesOnWhenItsOnlyCallerGivesUp()
    {
        _services.Explorer = null;
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var only = PriceAsync(impatient.Token);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => only);
        var later = PriceAsync();
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(2.28m, await later);
        Assert.Equal(1, _services.ExplorerCalls);
    }

    [Fact]
    public async Task WaitingInvoicesShareOneFailedRound()
    {
        _services.Explorer = () => Status(HttpStatusCode.BadGateway);
        _services.CoinPaprika = () => Status(HttpStatusCode.BadGateway);
        for (var invoice = 0; invoice < 60; invoice++)
        {
            await ThereIsNoPriceAsync("HTTP 502", "HTTP 502");
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal((6, 1), (_services.ExplorerCalls, _services.CoinPaprikaCalls));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    public async Task CoinPaprikaGetsNoMoreThan288CallsADayFromBothSources(HttpStatusCode status)
    {
        _services.Explorer = () => Status(HttpStatusCode.BadGateway);
        _services.CoinPaprika = () => status == HttpStatusCode.OK ? _services.CoinPaprikaSays(2.28m) : Status(status);
        for (var round = 0; round < 24 * 60 * 2; round++)
        {
            foreach (var provider in new IRateProvider[] { _provider, _coinPaprika })
            {
                var rates = await Record.ExceptionAsync(() => provider.GetRatesAsync(Token));
                Assert.Equal(status == HttpStatusCode.OK, rates is null);
            }
            _clock.Advance(TimeSpan.FromSeconds(30));
        }
        Assert.Equal(288, _services.CoinPaprikaCalls);
    }
}