using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Rating;

using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Zano.Services;

// The ZANO price in dollars that a service gives, or what it gave instead. Shops read the problem, so it is always a text of our own and
// never one from the answer.
public sealed record ZanoPriceAnswer(decimal Price, string Problem = null)
{
    public bool IsUsable => Problem is null;

    internal PairRate[] ToRates() => IsUsable
        ? [new PairRate(new CurrencyPair("ZANO", "USD"), new BidAsk(Price))]
        : throw new InvalidOperationException($"No usable ZANO price ({Problem}).");
}

internal static class ZanoPriceRequest
{
    // BTCPay gives all its price sources together 20 seconds. A service that hangs must leave enough of them for the other one.
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(5);

    public static async Task<ZanoPriceAnswer> SendAsync(HttpClient httpClient, string url, TimeProvider time, Func<JObject, DateTimeOffset, ZanoPriceAnswer> read)
    {
        using var limit = new CancellationTokenSource(TimeLimit, time);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("BTCPayServer-Zano");
            using var response = await httpClient.SendAsync(request, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new ZanoPriceAnswer(0m, $"HTTP {(int)response.StatusCode}");
            }
            var answer = JObject.Parse(await response.Content.ReadAsStringAsync(limit.Token));
            // The time of the service itself, so that a wrong clock of this server does not make its price look old.
            return read(answer, response.Headers.Date ?? time.GetUtcNow());
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException)
        {
            return new ZanoPriceAnswer(0m, "no answer");
        }
        catch (Exception)
        {
            return new ZanoPriceAnswer(0m, "an answer that the plugin cannot read");
        }
    }
}