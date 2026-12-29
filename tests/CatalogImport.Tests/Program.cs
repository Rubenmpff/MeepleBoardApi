// BGG catalogue: upload inspection (security limits), live BGG search (cache, shared lookups, rate limit, cancellation,
// merging with the catalogue and local games, filters, orders and totals) and the expansions of a match. No database, no network: BGG and the repositories are stand-ins.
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
(BggSearchFallback Fallback, FakeBgg Bgg, BggRequestBudget Budget) NewFallback(BggSearchFallbackOptions? options = null, FakeBgg? fake = null)
{
    fake ??= new FakeBgg(pool);
    var services = new ServiceCollection().AddSingleton<IBGGService>(fake).BuildServiceProvider();
    var budget = new BggRequestBudget(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options ?? new BggSearchFallbackOptions()), NullLogger<BggRequestBudget>.Instance);
    return (new BggSearchFallback(signedIn, budget, NullLogger<BggSearchFallback>.Instance), fake, budget);
}

await Check("short queries never reach BGG; a query is looked up once and then served from cache", async () => {
    var (fallback, fake, _) = NewFallback();
    Assert((await fallback.GetAsync("ca", "ca", default)).Reach == BggReach.Off && fake.Calls == 0, "two letters: no BGG");
    var first = await fallback.GetAsync("catan", "Catan", default);
    var second = await fallback.GetAsync("catan", "catan ", default);
    Assert(first.Reach == BggReach.Ok && first.Pool.Count == pool.Count && ReferenceEquals(first, second) && fake.Calls == 1, $"one lookup, cached (calls {fake.Calls})");
    Assert(first.Pool.All(g => g.ImageUrl is null && g.AverageRating is null && g.MinPlayers is null), "the listing has only what /search gives");
});
await Check("concurrent requests for the same query share one BGG lookup", async () => {
    var (fallback, fake, _) = NewFallback(fake: new FakeBgg(pool) { Delay = TimeSpan.FromMilliseconds(300) });
    var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => fallback.GetAsync("catan", "catan", default)));
    Assert(results.All(r => r.Reach == BggReach.Ok && r.Pool.Count == pool.Count) && fake.Calls == 1, $"20 requests, {fake.Calls} lookup(s)");
});
await Check("a cancelled search stops waiting, but the shared lookup finishes for the others and is cached", async () => {
    var (fallback, fake, _) = NewFallback(fake: new FakeBgg(pool) { Delay = TimeSpan.FromMilliseconds(400) });
    using var typingOn = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
    var cancelled = false;
    var stillWaiting = fallback.GetAsync("catan", "catan", default);
    try { await fallback.GetAsync("catan", "catan", typingOn.Token); } catch (OperationCanceledException) { cancelled = true; }
    var other = await stillWaiting;
    Assert(cancelled && other.Reach == BggReach.Ok && fake.Calls == 1 && fake.Cancellations == 0, "older request cancelled; lookup not wasted");
    Assert((await fallback.GetAsync("catan", "catan", default)).Reach == BggReach.Ok && fake.Calls == 1, "then cached");
});
await Check("new BGG requests are limited per minute for the whole API; beyond the limit the answer says BGG was not reached", async () => {
    var (fallback, fake, _) = NewFallback(new BggSearchFallbackOptions { MaxLookupsPerMinute = 3 });
    var results = new List<BggFallbackResult>();
    foreach (var q in new[] { "aaa", "bbb", "ccc", "ddd", "eee" }) results.Add(await fallback.GetAsync(q, q, default));
    Assert(fake.Calls == 3 && results.Count(r => r.Reach == BggReach.Ok) == 3 && results.Skip(3).All(r => r.Reach == BggReach.Unavailable), $"3 lookups then refused (calls {fake.Calls})");
});
await Check("a BGG failure or timeout pauses BGG requests instead of retrying on every search; it is never cached as «no games»", async () => {
    var (fallback, fake, _) = NewFallback(new BggSearchFallbackOptions { FailureCooldownSeconds = 60 }, new FakeBgg(pool) { Fail = true });
    Assert((await fallback.GetAsync("catan", "catan", default)).Reach == BggReach.Unavailable, "failure is unavailable, not empty");
    Assert((await fallback.GetAsync("azul", "azul", default)).Reach == BggReach.Unavailable && fake.Calls == 1, "cooldown: no second call");
    var (slow, slowFake, _) = NewFallback(new BggSearchFallbackOptions { LookupTimeoutSeconds = 1 }, new FakeBgg(pool) { Delay = TimeSpan.FromSeconds(10) });
    var sw = Stopwatch.StartNew();
    Assert((await slow.GetAsync("catan", "catan", default)).Reach == BggReach.Unavailable && sw.Elapsed < TimeSpan.FromSeconds(5) && slowFake.Cancellations == 1, "own timeout");
});
await Check("an empty BGG answer is cached briefly (a known «no games»)", async () => {
    var (fallback, fake, _) = NewFallback(fake: new FakeBgg([]));
    var empty = await fallback.GetAsync("zzzz", "zzzz", default);
    Assert(empty.Reach == BggReach.Ok && empty.Pool.Count == 0 && (await fallback.GetAsync("zzzz", "zzzz", default)).Reach == BggReach.Ok && fake.Calls == 1, "empty cached");
});
await Check("no artificial limit: every game /search finds is kept, up to a memory guard that says it truncated", async () => {
    var many = Enumerable.Range(1, 120).Select(i => Suggestion(10_000 + i, $"Catan Variant {i:D3}", 2, 4, 6.0, i, i % 3 == 0, 2000 + i % 20)).ToList();
    var (fallback, _, _) = NewFallback(fake: new FakeBgg(many));
    Assert((await fallback.GetAsync("catan", "catan", default)) is { Pool.Count: 120, Truncated: false }, "120 kept (the old limit was 40)");
    var (guarded, _, _) = NewFallback(new BggSearchFallbackOptions { MaxSearchItems = 50 }, new FakeBgg(many));
    Assert((await guarded.GetAsync("catan", "catan", default)) is { Pool.Count: 50, Truncated: true }, "guard: said, not hidden");
});

