using BTCPayServer.Hosting;
using BTCPayServer.Plugins.UnitTests.Zano.Services;
using BTCPayServer.Plugins.Zano;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using NBitcoin;

using NBXplorer;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano;

// Registers the plugin as BTCPay does and asks BTCPay's own rule engine for prices.
public class ZanoRateRulesTests
{
    private const string PeggedId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string FixedId = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private const string Assets = $"PEG|{PeggedId}|6|Pegged|pegged_usd;FIX|{FixedId}|8|Fixed|fixed_usd|0.50";

    // One Bitcoin in the currencies for which BTCPay recommends a source, and in one for which it does not.
    private static readonly Dictionary<string, decimal> Bitcoin = new()
    {
        { "USD", 50000m }, { "EUR", 47000m }, { "CAD", 71500m }, { "GBP", 39500m }, { "CHF", 43250m }, { "GTQ", 383000m }, { "CLF", 1290m },
        { "COP", 190000000m }, { "ARS", 81000000m }, { "JPY", 7800000m }, { "TRY", 2150000m }, { "UGX", 179000000m }, { "RSD", 5500000m },
        { "NGN", 72000000m }, { "NOK", 505000m }, { "CZK", 1149000m }, { "ZAR", 832000m }, { "INR", 4490000m }, { "PLN", 180000m }
    };

    // The coins that BTCPay's Kraken source has in dollars. The prices are made up, another one for each coin.
    private static readonly Dictionary<string, decimal> Coins =
        "ADA ALGO ATOM AVAX BCH DAI DASH DOT ETC ETH FIL LINK PAXG PYUSD SOL TRX USDC USDT XAUT XLM XRP ZEC".Split(' ')
            .Select((coin, i) => (Coin: coin, Price: 0.80m + i)).ToDictionary(c => c.Coin, c => c.Price);

    private readonly FakePriceServices _services;
    private readonly DefaultRulesCollection _defaultRules;
    private readonly List<IRateProvider> _sources;

    public ZanoRateRulesTests() : this(Assets)
    {
    }

