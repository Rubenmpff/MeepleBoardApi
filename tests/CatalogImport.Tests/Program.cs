// BGG catalogue: upload inspection (security limits) and the BGG search fallback (cache, shared lookups, rate limit,
// cancellation, filters and totals). No database, no network: BGG and the repositories are stand-ins.
using AutoMapper;
using Hangfire;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Catalog;
using MeepleBoard.Services.ExternalServices.Implementations;
using MeepleBoard.Services.Implementations;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;

var passed = 0;
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
async Task Check(string name, Func<Task> test) { await test(); passed++; Console.WriteLine("PASS " + name); }
Task CheckSync(string name, Action test) => Check(name, () => { test(); return Task.CompletedTask; });

// ====================================================================== upload inspection

var reader = new BggGameCatalogImportService();
var limits = new CatalogImportOptions { MinValidRows = 3 };
const string Header = "id,name,yearpublished,rank,bayesaverage,average,usersrated,is_expansion,abstracts_rank,cgs_rank,childrensgames_rank,familygames_rank,partygames_rank,strategygames_rank,thematic_rank,wargames_rank";
string Rows(int n, int start = 1) => string.Concat(Enumerable.Range(start, n).Select(i => $"{i},Game {i},2020,{i},6.5,7.1,{i * 10},0,,,,,,,,\n"));
byte[] Csv(string body) => Encoding.UTF8.GetBytes(Header + "\n" + body);
byte[] Zip(params (string Name, byte[] Content)[] entries)
{
    using var ms = new MemoryStream();
    using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        foreach (var (name, content) in entries) { using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open(); s.Write(content); }
    return ms.ToArray();
}
string Refusal(byte[] file, CatalogImportOptions? options = null)
{
    try { reader.Inspect(new MemoryStream(file), options ?? limits); return "accepted"; }
    catch (CatalogImportException ex) { return ex.Code; }
}

