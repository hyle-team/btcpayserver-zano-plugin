using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Services.Invoices;

using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Zano.Services
{
    // An invoice keeps the asset ID and the decimals it was made with, and its payments are counted in
    // them. If the chain has another number, every amount would be wrong. Then the plugin leaves the
    // payment alone and tells the store.
    public partial class ZanoListener
    {
        // What was said about a payment since the start, so that it is said once.
        private readonly ConcurrentDictionary<string, ZanoAssetState> _heldBack = new(StringComparer.OrdinalIgnoreCase);

        // For a transfer that the wallet lists. True if it must be neither recorded nor updated.
        internal async Task<bool> IsHeldBackAsync(ZanoPaymentMethodHandler handler, InvoiceEntity invoice, string assetId,
            string txId, string paymentId, decimal atomicAmount, CancellationToken cancellationToken)
        {
            var id = $"{txId}#{paymentId}";
            var recorded = GetAllZanoPayments(invoice, handler.Network.CryptoCode).FirstOrDefault(p => p.Id == id);
            return await IsHeldBackAsync(handler, invoice, recorded?.Status, assetId, txId, paymentId, atomicAmount, cancellationToken);
        }

        // For a payment that is recorded already.
        internal Task<bool> IsHeldBackAsync(ZanoPaymentMethodHandler handler, InvoiceEntity invoice, PaymentEntity payment,
            ZanoPaymentData details, CancellationToken cancellationToken)
        {
            var atomicAmount = payment.Value;
            for (var decimals = SavedDecimals(handler, invoice); decimals > 0; decimals--)
            {
                atomicAmount *= 10m;
            }
            return IsHeldBackAsync(handler, invoice, payment.Status,
                ZanoOnChainPaymentMethodDetails.ResolveAssetId(handler.Network, details.AssetId) ?? handler.Network.AssetId,
                details.TransactionId, details.PaymentId, atomicAmount, cancellationToken);
        }

        private async Task<bool> IsHeldBackAsync(ZanoPaymentMethodHandler handler, InvoiceEntity invoice, PaymentStatus? recorded,
            string assetId, string txId, string paymentId, decimal atomicAmount, CancellationToken cancellationToken)
        {
            // What has settled stays what it is.
            var network = handler.Network;
            if (network.IsNative || recorded == PaymentStatus.Settled)
            {
                return false;
            }

            await _zanoRpcProvider.AskForAssetAsync(network.CryptoCode, assetId, cancellationToken);
            var saved = SavedDecimals(handler, invoice);
            var state = _zanoRpcProvider.Assets.StateOf(network, assetId, saved);
            if (state == ZanoAssetState.Confirmed)
            {
                return false;
            }

            var key = WorkKey(network.CryptoCode, invoice.Id, $"{txId}#{paymentId}");
            if (_heldBack.TryGetValue(key, out var said) && said == state)
            {
                return true;
            }
            if (state == ZanoAssetState.WrongDecimals)
            {
                var text = ZanoAssetTexts.ForPayment(txId, atomicAmount, network.CryptoCode, saved,
                    _zanoRpcProvider.Assets.DecimalsOf(assetId).GetValueOrDefault(), invoice.GetInvoiceState().CanMarkComplete());
                _logger.LogWarning("Invoice {InvoiceId}, store {StoreId}: {Problem}", invoice.Id, invoice.StoreId, text);
                await WarnInInvoiceLogAsync(invoice.Id, text);
            }
            else
            {
                _logger.LogWarning("Invoice {InvoiceId}, store {StoreId}: the payment {Tx} waits, because the Zano node has not confirmed the decimals of the asset {AssetId}",
                    invoice.Id, invoice.StoreId, txId, assetId);
            }
            _heldBack[key] = state;
            return true;
        }

        private static int SavedDecimals(ZanoPaymentMethodHandler handler, InvoiceEntity invoice)
            => invoice.GetPaymentPrompt(handler.PaymentMethodId)?.Divisibility ?? handler.Network.Divisibility;

        internal virtual Task WarnInInvoiceLogAsync(string invoiceId, string message)
        {
            var logs = new InvoiceLogs();
            logs.Write(message, InvoiceEventData.EventSeverity.Warning);
            return _invoiceRepository.AddInvoiceLogs(invoiceId, logs);
        }
    }
}