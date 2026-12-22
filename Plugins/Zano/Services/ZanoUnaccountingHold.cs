using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Zano.Services
{
    // A settled payment that looks lost and was left alone by the blast-radius cap.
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

    // The cap's memory: which payments are on hold per wallet, and which of them a server
    // admin has accepted as lost.
    //
    // An approval names payments, never a number. It works once per payment, only while a
    // pass still finds that payment missing on the daemon and in the wallet, and it ends
    // after ApprovalLifetime or as soon as the payment is seen again. Approved payments keep
    // counting toward the cap until then, so a payment that goes missing later in the same
    // incident is held for its own approval instead of passing under a cap that the
    // approval has just emptied.
    //
    // Kept in memory on purpose: after a restart nothing is approved. The next passes
    // rebuild the list from the payment rows, and the admin decides on what it shows then.
    //
    // Written by the payment listener, read and approved from web requests.
    public sealed class ZanoUnaccountingHold
    {
        // Page where a server admin reviews and approves.
        public const string ReviewPath = "/server/zano/reconciliation";

        internal static readonly TimeSpan ApprovalLifetime = TimeSpan.FromHours(1);

        // A held payment no pass has confirmed for this long is dropped from the list.
        internal static readonly TimeSpan HeldLifetime = TimeSpan.FromHours(1);

        private readonly object _lock = new();
        private readonly Dictionary<string, Wallet> _wallets = new(StringComparer.Ordinal);

        internal sealed record Decision(
            IReadOnlySet<string> Apply,
            IReadOnlyDictionary<string, string> ApprovedBy,
            int HeldNow,
            int HeldTotal);

        public sealed record ApprovalResult(int Approved, int AlreadyApproved, int NoLongerHeld, int StillHeld);

        // What a pass may do with the settled payments it found missing on both sides.
        internal Decision Decide(string walletKey, IReadOnlyCollection<ZanoHeldPayment> missing, int limit, DateTimeOffset now)
        {
            lock (_lock)
            {
                var wallet = Current(walletKey, now);
                var keys = missing.Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var involved = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                // A pass cut short sees only part of an incident. What earlier passes held
                // still counts, or that part would slip under the cap.
                involved.UnionWith(wallet.Held.Keys);
                involved.UnionWith(wallet.Approvals.Keys);

                var approvedBy = wallet.Approvals
                    .Where(a => !a.Value.Used && keys.Contains(a.Key))
                    .ToDictionary(a => a.Key, a => a.Value.By, StringComparer.OrdinalIgnoreCase);
                if (involved.Count <= limit)
                {
                    return new Decision(keys, approvedBy, 0, 0);
                }

                foreach (var payment in missing)
                {
                    wallet.Held[payment.Key] = (payment, now);
                }
                return new Decision(
                    approvedBy.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
                    approvedBy,
                    keys.Count(k => !approvedBy.ContainsKey(k)),
                    wallet.Held.Keys.Count(k => !wallet.IsApproved(k)));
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
                    if (wallet.Approvals.TryGetValue(key, out var approval))
                    {
                        wallet.Approvals[key] = approval with { Used = true };
                    }
                }
            }
        }

        // The payment is on the daemon or in the wallet: it is not lost, and an approval
        // given while it looked lost no longer stands.
        internal void Seen(string walletKey, string key)
        {
            lock (_lock)
            {
                if (_wallets.TryGetValue(walletKey, out var wallet))
                {
                    wallet.Held.Remove(key);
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
                    .SelectMany(w => w.Held.Select(h => (h.Value.Payment, w.IsApproved(h.Key))))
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
                            stillHeld += wallet.IsApproved(key) ? 0 : 1;
                        }
                        else if (wallet.IsApproved(key))
                        {
                            already++;
                        }
                        else
                        {
                            wallet.Approvals[key] = new Approval(approvedBy, now, false);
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
            return wallet;
        }

        private sealed record Approval(string By, DateTimeOffset At, bool Used);

        private sealed class Wallet
        {
            public Dictionary<string, (ZanoHeldPayment Payment, DateTimeOffset At)> Held { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, Approval> Approvals { get; } = new(StringComparer.OrdinalIgnoreCase);
            public bool IsApproved(string key) => Approvals.TryGetValue(key, out var approval) && !approval.Used;
        }
    }
}