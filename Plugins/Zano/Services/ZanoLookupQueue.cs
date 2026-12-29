using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Zano.Services
{
    internal enum ZanoLookupKind
    {
        // Not recorded yet, on an open invoice.
        New,

        // Not recorded yet, on a closed invoice: paid late, or missed by an older version.
        Late,

        // Recorded, but not settled.
        Unsettled,

        // Settled. Looked up again to notice when it loses its confirmations.
        Settled
    }

    // A transaction the wallet reports and the daemon has to confirm. It can pay many invoices.
    // Its kind is the first of theirs in the order above.
    internal sealed record ZanoLookup(string Key, ZanoLookupKind Kind);

    // The order in which a pass asks the daemon about transactions. A pass has a fixed time for
    // this and a slow daemon answers only a few lookups in it, so the order decides how long a
    // payment waits:
    //   1. payments to open invoices that were never looked up, oldest first
    //   2. the lookup the last pass ran out of time for
    //   3. the other payments that are not settled: new, late, unsettled
    //   4. settled payments
    // No payment keeps the others from their turn, however slow the daemon is:
    //   - A transaction has one turn, however many invoices it pays.
    //   - While others wait, every fourth lookup goes to a settled payment, and every eighth to
    //     steps 2 and 3.
    //   - Within a kind, the one that waits longest goes first: since it was first seen, or
    //     since its last turn.
    //   - When the time runs out in step 3, the next pass goes on with the kind after that one.
    //   - A lookup gives up its place only for an answer or after a whole pass. When it is cut
    //     short in step 2 as well, it starts the next pass.
    //
    // One per wallet, used from one pass at a time (the pass holds the wallet's scan lock). In
    // memory only: it decides the order of work, never a payment's state.
    internal sealed class ZanoLookupQueue
    {
        // Lookups of others after which one is due.
        private const int OthersPerSettled = 3;
        private const int OthersPerRepeated = 7;
        private const int MaxRemembered = 10_000;
        private readonly Dictionary<string, long> _waitsSince = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _hadTurn = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ZanoLookup> _waiting = [];
        private ZanoLookup _interrupted;
        private long _clock;
        private bool _turnInPass;
        private int _sinceSettled;
        private int _sinceRepeated;

        // The lookups of this pass that had no turn yet, in their order.
        public IReadOnlyList<ZanoLookup> Waiting => _waiting;

        // lookups: newest payment first.
        public ZanoLookup[] StartPass(IReadOnlyCollection<ZanoLookup> lookups)
        {
            _interrupted = _waiting.FirstOrDefault(IsRepeated);
            if (_interrupted is null)
            {
                _sinceRepeated = 0;
            }
            if (_waiting.All(l => l.Kind != ZanoLookupKind.Settled))
            {
                _sinceSettled = 0;
            }
            _turnInPass = false;
            if (_waitsSince.Count > MaxRemembered)
            {
                var current = lookups.Select(l => l.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _hadTurn.IntersectWith(current);
                foreach (var key in _waitsSince.Keys.Where(k => !current.Contains(k)).ToList())
                {
                    _waitsSince.Remove(key);
                }
            }
            foreach (var lookup in lookups.Reverse())
            {
                _waitsSince.TryAdd(lookup.Key, ++_clock);
            }

            var arrived = new Queue<ZanoLookup>(lookups.Where(NeverLookedUp).OrderBy(WaitsSince));
            var repeated = new Queue<ZanoLookup>(lookups.Where(IsRepeated).OrderBy(Rank).ThenBy(WaitsSince));
            var settled = new Queue<ZanoLookup>(lookups.Where(l => l.Kind == ZanoLookupKind.Settled).OrderBy(WaitsSince));
            _waiting.Clear();
            var (sinceSettled, sinceRepeated) = (_sinceSettled, _sinceRepeated);
            while (_waiting.Count < lookups.Count)
            {
                var next = settled.Count > 0 && sinceSettled >= OthersPerSettled ? settled
                    : repeated.Count > 0 && sinceRepeated >= OthersPerRepeated ? repeated
                    : arrived.Count > 0 ? arrived
                    : repeated.Count > 0 ? repeated
                    : settled;
                _waiting.Add(next.Dequeue());
                sinceSettled = next == settled ? 0 : sinceSettled + 1;
                sinceRepeated = next == repeated ? 0 : sinceRepeated + 1;
            }
            return _waiting.ToArray();
        }

        public void TookTurn(ZanoLookup lookup)
        {
            _sinceSettled = lookup.Kind == ZanoLookupKind.Settled ? 0 : _sinceSettled + 1;
            _sinceRepeated = IsRepeated(lookup) ? 0 : _sinceRepeated + 1;
            _waiting.Remove(lookup);
            _waitsSince[lookup.Key] = ++_clock;
            _hadTurn.Add(lookup.Key);
            _turnInPass = true;
        }

        // The time of the pass ran out during this lookup.
        public void CutShort(ZanoLookup lookup)
        {
            if (!_turnInPass)
            {
                // It had the whole pass. The others must not wait for it any longer.
                TookTurn(lookup);
                if (lookup.Kind != ZanoLookupKind.Settled)
                {
                    _sinceSettled = OthersPerSettled;
                }
            }
            else if (Same(lookup, _interrupted))
            {
                _sinceRepeated = OthersPerRepeated;
            }
        }

        private bool NeverLookedUp(ZanoLookup lookup) => lookup.Kind == ZanoLookupKind.New && !_hadTurn.Contains(lookup.Key);

        private bool IsRepeated(ZanoLookup lookup) => lookup.Kind != ZanoLookupKind.Settled && !NeverLookedUp(lookup);

        private long WaitsSince(ZanoLookup lookup) => _waitsSince[lookup.Key];

        private int Rank(ZanoLookup lookup)
        {
            const int kinds = (int)ZanoLookupKind.Settled;
            var first = _interrupted is null ? 0 : (int)_interrupted.Kind + 1;
            return Same(lookup, _interrupted) ? 0 : 1 + (((int)lookup.Kind - first + kinds) % kinds);
        }

        // The kind changes when a payment is recorded or settles.
        private static bool Same(ZanoLookup left, ZanoLookup right) => string.Equals(left?.Key, right?.Key, StringComparison.OrdinalIgnoreCase);
    }
}