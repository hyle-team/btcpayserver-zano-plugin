using BTCPayServer.Plugins.Zano;

using Xunit;

namespace BTCPayServer.Plugins.UnitTests.Zano
{
    public class ZanoAssetDefinitionTests
    {
        private const string ValidAssetId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        private const string OtherAssetId = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_EmptyOrNull_ReturnsEmpty()
        {
            Assert.Empty(ZanoAssetDefinition.ParseExtraAssets(null));
            Assert.Empty(ZanoAssetDefinition.ParseExtraAssets(""));
            Assert.Empty(ZanoAssetDefinition.ParseExtraAssets("   "));
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_SingleEntry_Parsed()
        {
            var result = ZanoAssetDefinition.ParseExtraAssets($"USDZ|{ValidAssetId}|6|USD Zano");
            var a = Assert.Single(result);
            Assert.Equal("USDZ", a.Ticker);
            Assert.Equal(ValidAssetId, a.AssetId);
            Assert.Equal(6, a.Decimals);
            Assert.Equal("USD Zano", a.DisplayName);
            Assert.Equal("ZANOUSDZ", a.CryptoCode);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_DisplayNameOptional_FallsBackToTicker()
        {
            var result = ZanoAssetDefinition.ParseExtraAssets($"USDZ|{ValidAssetId}|6");
            Assert.Equal("USDZ", result[0].DisplayName);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_MultipleEntries_Parsed()
        {
            var raw = $"USDZ|{ValidAssetId}|6|USD Zano;BTCZ|{OtherAssetId}|8";
            var result = ZanoAssetDefinition.ParseExtraAssets(raw);
            Assert.Equal(2, result.Count);
            Assert.Equal("USDZ", result[0].Ticker);
            Assert.Equal("BTCZ", result[1].Ticker);
            Assert.Equal(8, result[1].Decimals);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_TickerAndAssetIdNormalized()
        {
            var result = ZanoAssetDefinition.ParseExtraAssets($"usdz|{ValidAssetId.ToUpperInvariant()}|6");
            Assert.Equal("USDZ", result[0].Ticker);
            Assert.Equal(ValidAssetId, result[0].AssetId);
        }

        [Trait("Category", "Unit")]
        [Theory]
        [InlineData("ZANO|" + ValidAssetId + "|12")]  // collides with native ticker
        [InlineData("USDZ|tooshort|6")]                // bad asset_id length
        [InlineData("USDZ|" + ValidAssetId + "|-1")]   // negative decimals
        [InlineData("USDZ|" + ValidAssetId + "|99")]   // decimals out of range
        [InlineData("USDZ|" + ValidAssetId)]           // missing decimals
        [InlineData("|" + ValidAssetId + "|6")]        // empty ticker
        [InlineData("USDZ|zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz|6")]  // 64 chars but not hex
        [InlineData("USDZ|0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg|6")]  // 'g' not in [0-9a-f]
        [InlineData("USDZ|0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde&|6")]  // query-special char
        public void ParseExtraAssets_Invalid_Throws(string raw)
        {
            Assert.Throws<FormatException>(() => ZanoAssetDefinition.ParseExtraAssets(raw));
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_NativeAssetIdRejected()
        {
            var raw = $"FOO|{ZanoAssets.NativeAssetId}|12";
            Assert.Throws<FormatException>(() => ZanoAssetDefinition.ParseExtraAssets(raw));
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_DuplicateTicker_Throws()
        {
            var raw = $"USDZ|{ValidAssetId}|6;USDZ|{OtherAssetId}|6";
            Assert.Throws<FormatException>(() => ZanoAssetDefinition.ParseExtraAssets(raw));
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_DuplicateAssetId_Throws()
        {
            var raw = $"USDZ|{ValidAssetId}|6;USDY|{ValidAssetId}|6";
            Assert.Throws<FormatException>(() => ZanoAssetDefinition.ParseExtraAssets(raw));
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_DefaultRateMode_IsNone()
        {
            var a = ZanoAssetDefinition.ParseExtraAssets($"USDZ|{ValidAssetId}|6")[0];
            Assert.Equal(ZanoAssetRateMode.None, a.RateMode);
            Assert.Empty(a.BuildDefaultRateRules(["ZANO"]));
        }

        [Trait("Category", "Unit")]
        [Theory]
        [InlineData("FUSD|" + ZanoAssets.FusdAssetId + "|4")]
        [InlineData("FUSD|" + ZanoAssets.FusdTestnetAssetId + "|4")]
        [InlineData("FUSD|" + ZanoAssets.FusdAssetId + "|4|Freedom Dollar")]
        [InlineData("FUSD|" + ZanoAssets.FusdAssetId + "|4|Freedom Dollar|")]
        [InlineData("FUSD|" + ZanoAssets.FusdAssetId + "|4|| |")]
        [InlineData("DOLLAR|" + ZanoAssets.FusdAssetId + "|4|Something else")]
        [InlineData("FUSD|86143388BD056A8F0BAB669F78F14873FAC8E2DD8D57898CDB725A2D5E2E4F8F|4")]
        public void Fusd_WithoutMode_IsPeggedUsd(string raw)
        {
            var a = Assert.Single(ZanoAssetDefinition.ParseExtraAssets(raw));
            Assert.Equal(ZanoAssetRateMode.PeggedUsd, a.RateMode);
            Assert.NotEmpty(a.BuildDefaultRateRules(["ZANO"]));
        }

        [Trait("Category", "Unit")]
        [Theory]
        [InlineData("none", ZanoAssetRateMode.None)]
        [InlineData("None", ZanoAssetRateMode.None)]
        [InlineData("fixed_usd|0.98", ZanoAssetRateMode.FixedUsd)]
        [InlineData("coingecko|freedom-dollar", ZanoAssetRateMode.CoinGecko)]
        public void Fusd_ModeInTheList_Wins(string mode, ZanoAssetRateMode expected)
        {
            foreach (var assetId in new[] { ZanoAssets.FusdAssetId, ZanoAssets.FusdTestnetAssetId })
            {
                var a = Assert.Single(ZanoAssetDefinition.ParseExtraAssets($"FUSD|{assetId}|4|Freedom Dollar|{mode}"));
                Assert.Equal(expected, a.RateMode);
            }
        }

        [Trait("Category", "Unit")]
        [Theory]
        [InlineData("BTCX|040a180aca4194a158c17945dd115db42086f6f074c1f77838621a4927fffa91|8|Wrapped Bitcoin")]
        [InlineData("BTCX|0b9c29a40c41c4d7b380b8784dd9b98e9a0b3777c9a24f24c3420aacda6cdf22|8|Wrapped Bitcoin|")]
        [InlineData("FUSD|" + ValidAssetId + "|4")]
        [InlineData("FUSD|" + ValidAssetId + "|4|Freedom Dollar|")]
        public void EveryOtherAsset_WithoutMode_HasNoPrice(string raw)
        {
            var a = Assert.Single(ZanoAssetDefinition.ParseExtraAssets(raw));
            Assert.Equal(ZanoAssetRateMode.None, a.RateMode);
            Assert.Empty(a.BuildDefaultRateRules(["ZANO"]));
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void RateMode_PeggedUsd_Parsed()
        {
            var a = ZanoAssetDefinition.ParseExtraAssets($"USDZ|{ValidAssetId}|6|USD Zano|pegged_usd")[0];
            Assert.Equal(ZanoAssetRateMode.PeggedUsd, a.RateMode);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void RateMode_FixedUsd_Parsed()
        {
            var a = ZanoAssetDefinition.ParseExtraAssets($"FOOZ|{ValidAssetId}|8||fixed_usd|0.50")[0];
            Assert.Equal(ZanoAssetRateMode.FixedUsd, a.RateMode);
            Assert.Equal("0.50", a.RateParam);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void RateMode_CoinGecko_ParsesButEmitsNoRules()
        {
            // BTCPay's rate-rule parser rejects hyphenated coingecko ids, so for now
            // coingecko mode is accepted at parse time but produces no default rule —
            // merchants configure rates manually.
            var a = ZanoAssetDefinition.ParseExtraAssets($"BTCZ|{ValidAssetId}|12|Wrapped BTC|coingecko|wrapped-bitcoin")[0];
            Assert.Equal(ZanoAssetRateMode.CoinGecko, a.RateMode);
            Assert.Equal("wrapped-bitcoin", a.RateParam);
            Assert.Empty(a.BuildDefaultRateRules(["ZANO"]));
        }

        [Trait("Category", "Unit")]
        [Theory]
        [InlineData("pegged_usd")]
        [InlineData("PEGGED-USD")]
        [InlineData("peggedusd")]
        public void ParseExtraAssets_RateModeAliases_Accepted(string alias)
        {
            var a = ZanoAssetDefinition.ParseExtraAssets($"USDZ|{ValidAssetId}|6||{alias}")[0];
            Assert.Equal(ZanoAssetRateMode.PeggedUsd, a.RateMode);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssets_UnknownRateMode_Throws()
        {
            Assert.Throws<FormatException>(() =>
                ZanoAssetDefinition.ParseExtraAssets($"USDZ|{ValidAssetId}|6||garbage"));
        }

        [Trait("Category", "Unit")]
        [Theory]
        [InlineData("fixed_usd", "")]        // missing param
        [InlineData("fixed_usd", "notanumber")]
        [InlineData("fixed_usd", "0")]       // not positive
        [InlineData("fixed_usd", "-1.5")]
        [InlineData("coingecko", "")]        // missing param
        [InlineData("coingecko", "has space")]
        [InlineData("coingecko", "bad!chars")]
        public void ParseExtraAssets_InvalidRateParam_Throws(string mode, string param)
        {
            Assert.Throws<FormatException>(() =>
                ZanoAssetDefinition.ParseExtraAssets($"USDZ|{ValidAssetId}|6||{mode}|{param}"));
        }

        // Resilient parse: one bad row must not disable the other configured CAs — the
        // failure class that took down FUSD QA when a wrong asset_id would have dropped
        // every extra asset.
        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssetsResilient_KeepsValidSkipsInvalid()
        {
            var raw = $"USDZ|{ValidAssetId}|6;BADROW|tooshort|6;BTCZ|{OtherAssetId}|8";
            var result = ZanoAssetDefinition.ParseExtraAssetsResilient(raw);
            Assert.Equal(2, result.Assets.Count);
            Assert.Contains(result.Assets, a => a.Ticker == "USDZ");
            Assert.Contains(result.Assets, a => a.Ticker == "BTCZ");
            Assert.Single(result.Errors);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssetsResilient_DuplicateTicker_KeepsFirst()
        {
            var raw = $"USDZ|{ValidAssetId}|6;USDZ|{OtherAssetId}|6";
            var result = ZanoAssetDefinition.ParseExtraAssetsResilient(raw);
            Assert.Single(result.Assets);
            Assert.Equal(ValidAssetId, result.Assets[0].AssetId);
            Assert.Single(result.Errors);
        }

        [Trait("Category", "Unit")]
        [Fact]
        public void ParseExtraAssetsResilient_AllValid_NoErrors()
        {
            var raw = $"USDZ|{ValidAssetId}|6;BTCZ|{OtherAssetId}|8";
            var result = ZanoAssetDefinition.ParseExtraAssetsResilient(raw);
            Assert.Equal(2, result.Assets.Count);
            Assert.Empty(result.Errors);
        }
    }
}