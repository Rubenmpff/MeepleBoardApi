using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MeepleBoard.Services.Implementations
{
    /// <summary>
    /// Failed sign-ins, counted by email address (normalised and hashed, before anyone looks it up), so an address
    /// without an account is treated exactly like one with an account.
    ///
    /// - Per address and client: after <see cref="PairLimit"/> failures in <see cref="Window"/>, that client cannot try
    ///   that address for <see cref="Block"/>. Someone else's failures never lock the real person out on their own
    ///   connection.
    /// - Per address, from any client: after <see cref="AccountLimit"/> failures in <see cref="Window"/>, attempts are
    ///   refused for <see cref="Block"/>, except from clients that signed in to that address successfully in the last
    ///   <see cref="KnownClientTtl"/>. Guessing from many addresses stops; the person keeps signing in where they
    ///   usually do.
    ///
    /// The counters live in memory (one instance) and start again when the API restarts. The rate limits per client
    /// address (RateLimiting in appsettings) apply on top.
    /// </summary>
    public class LoginAttemptGuard
    {
        public const int PairLimit = 5;
        public const int AccountLimit = 20;
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan Block = TimeSpan.FromMinutes(15);
        public static readonly TimeSpan KnownClientTtl = TimeSpan.FromDays(30);

        private sealed record Counter(DateTime Start, int Count, DateTime? BlockedUntil);
        private readonly ConcurrentDictionary<string, Counter> _counters = new();
        private readonly ConcurrentDictionary<string, DateTime> _knownClients = new();
        private readonly Func<DateTime> _now;

        public LoginAttemptGuard() : this(() => DateTime.UtcNow) { }
        public LoginAttemptGuard(Func<DateTime> now) => _now = now;

        /// <summary>Whether this client may try this address now.</summary>
        public bool IsAllowed(string email, string? client)
        {
            var now = _now();
            var account = Hash(email);
            var pair = account + "|" + Hash(client ?? "");
            if (Blocked(pair, now)) return false;
            if (!Blocked(account, now)) return true;
            return _knownClients.TryGetValue(pair, out var seen) && now - seen < KnownClientTtl;
        }

        public void RecordFailure(string email, string? client)
        {
            var now = _now();
            var account = Hash(email);
            Count(account + "|" + Hash(client ?? ""), PairLimit, now);
            Count(account, AccountLimit, now);
            if (_counters.Count > 50_000) Prune(now);
        }

        /// <summary>A successful sign-in clears this client's failures and remembers it as a usual client.</summary>
        public void RecordSuccess(string email, string? client)
        {
            var pair = Hash(email) + "|" + Hash(client ?? "");
            _counters.TryRemove(pair, out _);
            _knownClients[pair] = _now();
        }

        private bool Blocked(string key, DateTime now) =>
            _counters.TryGetValue(key, out var c) && c.BlockedUntil is { } until && until > now;

        private void Count(string key, int limit, DateTime now) =>
            _counters.AddOrUpdate(key,
                _ => new Counter(now, 1, limit <= 1 ? now + Block : null),
                (_, c) =>
                {
                    if (c.BlockedUntil is { } until && until > now) return c;
                    var fresh = now - c.Start >= Window || c.BlockedUntil != null;
                    var count = fresh ? 1 : c.Count + 1;
                    return new Counter(fresh ? now : c.Start, count, count >= limit ? now + Block : null);
                });

        // Only hashes of the normalised address and of the client address are kept.
        private static string Hash(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToUpperInvariant())));

        private void Prune(DateTime now)
        {
            foreach (var (key, c) in _counters)
                if (now - c.Start >= Window && (c.BlockedUntil == null || c.BlockedUntil <= now)) _counters.TryRemove(key, out _);
            foreach (var (key, seen) in _knownClients)
                if (now - seen >= KnownClientTtl) _knownClients.TryRemove(key, out _);
        }
    }
}
