using System.Net;

using BTCPayServer.Plugins.Zano.Configuration;
using BTCPayServer.Plugins.Zano.Services;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

public class ZanoPriceWatchTests
{
    private readonly PriceServer _server = new();

    [Fact]
    public async Task NothingIsShownWhileThePriceIsFine()
    {
        await _server.RunAsync(24 * 60);
        Assert.Empty(_server.Seen);
        Assert.Equal((1440, 24), (_server.Services.ExplorerCalls, _server.Services.CoinPaprikaCalls));
    }

    [Fact]
    public async Task AnExplorerThatIsDownIsShownAfterTenMinutesUntilItIsBack()
    {
        await _server.RunAsync(5);
        _server.ExplorerIsDown = true;
        await _server.RunAsync(10);
        Assert.Equal(2.28m, _server.Price);
        Assert.Null(_server.Shown);

        await _server.RunAsync(1);
        Assert.Equal("Since 28 Dec 14:05 UTC, Zano's explorer gives no usable ZANO price (no answer). New invoices use the price of CoinPaprika. " +
                     "You do not need to do anything, the plugin goes back to the explorer by itself.", _server.Shown);

        await _server.RunAsync(24 * 60);
        Assert.Equal(2.28m, _server.Price);
        Assert.StartsWith("Since 28 Dec 14:05 UTC, Zano's explorer gives no usable", _server.Shown);

        _server.ExplorerIsDown = false;
        await _server.RunAsync(1);
        Assert.Equal(2.30m, _server.Price);
        Assert.Null(_server.Shown);
        Assert.Equal([ZanoPriceOddity.ExplorerNotUsable], _server.Notified);
    }

    [Fact]
    public async Task APriceThatIsNoLongerRenewedIsShownWithTheReason()
    {
        await _server.RunAsync(5);
        _server.ExplorerIsStuck = true;
        await _server.RunAsync(22);
        Assert.Contains("(a price that is no longer renewed)", _server.Shown);
    }

    [Fact]
    public async Task SingleFailedCallsAreNotShown()
    {
        for (var i = 0; i < 200; i++)
        {
            await _server.RunAsync(7);
            _server.ExplorerIsDown = true;
            await _server.RunAsync(1);
            _server.ExplorerIsDown = false;
        }
        Assert.Empty(_server.Seen);
    }

    [Fact]
    public async Task AFailedCallBeforeAPauseIsNotShown()
    {
        // BTCPay stops asking when no store has used the price for a day. The last answer before that says nothing about the time after it.
        await _server.RunAsync(5);
        _server.ExplorerIsDown = true;
        await _server.RunAsync(1);
        _server.IsInUse = false;
        await _server.RunAsync(60);
        Assert.Empty(_server.Seen);
    }

    [Fact]
    public async Task GoingBackAndForthIsOneIncident()
    {
        await _server.RunAsync(5);
        for (var i = 0; i < 200; i++)
        {
            _server.ExplorerIsDown = true;
            await _server.RunAsync(4);
            if (i >= 2)
            {
                Assert.StartsWith("Since 28 Dec 14:05 UTC, Zano's explorer gives no usable", _server.Shown);
            }
            _server.ExplorerIsDown = false;
            await _server.RunAsync(2);
            Assert.Null(_server.Shown);
        }
        Assert.Equal([ZanoPriceOddity.ExplorerNotUsable], _server.Notified);
    }

    [Fact]
    public async Task AfterSixQuietHoursItIsANewIncident()
    {
        await _server.RunAsync(5);
        foreach (var (quietMinutes, notifications) in new[] { (340, 1), (340, 1), (370, 2) })
        {
            _server.ExplorerIsDown = true;
            await _server.RunAsync(20);
            _server.ExplorerIsDown = false;
            await _server.RunAsync(quietMinutes);
            _server.ExplorerIsDown = true;
            await _server.RunAsync(20);
            _server.ExplorerIsDown = false;
            await _server.RunAsync(20);
            Assert.Equal(notifications, _server.Notified.Count);
        }
    }

