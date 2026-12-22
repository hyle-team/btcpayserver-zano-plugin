using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Zano.Services
{
    // A settled payment that looks lost and was left alone by the limit on unapproved losses.
    public sealed record ZanoHeldPayment(
        string CryptoCode,
        string PaymentId,
        string InvoiceId,
        string InvoiceStatus,
        string TransactionId,
        decimal Amount,
        string Currency)
    {
        public string Key => KeyOf(CryptoCode, PaymentId);
        public static string KeyOf(string cryptoCode, string paymentId) => $"{cryptoCode}/{paymentId}";
    }

    // Decides which lost payments a pass may mark without a server admin, and remembers
    // which are on hold and which an admin has accepted as lost.
    //
    // The limit counts every settled payment of the wallet that is missing now or was lost
    // within LossWindow, however far its own checks have got. Payments that vanish together
    // rarely reach the last check in the same pass, so counting only those would let a large
    // loss through in small parts.
    //
    // An approval names payments, never a number. It works once per payment, only while a
    // pass still finds that payment missing on the daemon and in the wallet, and it ends
    // after ApprovalLifetime or as soon as the payment is seen again. Marked payments keep
    // counting toward the limit, so a payment that goes missing later in the same incident
    // is held for its own approval.
    //
    // Approvals and the list are kept in memory on purpose: after a restart nothing is
    // approved. The next passes rebuild the list from the payment rows, and the admin decides
    // on what it shows then. Marked payments are counted from their rows as well (see
    // ZanoListener), so a restart does not forget them.
    //
    // Written by the payment listener, read and approved from web requests.
    public sealed class ZanoUnaccountingHold
    {
        // Page where a server admin reviews and approves.
        public const string ReviewPath = "/server/zano/reconciliation";

        internal static readonly TimeSpan ApprovalLifetime = TimeSpan.FromHours(1);

        // How long a loss counts toward the limit after it was marked, or after a payment
        // that was on hold came back. It has to outlast the spread between payments that
        // vanish together (a cached daemon answer lives 5 minutes, then come 5 polls) and
        // the reorganization or node fault behind it. Equal to ApprovalLifetime, so accepted
        // and automatic losses count alike.
        internal static readonly TimeSpan LossWindow = TimeSpan.FromHours(1);

        // A held payment no pass has confirmed for this long is dropped from the list.
        internal static readonly TimeSpan HeldLifetime = TimeSpan.FromHours(1);

        private readonly object _lock = new();
        private readonly Dictionary<string, Wallet> _wallets = new(StringComparer.Ordinal);

        internal sealed record Decision(
            IReadOnlySet<string> Apply,
            IReadOnlyDictionary<string, string> ApprovedBy,
            int HeldNow,
            int HeldTotal,
            int Waiting = 0);

        public sealed record ApprovalResult(int Approved, int AlreadyApproved, int NoLongerHeld, int StillHeld);

        // What a pass may do with the settled payments that reached the last check.
        //   suspected     missing on both sides too, but not checked often enough yet
        //   lostRecently  payments whose row says they were marked within LossWindow
        //   unknown       other settled payments without a fresh answer
        internal Decision Decide(
            string walletKey,
            IReadOnlyCollection<ZanoHeldPayment> missing,
            int limit,
            DateTimeOffset now,
            IReadOnlyCollection<ZanoHeldPayment> suspected = null,
            IReadOnlyCollection<string> lostRecently = null,
            int unknown = 0)
        {
            lock (_lock)
            {
                var wallet = Current(walletKey, now);
                var keys = missing.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var lost = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                lost.UnionWith((suspected ?? []).Select(p => p.Key));
                lost.UnionWith(lostRecently ?? []);
                lost.UnionWith(wallet.Recent.Keys);
                // A pass cut short sees only part of an incident. What earlier passes held
                // still counts, or that part would slip under the limit.
                lost.UnionWith(wallet.Held.Keys);
                lost.UnionWith(wallet.Approvals.Keys);

                var approvedBy = wallet.Approvals
                    .Where(a => keys.Contains(a.Key))
                    .ToDictionary(a => a.Key, a => a.Value.By, StringComparer.OrdinalIgnoreCase);
                var approved = approvedBy.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var unapproved = keys.Count - approved.Count;
                if (lost.Count > limit)
                {
                    foreach (var payment in missing.Concat(suspected ?? []))
                    {
                        wallet.Held[payment.Key] = (payment, now);
                    }
                    return new Decision(approved, approvedBy, unapproved, wallet.Held.Keys.Count(k => !wallet.Approvals.ContainsKey(k)));
                }
                if (lost.Count + unknown > limit)
                {
                    // Enough payments are unknown to exceed the limit. Not a hold: the next
                    // passes answer it one way or the other.
                    return new Decision(approved, approvedBy, 0, 0, unapproved);
                }
                return new Decision(keys, approvedBy, 0, 0);
            }
        }

        // Call after the payments were written as Unaccounted: this uses up their approval.
        internal void Applied(string walletKey, IEnumerable<string> keys, DateTimeOffset now)
        {
            lock (_lock)
            {
                var wallet = Current(walletKey, now);
                foreach (var key in keys)
                {
                    wallet.Held.Remove(key);
                    wallet.Approvals.Remove(key);
                    wallet.Recent[key] = now;
                }
            }
        }

        // The payment is on the daemon or in the wallet: it is not lost, and an approval
        // given while it looked lost no longer stands. It still counts for the rest of the
        // window, or the others of a large loss would pass as soon as a few came back.
        internal void Seen(string walletKey, string key)
        {
            lock (_lock)
            {
                if (_wallets.TryGetValue(walletKey, out var wallet))
                {
                    if (wallet.Held.Remove(key, out var held))
                    {
                        wallet.Recent[key] = held.At;
                    }
                    wallet.Approvals.Remove(key);
                }
            }
        }

        public IReadOnlyList<(ZanoHeldPayment Payment, bool Approved)> GetHeld(DateTimeOffset now)
        {
            lock (_lock)
            {
                return _wallets.Keys.ToList()
                    .Select(key => Current(key, now))
                    .SelectMany(w => w.Held.Select(h => (h.Value.Payment, w.Approvals.ContainsKey(h.Key))))
                    .OrderBy(h => h.Payment.InvoiceId, StringComparer.Ordinal)
                    .ThenBy(h => h.Payment.Key, StringComparer.Ordinal)
                    .ToList();
            }
        }

        // Approves exactly the given payments, and of those only the ones on hold right
        // now. Repeating the call changes nothing, so a double click is harmless.
        public ApprovalResult Approve(IEnumerable<string> keys, string approvedBy, DateTimeOffset now)
        {
            lock (_lock)
            {
                var requested = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var approved = 0;
                var already = 0;
                var stillHeld = 0;
                foreach (var wallet in _wallets.Keys.ToList().Select(key => Current(key, now)))
                {
                    foreach (var key in wallet.Held.Keys)
                    {
                        if (!requested.Contains(key))
                        {
                            stillHeld += wallet.Approvals.ContainsKey(key) ? 0 : 1;
                        }
                        else if (wallet.Approvals.ContainsKey(key))
                        {
                            already++;
                        }
                        else
                        {
                            wallet.Approvals[key] = new Approval(approvedBy, now);
                            approved++;
                        }
                    }
                }
                return new ApprovalResult(approved, already, requested.Count - approved - already, stillHeld);
            }
        }

        private Wallet Current(string walletKey, DateTimeOffset now)
        {
            if (!_wallets.TryGetValue(walletKey, out var wallet))
            {
                wallet = new Wallet();
                _wallets[walletKey] = wallet;
            }
            foreach (var key in wallet.Held.Where(h => now - h.Value.At >= HeldLifetime).Select(h => h.Key).ToList())
            {
                wallet.Held.Remove(key);
            }
            foreach (var key in wallet.Approvals.Where(a => now - a.Value.At >= ApprovalLifetime).Select(a => a.Key).ToList())
            {
                wallet.Approvals.Remove(key);
            }
            foreach (var key in wallet.Recent.Where(r => now - r.Value >= LossWindow).Select(r => r.Key).ToList())
            {
                wallet.Recent.Remove(key);
            }
            return wallet;
        }

        private sealed record Approval(string By, DateTimeOffset At);

        private sealed class Wallet
        {
            public Dictionary<string, (ZanoHeldPayment Payment, DateTimeOffset At)> Held { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Approval> Approvals { get; } = new(StringComparer.OrdinalIgnoreCase);

            // Marked, or held and then seen again, within LossWindow.
            public Dictionary<string, DateTimeOffset> Recent { get; } = new(StringComparer.OrdinalIgnoreCase);
        }
    }
}