    private ZanoRateRulesTests(string extraAssets)
    {
        var clock = new TestClock();
        _services = new FakePriceServices(clock) { Explorer = () => FakePriceServices.ExplorerSays(2.50m, 4.79) };
        _services.CoinPaprika = () => _services.CoinPaprikaSays(2.00m);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("ZANO_EXTRA_ASSETS", extraAssets)]).Build();
        var bootstrap = new ServiceCollection()
            .AddSingleton(new NBXplorerNetworkProvider(ChainName.Regtest))
            .AddSingleton<IConfiguration>(configuration)
            .BuildServiceProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddTransient(_ => new HttpClient(_services, false));
        // The other coins of a store, with the rules that BTCPay's Litecoin and the Monero plugin bring.
        services.AddSingleton(new DefaultRules(["LTC_X = LTC_BTC * BTC_X", "LTC_BTC = kraken(LTC_BTC)"]));
        services.AddSingleton(new DefaultRules(["XMR_X = XMR_BTC * BTC_X", "XMR_BTC = kraken(XMR_BTC)"]));
        BTCPayServerServices.RegisterExchangeRecommendations(services);
        new ZanoPlugin().Execute(new PluginServiceCollection(services, bootstrap));
        var provider = services.BuildServiceProvider();
        _defaultRules = new DefaultRulesCollection(provider.GetServices<DefaultRules>());
        _sources = provider.GetServices<IRateProvider>().ToList();
    }

    // Prices like those of BTCPay's sources: each has Bitcoin in the currencies that it is recommended for, and none has one currency in another.
    private ZanoRateRulesTests WithRecommendedSources()
    {
        foreach (var source in Recommended.GroupBy(r => r.Value, r => r.Key))
        {
            var pairs = source.ToDictionary(currency => $"BTC_{currency}", currency => Bitcoin[currency]);
            if (source.Key == "kraken")
            {
                pairs.Add("LTC_BTC", 0.002m);
                pairs.Add("XMR_BTC", 0.004m);
                foreach (var (coin, price) in Coins)
                {
                    pairs.Add($"{coin}_USD", price);
                }
            }
            _sources.Add(new FixedPrices(source.Key, pairs));
        }
        return this;
    }

    private Dictionary<string, string> Recommended => _defaultRules.RecommendedExchanges;

    private Task<decimal?> PriceAsync(string pair, string? preferredExchange = null) =>
        PriceAsync(pair, _defaultRules.WithPreferredExchange(preferredExchange));

    private async Task<decimal?> PriceAsync(string pair, RateRules rules)
    {
        var fetcher = new RateFetcher(new RateProviderFactory(null!, _sources));
        var result = await fetcher.FetchRate(CurrencyPair.Parse(pair), rules, null, TestContext.Current.CancellationToken);
        return result.BidAsk is null ? null : Math.Round(result.BidAsk.Bid, 12);
    }

    private static decimal Expect(decimal dollars, string currency) => Math.Round(dollars * Bitcoin[currency] / Bitcoin["USD"], 12);

    [Theory]
    [InlineData("ZANO", 2.50)]
    [InlineData("ZANOPEG", 1.00)]
    [InlineData("ZANOFIX", 0.50)]
    public async Task HaveAPriceInEveryCurrencyThatBtcPayRecommendsASourceFor(string code, double usd)
    {
        var dollars = (decimal)usd;
        WithRecommendedSources();
        Assert.True(Recommended.Count >= 18);
        foreach (var currency in Recommended.Keys)
        {
            Assert.Equal((currency, Expect(dollars, currency)), (currency, await PriceAsync($"{code}_{currency}")));
        }
        foreach (var (coin, price) in Coins)
        {
            Assert.Equal((coin, Math.Round(dollars / price, 12)), (coin, await PriceAsync($"{code}_{coin}")));
        }
        Assert.Equal(dollars / 50000m, await PriceAsync($"{code}_BTC"));
        Assert.Equal(dollars / 50000m * 100000000m, await PriceAsync($"{code}_SATS"));
        Assert.Null(await PriceAsync($"{code}_PLN"));
    }

    [Fact]
    public async Task HaveTheSameCurrenciesWhileCoinPaprikaReplacesTheExplorer()
    {
        WithRecommendedSources();
        _services.Explorer = () => FakePriceServices.Json("{}");
        foreach (var currency in Recommended.Keys)
        {
            Assert.Equal((currency, Expect(2.00m, currency)), (currency, await PriceAsync($"ZANO_{currency}")));
        }
    }

    [Theory]
    [InlineData("ZANO", 2.50)]
    [InlineData("ZANOPEG", 1.00)]
    [InlineData("ZANOFIX", 0.50)]
    public async Task HaveAPriceInEveryCurrencyOfAPreferredExchange(string code, double usd)
    {
        var dollars = (decimal)usd;
        _sources.Add(new FixedPrices("kraken", new() { ["BTC_USD"] = Bitcoin["USD"], ["USDT_USD"] = 1.25m }));
        _sources.Add(new FixedPrices("bitpay", Bitcoin.ToDictionary(b => $"BTC_{b.Key}", b => b.Value)));
        foreach (var currency in Bitcoin.Keys)
        {
            Assert.Equal((currency, Expect(dollars, currency)), (currency, await PriceAsync($"{code}_{currency}", "bitpay")));
        }

        // Many exchanges have Bitcoin in the currency of their country and not in dollars.
        _sources.Add(new FixedPrices("bitflyer", new() { ["BTC_JPY"] = Bitcoin["JPY"] }));
        Assert.Equal(Expect(dollars, "JPY"), await PriceAsync($"{code}_JPY", "bitflyer"));
        Assert.Equal(dollars, await PriceAsync($"{code}_USD", "bitflyer"));
        Assert.Equal(dollars / 1.25m, await PriceAsync($"{code}_USDT", "bitflyer"));
    }

    [Fact]
    public async Task AnInvoiceInZanoCanStillBePaidWithTheOtherCoins()
    {
        WithRecommendedSources();
        Assert.Equal(20000m, await PriceAsync("BTC_ZANO"));
        Assert.Equal(40m, await PriceAsync("LTC_ZANO"));
        Assert.Equal(80m, await PriceAsync("XMR_ZANO"));
        Assert.Equal(Math.Round(Coins["DASH"] / 2.50m, 12), await PriceAsync("DASH_ZANO"));
        Assert.Equal(1m, await PriceAsync("ZANO_ZANO"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bitflyer")]
    public async Task ZanoAndItsAssetsNeedNoBitcoinPriceBetweenThem(string? preferredExchange)
    {
        // No Bitcoin price in dollars, as when Kraken does not answer.
        _sources.Add(new FixedPrices("bitflyer", new() { ["BTC_JPY"] = 7800000m }));
        Assert.Equal(2.50m, await PriceAsync("ZANO_USD", preferredExchange));
        Assert.Equal(1.00m, await PriceAsync("ZANOPEG_USD", preferredExchange));
        Assert.Equal(0.50m, await PriceAsync("ZANOFIX_USD", preferredExchange));
        Assert.Equal(2.50m, await PriceAsync("ZANO_ZANOPEG", preferredExchange));
        Assert.Equal(0.40m, await PriceAsync("ZANOPEG_ZANO", preferredExchange));
        Assert.Equal(5.00m, await PriceAsync("ZANO_ZANOFIX", preferredExchange));
        Assert.Equal(0.20m, await PriceAsync("ZANOFIX_ZANO", preferredExchange));
        Assert.Equal(2.00m, await PriceAsync("ZANOPEG_ZANOFIX", preferredExchange));
        Assert.Equal(0.50m, await PriceAsync("ZANOFIX_ZANOPEG", preferredExchange));
    }

    [Fact]
    public async Task OfTheAssetsWithoutAModeOnlyFusdIsWorthADollar()
    {
        var bitcoinId = "040a180aca4194a158c17945dd115db42086f6f074c1f77838621a4927fffa91";
        var rules = new ZanoRateRulesTests($"FUSD|{ZanoAssets.FusdAssetId}|4;BTCX|{bitcoinId}|8|Wrapped Bitcoin;FAKE|{PeggedId}|4|FUSD").WithRecommendedSources();
        foreach (var currency in rules.Recommended.Keys)
        {
            Assert.Equal((currency, Expect(1m, currency)), (currency, await rules.PriceAsync($"ZANOFUSD_{currency}")));
            Assert.Null(await rules.PriceAsync($"ZANOBTCX_{currency}"));
            Assert.Null(await rules.PriceAsync($"ZANOFAKE_{currency}"));
        }
        Assert.Null(await rules.PriceAsync("ZANOBTCX_ZANO"));
        Assert.Null(await rules.PriceAsync("ZANOBTCX_ZANOFUSD"));
    }

    [Fact]
    public async Task AStoreWithItsOwnScriptKeepsCoinPaprika()
    {
        WithRecommendedSources();
        var rules = RateRules.Parse("ZANO_USD = zanocoinpaprika(ZANO_USD); ZANO_X = ZANO_USD * USD_X; X_X = kraken(X_X);");
        Assert.Equal(2.00m, await PriceAsync("ZANO_USD", rules));
        Assert.Equal(0, _services.ExplorerCalls);
    }

    [Fact]
    public async Task TheLinesOfTheReadmeBringAnOwnScriptUpToDate()
    {
        WithRecommendedSources();
        var rules = RateRules.Parse("""
            ZANO_USD = zanoexplorer(ZANO_USD);
            ZANO_BTC = ZANO_USD / kraken(BTC_USD);
            ZANO_USDT = ZANO_USD / kraken(USDT_USD);
            ZANO_USDC = ZANO_USD / kraken(USDC_USD);
            ZANO_X = ZANO_BTC * BTC_X;
            X_X = kraken(X_X);
            """);
        Assert.Equal(2.50m, await PriceAsync("ZANO_USD", rules));
        Assert.Equal(Math.Round(2.50m / Coins["USDT"], 12), await PriceAsync("ZANO_USDT", rules));
        Assert.Equal(Math.Round(2.50m / Coins["USDC"], 12), await PriceAsync("ZANO_USDC", rules));
        Assert.Equal(Expect(2.50m, "EUR"), await PriceAsync("ZANO_EUR", rules));
        Assert.Equal(20000m, await PriceAsync("BTC_ZANO", rules));
    }

    private sealed class FixedPrices(string id, Dictionary<string, decimal> prices) : IRateProvider
    {
        public RateSourceInfo RateSourceInfo => new(id, id, "https://example.com");

        public Task<PairRate[]> GetRatesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(prices.Select(p => new PairRate(CurrencyPair.Parse(p.Key), new BidAsk(p.Value))).ToArray());
    }
}