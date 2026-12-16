using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Zano.RPC.Models
{
    public class GetTxDetailsRequest
    {
        [JsonProperty("tx_hash")] public string TxHash { get; set; }
    }

    public class GetTxDetailsResponse
    {
        [JsonProperty("status")] public string Status { get; set; }
        [JsonProperty("tx_info")] public GetTxDetailsTxInfo TxInfo { get; set; }
    }

    // Subset of Zano's tx_rpc_extended_info. keeper_block is the height of the block
    // that contains the transaction, or -1 while it is only in the tx pool
    // (core_rpc_server_commands_defs.h). A mined placement still requires main-chain evidence.
    public class GetTxDetailsTxInfo
    {
        [JsonProperty("id")] public string Id { get; set; }
        [JsonProperty("keeper_block")] public long? KeeperBlock { get; set; }
        [JsonProperty("timestamp")] public long? Timestamp { get; set; }
    }
}