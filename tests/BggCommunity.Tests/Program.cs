// BGG community data (phase 3): player-count votes, age/language polls and linked terms read from the same /thing
// request, the October rules, storage on the game, the daily sync and what the app receives.
// No database, no network: BGG answers canned XML whose shape and numbers come from the real sample of 2026-12-29.
using AutoMapper;
using Hangfire;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.ExternalServices.Implementations;
using MeepleBoard.Services.Implementations;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.AutoMapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Text.Json;

var passed = 0;
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
async Task Check(string name, Func<Task> test) { await test(); passed++; Console.WriteLine("PASS " + name); }
Task CheckSync(string name, Action test) => Check(name, () => { test(); return Task.CompletedTask; });

// Catan and Codenames as BGG sends them (description and most links trimmed; votes as in the sample).
const string CatanXml = """
    <items termsofuse="https://boardgamegeek.com/xmlapi/termsofuse"><item type="boardgame" id="13">
      <name type="primary" sortindex="1" value="Catan" /><description>Trade, build, settle.</description>
      <yearpublished value="1995" /><minplayers value="3" /><maxplayers value="4" />
      <poll name="suggested_numplayers" title="User Suggested Number of Players" totalvotes="2231">
        <results numplayers="1"><result value="Best" numvotes="1" /><result value="Recommended" numvotes="4" /><result value="Not Recommended" numvotes="1586" /></results>
        <results numplayers="2"><result value="Best" numvotes="17" /><result value="Recommended" numvotes="274" /><result value="Not Recommended" numvotes="1415" /></results>
        <results numplayers="3"><result value="Best" numvotes="747" /><result value="Recommended" numvotes="1194" /><result value="Not Recommended" numvotes="114" /></results>
        <results numplayers="4"><result value="Best" numvotes="1587" /><result value="Recommended" numvotes="481" /><result value="Not Recommended" numvotes="48" /></results>
        <results numplayers="4+"><result value="Best" numvotes="64" /><result value="Recommended" numvotes="213" /><result value="Not Recommended" numvotes="1012" /></results>
      </poll>
      <poll-summary name="suggested_numplayers" title="User Suggested Number of Players">
        <result name="bestwith" value="Best with 4 players" /><result name="recommmendedwith" value="Recommended with 3–4 players" />
      </poll-summary>
      <playingtime value="120" /><minplaytime value="60" /><maxplaytime value="120" /><minage value="10" />
      <poll name="suggested_playerage" title="User Suggested Player Age" totalvotes="626">
        <results><result value="8" numvotes="180" /><result value="10" numvotes="320" /><result value="21 and up" numvotes="0" /></results>
      </poll>
      <poll name="language_dependence" title="Language Dependence" totalvotes="362">
        <results><result level="1" value="No necessary in-game text" numvotes="300" /><result level="2" value="Some necessary text" numvotes="62" /></results>
      </poll>
      <link type="boardgamecategory" id="1029" value="City Building" />
      <link type="boardgamecategory" id="1026" value="Negotiation" />
      <link type="boardgamemechanic" id="2072" value="Dice Rolling" />
      <link type="boardgamemechanic" id="2008" value="Trading" />
      <link type="boardgamemechanic" id="2008" value="Trading" />
      <link type="boardgamedesigner" id="11" value="Klaus Teuber" />
      <link type="boardgamepublisher" id="37" value="KOSMOS" />
      <link type="boardgameexpansion" id="926" value="Catan: Seafarers" />
      <statistics page="1"><ratings><usersrated value="146303" /><average value="7.08917" /><averageweight value="2.2787" />
        <ranks><rank type="subtype" id="1" name="boardgame" friendlyname="Board Game Rank" value="625" /></ranks></ratings></statistics>
    </item></items>
    """;