await CheckSync("a valid CSV with BOM and CRLF is accepted; SHA-256 and counts are the file's", () => {
    var file = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes((Header + "\n" + Rows(5)).Replace("\n", "\r\n"))).ToArray();
    var result = reader.Inspect(new MemoryStream(file), limits);
    Assert(result.Sha256 == Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant(), "sha256");
    Assert(result is { IsZip: false, TotalLines: 5, ValidRows: 5, InvalidRows: 0 }, $"counts {result}");
    var rows = reader.Read(new MemoryStream(file), limits).ToList();
    Assert(rows.Count == 5 && rows.Select(r => r.Line).SequenceEqual(Enumerable.Range(1, 5)) && rows[0].Row!.Name == "Game 1" && rows[0].Row!.NormalizedName == "game 1", "rows");
});
await CheckSync("the official ZIP layout is accepted, ignoring macOS metadata entries", () => {
    var file = Zip(("boardgames_ranks.csv", Csv(Rows(4))), ("__MACOSX/._boardgames_ranks.csv", [0, 1, 2]), ("._boardgames_ranks.csv", [0]));
    Assert(reader.Inspect(new MemoryStream(file), limits) is { IsZip: true, ValidRows: 4 }, "zip accepted");
});
await CheckSync("quoted names with commas and quotes keep their text; over-long names and bad ratings never reach the catalogue", () => {
    var file = Csv($"1,\"Catan: \"\"Seafarers\"\", 5-6\",1997,1,7,7.3,100,1,,,,,,,,\n2,{new string('x', 501)},2000,0,0,5,1,0,,,,,,,,\n3,Odd rating,2000,0,0,42,1,0,,,,,,,,\n4,Ok,2000,0,0,6,1,0,,,,,,,,\n");
    var rows = reader.Read(new MemoryStream(file), limits).ToList();
    Assert(rows[0].Row!.Name == "Catan: \"Seafarers\", 5-6" && rows[0].Row!.IsExpansion, "quoted name");
    Assert(rows[1].Row is null, "501 characters is invalid");
    Assert(rows[2].Row is { AverageRating: null }, "rating outside 0–10 dropped, game kept");
});
await CheckSync("container attacks are refused before anything is stored", () => {
    Assert(Refusal(Zip(("a.csv", Csv(Rows(4))), ("b.csv", Csv(Rows(4))))) == "zip_multiple_csv", "two CSV");
    Assert(Refusal(Zip(("readme.txt", [1, 2, 3]))) == "zip_no_csv", "no CSV");
    Assert(Refusal(Zip(("inner.zip", Zip(("a.csv", Csv(Rows(4))))), ("a.csv", Csv(Rows(4))))) == "zip_nested", "nested archive");
    Assert(Refusal(Zip(Enumerable.Range(0, 11).Select(i => ($"f{i}.txt", new byte[] { 1 })).ToArray())) == "zip_too_many_entries", "entries");
    Assert(Refusal(Encoding.ASCII.GetBytes("PK\u0003\u0004 this is not a zip at all")) == "zip_invalid", "corrupt zip");
    Assert(Refusal(Encoding.ASCII.GetBytes("PK\u0005\u0006")) == "zip_invalid", "zip-like magic");
    var encrypted = Zip(("a.csv", Csv(Rows(4))));
    SetEncryptedFlag(encrypted);
    Assert(Refusal(encrypted) == "zip_encrypted", "encrypted entry");
});
await CheckSync("a ZIP bomb is refused by ratio and by the inflated size, not by trusting the header", () => {
    var bomb = Zip(("a.csv", Csv(Rows(4) + new string(' ', 5_000_000))));
    Assert(Refusal(bomb) == "zip_ratio", "highly compressible content");
    var big = Zip(("a.csv", Csv(Rows(4000))));
    Assert(Refusal(big, new CatalogImportOptions { MinValidRows = 3, MaxUncompressedBytes = 50_000, MaxCompressionRatio = 1000 }) == "zip_too_large_uncompressed", "uncompressed cap");
    var huge = Zip(("a.csv", Encoding.UTF8.GetBytes(Header + "\n" + Rows(4)).Concat(new byte[100_000_000]).ToArray()));
    var sw = Stopwatch.StartNew();
    var before = GC.GetTotalAllocatedBytes(true);
    var code = Refusal(huge, new CatalogImportOptions { MinValidRows = 3, MaxCompressionRatio = int.MaxValue });
    var allocated = GC.GetTotalAllocatedBytes(true) - before;
    Assert(code == "csv_line_too_long" && allocated < 16_000_000 && sw.Elapsed < TimeSpan.FromSeconds(20),
        $"a 100 MB inflated entry is streamed, never buffered ({code}, {allocated / 1048576.0:F1} MB allocated)");
});
await CheckSync("text attacks and wrong files are refused with a stable code", () => {
    Assert(Refusal(Encoding.UTF8.GetBytes("<!DOCTYPE html><html>login</html>\n")) == "csv_header", "HTML login page");
    Assert(Refusal(Encoding.UTF8.GetBytes("a,b,c\n1,2,3\n")) == "csv_header", "other CSV");
    Assert(Refusal(Csv(Rows(4)).Concat(new byte[] { 0xC3, 0x28, (byte)'\n' }).ToArray()) == "csv_encoding", "invalid UTF-8");
    Assert(Refusal(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(Header + "\n" + Rows(4))).ToArray()) == "csv_encoding", "UTF-16");
    Assert(Refusal(Csv(Rows(4) + "5," + new string('a', 20_000) + "\n")) == "csv_line_too_long", "long line");
    Assert(Refusal(Csv(Rows(4) + new string('a', 3_000_000))) == "csv_line_too_long", "one huge line is refused without buffering it");
    Assert(Refusal([]) == "csv_too_few_rows", "empty");
    Assert(Refusal(Csv(Rows(2))) == "csv_too_few_rows", "too few");
    Assert(Refusal(Csv(Rows(10)), new CatalogImportOptions { MinValidRows = 3, MaxRows = 9 }) == "csv_too_many_rows", "too many rows");
    Assert(Refusal(Csv(Rows(20) + "x,no id,,,,,,,,,,,,,,\n,,,,,,,,,,,,,,,\n")) == "csv_too_many_invalid", "invalid ratio over 5%");
    Assert(Refusal(new byte[2048], new CatalogImportOptions { MaxUploadBytes = 1024 }) == "file_too_large", "upload cap");
});

// ====================================================================== BGG search fallback