    [Fact]
    public async Task WithoutAnyPriceItIsShownAfterFiveMinutes()
    {
        _server.CoinPaprikaRefuses = true;
        await _server.RunAsync(5);
        _server.ExplorerIsDown = true;
        await _server.RunAsync(5);
        Assert.Null(_server.Price);
        Assert.Null(_server.Shown);
        await _server.RunAsync(1);
        Assert.Equal("Since 28 Dec 14:05 UTC there is no ZANO price, because no source gives a usable one (Zano's explorer: no answer, CoinPaprika: HTTP " +
                     "429). New invoices in dollars, euros and other currencies cannot offer ZANO. It comes back by itself. If this lasts, a server " +
                     "admin should check that the server can reach explorer.zano.org and api.coinpaprika.com.", _server.Shown);

        // With a price again, the rest of the incident is less serious. It is shown, and nobody gets another message.
        await _server.RunAsync(120);
        _server.CoinPaprikaRefuses = false;
        await _server.RunAsync(11);
        Assert.Equal(2.28m, _server.Price);
        Assert.StartsWith("Since 28 Dec 14:05 UTC, Zano's explorer gives no usable ZANO price", _server.Shown);
        _server.ExplorerIsDown = false;
        await _server.RunAsync(2);
        Assert.Null(_server.Shown);
        Assert.Equal([ZanoPriceOddity.NoPrice], _server.Notified);
    }

    [Fact]
    public async Task AnIncidentThatGetsMoreSeriousIsToldAgain()
    {
        await _server.RunAsync(5);
        _server.ExplorerIsDown = true;
        await _server.RunAsync(60);
        _server.CoinPaprikaRefuses = true;

        // Its last price counts until it is half an hour old.
        await _server.RunAsync(24);
        Assert.Equal(2.28m, _server.Price);
        await _server.RunAsync(20);
        Assert.Null(_server.Price);
        Assert.StartsWith("Since 28 Dec 15:31 UTC there is no ZANO price", _server.Shown);
        Assert.Equal([ZanoPriceOddity.ExplorerNotUsable, ZanoPriceOddity.NoPrice], _server.Notified);
    }

    [Fact]
    public async Task ACoinPaprikaThatFailsIsNotShown()
    {
        _server.CoinPaprikaRefuses = true;
        await _server.RunAsync(24 * 60);
        Assert.Equal(2.30m, _server.Price);
        Assert.Empty(_server.Seen);
        Assert.Equal(24, _server.Services.CoinPaprikaCalls);
    }

    [Fact]
    public async Task SourcesThatAreFarApartAreShownAfterTheSecondComparison()
    {
        await _server.RunAsync(15);
        _server.ExplorerPrice = 2.90m;
        await _server.RunAsync(10);
        Assert.Null(_server.Shown);
        await _server.RunAsync(1);
        Assert.Equal("Since 28 Dec 14:15 UTC, the two sources of the ZANO price are 27% apart: Zano's explorer says 2.90 dollars, CoinPaprika 2.28. New " +
                     "invoices use the explorer's price. Compare it with an exchange. If it is wrong, a server admin can switch ZANO off for the store " +
                     "until this notice is gone.", _server.Shown);

        // The explorer is the source of truth, so its price stays. The jump itself, more than 25%, is the same incident.
        await _server.RunAsync(24 * 60);
        Assert.Equal(2.90m, _server.Price);
        Assert.StartsWith("Since 28 Dec 14:15 UTC, the two sources", _server.Shown);
        Assert.Equal([ZanoPriceOddity.SourcesApart], _server.Notified);
        Assert.InRange(_server.Services.CoinPaprikaCalls, 140, 150);

        _server.ExplorerPrice = 2.40m;
        await _server.RunAsync(12);
        Assert.Null(_server.Shown);
    }

    [Theory]
    [InlineData(2.90, 2.28)]
    [InlineData(1.80, 2.28)]
    public async Task TheDirectionMakesNoDifference(double explorer, double coinPaprika)
    {
        _server.ExplorerPrice = (decimal)explorer;
        _server.CoinPaprikaPrice = (decimal)coinPaprika;
        await _server.RunAsync(12);
        Assert.Contains("% apart", _server.Shown);
    }

