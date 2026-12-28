using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Zano.RPC.Models
{
    public class GetAssetInfoRequest
    {
        [JsonProperty("asset_id")] public string AssetId { get; set; }
    }

    // Subset of the answer. For an ID that the chain does not have, the status is NOT_FOUND and
    // the descriptor is there all the same, with 0 decimals.
    public class GetAssetInfoResponse
    {
        [JsonProperty("status")] public string Status { get; set; }
        [JsonProperty("asset_descriptor")] public AssetDescriptor Asset { get; set; }

        public class AssetDescriptor
        {
            [JsonProperty("decimal_point")] public int? Decimals { get; set; }
        }
    }
}