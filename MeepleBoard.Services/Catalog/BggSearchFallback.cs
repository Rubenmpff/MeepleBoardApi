using MeepleBoard.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;

namespace MeepleBoard.Services.Catalog
{
    /// <summary>Settings of the BGG search fallback (section <c>Bgg:SearchFallback</c>).</summary>
    public sealed class BggSearchFallbackOptions
    {
        public const string Section = "Bgg:SearchFallback";

        public bool Enabled { get; set; } = true;
        /// <summary>Shorter queries never reach BGG (the app already waits for 2–3 letters and a pause in typing).</summary>
        public int MinQueryLength { get; set; } = 3;
        /// <summary>Best text matches detailed with /thing: 40 means one /search and two /thing requests per new query.</summary>
        public int MaxCandidates { get; set; } = 40;
        /// <summary>New BGG lookups allowed per minute for the whole API; beyond it the search answers without BGG.</summary>
        public int MaxLookupsPerMinute { get; set; } = 12;
        public int MaxConcurrentLookups { get; set; } = 2;
        public int LookupTimeoutSeconds { get; set; } = 20;
        public int CacheHours { get; set; } = 6;
        public int EmptyCacheMinutes { get; set; } = 30;
        /// <summary>After a BGG failure, no lookups for this long (an outage or a bad token is not retried per keystroke).</summary>
        public int FailureCooldownSeconds { get; set; } = 60;
    }

    /// <summary>What the fallback had for a query: <c>Available</c> false means BGG was not asked or failed (unknown, not "none").</summary>
    public sealed record BggFallbackResult(bool Available, IReadOnlyList<GameSuggestionDto> Pool)
    {
        public static readonly BggFallbackResult Unavailable = new(false, []);
    }

    /// <summary>
    /// Search on BGG for queries the local catalogue does not know. One lookup per query (cached), shared by concurrent
    /// requests, limited per minute and in parallel, with its own timeout so a cancelled request does not waste it.
    /// It only reads: nothing is imported until the user picks a game (POST game/import/{bggId}).
    /// </summary>
    public sealed class BggSearchFallback
    {
        private const string CooldownKey = "bgg:fallback:cooldown";
        private readonly IServiceScopeFactory _scopes;
        private readonly IHttpContextAccessor _http;
        private readonly IMemoryCache _cache;
        private readonly BggSearchFallbackOptions _options;
        private readonly ILogger<BggSearchFallback> _logger;
        private readonly ConcurrentDictionary<string, Lazy<Task<BggFallbackResult>>> _inFlight = new();
        private readonly SemaphoreSlim _parallel;
        private readonly Lock _windowLock = new();
        private readonly Queue<DateTime> _window = new();

        public BggSearchFallback(IServiceScopeFactory scopes, IHttpContextAccessor http, IMemoryCache cache, IOptions<BggSearchFallbackOptions> options, ILogger<BggSearchFallback> logger)
        {
            _http = http;
            _scopes = scopes;
            _cache = cache;
            _options = options.Value;
            _logger = logger;
            _parallel = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentLookups));
        }

        /// <summary>
        /// Only for signed-in people: the search routes are public, and a visitor must not spend the API's BGG allowance.
        /// Background work (no request) never searches BGG either.
        /// </summary>
        public bool Applies(string normalizedQuery) =>
            _options.Enabled && normalizedQuery.Length >= _options.MinQueryLength
            && _http.HttpContext?.User.Identity?.IsAuthenticated == true;

        /// <param name="normalizedQuery">Cache key (lower case, no accents).</param>
        /// <param name="query">What the user typed, sent to BGG as is (BGG matches accents itself).</param>
        public async Task<BggFallbackResult> GetAsync(string normalizedQuery, string query, CancellationToken cancellationToken)
        {
            if (!Applies(normalizedQuery)) return BggFallbackResult.Unavailable;
            var key = $"bgg:fallback:{normalizedQuery}";
            if (_cache.TryGetValue(key, out BggFallbackResult? cached) && cached is not null) return cached;
            if (_cache.TryGetValue(CooldownKey, out _)) return BggFallbackResult.Unavailable;

            // Concurrent requests for the same query (pages, the total, several users) share one lookup.
            var lookup = _inFlight.GetOrAdd(key, k => new Lazy<Task<BggFallbackResult>>(() => LookupAsync(k, normalizedQuery, query.Trim())));
            return await lookup.Value.WaitAsync(cancellationToken);
        }

        /// <summary>Number of BGG lookups started since the process began (tests and logs).</summary>
        public int LookupsStarted => _lookupsStarted;
        private int _lookupsStarted;

        private async Task<BggFallbackResult> LookupAsync(string key, string normalizedQuery, string query)
        {
            try
            {
                if (!TryTakeWindowSlot())
                {
                    _logger.LogInformation("Fallback BGG: limite de {Limit} pesquisas por minuto atingido.", _options.MaxLookupsPerMinute);
                    return BggFallbackResult.Unavailable;
                }
                if (!await _parallel.WaitAsync(TimeSpan.FromSeconds(2)))
                    return BggFallbackResult.Unavailable;
                try
                {
                    Interlocked.Increment(ref _lookupsStarted);
                    // Own timeout, not the caller's token: the first caller may give up while others wait for the result.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.LookupTimeoutSeconds));
                    await using var scope = _scopes.CreateAsyncScope();
                    var bgg = scope.ServiceProvider.GetRequiredService<IBGGService>();
                    var pool = await bgg.SearchSuggestionPoolAsync(query, _options.MaxCandidates, timeout.Token);
                    var result = new BggFallbackResult(true, pool);
                    _cache.Set(key, result, pool.Count > 0 ? TimeSpan.FromHours(_options.CacheHours) : TimeSpan.FromMinutes(_options.EmptyCacheMinutes));
                    _logger.LogInformation("Fallback BGG '{Query}': {Count} jogos.", normalizedQuery, pool.Count);
                    return result;
                }
                finally
                {
                    _parallel.Release();
                }
            }
            catch (Exception ex)
            {
                _cache.Set(CooldownKey, true, TimeSpan.FromSeconds(_options.FailureCooldownSeconds));
                _logger.LogWarning("Fallback BGG '{Query}' indisponível ({Error}); pausa de {Seconds} s.", normalizedQuery, ex.GetType().Name, _options.FailureCooldownSeconds);
                return BggFallbackResult.Unavailable;
            }
            finally
            {
                _inFlight.TryRemove(key, out _);
            }
        }

        private bool TryTakeWindowSlot()
        {
            lock (_windowLock)
            {
                var now = DateTime.UtcNow;
                while (_window.Count > 0 && now - _window.Peek() > TimeSpan.FromMinutes(1)) _window.Dequeue();
                if (_window.Count >= _options.MaxLookupsPerMinute) return false;
                _window.Enqueue(now);
                return true;
            }
        }
    }
}