var pool = new List<GameSuggestionDto>
{
    Suggestion(13, "Catan", 3, 4, 7.1, 120_000, false, 1995),
    Suggestion(926, "Catan: Seafarers", 3, 4, 7.0, 20_000, true, 1997),
    Suggestion(325, "Catan: Cities & Knights", 3, 4, 7.6, 25_000, true, 1998),
    Suggestion(27710, "Catan Dice Game", 1, 4, 6.4, 8_000, false, 2007),
    Suggestion(400, "Catan Junior", 2, 4, 6.2, 3_000, false, 2007),
    Suggestion(401, "Catan: 5-6 Player Extension", 5, 6, 7.2, 18_000, true, 1996),
    Suggestion(402, "Catan Histories: Settlers of America", 3, 4, 7.0, 4_000, false, 2011),
    Suggestion(403, "Catan Unknown Players", null, null, null, 0, false, 2019),
};

// The requests below come from a signed-in person, as in the app; one check switches to a visitor.
var signedIn = new FixedHttpContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())], "Bearer")) } };
(BggSearchFallback Fallback, FakeBgg Bgg) NewFallback(BggSearchFallbackOptions? options = null, FakeBgg? fake = null)
{
    fake ??= new FakeBgg(pool);
    var services = new ServiceCollection().AddSingleton<IBGGService>(fake).BuildServiceProvider();
    return (new BggSearchFallback(services.GetRequiredService<IServiceScopeFactory>(), signedIn, new MemoryCache(new MemoryCacheOptions()),
        Options.Create(options ?? new BggSearchFallbackOptions()), NullLogger<BggSearchFallback>.Instance), fake);
}

await Check("short queries never reach BGG; a query is looked up once and then served from cache", async () => {
    var (fallback, fake) = NewFallback();
    Assert(!(await fallback.GetAsync("ca", "ca", default)).Available && fake.Calls == 0, "two letters: no BGG");
    var first = await fallback.GetAsync("catan", "Catan", default);
    var second = await fallback.GetAsync("catan", "catan ", default);
    Assert(first.Available && first.Pool.Count == pool.Count && ReferenceEquals(first, second) && fake.Calls == 1, $"one lookup, cached (calls {fake.Calls})");
});
await Check("concurrent requests for the same query share one BGG lookup", async () => {
    var (fallback, fake) = NewFallback(fake: new FakeBgg(pool) { Delay = TimeSpan.FromMilliseconds(300) });
    var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => fallback.GetAsync("catan", "catan", default)));
    Assert(results.All(r => r.Available && r.Pool.Count == pool.Count) && fake.Calls == 1, $"20 requests, {fake.Calls} lookup(s)");
});
await Check("a cancelled search stops waiting, but the shared lookup finishes for the others and is cached", async () => {
    var (fallback, fake) = NewFallback(fake: new FakeBgg(pool) { Delay = TimeSpan.FromMilliseconds(400) });
    using var typingOn = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
    var cancelled = false;
    var stillWaiting = fallback.GetAsync("catan", "catan", default);
    try { await fallback.GetAsync("catan", "catan", typingOn.Token); } catch (OperationCanceledException) { cancelled = true; }
    var other = await stillWaiting;
    Assert(cancelled && other.Available && fake.Calls == 1 && fake.Cancellations == 0, "older request cancelled; lookup not wasted");
    Assert((await fallback.GetAsync("catan", "catan", default)).Available && fake.Calls == 1, "then cached");
});
await Check("new lookups are limited per minute; beyond the limit the search answers without BGG", async () => {
    var (fallback, fake) = NewFallback(new BggSearchFallbackOptions { MaxLookupsPerMinute = 3 });
    var results = new List<BggFallbackResult>();
    foreach (var q in new[] { "aaa", "bbb", "ccc", "ddd", "eee" }) results.Add(await fallback.GetAsync(q, q, default));
    Assert(fake.Calls == 3 && results.Count(r => r.Available) == 3 && results.Skip(3).All(r => !r.Available), $"3 lookups then refused (calls {fake.Calls})");
});
await Check("a BGG failure or timeout pauses the fallback instead of retrying on every search; it is never cached as «no games»", async () => {
    var (fallback, fake) = NewFallback(new BggSearchFallbackOptions { FailureCooldownSeconds = 60 }, new FakeBgg(pool) { Fail = true });
    Assert(!(await fallback.GetAsync("catan", "catan", default)).Available, "failure is unavailable, not empty");
    Assert(!(await fallback.GetAsync("azul", "azul", default)).Available && fake.Calls == 1, "cooldown: no second call");
    var (slow, slowFake) = NewFallback(new BggSearchFallbackOptions { LookupTimeoutSeconds = 1 }, new FakeBgg(pool) { Delay = TimeSpan.FromSeconds(10) });
    var sw = Stopwatch.StartNew();
    Assert(!(await slow.GetAsync("catan", "catan", default)).Available && sw.Elapsed < TimeSpan.FromSeconds(5) && slowFake.Cancellations == 1, "own timeout");
});
await Check("an empty BGG answer is cached briefly (a known «no games»)", async () => {
    var (fallback, fake) = NewFallback(fake: new FakeBgg([]));
    var empty = await fallback.GetAsync("zzzz", "zzzz", default);
    Assert(empty.Available && empty.Pool.Count == 0 && (await fallback.GetAsync("zzzz", "zzzz", default)).Available && fake.Calls == 1, "empty cached");
});

