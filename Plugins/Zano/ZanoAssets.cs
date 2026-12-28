namespace BTCPayServer.Plugins.Zano;

public static class ZanoAssets
{
    public const string NativeAssetId = "d6329b5b1f7c0805b5c345f4957554002a2f557845f64d7645dae0e051a6498a";
    public const int NativeDecimals = 12;
    public const string NativeTicker = "ZANO";

    // Freedom Dollar (fUSD) in Zano's own lists: https://api.zano.org/assets_whitelist.json and assets_whitelist_testnet.json.
    public const string FusdAssetId = "86143388bd056a8f0bab669f78f14873fac8e2dd8d57898cdb725a2d5e2e4f8f";
    public const string FusdTestnetAssetId = "625829188fa787fb71153aa09d251c162be072eaf5402888032d014d7ad4bf9e";
}