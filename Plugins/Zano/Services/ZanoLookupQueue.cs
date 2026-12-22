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

    // A payment the wallet reports and the daemon has to confirm.
    internal sealed record ZanoLookup(string Key, ZanoLookupKind Kind);

    // The order in which a pass asks the daemon about payments. A pass has a fixed time for
    // this and a slow daemon answers only a few lookups in it, so the order decides how long a
    // payment waits:
    //   1. payments to open invoices that were never looked up, oldest first
    //   2. the lookup the last pass ran out of time for
    //   3. the other payments that are not settled: new, late, unsettled
    //   4. settled payments
    // No payment keeps the others from their turn, however slow the daemon is:
    //   - Within a kind, the payment whose last turn is longest ago goes first.
    //   - When the time runs out in step 3, the next pass goes on with the kind after that one.
    //   - While others wait, every fourth lookup still goes to a settled payment.
    //   - A lookup gives up its place only for an answer or after a whole pass. When it is cut
    //     short in step 2 as well, it starts the next pass.
    // Only new payments that keep coming and take up all the time can hold up the late and
    // unsettled ones.
    //
    // One per wallet, used from one pass at a time (the pass holds the wallet's scan lock). In
    // memory only: it decides the order of work, never a payment's state.
    internal sealed class ZanoLookupQueue
    {
        private const int OthersPerSettled = 3;
        private const int MaxRemembered = 10_000;
        private readonly Dictionary<string, long> _lastTurn = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ZanoLookup> _waiting = [];
        private ZanoLookup _interrupted;
        private ZanoLookup _startWith;
        private long _turns;
        private long _turnsBeforePass;
        private int _othersSinceSettled;

        // The lookups of this pass that had no turn yet, in their order.
        public IReadOnlyList<ZanoLookup> Waiting => _waiting;

        // lookups: newest payment first.
        public ZanoLookup[] StartPass(IReadOnlyCollection<ZanoLookup> lookups)
        {
            _interrupted = _waiting.FirstOrDefault(l => l.Kind != ZanoLookupKind.Settled && !NeverLookedUp(l));
            if (_waiting.All(l => l.Kind != ZanoLookupKind.Settled))
            {
                _othersSinceSettled = 0;
            }
            _turnsBeforePass = _turns;
            if (_lastTurn.Count > MaxRemembered)
            {
                var current = lookups.Select(l => l.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var key in _lastTurn.Keys.Where(k => !current.Contains(k)).ToList())
                {
                    _lastTurn.Remove(key);
                }
            }

            var settled = new Queue<ZanoLookup>(lookups.Where(l => l.Kind == ZanoLookupKind.Settled).OrderBy(LastTurn));
            var others = lookups.Where(NeverLookedUp).Reverse()
                .Concat(lookups.Where(l => l.Kind != ZanoLookupKind.Settled && !NeverLookedUp(l)).OrderBy(Rank).ThenBy(LastTurn))
                .OrderByDescending(l => Same(l, _startWith)).ToList();
            _startWith = null;
            _waiting.Clear();
            var sinceSettled = _othersSinceSettled;
            foreach (var lookup in others)
            {
                if (sinceSettled >= OthersPerSettled && settled.TryDequeue(out var recheck))
                {
                    _waiting.Add(recheck);
                    sinceSettled = 0;
                }
                _waiting.Add(lookup);
                sinceSettled++;
            }
            _waiting.AddRange(settled);
            return _waiting.ToArray();
        }

        public void TookTurn(ZanoLookup lookup)
        {
            _waiting.Remove(lookup);
            _lastTurn[lookup.Key] = ++_turns;
            _othersSinceSettled = lookup.Kind == ZanoLookupKind.Settled ? 0 : _othersSinceSettled + 1;
        }

        // The time of the pass ran out during this lookup.
        public void CutShort(ZanoLookup lookup)
        {
            if (_turns == _turnsBeforePass)
            {
                // It had the whole pass. The others must not wait for it any longer.
                TookTurn(lookup);
                if (lookup.Kind != ZanoLookupKind.Settled)
                {
                    _othersSinceSettled = OthersPerSettled;
                }
            }
            else if (Same(lookup, _interrupted))
            {
                _startWith = lookup;
            }
        }

        private bool NeverLookedUp(ZanoLookup lookup) => lookup.Kind == ZanoLookupKind.New && !_lastTurn.ContainsKey(lookup.Key);

        private long LastTurn(ZanoLookup lookup) => _lastTurn.GetValueOrDefault(lookup.Key);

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