// ---------------------------------------------------------------------- the search service with the fallback

(GameService Service, Stub Catalog, Stub Games, FakeBgg Bgg) NewSearch(int catalogTextMatches, BggSearchFallbackOptions? options = null, FakeBgg? fake = null, List<Game>? local = null)
{
    var (fallback, bggFake) = NewFallback(options, fake);
    var catalog = Stub.For<IGameSearchCatalogService>(out var catalogStub);
    catalogStub.On("CountAsync", a => Task.FromResult(a[1] is null && a[2] is null && a[3] is null ? catalogTextMatches : 0));
    catalogStub.On("SearchAsync", _ => Task.FromResult(new List<GameSuggestionDto>()));
    var games = Stub.For<IGameRepository>(out var gamesStub);
    foreach (var name in new[] { "SearchByNameAsync", "SearchBaseGamesByNameAsync", "SearchExpansionsByNameAsync" })
        gamesStub.On(name, _ => Task.FromResult(local ?? []));
    var service = new GameService(games, bggFake, catalog, Stub.For<IBackgroundJobClient>(out _), new MemoryCache(new MemoryCacheOptions()),
        Stub.For<IMapper>(out _), NullLogger<GameService>.Instance, fallback);
    return (service, catalogStub, gamesStub, bggFake);
}

