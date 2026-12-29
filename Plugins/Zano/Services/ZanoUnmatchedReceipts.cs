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
        private readonly Dictionary<string, long> _attempted = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _notReached = new(StringComparer.OrdinalIgnoreCase);
        private long _attempts;
        private int _turn;
        private bool _unfinished = true;

        // Nothing is known yet, or receipts are waiting that may lie past the first page.
        public bool NeedsFullHistory => _unfinished || _done.Count > MaxRemembered;

        public bool HasNew(ZanoTransfer transfer) => Receipts(transfer).Any(r => !_done.Contains(r.Id));

        // Receipts to look up. A pass takes only the first of them, and somebody can send more
        // than that all the time. So three take turns: the newest and the oldest that were not
        // tried yet, and the one whose last try is longest ago. New ones are found at once, old
        // ones before they leave the history window, and those that could not be proven on the
        // daemon neither wait for ever nor keep the rest from their turn. Before all of them come
        // those that joined a pass and had no time in it. With a slow daemon they leave little
        // room, so the turns go on where the last pass stopped.
        // transfers: newest first.
        public List<ZanoReceipt> Pending(IEnumerable<ZanoTransfer> transfers, ISet<string> matchedPaymentIds)
        {
            var pending = transfers.SelectMany(Receipts)
                .Where(r => !matchedPaymentIds.Contains(r.PaymentId) && !_done.Contains(r.Id))
                .DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
                .ToLookup(r => _attempted.ContainsKey(r.Id));
            var untried = pending[false].ToList();
            var tried = pending[true].OrderBy(r => _attempted[r.Id]).ToList();
            List<ZanoReceipt>[] inTurn = [untried, Enumerable.Reverse(untried).ToList(), tried];
            return tried.Where(r => _notReached.Contains(r.Id))
                .Concat(Enumerable.Range(0, Math.Max(untried.Count, tried.Count))
                    .SelectMany(n => Enumerable.Range(_turn, inTurn.Length).Select(turn => inTurn[turn % inTurn.Length].ElementAtOrDefault(n))))
                .Where(r => r != null).Distinct().ToList();
        }

        public void Attempted(ZanoReceipt receipt)
        {
            if (!_notReached.Remove(receipt.Id))
            {
                _turn = (_turn + 1) % 3;
            }
            _attempted[receipt.Id] = ++_attempts;
        }

        // It joined a pass that had no time to look it up. It goes first in the next one.
        public void NotReached(string receiptId)
        {
            if (_attempted.ContainsKey(receiptId))
            {
                _notReached.Add(receiptId);
            }
        }

        public void Done(string receiptId)
        {
            _done.Add(receiptId);
            _attempted.Remove(receiptId);
            _notReached.Remove(receiptId);
        }

        public void PassFinished(bool unfinished) => _unfinished = unfinished;

        // Forget receipts that left the history window. Only after a full read.
        public void Prune(IEnumerable<ZanoTransfer> transfers)
        {
            var present = transfers.SelectMany(Receipts).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _done.IntersectWith(present);
            _notReached.IntersectWith(present);
            foreach (var id in _attempted.Keys.Where(id => !present.Contains(id)).ToList())
            {
                _attempted.Remove(id);
            }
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