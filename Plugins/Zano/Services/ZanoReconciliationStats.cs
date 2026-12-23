using System;
using System.Collections.Generic;

namespace BTCPayServer.Plugins.Zano.Services
{
    // What a payment pass did, in numbers. Only counts belong here: the hourly summary
    // built from them is logged at Information, where payment ids and transaction
    // hashes must not appear.
    internal sealed class ZanoReconciliationStats
    {
        public long Passes { get; set; }

        // Poll ticks merged into one that was already waiting (see ZanoListener.QueuePoll).
        public long CoalescedPolls { get; set; }

        // Transactions asked for by RPC, on the daemon or the wallet. Cached answers are
        // not lookups.
        public long Lookups { get; set; }

        // Conclusive "the daemon does not have this transaction" answers.
        public long NotFound { get; set; }

        // Lookups that proved nothing: failed, cancelled by the pass budget, malformed,
        // no provable placement, or "not found" from a daemon that did not show it
        // follows the wallet's chain.
        public long Inconclusive { get; set; }

        // Settled payments marked Unaccounted, and those left alone because more were lost
        // than the limit allows. A held payment is counted again by every pass that holds it.
        public long Unaccounted { get; set; }
        public long Held { get; set; }

        public bool NothingProven => Lookups > 0 && Inconclusive == Lookups;

        public void DiscountNotFound()
        {
            Inconclusive += NotFound;
            NotFound = 0;
        }

        public void Add(ZanoReconciliationStats other)
        {
            Passes += other.Passes;
            CoalescedPolls += other.CoalescedPolls;
            Lookups += other.Lookups;
            NotFound += other.NotFound;
            Inconclusive += other.Inconclusive;
            Unaccounted += other.Unaccounted;
            Held += other.Held;
        }
    }

    // Adds passes up per wallet and hands back the totals once per interval. The first
    // pass after a start is reported at once, so an operator sees that passes run.
    internal sealed class ZanoReconciliationStatsLog
    {
        internal static readonly TimeSpan SummaryInterval = TimeSpan.FromHours(1);

        private readonly Dictionary<string, (DateTimeOffset Since, bool Reported, ZanoReconciliationStats Totals)> _wallets = new(StringComparer.Ordinal);

        public void RecordCoalescedPoll(string walletKey, DateTimeOffset now)
        {
            lock (_wallets)
            {
                Current(walletKey, now).Totals.CoalescedPolls++;
            }
        }

        // The totals since the last summary when one is due, else null.
        public (ZanoReconciliationStats Totals, TimeSpan Period)? RecordPass(string walletKey, ZanoReconciliationStats pass, DateTimeOffset now)
        {
            lock (_wallets)
            {
                var entry = Current(walletKey, now);
                entry.Totals.Add(pass);
                entry.Totals.Passes++;
                if (entry.Reported && now - entry.Since < SummaryInterval)
                {
                    return null;
                }
                _wallets[walletKey] = (now, true, new ZanoReconciliationStats());
                return (entry.Totals, now - entry.Since);
            }
        }

        private (DateTimeOffset Since, bool Reported, ZanoReconciliationStats Totals) Current(string walletKey, DateTimeOffset now)
        {
            if (!_wallets.TryGetValue(walletKey, out var entry))
            {
                entry = (now, false, new ZanoReconciliationStats());
                _wallets[walletKey] = entry;
            }
            return entry;
        }
    }
}