const string CodenamesPoll = """
    <poll name="suggested_numplayers" title="User Suggested Number of Players" totalvotes="1477">
      <results numplayers="2"><result value="Best" numvotes="12" /><result value="Recommended" numvotes="165" /><result value="Not Recommended" numvotes="1009" /></results>
      <results numplayers="4"><result value="Best" numvotes="445" /><result value="Recommended" numvotes="764" /><result value="Not Recommended" numvotes="155" /></results>
      <results numplayers="6"><result value="Best" numvotes="1130" /><result value="Recommended" numvotes="233" /><result value="Not Recommended" numvotes="15" /></results>
      <results numplayers="8"><result value="Best" numvotes="785" /><result value="Recommended" numvotes="412" /><result value="Not Recommended" numvotes="82" /></results>
      <results numplayers="8+"><result value="Best" numvotes="161" /><result value="Recommended" numvotes="495" /><result value="Not Recommended" numvotes="357" /></results>
    </poll>
    """;

static string Item(int id, string name, string inner) =>
    $"""<items><item type="boardgame" id="{id}"><name type="primary" value="{name}" /><minplayers value="2" /><maxplayers value="8" />{inner}</item></items>""";

BGGService RealBgg(Func<string, string> answer) =>
    new(new HttpClient(new CannedHandler(answer)) { BaseAddress = new Uri("https://bgg.invalid/xmlapi2/") }, NullLogger<BGGService>.Instance, new MemoryCache(new MemoryCacheOptions()));

var mapper = new ServiceCollection().AddLogging().AddAutoMapper(typeof(AutoMapperConfig)).BuildServiceProvider().GetRequiredService<IMapper>();

(GameService Service, List<Game> Stored, List<string> RepoCalls) NewService(IBGGService bgg, List<Game>? stored = null)
{
    var games = stored ?? [];
    var repo = Stub.For<IGameRepository>(out var stub);
    stub.On("GetGameByBggIdAsync", a => Task.FromResult(games.FirstOrDefault(g => g.BGGId == (int)a[0]!)));
    stub.On("AddAsync", a => { games.Add((Game)a[0]!); return Task.CompletedTask; });
    stub.On("CommitAsync", _ => Task.FromResult(1));
    var service = new GameService(repo, bgg, Stub.For<IGameSearchCatalogService>(out _), Stub.For<IBackgroundJobClient>(out _),
        new MemoryCache(new MemoryCacheOptions()), mapper, NullLogger<GameService>.Instance, null!, null!, null!);
    return (service, games, stub.Calls);
}

// ---------------------------------------------------------------------- the October rules

await CheckSync("October rules: Best needs more votes than each other answer; Recommended is Best + Recommended > Not; ties give nothing", () =>
{
    var (best, recommended) = BggPlayerPoll.Derive([
        new("1", 1, 4, 1586),        // clearly not recommended
        new("2", 40, 40, 10),        // Best ties Recommended: no «Melhor», but recommended
        new("3", 50, 20, 20),        // Best wins
        new("4", 10, 10, 20),        // Best + Recommended ties Not: no conclusion
        new("5", 3, 3, 3),           // 9 votes: below the minimum, nothing
        new("6", 10, 0, 0),          // exactly 10 votes: counts
        new("6+", 64, 213, 1012),
    ]);
    Assert(best.SequenceEqual(["3", "6"]), "best: " + string.Join(",", best));
    Assert(recommended.SequenceEqual(["2", "3", "6"]), "recommended: " + string.Join(",", recommended));
    Assert(BggPlayerPoll.MinVotes == 10, "minimum 10 votes (MeepleBoard criterion)");
});

// ---------------------------------------------------------------------- reading the XML

