using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace BTCPayServer.Plugins.Zano;

public enum ZanoAssetRateMode
{
    None = 0,
    PeggedUsd,
    FixedUsd,
    CoinGecko
}

public class ZanoAssetDefinition
{
    public string Ticker { get; set; }
    public string AssetId { get; set; }
    public int Decimals { get; set; }
    public string DisplayName { get; set; }
    public ZanoAssetRateMode RateMode { get; set; } = ZanoAssetRateMode.None;
    public string RateParam { get; set; }

    // BTCPay's rate-rule parser treats currency identifiers as alphanumeric only —
    // hyphens cause InvalidCurrencyIdentifier at network registration. Keep the
    // crypto code concatenated; the ticker is still surfaced via AssetTicker/DisplayName.
    public string CryptoCode => $"ZANO{Ticker}";

    // pricedBefore: the crypto codes of ZANO and of the assets with a price that are registered before this one.
    public string[] BuildDefaultRateRules(IEnumerable<string> pricedBefore)
    {
        return RateMode switch
        {
            ZanoAssetRateMode.None => Array.Empty<string>(),
            ZanoAssetRateMode.PeggedUsd => BuildRateRules(CryptoCode, "1", pricedBefore),
            ZanoAssetRateMode.FixedUsd => BuildRateRules(CryptoCode, RateParam, pricedBefore),
            // coingecko ids frequently contain hyphens (e.g. "wrapped-bitcoin"), which
            // BTCPay's rate-rule parser rejects as InvalidCurrencyIdentifier. Until we
            // add a per-asset coingecko symbol mapping, fall back to no default rule —
            // the merchant can configure rates manually in BTCPay's UI.
            ZanoAssetRateMode.CoinGecko => Array.Empty<string>(),
            _ => Array.Empty<string>()
        };
    }

    // BTCPay takes any code as the currency of an invoice. Its Kraken source has these coins in dollars, but the default rules have no Bitcoin
    // price for them.
    private static readonly string[] CoinsInDollars =
    [
        "ADA", "ALGO", "ATOM", "AVAX", "BCH", "DAI", "DASH", "DOT", "ETC", "ETH", "FIL", "LINK", "PAXG", "PYUSD", "SOL", "TRX", "USDC", "USDT",
        "XAUT", "XLM", "XRP", "ZEC"
    ];

    // The way to other currencies leads through Bitcoin. BTCPay has a Bitcoin price for every currency that it recommends a source for, but
    // hardly any source has a price between the dollar and another currency. The dollar price of Bitcoin is always Kraken's, as for Litecoin and
    // Monero, because an exchange that a store prefers may have Bitcoin in the currency of its own country only. The rules know no "or", so each
    // coin with another way has a line of its own. ZANO and its assets have a price in each other without Bitcoin.
    internal static string[] BuildRateRules(string cryptoCode, string usdPrice, IEnumerable<string> pricedBefore) =>
    [
        $"{cryptoCode}_USD = {usdPrice}",
        $"{cryptoCode}_BTC = {cryptoCode}_USD / kraken(BTC_USD)",
        $"{cryptoCode}_X = {cryptoCode}_BTC * BTC_X",
        .. CoinsInDollars.Select(coin => $"{cryptoCode}_{coin} = {cryptoCode}_USD / kraken({coin}_USD)"),
        .. pricedBefore.Select(other => $"{other}_{cryptoCode} = {other}_USD / {cryptoCode}_USD")
    ];

    // Strict parse: throws FormatException on the first invalid row or duplicate. Kept for
    // callers/tests that want fail-fast validation of a single known-good config string.
    public static IReadOnlyList<ZanoAssetDefinition> ParseExtraAssets(string raw)
    {
        var result = ParseExtraAssetsResilient(raw);
        if (result.Errors.Count > 0)
        {
            throw new FormatException(result.Errors[0]);
        }
        return result.Assets;
    }

    public sealed record ExtraAssetsParseResult(
        IReadOnlyList<ZanoAssetDefinition> Assets,
        IReadOnlyList<string> Errors);

    // Resilient parse: an invalid row is skipped and its reason collected, so one typo does
    // not disable every other configured CA (a whole-config throw would drop all extras and
    // stop polling their outstanding invoices). Duplicate ticker/asset_id keeps the first and
    // reports the rest. Callers log Errors and use Assets.
    public static ExtraAssetsParseResult ParseExtraAssetsResilient(string raw)
    {
        var list = new List<ZanoAssetDefinition>();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ExtraAssetsParseResult(list, errors);
        }