    [Fact]
    public async Task NobodyIsToldThatTheSourcesAreApartWhenCoinPaprikaStopsAnswering()
    {
        _server.ExplorerPrice = 2.90m;
        await _server.RunAsync(30);
        Assert.Contains("% apart", _server.Shown);
        _server.CoinPaprikaRefuses = true;
        await _server.RunAsync(45);
        Assert.Null(_server.Shown);
    }

    [Fact]
    public async Task AMoveOfTheMarketThatCoinPaprikaFollowsLaterIsNotShown()
    {
        await _server.RunAsync(15);
        _server.ExplorerPrice = 2.80m;
        await _server.RunAsync(8);
        _server.CoinPaprikaPrice = 2.79m;
        await _server.RunAsync(180);
        Assert.Empty(_server.Seen);
    }

    [Fact]
    public async Task AnUnusuallyBigMoveIsShownUntilAnHourHasPassed()
    {
        await _server.RunAsync(15);
        _server.ExplorerPrice = 3.00m;
        _server.CoinPaprikaPrice = 2.98m;
        await _server.RunAsync(25);
        Assert.Null(_server.Shown);
        await _server.RunAsync(1);
        Assert.Equal("The ZANO price of Zano's explorer moved from 2.30 to 3.00 dollars within an hour (28 Dec 14:15 UTC). New invoices use the new price. " +
                     "Compare it with an exchange before you hand over expensive goods.", _server.Shown);
        Assert.Equal(3.00m, _server.Price);
        await _server.RunAsync(35);
        Assert.Null(_server.Shown);
        Assert.Equal([ZanoPriceOddity.BigMove], _server.Notified);
    }

    [Fact]
    public async Task APriceThatJumpsAndComesBackHasMovedTwice()
    {
        foreach (var (price, minutes) in new[] { (2.30m, 10), (2.31m, 5), (3.00m, 20), (2.99m, 10) })
        {
            _server.ExplorerPrice = price;
            _server.CoinPaprikaPrice = price - 0.02m;
            await _server.RunAsync(minutes);
        }
        Assert.Contains("moved from 2.30 to 2.99 dollars within an hour (28 Dec 14:15 UTC)", _server.Shown);

        _server.ExplorerPrice = 2.31m;
        _server.CoinPaprikaPrice = 2.29m;
        await _server.RunAsync(1);
        Assert.Contains("moved from 3.00 to 2.31 dollars within an hour (28 Dec 14:45 UTC)", _server.Shown);
        await _server.RunAsync(60);
        Assert.Null(_server.Shown);
        Assert.Equal([ZanoPriceOddity.BigMove], _server.Notified);
    }

    [Fact]
    public async Task AWrongPriceIsOneNoticeAlsoRightAfterAComparison()
    {
        await _server.RunAsync(1);
        _server.ExplorerPrice = 4.60m;
        await _server.RunAsync(180);
        Assert.Equal([ZanoPriceOddity.SourcesApart], _server.Notified);
    }

    [Fact]
    public async Task AStepIsComparedOnce()
    {
        await _server.RunAsync(30);
        Assert.Equal(1, _server.Services.CoinPaprikaCalls);
        _server.ExplorerPrice = 2.60m;
        await _server.RunAsync(1);
        Assert.Equal(2, _server.Services.CoinPaprikaCalls);
        await _server.RunAsync(59);
        Assert.Equal(2, _server.Services.CoinPaprikaCalls);
        await _server.RunAsync(1);
        Assert.Equal(3, _server.Services.CoinPaprikaCalls);
    }

    [Fact]
    public async Task WithoutAStoreThatAsksForThePriceNothingIsShownOrAsked()
    {
        await _server.RunAsync(5);
        _server.ExplorerIsDown = true;
        await _server.RunAsync(20);
        Assert.NotNull(_server.Shown);

        _server.IsInUse = false;
        await _server.RunAsync(11);
        Assert.Null(_server.Shown);
        var calls = _server.Services.CoinPaprikaCalls;
        await _server.RunAsync(24 * 60);
        Assert.Equal(calls, _server.Services.CoinPaprikaCalls);

        // What was a day ago says nothing about today.
        _server.IsInUse = true;
        await _server.RunAsync(9);
        Assert.Null(_server.Shown);
        await _server.RunAsync(3);
        Assert.StartsWith("Since 29 Dec 14:36 UTC", _server.Shown);
    }

