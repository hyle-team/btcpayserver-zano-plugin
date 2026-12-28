using System;
using System.Net.Http;
using System.Threading.Tasks;

using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zano.Services;

// Zano's block explorer gives the price in whole cents and its change over 24 hours, but not when it was renewed.
public class ZanoExplorerPrice(HttpClient httpClient, TimeProvider time)
{
    internal const string Url = "https://explorer.zano.org/api/price";

    // Price and change together are renewed about once a minute. The price alone is no sign of life, because in whole cents it can stand still for
    // more than an hour. Neither is the rest of the answer, because the other currencies in it are renewed on their own.
    internal static readonly TimeSpan RenewalLimit = TimeSpan.FromMinutes(10);

    private (decimal Price, double Change) _last;
    private long _firstSeen;

    public Task<ZanoPriceAnswer> AskAsync() => ZanoPriceRequest.SendAsync(httpClient, Url, time, Read);

    private ZanoPriceAnswer Read(JObject answer, DateTimeOffset _)
    {
        var data = answer["data"];
        var price = data?["usd"]?.Value<decimal?>();
        var change = data?["usd_24h_change"]?.Value<double?>();
        if (answer["success"]?.Value<bool?>() is not true || price is not > 0m || change is null)
        {
            return new ZanoPriceAnswer(0m, "an answer without a ZANO price");
        }

        // The answer has the price twice, and the price of ZANO in ZANO.
        if (IsOff(data["fiat_prices"]?["usd"]?.Value<decimal?>(), price.Value) || IsOff(data["zano_price"]?.Value<decimal?>(), 1m))
        {
            return new ZanoPriceAnswer(0m, "an answer that contradicts itself");
        }

        if (_last != (price.Value, change.Value))
        {
            _last = (price.Value, change.Value);
            _firstSeen = time.GetTimestamp();
        }
        return time.GetElapsedTime(_firstSeen) > RenewalLimit
            ? new ZanoPriceAnswer(0m, "a price that is no longer renewed")
            : new ZanoPriceAnswer(price.Value);
    }

    private static bool IsOff(decimal? value, decimal expected) => value is not null && Math.Abs(value.Value - expected) > expected / 100m;
}