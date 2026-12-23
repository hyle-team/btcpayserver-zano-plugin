using System;
using System.Collections.Generic;
using System.Linq;

using BTCPayServer.Plugins.Zano.RPC.Models;

namespace BTCPayServer.Plugins.Zano.Services
{
    // One payment ID in one incoming wallet transfer. Id is the payment row's id.
    internal sealed record ZanoReceipt(string TransactionId, string PaymentId, IReadOnlyCollection<string> AssetIds)
    {
        public string Id => $"{TransactionId}#{PaymentId}";
    }

    // Per wallet: which receipts need no further lookup, because they are recorded or no
    // invoice can take them. Without this memory every transfer unrelated to an open
    // invoice would cost a database query on every poll. In memory only: after a restart
    // each receipt in the history window is looked up once more.
    //
    // Used from one pass at a time (the pass holds the wallet's scan lock).
    internal sealed class ZanoUnmatchedReceipts
    {
        private const int MaxRemembered = 10_000;
        private readonly HashSet<string> _done = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _attempted = new(StringComparer.OrdinalIgnoreCase);
        private bool _unfinished = true;

        // Nothing is known yet, or receipts are waiting that may lie past the first page.
        public bool NeedsFullHistory => _unfinished || _done.Count > MaxRemembered;

        public bool HasNew(ZanoTransfer transfer) => Receipts(transfer).Any(r => !_done.Contains(r.Id));

        // Receipts to look up, newest first. Ones not tried yet come first, so a few that
        // cannot be proven on the daemon do not keep the rest from their turn.
        public List<ZanoReceipt> Pending(IEnumerable<ZanoTransfer> transfers, ISet<string> matchedPaymentIds)
        {
            var pending = transfers.SelectMany(Receipts)
                .Where(r => !matchedPaymentIds.Contains(r.PaymentId) && !_done.Contains(r.Id))
                .DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (pending.All(r => _attempted.Contains(r.Id)))
            {
                _attempted.Clear();
            }
            return pending.OrderBy(r => _attempted.Contains(r.Id)).ToList();
        }

        public void Attempted(ZanoReceipt receipt) => _attempted.Add(receipt.Id);

        // It joined a pass that had no time to look it up. It goes first again.
        public void NotReached(string receiptId) => _attempted.Remove(receiptId);

        public void Done(string receiptId)
        {
            _done.Add(receiptId);
            _attempted.Remove(receiptId);
        }

        public void PassFinished(bool unfinished) => _unfinished = unfinished;

        // Forget receipts that left the history window. Only after a full read.
        public void Prune(IEnumerable<ZanoTransfer> transfers)
        {
            var present = transfers.SelectMany(Receipts).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _done.IntersectWith(present);
            _attempted.IntersectWith(present);
        }

        private static IEnumerable<ZanoReceipt> Receipts(ZanoTransfer transfer)
        {
            if (string.IsNullOrEmpty(transfer?.TxHash) || transfer.SubtransfersByPid is null)
            {
                yield break;
            }
            foreach (var group in transfer.SubtransfersByPid)
            {
                var assets = group.Subtransfers?.Where(s => s.IsIncome).Select(s => s.AssetId).Distinct().ToArray();
                if (!string.IsNullOrEmpty(group.PaymentId) && assets is { Length: > 0 })
                {
                    yield return new ZanoReceipt(transfer.TxHash, group.PaymentId, assets);
                }
            }
        }
    }
}