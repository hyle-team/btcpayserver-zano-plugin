using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;

using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zano.Services;

// CoinPaprika's price, for stores that name it in a rate script of their own, and as the replacement when Zano's explorer has no usable price.
// CoinPaprika limits the number of calls, so it is asked rarely.
public class ZanoCoinPaprikaRateProvider : IRateProvider
{
    // Whoever asks, and whatever the answer was: 288 calls a day at most. A new price comes about every five minutes, and CoinPaprika's own
    // cache holds an answer for five more, so asking more often would not even help.
    internal static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    internal static readonly TimeSpan AgeLimit = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _time;
    private readonly SharedCall<ZanoPriceAnswer> _call;
    private (ZanoPriceAnswer Answer, long Received, TimeSpan Age)? _last;

    public ZanoCoinPaprikaRateProvider(HttpClient httpClient, TimeProvider time)
    {
        _time = time;
        _call = new SharedCall<ZanoPriceAnswer>(() => ZanoPriceRequest.SendAsync(httpClient, RateSourceInfo.Url, time, Read), Pause, time);
    }

    public RateSourceInfo RateSourceInfo => new(
        "zanocoinpaprika", "Zano (CoinPaprika)",
        "https://api.coinpaprika.com/v1/tickers/zano-zano");

    public async Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken) => (await AskAsync().WaitAsync(cancellationToken)).ToRates();

    // One failed call must not take ZANO off the invoices, so the last price counts until it is too old.
    internal async Task<ZanoPriceAnswer> AskAsync()
    {
        var answer = await _call.GetAsync(CancellationToken.None);
        return !answer.IsUsable && _last is { } last && last.Age + _time.GetElapsedTime(last.Received) <= AgeLimit ? last.Answer : answer;
    }

    private ZanoPriceAnswer Read(JObject ticker, DateTimeOffset now)
    {
        var price = ticker["quotes"]?["USD"]?["price"]?.Value<decimal?>();
        if (price is not > 0m)
        {
            return new ZanoPriceAnswer(0m, "an answer without a ZANO price");
        }
        if (now - (DateTimeOffset?)ticker["last_updated"] is not { } age || age > AgeLimit)
        {
            return new ZanoPriceAnswer(0m, "a price that is no longer renewed");
        }
        var answer = new ZanoPriceAnswer(price.Value);
        _last = (answer, _time.GetTimestamp(), age);
        return answer;
    }
}