// ---------------------------------------------------------------------- reading BGG's XML (no network: a canned handler)

BGGService RealBgg(Func<string, string> answer, List<string>? urls = null) =>
    new(new HttpClient(new CannedHandler(answer, urls)) { BaseAddress = new Uri("https://bgg.invalid/xmlapi2/") }, NullLogger<BGGService>.Instance, new MemoryCache(new MemoryCacheOptions()));

await Check("BGG /search XML: one entry per game, an expansion if either listing says so, the matched name, no text misses", async () => {
    var xml = """
        <items total="5">
          <item type="boardgame" id="13"><name type="primary" value="Catan"/><yearpublished value="1995"/></item>
          <item type="boardgame" id="926"><name type="primary" value="Catan: Seafarers"/><yearpublished value="1997"/></item>
          <item type="boardgameexpansion" id="926"><name type="primary" value="Catan: Seafarers"/><yearpublished value="1997"/></item>
          <item type="boardgame" id="5"><name type="alternate" value="Catán: Los Colonos"/></item>
          <item type="boardgame" id="7"><name type="primary" value="Acquire"/><yearpublished value="0"/></item>
        </items>
        """;
    var urls = new List<string>();
    var listing = await RealBgg(_ => xml, urls).SearchListingAsync("catan", 100);
    Assert(urls.Single().Contains("search?query=catan&type=boardgame,boardgameexpansion"), urls.Single());
    Assert(listing.Games.Count == 3 && !listing.Truncated, $"3 games ({listing.Games.Count})");
    Assert(listing.Games.Single(g => g.BggId == 926).IsExpansion && !listing.Games.Single(g => g.BggId == 13).IsExpansion, "type");
    Assert(listing.Games.Single(g => g.BggId == 5).Name == "Catán: Los Colonos" && listing.Games.Single(g => g.BggId == 5).YearPublished is null, "alternate name, no year");
    Assert(listing.Games[0].BggId == 13, "exact title first");
    Assert((await RealBgg(_ => xml).SearchListingAsync("catan", 2)) is { Games.Count: 2, Truncated: true }, "guard");
});
await Check("BGG /thing links: a base game's expansions, not the inbound links; a BGG error is an error, not «none»", async () => {
    var xml = """
        <items>
          <item type="boardgame" id="13"><name type="primary" value="Catan"/>
            <link type="boardgameexpansion" id="926" value="Catan: Seafarers"/>
            <link type="boardgameexpansion" id="325" value="Catan: Cities &amp; Knights"/>
            <link type="boardgameexpansion" id="926" value="Catan: Seafarers"/>
            <link type="boardgameexpansion" id="1" value="Some base" inbound="true"/>
            <link type="boardgamemechanic" id="2" value="Trading"/>
          </item>
        </items>
        """;
    var expansions = await RealBgg(_ => xml).GetExpansionLinksAsync(13);
    Assert(expansions.Select(e => e.BggId).SequenceEqual([926, 325]) && expansions[1].Name == "Catan: Cities & Knights" && expansions.All(e => e.IsExpansion), string.Join(",", expansions.Select(e => e.BggId)));
    var failed = false;
    try { await RealBgg(_ => "<html>maintenance</html>").GetExpansionLinksAsync(13); } catch (HttpRequestException) { failed = true; }
    Assert(failed, "not XML: throws");
});
await Check("BGG /thing details: 20 games per request, only the ones asked for", async () => {
    var urls = new List<string>();
    var bgg = RealBgg(url => "<items>" + string.Concat(url.Split("id=")[1].Split('&')[0].Split(',').Select(id =>
        $"""<item type="boardgame" id="{id}"><name type="primary" value="Game {id}"/><yearpublished value="2001"/><thumbnail>https://cf.geekdo-images.com/{id}.jpg</thumbnail><minplayers value="2"/><maxplayers value="4"/></item>""")) + "</items>", urls);
    var details = await bgg.GetSuggestionDetailsAsync(Enumerable.Range(1, 45).ToList());
    Assert(urls.Count == 3 && urls.All(u => u.Contains("thing?id=") && u.Contains("stats=1")) && details.Count == 45, $"{urls.Count} requests, {details.Count} games");
});