    [Fact]
    public async Task AWrongClockOfTheServerRaisesNoAlarm()
    {
        await _server.RunAsync(5);
        _server.Clock.WallClockError = TimeSpan.FromDays(2);
        await _server.RunAsync(30);
        _server.Clock.WallClockError = TimeSpan.FromDays(-2);
        await _server.RunAsync(30);
        Assert.Empty(_server.Seen);
    }

    [Theory]
    [InlineData(1e18, 1e-11)]
    [InlineData(0.01, 2.28)]
    public async Task AnAbsurdPriceDoesNoHarm(double explorer, double coinPaprika)
    {
        await _server.RunAsync(5);
        _server.ExplorerPrice = (decimal)explorer;
        _server.CoinPaprikaPrice = (decimal)coinPaprika;
        await _server.RunAsync(30);
        Assert.Equal((decimal)explorer, _server.Price);
        Assert.Contains("% apart", _server.Shown);
    }

    [Fact]
    public async Task AServerWithoutZanoIsLeftAlone()
    {
        var clock = new TestClock();
        var services = new FakePriceServices(clock);
        var coinPaprika = services.CoinPaprikaProvider();
        var watch = new ZanoPriceWatch(coinPaprika, clock);
        var notices = new ZanoPriceNotices(watch, new ZanoConfiguration(), null!, null!, null!, null!, null!, clock);
        watch.Follow(new ZanoPriceAnswer(0m, "no answer"), new ZanoPriceAnswer(0m, "no price"));
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.NotNull(watch.Notice);

        await notices.Do(TestContext.Current.CancellationToken);

        Assert.Null(notices.Shown);
        Assert.Equal(0, services.CoinPaprikaCalls);
    }

    // Days with faults, moves of the market and pauses in random order. The rules below come from what a shop may expect and are checked against
    // the whole history, not against the state of the plugin.
    [Fact]
    public async Task RandomDaysKeepThePromises()
    {
        var kinds = new HashSet<ZanoPriceOddity>();
        for (var seed = 0; seed < 25; seed++)
        {
            var server = new PriceServer();
            var random = new Random(seed);
            var history = new List<Minute>();
            var fault = "";
            var good = 2.30m;
            var left = 0;
            for (var minute = 0; minute < 3 * 24 * 60; minute++)
            {
                if (left-- <= 0)
                {
                    fault = random.Next(3) == 0 ? "" : new[] { "down", "stuck", "wrong", "refused", "both", "flips", "jump", "quiet", "clock" }[random.Next(9)];
                    left = new[] { 1, 4, 12, 45, 200, 700 }[random.Next(6)];
                    if (fault == "jump")
                    {
                        good *= good > 2.30m ? 0.7m : 1.4m;
                    }
                }
                good = Math.Round(good * (1 + (decimal)((random.NextDouble() - 0.5) * 0.004)), 4);
                var off = fault == "flips" ? minute % 3 == 0 : fault is "down" or "both";
                server.ExplorerPrice = Math.Round(fault == "wrong" ? good * 1.5m : good, 2);
                server.CoinPaprikaPrice = good + 0.00005m; // never the same number as the explorer's, which has two decimals
                server.ExplorerIsDown = off;
                server.ExplorerIsStuck = fault == "stuck";
                server.CoinPaprikaRefuses = fault is "refused" or "both";
                server.IsInUse = fault != "quiet";
                server.Clock.WallClockError = fault == "clock" ? TimeSpan.FromHours(random.Next(-50, 50)) : TimeSpan.Zero;
                var asked = server.Asked;
                await server.RunAsync(1);
                history.Add(new Minute(fault, off, server.Asked > asked, server.Price, server.PriceIsFromExplorer, server.Notice?.Oddity, server.NoticeCameWith, server.Notified.Count));
                Check(history, $"seed {seed}, minute {minute}, {fault}");
                if (server.Notice is { } notice)
                {
                    kinds.Add(notice.Oddity);
                }
            }
            Assert.InRange(server.Services.CoinPaprikaCalls, 1, 3 * 288);
        }
        Assert.Equal(4, kinds.Count);
    }

