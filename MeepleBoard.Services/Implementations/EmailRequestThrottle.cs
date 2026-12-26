using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MeepleBoard.Services.Implementations
{
    /// <summary>
    /// The resend limits (60 s apart, 3 a day) counted per email address and reason, before anyone looks the
    /// address up: an address without an account is limited exactly like one with an account, so the answer
    /// never tells them apart. The per-account counts in EmailResendLogs still apply on top and survive restarts;
    /// this counter lives in memory (one instance) and starts again when the API restarts.
    /// </summary>
    public class EmailRequestThrottle
    {
        public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);
        public const int DailyLimit = 3;

        private sealed record Entry(DateOnly Day, int Count, DateTime Last);
        private readonly ConcurrentDictionary<string, Entry> _entries = new();
        private readonly Func<DateTime> _now;

        public EmailRequestThrottle() : this(() => DateTime.UtcNow) { }
        public EmailRequestThrottle(Func<DateTime> now) => _now = now;

        /// <summary>Counts the request and says whether it may go ahead; a refused request is not counted.</summary>
        public bool TryAcquire(string reason, string email)
        {
            var key = Key(reason, email);
            var now = _now();
            var today = DateOnly.FromDateTime(now);
            var allowed = false;
            _entries.AddOrUpdate(key,
                _ => { allowed = true; return new Entry(today, 1, now); },
                (_, entry) =>
                {
                    var count = entry.Day == today ? entry.Count : 0;
                    if (count >= DailyLimit || now - entry.Last < Cooldown) { allowed = false; return entry; }
                    allowed = true;
                    return new Entry(today, count + 1, now);
                });
            if (_entries.Count > 10_000) Prune(today);
            return allowed;
        }

        // Only a hash of the normalised address is kept.
        private static string Key(string reason, string email) =>
            reason + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToUpperInvariant())));

        private void Prune(DateOnly today)
        {
            foreach (var (key, entry) in _entries)
                if (entry.Day < today) _entries.TryRemove(key, out _);
        }
    }
}
