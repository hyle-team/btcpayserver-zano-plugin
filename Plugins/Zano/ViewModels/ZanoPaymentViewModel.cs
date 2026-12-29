using System;

using BTCPayServer.Payments;

namespace BTCPayServer.Plugins.Zano.ViewModels
{
    public class ZanoPaymentViewModel
    {
        public PaymentMethodId PaymentMethodId { get; set; }
        public string Confirmations { get; set; }
        public string DepositAddress { get; set; }
        public string Amount { get; set; }
        public string TransactionId { get; set; }
        public DateTimeOffset ReceivedTime { get; set; }
        public string TransactionLink { get; set; }
        public string Currency { get; set; }
        // The payment was recorded and does not count toward the invoice any more.
        public bool NoLongerCounted { get; set; }
        // It counts toward the invoice, but the wallet of the shop does not count it.
        public bool NotCountedByWallet { get; set; }
    }
}