    // CameWith: the price that BTCPay had when the notice was made, and whether it was the explorer's.
    private sealed record Minute(string Fault, bool Down, bool Asked, decimal? Price, bool FromExplorer, ZanoPriceOddity? Shown,
        (decimal? Price, bool FromExplorer) CameWith, int Notified)
    {
        public bool IsBad => Fault is "down" or "both" or "stuck" or "flips";
    }

    private static void Check(List<Minute> history, string at)
    {
        var now = history[^1];
        List<Minute> Last(int minutes) => history.GetRange(Math.Max(0, history.Count - minutes), Math.Min(minutes, history.Count));

        // The price is the explorer's whenever it has a usable one, whatever CoinPaprika says. There is none only when CoinPaprika had failed too.
        if (now.Asked && now.Fault is ("" or "refused" or "jump" or "clock" or "wrong"))
        {
            Assert.True(now.FromExplorer, at);
        }
        if (now.Asked && now.Down)
        {
            Assert.False(now.FromExplorer, at);
        }
        if (now.Asked && now.Price is null)
        {
            Assert.True(Last(40).Any(m => m.Fault is "refused" or "both"), at);
        }

        // What is shown fits to the price that the invoices get.
        switch (now.Shown)
        {
            case ZanoPriceOddity.ExplorerNotUsable:
                Assert.False(now.CameWith.FromExplorer, at);
                // It has gone on for ten minutes, seen at both ends.
                Assert.True(Last(40).FindLastIndex(m => m.Asked && m.IsBad) - Last(40).FindIndex(m => m.Asked && m.IsBad) >= 9, at);
                break;
            case ZanoPriceOddity.NoPrice:
                Assert.True(now.CameWith.Price is null, at);
                break;
            case ZanoPriceOddity.SourcesApart or ZanoPriceOddity.BigMove:
                Assert.True(now.CameWith.FromExplorer, at);
                Assert.True(Last(90).Any(m => m.Fault is "wrong" or "jump"), at);
                break;
        }

        // Nothing is shown when nothing was odd for a while, and what has lasted for a while is shown.
        if (Last(90) is { Count: 90 } calm && calm.All(m => m.Fault is "" or "refused" or "clock"))
        {
            Assert.True(now.Shown is null, at);
        }
        if (Last(40) is { Count: 40 } broken && broken.All(m => m.Down))
        {
            var noPrice = broken.TakeLast(12).All(m => m.Price is null);
            Assert.True(now.Shown == ZanoPriceOddity.NoPrice || (now.Shown == ZanoPriceOddity.ExplorerNotUsable && !noPrice), at);
        }
        if (Last(100) is { Count: 100 } wrong && wrong.All(m => m.Fault == "wrong"))
        {
            Assert.True(now.Shown == ZanoPriceOddity.SourcesApart, at);
        }

        // One message for an incident, and one more for each step up. Six hours without a notice end an incident.
        var toldBefore = history.Count > 1 ? history[^2].Notified : 0;
        var sixHours = Last(361).SkipLast(1).Where(m => m.Shown is not null).ToList();
        if (now.Notified > toldBefore)
        {
            Assert.Equal(toldBefore + 1, now.Notified);
            Assert.True(now.Shown is not null && sixHours.All(m => m.Shown < now.Shown), at);
        }
        else if (now.Shown is not null)
        {
            Assert.True(sixHours.Count > 0, at);
        }
    }

    // A server with BTCPay and the plugin, as far as the price goes. BTCPay asks a minute after a good answer, and after an error with pauses that
    // grow from ten seconds to five minutes. The plugin looks after the price once a minute.
    private sealed class PriceServer
    {
        private readonly ZanoPriceWatch _watch;
        private readonly ZanoExplorerRateProvider _provider;
        private readonly List<(DateTimeOffset RealTime, DateTimeOffset At, decimal Price)> _explorerPrices = [];
        private double _change = 4.79;
        private long _asked = long.MinValue / 2;
        private TimeSpan _pause;
        private TimeSpan _errorPause = TimeSpan.FromSeconds(10);