// ---------------------------------------------------------------------- the search service: catalogue, local games and BGG

(GameService Service, Stub Catalog, Stub Games, FakeBgg Bgg) NewSearch(List<GameSuggestionDto>? catalogGames = null, BggSearchFallbackOptions? options = null,
    FakeBgg? fake = null, List<Game>? local = null, List<Game>? byBggId = null)
{
    var (fallback, bggFake, budget) = NewFallback(options, fake);
    var inCatalog = catalogGames ?? [];
    var catalog = Stub.For<IGameSearchCatalogService>(out var catalogStub);
    // The catalogue stand-in knows its games by title only and ignores player/rating filters (they are SQL's job).
    catalogStub.On("CountAsync", a => Task.FromResult(inCatalog.Count(g => a[1] is null || g.IsExpansion == (bool)a[1]!)));
    catalogStub.On("SearchAsync", a => Task.FromResult(inCatalog.Where(g => a[3] is null || g.IsExpansion == (bool)a[3]!).Skip((int)a[1]!).Take((int)a[2]!).Select(g => g.Copy()).ToList()));
    catalogStub.On("GetMatchingBggIdsAsync", _ => Task.FromResult(inCatalog.Select(g => g.BggId).ToHashSet()));
    var games = Stub.For<IGameRepository>(out var gamesStub);
    foreach (var name in new[] { "SearchByNameAsync", "SearchBaseGamesByNameAsync", "SearchExpansionsByNameAsync" })
        gamesStub.On(name, _ => Task.FromResult(local ?? []));
    gamesStub.On("GetByBggIdsAsync", a => Task.FromResult<IReadOnlyList<Game>>((byBggId ?? []).Where(g => ((IReadOnlyCollection<int>)a[0]!).Contains(g.BGGId ?? 0)).ToList()));
    var service = new GameService(games, bggFake, catalog, Stub.For<IBackgroundJobClient>(out _), new MemoryCache(new MemoryCacheOptions()),
        Stub.For<IMapper>(out _), NullLogger<GameService>.Instance, fallback, new BggGameDetails(signedIn, budget), new BggExpansionLinks(signedIn, budget));
    return (service, catalogStub, gamesStub, bggFake);
}

