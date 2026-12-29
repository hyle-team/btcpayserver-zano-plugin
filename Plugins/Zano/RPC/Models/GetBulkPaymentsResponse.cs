using System.Collections.Generic;

using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Zano.RPC.Models
{
    public class GetBulkPaymentsResponse
    {
        [JsonProperty("payments")] public List<Payment> Payments { get; set; }
    }

    // What the wallet counts for one transaction and payment ID. ZANO is in Amount, every
    // other asset in PaymentSubtransfers. Wallets before 2.2.2.513 do not send the latter,
    // and list waiting payments too, with height 0.
    public class Payment
    {
        [JsonProperty("amount")] public decimal Amount { get; set; }
        [JsonProperty("block_height")] public long BlockHeight { get; set; }
        [JsonProperty("payment_id")] public string PaymentId { get; set; }
        [JsonProperty("tx_hash")] public string TxHash { get; set; }
        [JsonProperty("unlock_time")] public long UnlockTime { get; set; }
        [JsonProperty("payment_subtransfers")] public List<PaymentSubtransfer> PaymentSubtransfers { get; set; }
    }

    public class PaymentSubtransfer
    {
        [JsonProperty("amount")] public decimal Amount { get; set; }
        [JsonProperty("asset_id")] public string AssetId { get; set; }
    }
}