        public PriceServer()
        {
            Services = new FakePriceServices(Clock);
            Services.Explorer = () => ExplorerIsDown
                ? throw new HttpRequestException("Connection refused")
                : FakePriceServices.ExplorerSays(ExplorerPrice, ExplorerIsStuck ? _change : (_change += 0.0001));
            Services.CoinPaprika = () => CoinPaprikaRefuses
                ? FakePriceServices.Json("{}", HttpStatusCode.TooManyRequests)
                : Services.CoinPaprikaSays(CoinPaprikaPrice);
            var coinPaprika = Services.CoinPaprikaProvider();
            _watch = new ZanoPriceWatch(coinPaprika, Clock);
            _provider = Services.ExplorerProvider(coinPaprika, _watch);
        }

        public TestClock Clock { get; } = new();
        public FakePriceServices Services { get; }
        public decimal ExplorerPrice { get; set; } = 2.30m;
        public decimal CoinPaprikaPrice { get; set; } = 2.28m;
        public bool ExplorerIsDown { get; set; }
        public bool ExplorerIsStuck { get; set; }
        public bool CoinPaprikaRefuses { get; set; }
        public bool IsInUse { get; set; } = true;

        public int Asked { get; private set; }
        public decimal? Price { get; private set; }
        public bool PriceIsFromExplorer { get; private set; }
        public ZanoPriceNotice? Notice { get; private set; }
        public (decimal? Price, bool FromExplorer) NoticeCameWith { get; private set; }
        public string? Shown => Notice?.Text;
        public List<ZanoPriceNotice> Seen { get; } = [];
        public List<ZanoPriceOddity> Notified { get; } = [];

        public async Task RunAsync(int minutes)
        {
            for (var half = 0; half < 2 * minutes; half++)
            {
                if (IsInUse && Clock.GetElapsedTime(_asked) >= _pause)
                {
                    await AskAsync();
                }
                if (half % 2 == 0)
                {
                    await _watch.CompareAsync();
                    Notice = _watch.Notice;
                    NoticeCameWith = (Price, PriceIsFromExplorer);
                    if (Notice is not null)
                    {
                        Assert.True(Notice.Oddity != ZanoPriceOddity.BigMove || IsTrueMove(Notice.Text), Notice.Text);
                        Seen.Add(Notice);
                        if (_watch.ShouldNotify(Notice))
                        {
                            Notified.Add(Notice.Oddity);
                        }
                    }
                }
                Clock.Advance(TimeSpan.FromSeconds(30));
            }
        }

        private async Task AskAsync()
        {
            Asked++;
            _asked = Clock.GetTimestamp();
            try
            {
                Price = Assert.Single(await _provider.GetRatesAsync(TestContext.Current.CancellationToken)).BidAsk.Bid;
                PriceIsFromExplorer = !ExplorerIsDown && Price == ExplorerPrice;
                if (PriceIsFromExplorer)
                {
                    _explorerPrices.Add((Clock.RealTime, Clock.GetUtcNow(), ExplorerPrice));
                }
                _pause = TimeSpan.FromMinutes(1);
                _errorPause = TimeSpan.FromSeconds(10);
            }
            catch (InvalidOperationException)
            {
                Price = null;
                PriceIsFromExplorer = false;
                _pause = _errorPause;
                _errorPause = TimeSpan.FromSeconds(Math.Min(300, _errorPause.TotalSeconds * 2));
            }
        }

        // The notice names a price that the explorer had within the last hour, and the minute in which it went more than 25% away from it.
        private bool IsTrueMove(string text)
        {
            static bool IsFar(decimal a, decimal b) => (double)Math.Max(a, b) / (double)Math.Min(a, b) > 1.25;
            var hour = _explorerPrices.TakeLast(61).Where(p => p.RealTime >= _explorerPrices[^1].RealTime.AddHours(-1)).ToList();
            return Enumerable.Range(1, hour.Count - 1).Any(i => hour.Take(i).Any(old => IsFar(old.Price, hour[i].Price) && !IsFar(old.Price, hour[i - 1].Price) &&
                text.Contains(FormattableString.Invariant($"moved from {old.Price:0.00} to {hour[^1].Price:0.00} dollars within an hour ({hour[i].At:d MMM HH:mm} UTC)"))));
        }
    }
}