await Check("the /thing XML gives the raw votes, BGG's own conclusion and the terms with ids and original names", async () =>
{
    var urls = new List<string>();
    var dto = await RealBgg(url => { urls.Add(url); return CatanXml; }).GetGameByIdAsync("13");
    Assert(dto is not null, "parsed");
    Assert(urls.Count == 1 && urls[0].Contains("thing?id=13") && urls[0].Contains("stats=1"), "the one existing request: " + string.Join(" ", urls));
    Assert(dto!.PlayerVotes.Select(v => v.Players).SequenceEqual(["1", "2", "3", "4", "4+"]), "rows, «4+» kept as BGG sends it");
    Assert(dto.PlayerVotes[3] == new BggPlayerVote("4", 1587, 481, 48) && dto.PlayerPollVotes == 2231, "votes and total");
    // Same as BGG's poll-summary: «Best with 4 players», «Recommended with 3–4 players».
    Assert(dto.BestPlayers.SequenceEqual(["4"]) && dto.RecommendedPlayers.SequenceEqual(["3", "4"]), "matches BGG's summary");
    Assert(dto.Categories.SequenceEqual(["City Building", "Negotiation"]) && dto.Mechanics.SequenceEqual(["Dice Rolling", "Trading"]), "English names, no repeats");
    Assert(dto.Designers.SequenceEqual(["Klaus Teuber"]) && dto.Publishers.SequenceEqual(["KOSMOS"]), "designers and publishers");
    Assert(dto.BggLinks!.Mechanics.Select(t => t.Id).SequenceEqual([2072, 2008]), "BGG ids kept");
    Assert(dto.BggOtherPolls is { AgeVotes: 626, LanguageVotes: 362 } && dto.BggOtherPolls.Age.Any(a => a.Value == "21 and up")
        && dto.BggOtherPolls.Language.Select(a => a.Value).SequenceEqual(["1", "2"]), "age and language polls, raw");
    Assert(dto.MinPlayers == 3 && dto.MaxPlayers == 4 && dto.AverageWeight is > 2.27 and < 2.28 && dto.MinAge == 10, "the existing sheet is unchanged");
});

await Check("Codenames: «Melhor com 6, 8», «Recomendado com 4–8+», as BGG summarises it", async () =>
{
    var dto = await RealBgg(_ => Item(178900, "Codenames", CodenamesPoll)).GetGameByIdAsync("178900");
    Assert(dto!.BestPlayers.SequenceEqual(["6", "8"]) && dto.RecommendedPlayers.SequenceEqual(["4", "6", "8", "8+"]), string.Join(",", dto.RecommendedPlayers));
});

await Check("no poll, or a poll with too few votes, gives no recommendation (never invented)", async () =>
{
    var none = await RealBgg(_ => Item(1, "Obscure", "")).GetGameByIdAsync("1");
    Assert(none!.PlayerVotes.Count == 0 && none.PlayerPollVotes is null && none.BestPlayers.Count == 0 && none.RecommendedPlayers.Count == 0, "no poll");
    var few = await RealBgg(_ => Item(2, "New", """<poll name="suggested_numplayers" totalvotes="4"><results numplayers="2"><result value="Best" numvotes="3" /><result value="Recommended" numvotes="1" /><result value="Not Recommended" numvotes="0" /></results></poll>""")).GetGameByIdAsync("2");
    Assert(few!.PlayerVotes.Count == 1 && few.PlayerPollVotes == 4 && few.BestPlayers.Count == 0 && few.RecommendedPlayers.Count == 0, "4 votes: votes kept, no conclusion");
    Assert(few.BggLinks is not null && few.BggLinks.IsEmpty, "read from BGG, no terms");
});

// ---------------------------------------------------------------------- storage

await Check("importing a game stores the votes, the conclusions and the terms; the app receives them on the game", async () =>
{
    var (service, stored, _) = NewService(RealBgg(_ => CatanXml));
    var dto = await service.ImportByBggIdAsync(13);
    var game = stored.Single();
    Assert(game.BggBestPlayers == "4" && game.BggRecommendedPlayers == "3,4" && game.BggPlayerPollVotes == 2231, "derived columns");
    Assert(game.MinPlayers == 3 && game.MaxPlayers == 4 && game.YearPublished == 1995, $"box players and year kept by the import: {game.MinPlayers}-{game.MaxPlayers}, {game.YearPublished}");
    Assert(game.BggPlayerVotes.Count == 5 && game.BggLinks.Publishers.Single().Name == "KOSMOS" && game.BggOtherPolls.AgeVotes == 626, "raw JSON round-trips");
    Assert(dto is not null && dto.BestPlayers.SequenceEqual(["4"]) && dto.RecommendedPlayers.SequenceEqual(["3", "4"]) && dto.PlayerPollVotes == 2231, "GameDto conclusions");
    Assert(dto!.PlayerVotes.Count == 5 && dto.Categories.Count == 2 && dto.Mechanics.Count == 2 && dto.Designers.Single() == "Klaus Teuber", "GameDto terms and votes");
    var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    Assert(json.Contains("\"bestPlayers\":[\"4\"]") && json.Contains("\"playerVotes\":[{\"players\":\"1\"") && !json.Contains("bggLinks") && !json.Contains("bggOtherPolls"), "JSON sent to the app");
});