        var seenTickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenAssetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var row in rows)
        {
            ZanoAssetDefinition asset;
            try
            {
                asset = ParseSingleEntry(row);
            }
            catch (FormatException ex)
            {
                errors.Add(ex.Message);
                continue;
            }

            if (!seenTickers.Add(asset.Ticker))
            {
                errors.Add($"Duplicate extra-asset ticker '{asset.Ticker}' (kept the first).");
                continue;
            }
            if (!seenAssetIds.Add(asset.AssetId))
            {
                errors.Add($"Duplicate extra-asset asset_id '{asset.AssetId}' (kept the first).");
                continue;
            }
            list.Add(asset);
        }

        return new ExtraAssetsParseResult(list, errors);
    }

    private static ZanoAssetDefinition ParseSingleEntry(string row)
    {
        var parts = row.Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length < 3)
        {
            throw new FormatException(
                $"Invalid extra-asset entry '{row}'. Expected TICKER|asset_id|decimals[|DisplayName[|rate_mode[|rate_param]]].");
        }

        var ticker = parts[0].ToUpperInvariant();
        var assetId = parts[1].ToLowerInvariant();
        if (string.IsNullOrEmpty(ticker))
        {
            throw new FormatException("Extra-asset ticker is empty.");
        }
        if (string.Equals(ticker, ZanoAssets.NativeTicker, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException($"Extra-asset ticker '{ticker}' collides with native ZANO.");
        }
        if (assetId.Length != 64 || !IsLowercaseHex(assetId))
        {
            throw new FormatException(
                $"Extra-asset '{ticker}' asset_id must be 64 hex chars (got '{parts[1]}').");
        }
        if (string.Equals(assetId, ZanoAssets.NativeAssetId, StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException(
                $"Extra-asset '{ticker}' uses the native ZANO asset_id; configure it via the built-in native registration instead.");
        }
        if (!int.TryParse(parts[2], out var decimals) || decimals < 0 || decimals > 18)
        {
            throw new FormatException(
                $"Extra-asset '{ticker}' decimals must be an integer in [0, 18] (got '{parts[2]}').");
        }

        var displayName = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3] : ticker;
        // Without a mode in the list, only fUSD has a price. It counts by its asset ID, because anybody can call an asset FUSD.
        var rateMode = assetId is ZanoAssets.FusdAssetId or ZanoAssets.FusdTestnetAssetId ? ZanoAssetRateMode.PeggedUsd : ZanoAssetRateMode.None;
        string rateParam = null;

        if (parts.Length >= 5 && !string.IsNullOrWhiteSpace(parts[4]))
        {
            rateMode = ParseRateMode(ticker, parts[4]);
        }
        if (parts.Length >= 6 && !string.IsNullOrWhiteSpace(parts[5]))
        {
            rateParam = parts[5];
        }

        ValidateRateParam(ticker, rateMode, rateParam);

        return new ZanoAssetDefinition
        {
            Ticker = ticker,
            AssetId = assetId,
            Decimals = decimals,
            DisplayName = displayName,
            RateMode = rateMode,
            RateParam = rateParam
        };
    }

    private static bool IsLowercaseHex(string s)
    {
        foreach (var c in s)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }
        return true;
    }

    private static ZanoAssetRateMode ParseRateMode(string ticker, string raw)
    {
        return raw.Trim().ToLowerInvariant() switch
        {
            "none" or "" => ZanoAssetRateMode.None,
            "pegged_usd" or "pegged-usd" or "peggedusd" => ZanoAssetRateMode.PeggedUsd,
            "fixed_usd" or "fixed-usd" or "fixedusd" or "fixed" => ZanoAssetRateMode.FixedUsd,
            "coingecko" or "cg" => ZanoAssetRateMode.CoinGecko,
            _ => throw new FormatException(
                $"Extra-asset '{ticker}' has unknown rate_mode '{raw}'. Expected one of: none, pegged_usd, fixed_usd, coingecko.")
        };
    }

    private static void ValidateRateParam(string ticker, ZanoAssetRateMode mode, string rateParam)
    {
        switch (mode)
        {
            case ZanoAssetRateMode.None:
            case ZanoAssetRateMode.PeggedUsd:
                // rate_param ignored for these modes
                break;

            case ZanoAssetRateMode.FixedUsd:
                if (string.IsNullOrWhiteSpace(rateParam))
                {
                    throw new FormatException(
                        $"Extra-asset '{ticker}' rate_mode=fixed_usd requires a price in rate_param (e.g. '1.00').");
                }
                if (!decimal.TryParse(rateParam, NumberStyles.Number, CultureInfo.InvariantCulture, out var price) || price <= 0m)
                {
                    throw new FormatException(
                        $"Extra-asset '{ticker}' rate_mode=fixed_usd rate_param '{rateParam}' must be a positive decimal.");
                }
                break;

            case ZanoAssetRateMode.CoinGecko:
                if (string.IsNullOrWhiteSpace(rateParam))
                {
                    throw new FormatException(
                        $"Extra-asset '{ticker}' rate_mode=coingecko requires a coingecko coin id in rate_param (e.g. 'wrapped-bitcoin').");
                }
                foreach (var ch in rateParam)
                {
                    if (!(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_'))
                    {
                        throw new FormatException(
                            $"Extra-asset '{ticker}' coingecko id '{rateParam}' contains invalid characters (allowed: alphanumerics, '-', '_').");
                    }
                }
                break;
        }
    }
}