await Check("when the catalogue knows the game, BGG is never asked", async () => {
    var (service, _, _, fake) = NewSearch(catalogTextMatches: 5);
    Assert((await service.SearchSuggestionsAsync("catan", 0, 10, null, 4, 9.5)).Count == 0 && await service.CountSuggestionsAsync("catan", null, 4, 9.5) == 0, "filters exclude all: an honest zero");
    Assert(fake.Calls == 0, "no BGG call while the catalogue has the title");
});
await Check("fallback results honour type, player and rating filters, and the total matches the pages", async () => {
    var (service, _, _, fake) = NewSearch(catalogTextMatches: 0);
    foreach (var (isExpansion, players, rating) in new (bool?, int?, double?)[] { (null, null, null), (false, null, null), (true, null, null), (null, 4, null), (null, 5, null), (null, null, 7.0), (false, 4, 6.3), (true, 2, null) })
    {
        var total = await service.CountSuggestionsAsync("catan", isExpansion, players, rating);
        var all = new List<GameSuggestionDto>();
        for (var offset = 0; ; offset += 3)
        {
            var page = await service.SearchSuggestionsAsync("catan", offset, 3, isExpansion, players, rating);
            all.AddRange(page);
            if (page.Count < 3) break;
        }
        Assert(all.Count == total, $"filters {isExpansion}/{players}/{rating}: pages {all.Count} ≠ total {total}");
        Assert(all.Select(x => x.BggId).Distinct().Count() == all.Count, "no duplicates across pages");
        Assert(all.All(x => isExpansion is null || x.IsExpansion == isExpansion), "type filter applied");
        Assert(all.All(x => players is null || (x.MinPlayers <= players && (players == 5 ? x.MaxPlayers >= 5 : x.MaxPlayers >= players))), "player filter applied");
        Assert(all.All(x => rating is null || x.AverageRating >= rating), "rating filter applied");
        Assert(players is null || all.All(x => x.MinPlayers is not null), "unknown player counts never pass a player filter");
    }
    Assert(fake.Calls == 1, $"every page, filter and total came from one BGG lookup (calls {fake.Calls})");
});
await Check("fallback results follow the chosen order", async () => {
    var (service, _, _, _) = NewSearch(catalogTextMatches: 0);
    var byName = await service.SearchSuggestionsAsync("catan", 0, 50, sort: "name_asc");
    Assert(byName.Select(x => x.Name).SequenceEqual(byName.Select(x => x.Name).Order(StringComparer.Ordinal)), "name order");
    var byRating = await service.SearchSuggestionsAsync("catan", 0, 50, sort: "bgg_rating");
    Assert(byRating.Select(x => x.AverageRating ?? 0).SequenceEqual(byRating.Select(x => x.AverageRating ?? 0).OrderDescending()), "rating order");
    var relevance = await service.SearchSuggestionsAsync("catan", 0, 50);
    Assert(relevance[0].BggId == 13, "exact title first");
});
await Check("nothing is imported or detailed again: a game is imported only when the user picks it", async () => {
    var (service, _, games, fake) = NewSearch(catalogTextMatches: 0);
    await service.SearchSuggestionsAsync("catan", 0, 10);
    await service.CountSuggestionsAsync("catan");
    Assert(!games.Calls.Any(c => c.StartsWith("Add") || c.StartsWith("Update") || c.StartsWith("Commit") || c.StartsWith("Save")), "no writes: " + string.Join(",", games.Calls.Distinct()));
    Assert(fake.Calls == 1 && fake.OtherCalls == 0, "only the search lookup; no /thing per game, no import");
});
await Check("a game that already exists locally is shown as the local game", async () => {
    var mine = new Game("Catan", "", "https://example.invalid/catan.png");
    mine.SetBggId(13);
    var (service, _, _, _) = NewSearch(catalogTextMatches: 0, local: [mine]);
    var result = await service.SearchSuggestionsAsync("catan", 0, 10);
    Assert(result.Single(x => x.BggId == 13).Id == mine.Id.ToString(), "local id used");
});
await Check("when BGG is unavailable the search answers empty, quickly and without errors", async () => {
    var (service, _, _, _) = NewSearch(catalogTextMatches: 0, fake: new FakeBgg(pool) { Fail = true });
    Assert((await service.SearchSuggestionsAsync("catan", 0, 10)).Count == 0 && await service.CountSuggestionsAsync("catan") == 0, "empty and consistent");
});
await Check("a visitor (not signed in) never triggers a BGG search; background work neither", async () => {
    var (service, _, _, fake) = NewSearch(catalogTextMatches: 0);
    var user = signedIn.HttpContext;
    try
    {
        signedIn.HttpContext = new DefaultHttpContext();
        Assert((await service.SearchSuggestionsAsync("catan", 0, 10)).Count == 0 && await service.CountSuggestionsAsync("catan") == 0, "visitor: catalogue only");
        signedIn.HttpContext = null;
        Assert((await service.SearchSuggestionsAsync("catan", 0, 10)).Count == 0, "no request: catalogue only");
        Assert(fake.Calls == 0, "BGG never asked");
    }
    finally { signedIn.HttpContext = user; }
});
await Check("the fallback can be switched off by configuration", async () => {
    var (service, _, _, fake) = NewSearch(catalogTextMatches: 0, options: new BggSearchFallbackOptions { Enabled = false });
    Assert((await service.SearchSuggestionsAsync("catan", 0, 10)).Count == 0 && fake.Calls == 0, "off");
});
await Check("performance: 200 searches of a cached query, with filters and totals, stay in memory", async () => {
    var (service, _, _, fake) = NewSearch(catalogTextMatches: 0);
    await service.SearchSuggestionsAsync("catan", 0, 10);
    var sw = Stopwatch.StartNew();
    await Task.WhenAll(Enumerable.Range(0, 200).Select(i => i % 2 == 0
        ? service.SearchSuggestionsAsync("catan", i % 4, 3, null, i % 3 == 0 ? 4 : null, null)
        : (Task)service.CountSuggestionsAsync("catan", null, 4)));
    Console.WriteLine($"     200 pedidos em cache: {sw.Elapsed.TotalMilliseconds:F0} ms");
    Assert(fake.Calls == 1 && sw.Elapsed < TimeSpan.FromSeconds(2), "served from cache");
});