await Check("the daily sync refreshes the data from the same request; a DTO not read from BGG never erases it", async () =>
{
    var existing = new Game("Catan", "", null); existing.SetBggId(13);
    var (service, _, _) = NewService(RealBgg(_ => CatanXml), [existing]);
    Assert(existing.BggPlayerPollVotes is null, "never read: null (the app says «sem dados»)");
    var fromBgg = await RealBgg(_ => CatanXml).GetGameByIdAsync("13");
    Assert(await service.UpdateFromBggAsync(fromBgg!), "updated");
    Assert(existing.BggBestPlayers == "4" && existing.BggLinks.Categories.Count == 2, "filled by the sync");
    Assert(await service.UpdateFromBggAsync(new GameDto { BggId = 13, Name = "Catan", MinPlayers = 3, MaxPlayers = 4 }), "plain DTO");
    Assert(existing.BggBestPlayers == "4" && existing.BggLinks.Categories.Count == 2 && existing.BggPlayerVotes.Count == 5, "kept");
    var before = existing.UpdatedAt;
    existing.SetBggCommunity(fromBgg!.PlayerVotes, fromBgg.PlayerPollVotes, fromBgg.BggOtherPolls, fromBgg.BggLinks);
    Assert(existing.UpdatedAt == before, "same data: not marked as changed");
});

await CheckSync("a partial stats update (the cover job) keeps what it was not given: ranking, rating, year and players", () =>
{
    var game = new Game("Catan", "", null); game.SetBggId(13); game.SetPlayerCount(3, 4); game.SetBggRanking(600); game.SetAverageRating(7.1);
    game.UpdateBggStats(null, null, null, null, 1995);
    game.UpdateBggStats(null, "https://cf.geekdo-images.com/catan.jpg", null, null);
    Assert(game.ImageUrl.EndsWith("catan.jpg") && game.BggRanking == 600 && game.AverageRating == 7.1 && game.YearPublished == 1995, "stats kept");
    Assert(game.MinPlayers == 3 && game.MaxPlayers == 4, $"players kept: {game.MinPlayers}-{game.MaxPlayers}");
    game.UpdateBggStats(null, null, null, null, minPlayers: 5);
    Assert(game.MinPlayers == 3 && game.MaxPlayers == 4, "an incoherent partial count (5–4) is ignored");
});

await CheckSync("library entries and played games carry weight, player recommendation, categories and mechanics", () =>
{
    var game = new Game("Catan", "", null); game.SetBggId(13); game.SetBggSheet(60, 120, null, 10, 2.2787);
    game.SetBggCommunity([new("3", 747, 1194, 114), new("4", 1587, 481, 48)], 2231, null,
        new BggLinks([new(1029, "City Building")], [new(2008, "Trading")], [], []));
    var entry = new UserGameLibrary(Guid.NewGuid(), game.Id, MeepleBoard.Domain.Enums.GameLibraryStatus.Owned);
    typeof(UserGameLibrary).GetProperty("Game")!.SetValue(entry, game);
    var dto = mapper.Map<UserGameLibraryDto>(entry);
    Assert(dto.AverageWeight == 2.28 && dto.BestPlayers.SequenceEqual(["4"]) && dto.RecommendedPlayers.SequenceEqual(["3", "4"]) && dto.PlayerPollVotes == 2231, "library entry");
    Assert(dto.Categories.SequenceEqual(["City Building"]) && dto.Mechanics.SequenceEqual(["Trading"]), "library terms");
    var bare = mapper.Map<UserGameLibraryDto>(new UserGameLibrary(Guid.NewGuid(), Guid.NewGuid(), MeepleBoard.Domain.Enums.GameLibraryStatus.Owned));
    Assert(bare.AverageWeight is null && bare.BestPlayers.Count == 0 && bare.PlayerPollVotes is null, "no game loaded: empty, no error");
});

Console.WriteLine($"{passed} checks passed");

/// <summary>Answers every request with the given XML.</summary>
sealed class CannedHandler(Func<string, string> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(answer(Uri.UnescapeDataString(request.RequestUri!.PathAndQuery))) });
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
