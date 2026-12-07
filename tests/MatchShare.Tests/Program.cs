// In-memory service tests. No SQL, external deliveries or existing accounts.
using System.Reflection;
using System.Text.Json;
using AutoMapper;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Enums;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Implementations;
using MeepleBoard.Services.Interfaces;

int passed = 0;
void Assert(bool value, string message = "Assertion failed") { if (!value) throw new Exception(message); }
async Task Check(string name, Func<Task> run) { await run(); Console.WriteLine("PASS " + name); passed++; }
void Set(object target, string property, object? value) => target.GetType().GetProperty(property)!.SetValue(target, value);
var user = Guid.NewGuid(); var other = Guid.NewGuid(); var game = new Game("Full game title", "", "PRIVATE-COVER");
Match Make(DateTime date, DateTime created, string id) {
    var m = new Match(game.Id, date); Set(m, "CreatedAt", created); Set(m, "Id", Guid.Parse(id)); Set(m, "Game", game);
    m.MatchPlayers.Add(new MatchPlayer(m.Id, user)); m.MatchPlayers.Add(new MatchPlayer(m.Id, other));
    m.UpdateMatchDetails("PRIVATE-LOCATION", "PRIVATE-NOTES", null);
    return m;
}
var date = DateTime.UtcNow.AddDays(-4); var created = date.AddDays(1);
var a = Make(date, created, "00000000-0000-0000-0000-000000000001");
var target = Make(date, created, "00000000-0000-0000-0000-000000000002");
var b = Make(date, created.AddTicks(-1), "ffffffff-ffff-ffff-ffff-ffffffffffff");
var c = Make(date.AddDays(1), created, "00000000-0000-0000-0000-000000000003");
var history = new List<Match> { c, target, a, b };
int historyReads = 0;
T Unused<T>() where T : class => Stub.Create<T>((m, _) => throw new Exception("Unexpected dependency: " + m.Name));
var repository = Stub.Create<IMatchRepository>((m, args) => m.Name switch {
    "GetByIdAsync" => new ValueTask<Match?>((Guid)args![0]! == target.Id ? target : null),
    "GetMatchHistoryByGameForUserAsync" => ReadHistory(args!),
    // Expansions used: names only reach the card, in name order.
    "GetExpansionsAsync" => Task.FromResult<IReadOnlyList<MatchExpansion>>(((IReadOnlyCollection<Guid>)args![0]!).Contains(target.Id)
        ? new[] { ExpansionRow(target.Id, "Zeta: Mares"), ExpansionRow(target.Id, "Alfa: Ilhas") } : Array.Empty<MatchExpansion>()),
    _ => throw new Exception("Unexpected mutation or dependency: " + m.Name)
});
MatchExpansion ExpansionRow(Guid matchId, string name) {
    var expansion = new Game(name, "", null); var row = new MatchExpansion(matchId, expansion.Id);
    typeof(MatchExpansion).GetProperty("Expansion")!.SetValue(row, expansion); return row;
}
Task<IReadOnlyList<Match>> ReadHistory(object?[] args) { Assert((Guid)args[0]! == game.Id && (Guid)args[1]! == user); historyReads++; return Task.FromResult<IReadOnlyList<Match>>(history.ToList()); }
var service = new MatchService(repository, Unused<IMatchPlayerRepository>(), Unused<IGameSessionRepository>(),
    Unused<IGameSessionPlayerRepository>(), Unused<IUserRepository>(), Unused<IGameRepository>(), Unused<ICampaignRepository>(),
    Unused<IBGGService>(), Unused<IGameService>(), Unused<INotificationService>(), Unused<IMapper>(), Unused<IFriendshipRepository>(), Unused<ICommunityRepository>());
