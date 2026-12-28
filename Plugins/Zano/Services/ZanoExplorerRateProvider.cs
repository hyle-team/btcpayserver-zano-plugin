using System;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;

namespace BTCPayServer.Plugins.Zano.Services;

// The price source of the default rules: Zano's explorer, and CoinPaprika whenever the explorer's price cannot be used. BTCPay's rate rules
// cannot say "or", so the replacement has to be inside the source.
public class ZanoExplorerRateProvider : IRateProvider
{
    internal const string Id = "zanoexplorer";

    // Without a price, every new invoice asks at once. They share the result of one round for this time.
    internal static readonly TimeSpan Pause = TimeSpan.FromSeconds(10);

    private readonly ZanoExplorerPrice _explorer;
    private readonly ZanoCoinPaprikaRateProvider _coinPaprika;
    private readonly ZanoPriceWatch _watch;
    private readonly SharedCall<ZanoPriceAnswer> _round;
    private bool _explorerFailed;

    public ZanoExplorerRateProvider(ZanoExplorerPrice explorer, ZanoCoinPaprikaRateProvider coinPaprika, ZanoPriceWatch watch, TimeProvider time)
    {
        _explorer = explorer;
        _coinPaprika = coinPaprika;
        _watch = watch;
        _round = new SharedCall<ZanoPriceAnswer>(AskAsync, Pause, time);
    }

    public RateSourceInfo RateSourceInfo => new(Id, "Zano (explorer, CoinPaprika as fallback)", ZanoExplorerPrice.Url);

    public async Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken) => (await _round.GetAsync(cancellationToken)).ToRates();

    private async Task<ZanoPriceAnswer> AskAsync()
    {
        // As long as the explorer fails, both are asked at the same time, so that nobody waits for a hanging explorer first.
        var replacement = _explorerFailed ? _coinPaprika.AskAsync() : null;
        var explorer = await _explorer.AskAsync();
        _explorerFailed = !explorer.IsUsable;
        var result = explorer;
        if (!explorer.IsUsable)
        {
            var coinPaprika = await (replacement ?? _coinPaprika.AskAsync());
            result = coinPaprika.IsUsable
                ? coinPaprika
                : new ZanoPriceAnswer(0m, $"Zano's explorer: {explorer.Problem}, CoinPaprika: {coinPaprika.Problem}");
        }
        _watch.Follow(explorer, result);
        return result;
    }
}