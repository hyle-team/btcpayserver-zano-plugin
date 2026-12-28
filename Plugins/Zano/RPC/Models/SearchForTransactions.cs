using System.Collections.Generic;

using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Zano.RPC.Models
{
    // search_for_transactions2: the rows of the wallet's history for one transaction.
    public class SearchForTransactionsRequest
    {
        [JsonProperty("tx_id")] public string TransactionId { get; set; }
        [JsonProperty("in")] public bool In { get; set; } = true;
        [JsonProperty("out")] public bool Out { get; set; } = true;
        [JsonProperty("filter_by_height")] public bool FilterByHeight { get; set; } = true;
        [JsonProperty("min_height")] public long MinHeight { get; set; }
        [JsonProperty("max_height")] public long MaxHeight { get; set; }
    }

    public class SearchForTransactionsResponse
    {
        // Transactions in which the wallet spent something itself are in Out.
        [JsonProperty("in")] public List<ZanoTransfer> In { get; set; }
        [JsonProperty("out")] public List<ZanoTransfer> Out { get; set; }
    }
}