async Task<(List<GameSuggestionDto> All, SuggestionCount Count)> AllPages(GameService service, string query, int size, bool? isExpansion = null, int? players = null, double? rating = null, string sort = "relevance")
{
    var all = new List<GameSuggestionDto>();
    for (var offset = 0; ; offset += size)
    {
        var page = await service.SearchSuggestionsAsync(query, offset, size, isExpansion, players, rating, sort);
        all.AddRange(page);
        if (page.Count < size) break;
    }
    return (all, await service.CountSuggestionsWithMetaAsync(query, isExpansion, players, rating, sort));
}

await Check("a published catalogue never hides BGG: its matches come first, then the BGG games it lacks, without repeats", async () => {
    var catalogGames = pool.Take(3).Select(g => g.Copy()).ToList();
    var (service, _, _, fake) = NewSearch(catalogGames);
    var (all, count) = await AllPages(service, "catan", 3);
    Assert(all.Take(3).Select(g => g.BggId).SequenceEqual(catalogGames.Select(g => g.BggId)), "catalogue first, in its order");
    Assert(all.Count == pool.Count && count.Total == pool.Count && all.Select(g => g.BggId).Distinct().Count() == all.Count, $"all {pool.Count} once (pages {all.Count}, total {count.Total})");
    Assert(count.Meta.External == BggReach.Ok && fake.Calls == 1, "one BGG search");
});
await Check("a local game the catalogue lacks is offered (as the local game), and never repeated by BGG", async () => {
    var mine = new Game("Catan Junior", "", "https://example.invalid/400.png");
    mine.SetBggId(400);
    var (service, _, _, _) = NewSearch([pool[0].Copy()], local: [mine]);
    var (all, count) = await AllPages(service, "catan", 4);
    Assert(all.Count(g => g.BggId == 400) == 1 && all.Single(g => g.BggId == 400).Id == mine.Id.ToString(), "local game once, with its id");
    Assert(count.Total == all.Count, "total = pages");
});
await Check("without filters BGG's search cannot answer, type filters and every order apply to the whole merged list", async () => {
    var (service, _, _, fake) = NewSearch();
    foreach (var isExpansion in new bool?[] { null, true, false })
    {
        var (all, count) = await AllPages(service, "catan", 3, isExpansion);
        Assert(all.Count == count.Total && all.All(g => isExpansion is null || g.IsExpansion == isExpansion), $"type {isExpansion}");
        Assert(count.Meta is { ExcludedByFilters: 0, WithoutSortData: 0 }, "nothing left out");
    }
    var byName = (await AllPages(service, "catan", 50, sort: "name_asc")).All;
    Assert(byName.Select(g => g.Name).SequenceEqual(byName.Select(g => g.Name).Order(StringComparer.Ordinal)), "name order");
    var byYear = (await AllPages(service, "catan", 50, sort: "year_desc")).All;
    Assert(byYear.Select(g => g.YearPublished ?? 0).SequenceEqual(byYear.Select(g => g.YearPublished ?? 0).OrderDescending()), "year order");
    Assert((await service.SearchSuggestionsAsync("catan", 0, 10))[0].BggId == 13, "exact title first");
    Assert(fake.Calls == 1, $"one BGG search for every filter and order (calls {fake.Calls})");
});
await Check("player and rating filters are never guessed: BGG games are left out and counted, local games are filtered", async () => {
    var mine = new Game("Catan Family", "", null);
    mine.SetBggId(77);
    var (service, _, _, _) = NewSearch(local: [mine]);
    var (all, count) = await AllPages(service, "catan", 3, players: 4);
    Assert(all.All(g => !string.IsNullOrEmpty(g.Id)), "only games whose players are known");
    Assert(count.Meta.ExcludedByFilters == pool.Count && count.Total == all.Count, $"{pool.Count} BGG games left out and said (meta {count.Meta})");
    var rating = await AllPages(service, "catan", 3, rating: 7.0);
    Assert(rating.Count.Meta.ExcludedByFilters == pool.Count && rating.All.Count == rating.Count.Total, "rating filter: same");
});
await Check("an order BGG's search cannot rank by puts those games last, in text order, and says how many", async () => {
    var catalogGames = new List<GameSuggestionDto> { pool[1].Copy(), pool[2].Copy() };
    var (service, _, _, _) = NewSearch(catalogGames);
    var (all, count) = await AllPages(service, "catan", 4, sort: "bgg_rating");
    Assert(all.Take(2).Select(g => g.BggId).SequenceEqual(catalogGames.Select(g => g.BggId)), "catalogue's order first");
    Assert(count.Meta.WithoutSortData == pool.Count - 2 && all.Count == count.Total, $"the rest last and counted (meta {count.Meta})");
});
await Check("covers, players and ratings are fetched only for the page shown, once per game; order and totals never change", async () => {
    var (service, _, _, fake) = NewSearch();
    var first = await service.SearchSuggestionsAsync("catan", 0, 3);
    Assert(fake.DetailCalls == 1 && fake.DetailIds.Count == 3 && first.All(g => g.ImageUrl is not null), $"one /thing for the 3 games shown ({fake.DetailIds.Count})");
    Assert(first.Select(g => g.Name).SequenceEqual(first.Select(g => pool.First(p => p.BggId == g.BggId).Name)), "names as listed");
    await service.SearchSuggestionsAsync("catan", 0, 3);
    Assert(fake.DetailCalls == 1, "the same page again: cached");
    await service.SearchSuggestionsAsync("catan", 3, 3);
    Assert(fake.DetailCalls == 2 && fake.DetailIds.Count == 6, "next page: only its games");
    await service.CountSuggestionsAsync("catan");
    Assert(fake.DetailCalls == 2, "the total needs no details");
});
await Check("when BGG is unavailable the catalogue and local games still answer, and the meta says BGG was not reached", async () => {
    var (service, _, _, _) = NewSearch([pool[0].Copy()], fake: new FakeBgg(pool) { Fail = true });
    var (all, count) = await AllPages(service, "catan", 3);
    Assert(all.Count == 1 && count.Total == 1 && count.Meta.External == BggReach.Unavailable, $"catalogue only, said ({count.Meta.External})");
});
await Check("a visitor (not signed in) never triggers a BGG request; background work neither", async () => {
    var (service, _, _, fake) = NewSearch();
    var user = signedIn.HttpContext;
    try
    {
        signedIn.HttpContext = new DefaultHttpContext();
        Assert((await service.SearchSuggestionsAsync("catan", 0, 10)).Count == 0 && (await service.CountSuggestionsWithMetaAsync("catan")).Meta.External == BggReach.Off, "visitor: catalogue only");
        signedIn.HttpContext = null;
        Assert((await service.SearchSuggestionsAsync("catan", 0, 10)).Count == 0, "no request: catalogue only");
        Assert(fake.Calls == 0 && fake.DetailCalls == 0, "BGG never asked");
    }
    finally { signedIn.HttpContext = user; }
});
await Check("live BGG requests can be switched off by configuration", async () => {
    var (service, _, _, fake) = NewSearch(options: new BggSearchFallbackOptions { Enabled = false });
    Assert((await service.SearchSuggestionsAsync("catan", 0, 10)).Count == 0 && fake.Calls == 0, "off");
});
await Check("nothing is imported while searching: a game is imported only when the user picks it", async () => {
    var (service, _, games, fake) = NewSearch();
    await service.SearchSuggestionsAsync("catan", 0, 10);
    await service.CountSuggestionsAsync("catan");
    Assert(!games.Calls.Any(c => c.StartsWith("Add") || c.StartsWith("Update") || c.StartsWith("Commit") || c.StartsWith("Save")), "no writes: " + string.Join(",", games.Calls.Distinct()));
    Assert(fake.OtherCalls == 0, "no import");
});
await Check("performance: 200 searches of a cached query, with filters and totals, stay in memory", async () => {
    var (service, _, _, fake) = NewSearch();
    await service.SearchSuggestionsAsync("catan", 0, 10);
    var sw = Stopwatch.StartNew();
    await Task.WhenAll(Enumerable.Range(0, 200).Select(i => i % 2 == 0
        ? service.SearchSuggestionsAsync("catan", i % 4, 3, null, i % 3 == 0 ? 4 : null, null)
        : (Task)service.CountSuggestionsAsync("catan", null, 4)));
    Console.WriteLine($"     200 pedidos em cache: {sw.Elapsed.TotalMilliseconds:F0} ms");
    Assert(fake.Calls == 1 && sw.Elapsed < TimeSpan.FromSeconds(2), "served from cache");
});