Console.WriteLine($"{passed} catalogue import and BGG fallback tests passed; no database or network used.");
return 0;

static GameSuggestionDto Suggestion(int id, string name, int? min, int? max, double? rating, int ratings, bool expansion, int year) => new()
{
    BggId = id, Name = name, MinPlayers = min, MaxPlayers = max, AverageRating = rating, RatingsCount = ratings, IsExpansion = expansion,
    YearPublished = year, ImageUrl = $"https://example.invalid/{id}.png",
};

static void SetEncryptedFlag(byte[] zip)
{
    for (var i = 0; i + 8 < zip.Length; i++)
    {
        if (zip[i] == 0x50 && zip[i + 1] == 0x4B && zip[i + 2] == 3 && zip[i + 3] == 4) zip[i + 6] |= 1;       // local header
        else if (zip[i] == 0x50 && zip[i + 1] == 0x4B && zip[i + 2] == 1 && zip[i + 3] == 2) zip[i + 8] |= 1;  // central directory
    }
}

/// <summary>A plain accessor (the real one shares an AsyncLocal across the checks).</summary>
sealed class FixedHttpContext : IHttpContextAccessor
{
    public HttpContext? HttpContext { get; set; }
}

/// <summary>BGG stand-in: counts lookups, can be slow, fail, or observe cancellation.</summary>
sealed class FakeBgg(List<GameSuggestionDto> pool) : IBGGService
{
    private int _calls;
    public int Calls => _calls;
    public int Cancellations;
    public int OtherCalls;
    public TimeSpan Delay = TimeSpan.Zero;
    public bool Fail;

    public async Task<List<GameSuggestionDto>> SearchSuggestionPoolAsync(string query, int maxCandidates, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        try { if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken); }
        catch (OperationCanceledException) { Interlocked.Increment(ref Cancellations); throw; }
        if (Fail) throw new HttpRequestException("BGG down");
        return pool.Take(maxCandidates).ToList();
    }

    public Task<MeepleBoard.Services.DTOs.GameDto?> GetGameByNameAsync(string gameName, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult<MeepleBoard.Services.DTOs.GameDto?>(null); }
    public Task<MeepleBoard.Services.DTOs.GameDto?> GetGameByIdAsync(string gameId, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult<MeepleBoard.Services.DTOs.GameDto?>(null); }
    public Task<List<MeepleBoard.Services.DTOs.GameDto>> GetHotGamesAsync(CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<MeepleBoard.Services.DTOs.GameDto>()); }
    public Task<List<MeepleBoard.Services.DTOs.GameDto>> GetGamesByIdsAsync(List<string> ids, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<MeepleBoard.Services.DTOs.GameDto>()); }
    public Task<List<MeepleBoard.Services.DTOs.GameDto>> SearchGamesAsync(string gameName, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<MeepleBoard.Services.DTOs.GameDto>()); }
    public Task<List<GameSuggestionDto>> SearchGameSuggestionsAsync(string query, int offset = 0, int limit = 10, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<GameSuggestionDto>()); }
}

/// <summary>Interface stand-in: chosen methods answer; any other returns an empty collection or default, and every call is recorded.</summary>
public class Stub : DispatchProxy
{
    private readonly Dictionary<string, Func<object?[], object?>> _handlers = [];
    public List<string> Calls { get; } = [];
    public void On(string method, Func<object?[], object?> handler) => _handlers[method] = handler;

    public static T For<T>(out Stub stub) where T : class
    {
        var proxy = Create<T, Stub>();
        stub = (Stub)(object)proxy;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        lock (Calls) Calls.Add(method!.Name);
        if (_handlers.TryGetValue(method.Name, out var handler)) return handler(args ?? []);
        return Default(method.ReturnType);
    }

    private static object? Default(Type type)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = type.GetGenericArguments()[0];
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [Value(inner)]);
        }
        return Value(type);
    }

    private static object? Value(Type type)
    {
        if (type.IsGenericType && type.GetGenericArguments().Length == 1 && typeof(System.Collections.IEnumerable).IsAssignableFrom(type))
            return Activator.CreateInstance(typeof(List<>).MakeGenericType(type.GetGenericArguments()[0]));
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
