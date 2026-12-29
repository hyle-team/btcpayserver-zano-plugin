using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Zano.Services
{
    // What is known about a wallet's other settled payments since one of them went missing.
    //
    // A payment is marked after several missed checks, but payments that vanish together do
    // not get there together: a positive daemon answer is cached, and a slow daemon spreads
    // one round over several passes. Before the first of them is marked, each other settled
    // payment therefore needs an answer NEWER than the first miss of the one being marked.
    // Missing payments show up that way and count toward the limit (see ZanoListener.LossLimit).
    //
    // "Newer" is the order in which answers arrived, not wall-clock time. In memory only:
    // after a restart there are no cached answers either, and everything is asked again.
    internal sealed class ZanoLossEvidence
    {
        // Turns without an answer after which a payment stops delaying the others. Without
        // this, one transaction the daemon cannot answer for would block every real loss.
        internal const int MaxUnansweredTurns = 3;

        private readonly Dictionary<string, long> _firstMiss = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _seen = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Queue<long>> _unanswered = new(StringComparer.OrdinalIgnoreCase);

        // Payments that lost their block, but not their transaction: the number of checks in a
        // row that showed it (see ZanoListener.HasLostItsBlockAsync).
        private readonly Dictionary<string, int> _withoutBlock = new(StringComparer.OrdinalIgnoreCase);

        // A cached daemon answer must be newer than this. 0 while nothing is missing.
        public long LatestFirstMiss { get; private set; }

        // Returns true when nothing else was missing before.
        public bool Missing(string key, long order)
        {
            var opened = _firstMiss.Count == 0;
            if (_firstMiss.TryAdd(key, order))
            {
                LatestFirstMiss = Math.Max(LatestFirstMiss, order);
            }
            _seen.Remove(key);
            _unanswered.Remove(key);
            return opened;
        }

        public void Seen(string key, long order)
        {
            _firstMiss.Remove(key);
            _unanswered.Remove(key);
            _seen[key] = order;
            ResetWhenNothingIsMissing();
        }

        public void Unanswered(string key, long order)
        {
            if (_firstMiss.Count == 0)
            {
                return;
            }
            if (!_unanswered.TryGetValue(key, out var turns))
            {
                _unanswered[key] = turns = new Queue<long>();
            }
            turns.Enqueue(order);
            if (turns.Count > MaxUnansweredTurns)
            {
                turns.Dequeue();
            }
        }

        public int WithoutBlock(string key) => _withoutBlock[key] = _withoutBlock.GetValueOrDefault(key) + 1;

        public void InBlock(string key) => _withoutBlock.Remove(key);

        // Forget payments that are no longer settled or no longer scanned.
        public void Retain(IReadOnlySet<string> keys)
        {
            foreach (var key in _firstMiss.Keys.Concat(_seen.Keys).Concat(_unanswered.Keys).Concat(_withoutBlock.Keys).Where(k => !keys.Contains(k)).ToList())
            {
                _firstMiss.Remove(key);
                _seen.Remove(key);
                _unanswered.Remove(key);
                _withoutBlock.Remove(key);
            }
            ResetWhenNothingIsMissing();
        }

        public long LatestFirstMissOf(IEnumerable<string> keys)
            => keys.Select(key => _firstMiss.GetValueOrDefault(key)).DefaultIfEmpty().Max();

        // Seen after that point, or asked often enough without an answer.
        public bool IsAccountedForSince(string key, long order)
            => (_seen.TryGetValue(key, out var seen) && seen > order)
               || (_unanswered.TryGetValue(key, out var turns) && turns.Count == MaxUnansweredTurns && turns.Peek() > order);

        private void ResetWhenNothingIsMissing()
        {
            if (_firstMiss.Count == 0)
            {
                _seen.Clear();
                _unanswered.Clear();
                LatestFirstMiss = 0;
            }
        }
    }
}