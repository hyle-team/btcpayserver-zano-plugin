using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.Zano.Payments;
using BTCPayServer.Plugins.Zano.RPC.Models;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Notifications;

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
        internal Task<bool> IsHeldBackAsync(ZanoPaymentMethodHandler handler, InvoiceEntity invoice, string assetId,
            string txId, string paymentId, decimal atomicAmount, CancellationToken cancellationToken)
        {
            var id = $"{txId}#{paymentId}";
            var recorded = GetAllZanoPayments(invoice, handler.Network.CryptoCode).FirstOrDefault(p => p.Id == id);
            var hasSettled = recorded != null && HasSettled(recorded, handler.ParsePaymentDetails(recorded.Details));
            return IsHeldBackAsync(handler, invoice, hasSettled, assetId, txId, paymentId, atomicAmount, cancellationToken);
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
            return IsHeldBackAsync(handler, invoice, HasSettled(payment, details), AssetIdOf(handler, details),
                details.TransactionId, details.PaymentId, atomicAmount, cancellationToken);
        }

        private async Task<bool> IsHeldBackAsync(ZanoPaymentMethodHandler handler, InvoiceEntity invoice, bool hasSettled,
            string assetId, string txId, string paymentId, decimal atomicAmount, CancellationToken cancellationToken)
        {
            var network = handler.Network;
            if (network.IsNative || hasSettled)
            {
                return false;
            }

            // The status update asks for the asset in the list, so that no payment has to wait here
            // for a node that does not answer. An open invoice can still have another asset.
            if (!string.Equals(assetId, network.AssetId, StringComparison.OrdinalIgnoreCase))
            {
                await _zanoRpcProvider.AskForAssetAsync(network.CryptoCode, assetId, cancellationToken);
            }
            var saved = SavedDecimals(handler, invoice);
            var state = _zanoRpcProvider.Assets.StateOf(network, assetId, saved);
            if (state == ZanoAssetState.Confirmed)
            {
                return false;
            }

            var key = DropDetectionKey(txId, paymentId, assetId);
            if (_heldBack.TryGetValue(key, out var said) && said == state)
            {
                return true;
            }
            if (state == ZanoAssetState.WrongDecimals)
            {
                await TellStoreOnceAsync(invoice, txId, ZanoAssetTexts.ForPayment(txId, atomicAmount, network.CryptoCode, saved,
                    _zanoRpcProvider.Assets.DecimalsOf(assetId).GetValueOrDefault()));
            }
            else
            {
                _logger.LogWarning("Invoice {InvoiceId}, store {StoreId}: the payment {Tx} waits, because the Zano node has not confirmed the decimals of the asset {AssetId}",
                    invoice.Id, invoice.StoreId, txId, assetId);
            }
            _heldBack[key] = state;
            return true;
        }

        // The log of the invoice keeps what was said, so a restart does not repeat it. The notification
        // goes along because nobody opens an invoice that looks unpaid.
        private async Task TellStoreOnceAsync(InvoiceEntity invoice, string txId, string problem)
        {
            if ((await ReadInvoiceLogAsync(invoice.Id)).Any(line => line?.StartsWith(problem, StringComparison.Ordinal) == true))
            {
                return;
            }

            var text = $"{problem} {ZanoAssetTexts.WhatToDo(invoice.GetInvoiceState().CanMarkComplete())}";
            _logger.LogWarning("Invoice {InvoiceId}, store {StoreId}: {Problem}", invoice.Id, invoice.StoreId, text);
            await TellStoreAsync(text, new ZanoPaymentNotCreditedNotification
            {
                StoreId = invoice.StoreId,
                InvoiceId = invoice.Id,
                Text = $"Invoice {invoice.Id}: {text.Replace(txId, ZanoAssetTexts.Short(txId))}"
            });
        }

        // Once the store was told about a payment, nothing has to be asked about it any more. It is
        // never counted, so without this every poll would look it up again.
        private bool IsLeftToTheStore(string txId, string paymentId, string assetId)
            => _heldBack.TryGetValue(DropDetectionKey(txId, paymentId, assetId), out var said) && said == ZanoAssetState.WrongDecimals;

        internal void LeaveOutHeldBack(List<ZanoTransfer> history)
        {
            foreach (var transfer in history)
            {
                foreach (var received in transfer.SubtransfersByPid ?? [])
                {
                    received.Subtransfers?.RemoveAll(sub => IsLeftToTheStore(transfer.TxHash, received.PaymentId, sub.AssetId));
                }
            }
        }

        internal IEnumerable<PaymentEntity> LeaveOutHeldBack(ZanoPaymentMethodHandler handler, List<PaymentEntity> recorded)
            => _heldBack.IsEmpty ? recorded : recorded.Where(payment => handler.ParsePaymentDetails(payment.Details) is not { } details
                || !IsLeftToTheStore(details.TransactionId, details.PaymentId, AssetIdOf(handler, details))).ToList();

        private static string AssetIdOf(ZanoPaymentMethodHandler handler, ZanoPaymentData details)
            => ZanoOnChainPaymentMethodDetails.ResolveAssetId(handler.Network, details.AssetId) ?? handler.Network.AssetId;

        // What has settled is not touched, also when it loses its block or its transaction later and
        // comes back. The store was told about the loss, and has to be told that it is over.
        private static bool HasSettled(PaymentEntity payment, ZanoPaymentData details)
            => payment.Status is PaymentStatus.Settled or PaymentStatus.Unaccounted
               || details is { SettledAt: not null } or { RegressionEpisode: > 0 } or { LossEpisode: > 0 };

        private static int SavedDecimals(ZanoPaymentMethodHandler handler, InvoiceEntity invoice)
            => invoice.GetPaymentPrompt(handler.PaymentMethodId)?.Divisibility ?? handler.Network.Divisibility;

        internal virtual async Task<IEnumerable<string>> ReadInvoiceLogAsync(string invoiceId)
            => (await _invoiceRepository.GetInvoiceLogs(invoiceId)).Select(line => line.Message);

        // The log comes last. If one of the two fails, the next poll does both again.
        internal virtual async Task TellStoreAsync(string text, ZanoPaymentNotCreditedNotification notification)
        {
            await _notificationSender.SendNotification(new StoreScope(notification.StoreId), notification);
            var logs = new InvoiceLogs();
            logs.Write(text, InvoiceEventData.EventSeverity.Warning);
            await _invoiceRepository.AddInvoiceLogs(notification.InvoiceId, logs);
        }
    }
}