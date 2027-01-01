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
    /// <summary>Settings of the live BGG lookups made by searches and match expansions (section <c>Bgg:SearchFallback</c>).</summary>
    public sealed class BggSearchFallbackOptions
    {
        public const string Section = "Bgg:SearchFallback";

        public bool Enabled { get; set; } = true;
        /// <summary>Shorter queries never reach BGG (the app already waits for 2–3 letters and a pause in typing).</summary>
        public int MinQueryLength { get; set; } = 3;
        /// <summary>
        /// Memory guard, not a page limit: games kept from one BGG /search. Beyond it the search says it is truncated
        /// (the app asks for a more precise name) instead of pretending the list is complete.
        /// </summary>
        public int MaxSearchItems { get; set; } = 5000;
        /// <summary>New BGG requests allowed per minute for the whole API; beyond it the answer says BGG was not reached.</summary>
        public int MaxLookupsPerMinute { get; set; } = 12;
        public int MaxConcurrentLookups { get; set; } = 2;
        public int LookupTimeoutSeconds { get; set; } = 20;
        public int CacheHours { get; set; } = 6;
        public int EmptyCacheMinutes { get; set; } = 30;
        /// <summary>Cover, players and rating of one game, and the expansions BGG links to a base game.</summary>
        public int DetailsCacheHours { get; set; } = 24;
        /// <summary>After a BGG failure, no requests for this long (an outage or a bad token is not retried per keystroke).</summary>
        public int FailureCooldownSeconds { get; set; } = 60;
        /// <summary>Size of the BGG data cache, counted in games (one search of 300 games uses 300).</summary>
        public long CacheSizeLimit { get; set; } = 100_000;
    }

    /// <summary>Whether BGG was asked: <c>Off</c> (not for this request), <c>Ok</c>, or <c>Unavailable</c> (asked, no answer).</summary>
    public enum BggReach { Off, Ok, Unavailable }

    /// <summary>What a live BGG call gave: <c>Ok</c> false means unknown (limit, cooldown, failure), never "none".</summary>
    public readonly record struct BggCall<T>(bool Ok, T? Value)
    {
        public static readonly BggCall<T> Failed = new(false, default);
    }

    /// <summary>
    /// The API's whole allowance of live BGG requests: per-minute window, parallel limit, cooldown after a failure, and
    /// one shared request per key (concurrent pages, totals and users wait for the same answer). Each call runs with its
    /// own timeout, so a cancelled request does not waste a lookup others are waiting for. Owns the BGG data cache.
    /// </summary>
    public sealed class BggRequestBudget : IDisposable
    {
        private const string CooldownKey = "bgg:cooldown";
        private readonly IServiceScopeFactory _scopes;
        private readonly BggSearchFallbackOptions _options;
        private readonly ILogger<BggRequestBudget> _logger;
        private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _inFlight = new();
        private readonly SemaphoreSlim _parallel;
        private readonly Lock _windowLock = new();
        private readonly Queue<DateTime> _window = new();
        private int _requestsStarted;

        public BggRequestBudget(IServiceScopeFactory scopes, IOptions<BggSearchFallbackOptions> options, ILogger<BggRequestBudget> logger)
        {
            _scopes = scopes;
            _options = options.Value;
            _logger = logger;
            _parallel = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentLookups));
            Cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = Math.Max(1000, _options.CacheSizeLimit) });
        }

        /// <summary>BGG data only, bounded: every entry declares its size in games.</summary>
        public MemoryCache Cache { get; }
        public BggSearchFallbackOptions Options => _options;
        /// <summary>Live BGG calls started since the process began (tests and logs).</summary>
        public int RequestsStarted => _requestsStarted;

        public async Task<BggCall<T>> RunAsync<T>(string key, Func<IBGGService, CancellationToken, Task<T>> call, CancellationToken cancellationToken)
            where T : class
        {
            if (Cache.TryGetValue(CooldownKey, out _)) return BggCall<T>.Failed;
            var shared = _inFlight.GetOrAdd(key, k => new Lazy<Task<object?>>(() => CallAsync(k, call)));
            var value = await shared.Value.WaitAsync(cancellationToken);
            return value is T result ? new BggCall<T>(true, result) : BggCall<T>.Failed;
        }

        private async Task<object?> CallAsync<T>(string key, Func<IBGGService, CancellationToken, Task<T>> call) where T : class
        {
            try
            {
                if (!TryTakeWindowSlot())
                {
                    _logger.LogInformation("BGG: limite de {Limit} pedidos por minuto atingido ({Key}).", _options.MaxLookupsPerMinute, key);
                    return null;
                }
                if (!await _parallel.WaitAsync(TimeSpan.FromSeconds(2))) return null;
                try
                {
                    Interlocked.Increment(ref _requestsStarted);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.LookupTimeoutSeconds));
                    await using var scope = _scopes.CreateAsyncScope();
                    return await call(scope.ServiceProvider.GetRequiredService<IBGGService>(), timeout.Token);
                }
                finally
                {
                    _parallel.Release();
                }
            }
            catch (Exception ex)
            {
                Cache.Set(CooldownKey, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(_options.FailureCooldownSeconds) });
                _logger.LogWarning("BGG indisponível em {Key} ({Error}); pausa de {Seconds} s.", key, ex.GetType().Name, _options.FailureCooldownSeconds);
                return null;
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

        public void Dispose()
        {
            Cache.Dispose();
            _parallel.Dispose();
        }
    }

    /// <summary>What BGG's /search had for a query: <c>Reach</c> says whether it was asked and answered.</summary>
    public sealed record BggFallbackResult(BggReach Reach, IReadOnlyList<GameSuggestionDto> Pool, bool Truncated)
    {
        public static readonly BggFallbackResult Off = new(BggReach.Off, [], false);
        public static readonly BggFallbackResult Unavailable = new(BggReach.Unavailable, [], false);
    }

    /// <summary>
    /// Live BGG search for signed-in people: every game /search finds for the query (one request, cached), with only id,
    /// name, year and type. Covers, players and ratings come later, only for the games of the page shown
    /// (<see cref="BggGameDetails"/>). It only reads: nothing is imported until the user picks a game.
    /// </summary>
    public sealed class BggSearchFallback
    {
        private readonly IHttpContextAccessor _http;
        private readonly BggRequestBudget _budget;
        private readonly ILogger<BggSearchFallback> _logger;

        public BggSearchFallback(IHttpContextAccessor http, BggRequestBudget budget, ILogger<BggSearchFallback> logger)
        {
            _http = http;
            _budget = budget;
            _logger = logger;
        }

        /// <summary>
        /// Only for signed-in people: the search routes are public, and a visitor must not spend the API's BGG allowance.
        /// Background work (no request) never searches BGG either.
        /// </summary>
        public bool Applies(string normalizedQuery) =>
            _budget.Options.Enabled && normalizedQuery.Length >= _budget.Options.MinQueryLength && SignedIn(_http);

        internal static bool SignedIn(IHttpContextAccessor http) => http.HttpContext?.User.Identity?.IsAuthenticated == true;

        /// <summary>Number of BGG requests started since the process began (tests and logs).</summary>
        public int LookupsStarted => _budget.RequestsStarted;

        /// <param name="normalizedQuery">Cache key (lower case, no accents).</param>
        /// <param name="query">What the user typed, sent to BGG as is (BGG matches accents itself).</param>
        public async Task<BggFallbackResult> GetAsync(string normalizedQuery, string query, CancellationToken cancellationToken)
        {
            if (!Applies(normalizedQuery)) return BggFallbackResult.Off;
            var key = $"bgg:search:{normalizedQuery}";
            if (_budget.Cache.TryGetValue(key, out BggFallbackResult? cached) && cached is not null) return cached;

            var options = _budget.Options;
            var call = await _budget.RunAsync(key, (bgg, ct) => bgg.SearchListingAsync(query.Trim(), options.MaxSearchItems, ct), cancellationToken);
            if (!call.Ok || call.Value is null) return BggFallbackResult.Unavailable;

            var result = new BggFallbackResult(BggReach.Ok, call.Value.Games, call.Value.Truncated);
            _budget.Cache.Set(key, result, new MemoryCacheEntryOptions
            {
                Size = result.Pool.Count + 1,
                AbsoluteExpirationRelativeToNow = result.Pool.Count > 0 ? TimeSpan.FromHours(options.CacheHours) : TimeSpan.FromMinutes(options.EmptyCacheMinutes),
            });
            _logger.LogInformation("BGG /search '{Query}': {Count} jogos{Truncated}.", normalizedQuery, result.Pool.Count, result.Truncated ? " (truncado)" : "");
            return result;
        }
    }

    /// <summary>
    /// Cover, players and rating of BGG games, cached per game, fetched only for the games a page shows (20 per request).
    /// For display only: filters and order never depend on them, so pages and totals stay the same whatever is cached.
    /// </summary>
    public sealed class BggGameDetails
    {
        private readonly IHttpContextAccessor _http;
        private readonly BggRequestBudget _budget;

        public BggGameDetails(IHttpContextAccessor http, BggRequestBudget budget)
        {
            _http = http;
            _budget = budget;
        }

        /// <summary>The details known or fetched now; games BGG could not give now are simply missing.</summary>
        public async Task<IReadOnlyDictionary<int, GameSuggestionDto>> GetAsync(IReadOnlyCollection<int> bggIds, CancellationToken cancellationToken)
        {
            var found = new Dictionary<int, GameSuggestionDto>();
            var missing = new List<int>();
            foreach (var id in bggIds.Distinct())
            {
                if (_budget.Cache.TryGetValue(Key(id), out GameSuggestionDto? cached) && cached is not null) found[id] = cached;
                else missing.Add(id);
            }
            if (missing.Count == 0 || !_budget.Options.Enabled || !BggSearchFallback.SignedIn(_http)) return found;

            var ids = missing.Order().ToList();
            var call = await _budget.RunAsync($"bgg:things:{string.Join(",", ids)}", (bgg, ct) => bgg.GetSuggestionDetailsAsync(ids, ct), cancellationToken);
            foreach (var game in call.Value ?? [])
            {
                found[game.BggId] = game;
                _budget.Cache.Set(Key(game.BggId), game, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(_budget.Options.DetailsCacheHours) });
            }
            return found;
        }

        private static string Key(int bggId) => $"bgg:thing:{bggId}";
    }

    /// <summary>The expansions BGG links to a base game (id and name), cached; <c>Reach</c> separates "none" from "BGG not reached".</summary>
    public sealed record BggExpansionList(BggReach Reach, IReadOnlyList<GameSuggestionDto> Expansions);

    public sealed class BggExpansionLinks
    {
        private readonly IHttpContextAccessor _http;
        private readonly BggRequestBudget _budget;

        public BggExpansionLinks(IHttpContextAccessor http, BggRequestBudget budget)
        {
            _http = http;
            _budget = budget;
        }

        /// <param name="requireSignedIn">False only where the caller already checked who asks (saving a match).</param>
        public async Task<BggExpansionList> GetAsync(int baseGameBggId, CancellationToken cancellationToken, bool requireSignedIn = true)
        {
            var key = $"bgg:expansions:{baseGameBggId}";
            if (_budget.Cache.TryGetValue(key, out BggExpansionList? cached) && cached is not null) return cached;
            if (!_budget.Options.Enabled || (requireSignedIn && !BggSearchFallback.SignedIn(_http))) return new(BggReach.Off, []);

            var call = await _budget.RunAsync(key, (bgg, ct) => bgg.GetExpansionLinksAsync(baseGameBggId, ct), cancellationToken);
            if (!call.Ok || call.Value is null) return new(BggReach.Unavailable, []);
            var result = new BggExpansionList(BggReach.Ok, call.Value);
            _budget.Cache.Set(key, result, new MemoryCacheEntryOptions
            {
                Size = result.Expansions.Count + 1,
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(_budget.Options.DetailsCacheHours),
            });
            return result;
        }
    }
}