// ---------------------------------------------------------------------- expansions of a match (EXP01)

Game BaseGame(int bggId) { var g = new Game("Catan", "", null); g.SetBggId(bggId); return g; }
Game Expansion(string name, int bggId, Game? of = null, int? ofBggId = null)
{
    var g = new Game(name, "", null); g.SetBggId(bggId);
    if (of is not null) g.SetBaseGame(of);
    if (ofBggId is not null) g.SetBaseGameBggId(ofBggId);
    return g;
}
var links = new List<GameSuggestionDto> { new() { BggId = 926, Name = "Catan: Seafarers", IsExpansion = true }, new() { BggId = 325, Name = "Catan: Cities & Knights", IsExpansion = true }, new() { BggId = 401, Name = "Catan: 5-6 Player Extension", IsExpansion = true } };
(GameService Service, FakeBgg Bgg) NewExpansions(Game baseGame, List<Game> localExpansions, List<Game>? byBggId = null, FakeBgg? fake = null)
{
    var (service, _, games, bgg) = NewSearch(fake: fake ?? new FakeBgg(pool) { Links = links }, byBggId: byBggId);
    games.On("GetByIdAsync", a => Task.FromResult<Game?>((Guid)a[0]! == baseGame.Id ? baseGame : null));
    games.On("GetExpansionsForBaseGameAsync", _ => Task.FromResult(localExpansions.Where(e => e.BaseGameId == baseGame.Id).ToList()));
    games.On("GetExpansionsWithBaseGameBggIdAsync", _ => Task.FromResult(localExpansions.Where(e => e.BaseGameBggId == baseGame.BGGId).ToList()));
    return (service, bgg);
}