await Check("only an actual participant can read the card; creator alone is insufficient", async () => {
    Set(target, "CreatorId", Guid.NewGuid());
    foreach (var id in new[] { Guid.Empty, target.CreatorId!.Value, Guid.NewGuid() }) {
        try { await service.GetShareCardAsync(target.Id, id, true); throw new Exception("Access leaked"); } catch (UnauthorizedAccessException) { }
    }
    Assert(historyReads == 0);
    Assert(await service.GetShareCardAsync(Guid.NewGuid(), user, false) == null);
});
await Check("legacy winners and scores never imply a result; zero is kept", async () => {
    var own = target.MatchPlayers.Single(p => p.UserId == user); own.SetWinner(true); own.UpdateScore(0);
    target.MatchPlayers.Single(p => p.UserId == other).UpdateScore(10000);
    var card = (await service.GetShareCardAsync(target.Id, user, false))!;
    Assert(card.Outcome == "Undefined" && card.OwnScore == 0 && card.Ordinal == null && historyReads == 0);
    Assert(card.Expansions.SequenceEqual(new[] { "Alfa: Ilhas", "Zeta: Mares" }), "expansion names, in name order");
    var json = JsonSerializer.Serialize(card);
    Assert(!json.Contains("PRIVATE") && !json.Contains("10000") && !json.Contains(user.ToString()) && !json.Contains(other.ToString()));
    Assert(card.GetType().GetProperties().Select(p => p.Name).Order().SequenceEqual(new[] { "GameName", "MatchDate", "GameMode", "Outcome", "OwnScore", "DurationInMinutes", "DurationMethod", "Ordinal", "Expansions" }.Order()));
});
await Check("explicit competitive, cooperative, solo, draw and unknown outcomes are preserved", async () => {
    foreach (var mode in new[] { "COMPETITIVE", "COOPERATIVE", "SOLO" }) foreach (var outcome in new[] { "Win", "Loss", "Draw", "Undefined" }) {
        var outcomes = new Dictionary<Guid, string> { [user] = outcome, [other] = "Win" };
        target.SetExplicitResult(mode, outcome, false, outcomes);
        target.MatchPlayers.Single(p => p.UserId == user).SetOutcome(outcome);
        var card = (await service.GetShareCardAsync(target.Id, user, false))!;
        Assert(card.GameMode == mode && card.Outcome == outcome);
    }
});
await Check("missing, estimated and measured durations are not conflated", async () => {
    target.SetDuration(null, DurationMethod.Unknown);
    Assert((await service.GetShareCardAsync(target.Id, user, false))!.DurationInMinutes == null);
    foreach (var method in new[] { DurationMethod.Estimated, DurationMethod.Measured }) {
        target.SetDuration(70, method); var card = (await service.GetShareCardAsync(target.Id, user, false))!;
        Assert(card.DurationInMinutes == 70 && card.DurationMethod == method.ToString());
    }
});
await Check("ordinal uses date, creation timestamp, then canonical ordinal GUID; not current total or page order", async () => {
    Assert((await service.GetShareCardAsync(target.Id, user, true))!.Ordinal == 3);
    history.Reverse(); Assert((await service.GetShareCardAsync(target.Id, user, true))!.Ordinal == 3);
    history.Add(Make(date.AddDays(2), created, "00000000-0000-0000-0000-000000000004"));
    Assert((await service.GetShareCardAsync(target.Id, user, true))!.Ordinal == 3);
    var old = Make(date.AddDays(-1), created, "00000000-0000-0000-0000-000000000005"); history.Add(old);
    Assert((await service.GetShareCardAsync(target.Id, user, true))!.Ordinal == 4);
    history.Remove(old); Assert((await service.GetShareCardAsync(target.Id, user, true))!.Ordinal == 3);
    target.SetMatchDate(date.AddDays(-2)); Assert((await service.GetShareCardAsync(target.Id, user, true))!.Ordinal == 1);
});
await Check("a match removed from the complete history never receives a fabricated ordinal", async () => {
    history.Remove(target);
    try { await service.GetShareCardAsync(target.Id, user, true); throw new Exception("Expected unavailable history"); } catch (KeyNotFoundException) { }
});
// SEG07: a missing cover is asked for through a Hangfire job, once per game per cooldown, never with Task.Run.
await Check("last match without a cover: one GameImageRefreshJob per game, a full queue never breaks the answer", async () => {
    var coverless = Guid.NewGuid(); var withCover = Guid.NewGuid(); var enqueued = new List<string>(); var queueDown = false;
    var lastRepository = Stub.Create<IMatchRepository>((m, args) => m.Name == "GetLastMatchProjectionForUserAsync"
        ? Task.FromResult<(Guid?, string, string, string, string?, string?, string?, List<string>)?>(
            (Guid)args![0]! == user ? (coverless, "Sem capa", "2026-12-04", "", null, null, null, new List<string>())
                                    : (withCover, "Com capa", "2026-12-04", "", "https://img", null, null, new List<string>()))
        : throw new Exception("Unexpected: " + m.Name));
    var jobs = Stub.Create<Hangfire.IBackgroundJobClient>((m, args) => {
        if (queueDown) throw new Exception("queue unavailable");
        var job = (Hangfire.Common.Job)args![0]!; enqueued.Add(job.Type.Name + ":" + job.Args[0]); return "job"; });
    var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    var requests = new MeepleBoard.Services.Job.GameImageRefreshRequests(() => now);
    var last = new MatchService(lastRepository, Unused<IMatchPlayerRepository>(), Unused<IGameSessionRepository>(),
        Unused<IGameSessionPlayerRepository>(), Unused<IUserRepository>(), Unused<IGameRepository>(), Unused<ICampaignRepository>(),
        Unused<IBGGService>(), Unused<IGameService>(), Unused<INotificationService>(), Unused<IMapper>(), Unused<IFriendshipRepository>(), Unused<ICommunityRepository>(),
        jobs, requests);
    for (var i = 0; i < 3; i++) Assert((await last.GetLastMatchForUserAsync(user))!.Name == "Sem capa");
    Assert(enqueued.SequenceEqual(new[] { "GameImageRefreshJob:" + coverless }), "one job for the coverless game, not one per request");
    await last.GetLastMatchForUserAsync(other);
    Assert(enqueued.Count == 1, "a game with a cover asks nothing");
    now += MeepleBoard.Services.Job.GameImageRefreshRequests.Cooldown; queueDown = true;
    Assert((await last.GetLastMatchForUserAsync(user))!.Name == "Sem capa", "the answer arrives even with the queue down");
});
await Check("«Quem ganha»: explicit results only; shared victory counts for each winner; ties, undefined and older records never become wins", async () => {
    var third = Guid.NewGuid(); var n = 10;
    Match Played(string mode, string result, params (Guid Id, string Outcome)[] players) {
        var m = Make(date, created, $"00000000-0000-0000-0000-0000000001{n++:00}"); if (players.Any(p => p.Id == third)) m.MatchPlayers.Add(new MatchPlayer(m.Id, third));
        m.SetExplicitResult(mode, result, players.Count(p => p.Outcome == "Win") > 1, players.ToDictionary(p => p.Id, p => p.Outcome));
        foreach (var (id, outcome) in players) m.MatchPlayers.Single(p => p.UserId == id).SetOutcome(outcome);
        return m;
    }
    history.Clear();
    history.Add(Played("COMPETITIVE", "Win", (user, "Win"), (other, "Loss")));
    history.Add(Played("COMPETITIVE", "Win", (user, "Win"), (other, "Win"), (third, "Loss")));   // shared victory
    history.Add(Played("COMPETITIVE", "Draw", (user, "Draw"), (other, "Draw")));                 // tie for first: no win
    history.Add(Played("COMPETITIVE", "Undefined", (user, "Undefined"), (other, "Undefined")));
    history.Add(Played("COOPERATIVE", "Win", (user, "Win"), (other, "Win")));
    var legacy = Make(date, created, "00000000-0000-0000-0000-000000000199"); legacy.MatchPlayers.First(p => p.UserId == other).SetWinner(true); history.Add(legacy);
    var w = await service.GetWhoWinsAsync(game.Id, user);
    Assert(w.Matches == 6 && w.Competitive == 3 && w.Decided == 2 && w.Draws == 1 && w.Shared == 1, "competitive counts " + JsonSerializer.Serialize(w));
    Assert(w.Undefined == 1 && w.Legacy == 1 && w.Cooperative == 1 && w.CooperativeWins == 1 && w.Solo == 0, "apart, never wins");
    Assert(w.Players[0].UserId == user && w.Players[0].Wins == 2 && w.Players[0].Matches == 3, "you: two wins in three competitive matches with a result");
    var o = w.Players.Single(p => p.UserId == other); Assert(o.Wins == 1 && o.Matches == 3, "the older record's winner is not counted");
    Assert(w.Players.Single(p => p.UserId == third).Wins == 0, "a loser of a shared victory");
});
Console.WriteLine($"{passed} match share checks passed.");
public class Stub : DispatchProxy {
    public Func<MethodInfo, object?[]?, object?> Handler = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class { var proxy = Create<T, Stub>(); ((Stub)(object)proxy).Handler = handler; return proxy; }
}
