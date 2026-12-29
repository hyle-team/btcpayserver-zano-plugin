using System.Globalization;
using System.Net;
using System.Text;

using BTCPayServer.Plugins.Zano.Services;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano.Services;

// Time under the control of a test, also for the timers behind the time limits.
internal sealed class TestClock : TimeProvider
{
    private readonly List<TestTimer> _timers = [];
    private TimeSpan _passed;

    // How far the wall clock of the server is off. The passing of time is not affected by it.
    public TimeSpan WallClockError { get; set; }

    public DateTimeOffset RealTime => new DateTimeOffset(2026, 12, 28, 14, 0, 0, TimeSpan.Zero) + _passed;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => RealTime + WallClockError;

    public override long GetTimestamp() => TimeSpan.TicksPerDay + _passed.Ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new TestTimer(this, () => callback(state));
        timer.Change(dueTime, period);
        lock (_timers)
        {
            _timers.Add(timer);
        }
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        var end = _passed + by;
        while (true)
        {
            TestTimer? next;
            lock (_timers)
            {
                next = _timers.Where(t => t.Due <= end).MinBy(t => t.Due);
            }
            if (next?.Due is not { } due)
            {
                break;
            }
            _passed = due > _passed ? due : _passed;
            next.Due = null;
            next.Fire();
        }
        _passed = end;
    }

    private sealed class TestTimer(TestClock clock, Action fire) : ITimer
    {
        public TimeSpan? Due { get; set; }

        public Action Fire { get; } = fire;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._passed + dueTime;
            return true;
        }

        public void Dispose()
        {
            lock (clock._timers)
            {
                clock._timers.Remove(this);
            }
            Due = null;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

// Zano's explorer and CoinPaprika, as a test wants them. Without a function a service never answers.
internal sealed class FakePriceServices(TestClock clock) : HttpMessageHandler
{
    public Func<HttpResponseMessage>? Explorer { get; set; }

    public Func<HttpResponseMessage>? CoinPaprika { get; set; }

    public int ExplorerCalls { get; private set; }

    public int CoinPaprikaCalls { get; private set; }

    public ZanoCoinPaprikaRateProvider CoinPaprikaProvider() => new(Client(), clock);

    public ZanoExplorerRateProvider ExplorerProvider(ZanoCoinPaprikaRateProvider? coinPaprika = null, ZanoPriceWatch? watch = null)
    {
        coinPaprika ??= CoinPaprikaProvider();
        return new(new ZanoExplorerPrice(Client(), clock), coinPaprika, watch ?? new ZanoPriceWatch(coinPaprika, clock), clock);
    }

    // Only the clock of the test ends a call. HttpClient's own limit runs on real time.
    private HttpClient Client() => new(this, false) { Timeout = Timeout.InfiniteTimeSpan };

    // The explorer's answer of 28 December 2026, shortened to four of its 51 currencies.
    public static HttpResponseMessage ExplorerSays(decimal usd, double change) => Json(string.Create(CultureInfo.InvariantCulture,
        $$$"""{"success":true,"data":{"name":"Zano","usd":{{{usd}}},"zano_price":1,"usd_24h_change":{{{change:R}}},"fiat_prices":{"eur":{{{usd * 0.94m}}},"usd":{{{usd}}},"sats":4686.13,"jpy":{{{usd * 156m}}} } } }"""));

    public HttpResponseMessage CoinPaprikaSays(decimal usd, TimeSpan age = default)
    {
        var answer = Json(string.Create(CultureInfo.InvariantCulture,
            $$$"""{"id":"zano-zano","symbol":"ZANO","last_updated":"{{{clock.RealTime - age:yyyy-MM-ddTHH:mm:ssZ}}}","quotes":{"USD":{"price":{{{usd}}},"percent_change_24h":4.8} } }"""));
        answer.Headers.Date = clock.RealTime;
        return answer;
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("BTCPayServer-Zano", request.Headers.UserAgent.ToString());
        Func<HttpResponseMessage>? answer;
        switch (request.RequestUri?.AbsoluteUri)
        {
            case "https://explorer.zano.org/api/price":
                ExplorerCalls++;
                answer = Explorer;
                break;
            case "https://api.coinpaprika.com/v1/tickers/zano-zano":
                CoinPaprikaCalls++;
                answer = CoinPaprika;
                break;
            default:
                throw new InvalidOperationException($"Unexpected address {request.RequestUri}");
        }
        if (answer is null)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        return answer!();
    }
}