await Check("match expansions: the local ones plus the ones BGG links that are not imported yet, once each, in name order", async () => {
    var catan = BaseGame(13);
    var seafarers = Expansion("Catan: Seafarers", 926, of: catan);
    var (service, bgg) = NewExpansions(catan, [seafarers]);
    var options = await service.GetMatchExpansionOptionsAsync(catan.Id);
    Assert(options.External == BggReach.Ok && options.Expansions.Count == 3, $"3 options ({options.Expansions.Count})");
    Assert(options.Expansions.Single(e => e.BggId == 926).Id == seafarers.Id.ToString(), "the local one with its id");
    Assert(options.Expansions.Where(e => e.BggId != 926).All(e => e.Id is null && e.IsExpansion), "the others by BGG id only");
    Assert(options.Expansions.Select(e => e.Name).SequenceEqual(options.Expansions.Select(e => e.Name).Order(StringComparer.CurrentCultureIgnoreCase)), "name order");
    await service.GetMatchExpansionOptionsAsync(catan.Id);
    Assert(bgg.LinkCalls == 1, "BGG's list is cached");
});
await Check("match expansions: «BGG has none» is told apart from «BGG not reached»; the local ones always come", async () => {
    var catan = BaseGame(13);
    var seafarers = Expansion("Catan: Seafarers", 926, ofBggId: 13);
    var none = await NewExpansions(catan, [], fake: new FakeBgg(pool) { Links = [] }).Service.GetMatchExpansionOptionsAsync(catan.Id);
    Assert(none.External == BggReach.Ok && none.Expansions.Count == 0, "none: known");
    var down = await NewExpansions(catan, [seafarers], fake: new FakeBgg(pool) { Fail = true }).Service.GetMatchExpansionOptionsAsync(catan.Id);
    Assert(down.External == BggReach.Unavailable && down.Expansions.Single().Id == seafarers.Id.ToString(), "unavailable: said, with the local one");
});
await Check("match expansions: an expansion imported under another base game counts when BGG lists it for this one", async () => {
    var catan = BaseGame(13);
    var shared = Expansion("Catan: 5-6 Player Extension", 401, ofBggId: 9999);
    var (service, _) = NewExpansions(catan, [], byBggId: [shared]);
    var options = await service.GetMatchExpansionOptionsAsync(catan.Id);
    Assert(options.Expansions.Single(e => e.BggId == 401).Id == shared.Id.ToString(), "offered with its local id");
    Assert(await service.IsListedExpansionAsync(catan, shared), "and accepted when saving");
    Assert(MatchExpansion.Validate(catan, [shared.Id], [shared], g => g.Id == shared.Id).Single() == shared.Id, "the domain rule accepts it");
    var refused = false;
    try { MatchExpansion.Validate(catan, [shared.Id], [shared]); } catch (ArgumentException) { refused = true; }
    Assert(refused, "without BGG's word it stays refused");
});
await Check("saving by BGG id: a local expansion is used as is; an unlisted one is refused; BGG down is a clear retry, never a wrong save", async () => {
    var catan = BaseGame(13);
    var seafarers = Expansion("Catan: Seafarers", 926, of: catan);
    var (service, _) = NewExpansions(catan, [seafarers], byBggId: [seafarers]);
    Assert((await service.ResolveMatchExpansionsAsync(catan, null, [926])).Single() == seafarers.Id, "existing expansion by BGG id");
    async Task<string?> Refusal(GameService s, int bggId)
    {
        try { await s.ResolveMatchExpansionsAsync(catan, null, [bggId]); return null; }
        catch (ArgumentException ex) { return ex.Message; }
    }
    Assert((await Refusal(service, 555))?.Contains("não é deste jogo") == true, "not listed by BGG");
    var (down, _) = NewExpansions(catan, [], fake: new FakeBgg(pool) { Fail = true });
    Assert((await Refusal(down, 325))?.Contains("Tenta de novo") == true, "BGG down: retry");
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
    public int DetailCalls;
    public int LinkCalls;
    public List<int> DetailIds { get; } = [];
    public List<GameSuggestionDto> Links = [];
    public TimeSpan Delay = TimeSpan.Zero;
    public bool Fail;

    public async Task<BggSearchListing> SearchListingAsync(string query, int maxItems, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        try { if (Delay > TimeSpan.Zero) await Task.Delay(Delay, cancellationToken); }
        catch (OperationCanceledException) { Interlocked.Increment(ref Cancellations); throw; }
        if (Fail) throw new HttpRequestException("BGG down");
        var listed = pool.Select(g => new GameSuggestionDto { BggId = g.BggId, Name = g.Name, YearPublished = g.YearPublished, IsExpansion = g.IsExpansion }).ToList();
        return new BggSearchListing(listed.Take(maxItems).ToList(), listed.Count > maxItems);
    }

    public Task<List<GameSuggestionDto>> GetSuggestionDetailsAsync(IReadOnlyCollection<int> bggIds, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref DetailCalls);
        if (Fail) throw new HttpRequestException("BGG down");
        lock (DetailIds) DetailIds.AddRange(bggIds);
        return Task.FromResult(pool.Where(g => bggIds.Contains(g.BggId)).Select(g => g.Copy()).ToList());
    }

    public Task<List<GameSuggestionDto>> GetExpansionLinksAsync(int baseGameBggId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref LinkCalls);
        if (Fail) throw new HttpRequestException("BGG down");
        return Task.FromResult(Links.Select(l => l.Copy()).ToList());
    }

    public Task<MeepleBoard.Services.DTOs.GameDto?> GetGameByNameAsync(string gameName, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult<MeepleBoard.Services.DTOs.GameDto?>(null); }
    public Task<MeepleBoard.Services.DTOs.GameDto?> GetGameByIdAsync(string gameId, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult<MeepleBoard.Services.DTOs.GameDto?>(null); }
    public Task<List<MeepleBoard.Services.DTOs.GameDto>> GetHotGamesAsync(CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<MeepleBoard.Services.DTOs.GameDto>()); }
    public Task<List<MeepleBoard.Services.DTOs.GameDto>> GetGamesByIdsAsync(List<string> ids, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<MeepleBoard.Services.DTOs.GameDto>()); }
    public Task<List<MeepleBoard.Services.DTOs.GameDto>> SearchGamesAsync(string gameName, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<MeepleBoard.Services.DTOs.GameDto>()); }
    public Task<List<GameSuggestionDto>> SearchGameSuggestionsAsync(string query, int offset = 0, int limit = 10, CancellationToken cancellationToken = default) { OtherCalls++; return Task.FromResult(new List<GameSuggestionDto>()); }
}

/// <summary>Answers every request with the given XML and records the URLs.</summary>
sealed class CannedHandler(Func<string, string> answer, List<string>? urls) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.PathAndQuery;
        if (urls is not null) lock (urls) urls.Add(Uri.UnescapeDataString(url));
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(answer(url)) });
    }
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
