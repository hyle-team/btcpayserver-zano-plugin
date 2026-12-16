using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Zano.RPC.Models;

internal sealed class MainChainHeaderResponse
{
    [JsonProperty("status")] public string Status { get; set; }
    [JsonProperty("block_header")] public MainChainHeader Header { get; set; }
}

internal sealed class MainChainHeader
{
    [JsonProperty("height")] public long? Height { get; set; }
    [JsonProperty("hash")] public string Hash { get; set; }
    [JsonProperty("orphan_status")] public bool? IsOrphan { get; set; }
}

internal sealed class MainChainRangeResponse
{
    [JsonProperty("status")] public string Status { get; set; }
    [JsonProperty("blocks")] public MainChainBlock[] Blocks { get; set; }
}

internal sealed class MainChainBlock
{
    [JsonProperty("height")] public long? Height { get; set; }
    [JsonProperty("id")] public string Id { get; set; }
    [JsonProperty("prev_id")] public string PreviousId { get; set; }
    [JsonProperty("is_orphan")] public bool? IsOrphan { get; set; }
    [JsonProperty("transactions_details")] public GetTxDetailsTxInfo[] Transactions { get; set; }
}