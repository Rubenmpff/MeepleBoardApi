// Standalone focused tests: dotnet run --project tests/PlayerScores.Tests
// All dependencies are in-memory proxies; never starts the API or accesses SQL.
using System.Reflection;
using System.Text.Json;
using AutoMapper;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Implementations;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using MeepleBoard.Services.Mapping.AutoMapper;

var passed = 0;
async Task Check(string name, Func<Task> body) { await body(); Console.WriteLine($"PASS {name}"); passed++; }
void Assert(bool condition) { if (!condition) throw new Exception("Assertion failed"); }

await Check("legacy request persists absent scores and returns them", async () => {
    var f = new Fixture(); var response = await f.Service.CreateAsync(f.Request(null), f.UserId);
    Assert(f.Saved == 1 && f.Match!.MatchPlayers.All(p => p.Score == null));
    Assert(response.Players.Single().Score == null);
});
await Check("zero and positive scores reach entities and the read DTO", async () => {
    var f = new Fixture(); var other = Guid.NewGuid();
    var response = await f.Service.CreateAsync(f.Request(new() {
        new() { UserId = f.UserId, Score = 0 }, new() { UserId = other, Score = 42 }
    }, other), f.UserId);
    Assert(f.Saved == 1);
    Assert(f.Match!.MatchPlayers.Single(p => p.UserId == f.UserId).Score == 0);
    Assert(response.Players.Single(p => p.UserId == other).Score == 42);
    var read = await f.Service.GetByIdAsync(f.Match.Id, f.UserId);
    Assert(read!.Players.Single(p => p.UserId == f.UserId).Score == 0);
});
await Check("empty score list and explicit null preserve optional scores", async () => {
    var f = new Fixture(); await f.Service.CreateAsync(f.Request(new()), f.UserId);
    Assert(f.Match!.MatchPlayers.Single().Score == null);
    f = new Fixture(); await f.Service.CreateAsync(f.Request(new() { new() { UserId = f.UserId } }), f.UserId);
    Assert(f.Match!.MatchPlayers.Single().Score == null);
});
foreach (var kind in new[] { "outsider", "duplicate", "empty id", "null entry" }) {
    await Check($"{kind} rejected before any dependency call", async () => {
        var f = new Fixture(); var entries = new List<CreateMatchPlayerScoreDto>();
        entries.Add(kind switch {
            "outsider" => new() { UserId = Guid.NewGuid(), Score = 1 },
            "empty id" => new() { UserId = Guid.Empty, Score = 0 },
            "null entry" => null!,
            _ => new() { UserId = f.UserId, Score = 0 }
        });
        if (kind == "duplicate") entries.Add(new() { UserId = f.UserId, Score = 2 });
        try { await f.Service.CreateAsync(f.Request(entries), f.UserId); throw new Exception("Expected rejection"); }
        catch (ArgumentException) { Assert(f.Calls == 0 && f.Saved == 0); }
    });
}
await Check("legacy JSON remains compatible; decimal and overflow are rejected by int?", () => {
    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    Assert(JsonSerializer.Deserialize<CreateMatchDto>("{\"playerIds\":[]}", options)!.PlayerScores == null);
    foreach (var value in new[] { "1.5", "2147483648", "-2147483649" }) {
        try { JsonSerializer.Deserialize<CreateMatchDto>($"{{\"playerScores\":[{{\"score\":{value}}}]}}", options); throw new Exception("Expected rejection"); }
        catch (JsonException) { }
    }
    return Task.CompletedTask;
});
foreach (var value in new[] { int.MinValue, -17, 0, int.MaxValue }) {
    await Check($"signed integer {value} persists and is returned without selecting a winner", async () => {
        var f = new Fixture(); var dto = f.Request(new() { new() { UserId = f.UserId, Score = value } });
        var response = await f.Service.CreateAsync(dto, f.UserId);
        Assert(response.Players.Single().Score == value && response.WinnerId == null);
        Assert((await f.Service.GetByIdAsync(f.Match!.Id, f.UserId))!.Players.Single().Score == value);
    });
}
foreach (var kind in new[] { "missing", "null", "partial", "disabled", "implicit partial", "auto-added actor" }) {
    await Check($"{kind} score coverage rejected before any dependency call", async () => {
        var f = new Fixture(); var other = Guid.NewGuid();
        var ids = kind == "auto-added actor" ? new List<Guid> { other } : new List<Guid> { f.UserId, other };
        var scores = kind == "missing" ? null : new List<CreateMatchPlayerScoreDto> {
            new() { UserId = ids[0], Score = kind == "null" ? null : -10 }
        };
        var dto = new CreateMatchDto { GameId = f.Game.Id, GameName = f.Game.Name, PersonalRating = 7.5, MatchDate = DateTime.UtcNow,
            PlayerIds = ids, IsSoloGame = true, PlayerScores = scores,
            ScoresEnabled = kind == "implicit partial" ? null : kind != "disabled" };
        try { await f.Service.CreateAsync(dto, f.UserId); throw new Exception("Expected rejection"); }
        catch (ArgumentException) { Assert(f.Calls == 0 && f.Saved == 0); }
    });
}
await Check("competitive winner is explicit even when another player has higher score", async () => {
    var f = new Fixture(); var other = Guid.NewGuid();
    var response = await f.Service.CreateAsync(new CreateMatchDto { GameId = f.Game.Id, GameName = f.Game.Name, PersonalRating = 7.5,
        MatchDate = DateTime.UtcNow, PlayerIds = new() { f.UserId, other }, WinnerId = f.UserId,
        ScoresEnabled = true, PlayerScores = new() { new() { UserId = f.UserId, Score = -10 }, new() { UserId = other, Score = 0 } }
    }, f.UserId);
    Assert(response.WinnerId == f.UserId && response.Players.Single(p => p.UserId == other).Score == 0);
});
await Check("old partial scores remain readable without replacing null with zero", async () => {
    var f = new Fixture(); var other = Guid.NewGuid();
    await f.Service.CreateAsync(f.Request(null, other), f.UserId);
    f.Match!.MatchPlayers.Single(p => p.UserId == f.UserId).UpdateScore(-5);
    var read = await f.Service.GetByIdAsync(f.Match.Id, f.UserId);
    Assert(read!.Players.Single(p => p.UserId == f.UserId).Score == -5 && read.Players.Single(p => p.UserId == other).Score == null);
});

foreach (var customDeadline in new[] { false, true }) {
    await Check($"SQL session timestamps retain UTC and {(customDeadline ? "custom" : "automatic")} deadline", () => {
        var scheduled = DateTime.UtcNow.AddDays(3);
        var session = new GameSession("Session UTC test", Guid.NewGuid(), scheduledStartDateUtc: scheduled,
            responseDeadlineUtc: customDeadline ? scheduled.AddHours(-2) : null);
        var player = new GameSessionPlayer(session.Id, Guid.NewGuid());
        session.Players.Add(player);
        // Simulate SQL datetime2 materialization, which loses DateTime.Kind.
        foreach (var field in new[] { "ScheduledStartDate", "StartDate", "ResponseDeadline" }) {
            var property = typeof(GameSession).GetProperty(field)!;
            if (property.GetValue(session) is DateTime value)
                property.SetValue(session, DateTime.SpecifyKind(value, DateTimeKind.Unspecified));
        }
        foreach (var field in new[] { "InvitedAt", "JoinedAt" }) {
            var property = typeof(GameSessionPlayer).GetProperty(field)!;
            property.SetValue(player, DateTime.SpecifyKind((DateTime)property.GetValue(player)!, DateTimeKind.Unspecified));
        }
        var mapper = new MapperConfiguration(c => c.AddProfile<MappingEntityToDto>()).CreateMapper();
        var dto = mapper.Map<GameSessionDto>(session);
        Assert(dto.ScheduledStartDate.Ticks == scheduled.Ticks && dto.ScheduledStartDate.Kind == DateTimeKind.Utc);
        Assert(dto.StartDate.Kind == DateTimeKind.Utc && dto.Players.Single().InvitedAt.Kind == DateTimeKind.Utc);
        Assert(dto.ResponseDeadline.HasValue == customDeadline && dto.EffectiveDeadline.Kind == DateTimeKind.Utc);
        Assert(dto.EffectiveDeadline.Ticks == (customDeadline ? scheduled.AddHours(-2) : scheduled).Ticks);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(dto));
        Assert(json.RootElement.GetProperty("ScheduledStartDate").GetString()!.EndsWith("Z"));
        Assert(json.RootElement.GetProperty("EffectiveDeadline").GetString()!.EndsWith("Z"));
        return Task.CompletedTask;
    });
}


foreach (var rating in new double?[] { null, -0.5, 10.5, 7.25, double.NaN, double.PositiveInfinity }) {
    await Check($"invalid or missing rating {rating} rejected before dependencies", async () => {
        var f = new Fixture();
        try { await f.Service.CreateAsync(new CreateMatchDto { PersonalRating = rating, IsSoloGame = true, PlayerIds = new() { f.UserId } }, f.UserId); throw new Exception("Expected rejection"); }
        catch (ArgumentException) { Assert(f.Calls == 0 && f.Saved == 0); }
    });
}
foreach (var kind in new[] { "one", "duplicate", "session solo" }) {
    await Check($"{kind} participant rule rejects before writes", async () => {
        var f = new Fixture();
        var dto = new CreateMatchDto { PersonalRating = 0, IsSoloGame = kind == "session solo", GameSessionId = kind == "session solo" ? Guid.NewGuid() : null,
            PlayerIds = kind == "duplicate" ? new() { f.UserId, f.UserId } : new() { f.UserId }, WinnerId = f.UserId };
        try { await f.Service.CreateAsync(dto, f.UserId); throw new Exception("Expected rejection"); }
        catch (ArgumentException) { Assert(f.Calls == 0 && f.Saved == 0); }
    });
}
foreach (var rating in new[] { 0d, .5, 7.5, 10d }) {
    await Check($"own journal preserves rating {rating} without rounding or peer ratings", async () => {
        var f = new Fixture(); var other = Guid.NewGuid();
        await f.Service.CreateAsync(new CreateMatchDto { GameId = f.Game.Id, GameName = f.Game.Name, MatchDate = DateTime.UtcNow.AddMinutes(-1),
            PersonalRating = rating, PlayerIds = new() { f.UserId, other }, WinnerId = f.UserId }, f.UserId);
        Assert(f.Entries.Count == 1 && f.Entries.Single().UserId == f.UserId && f.Entries.Single().PersonalRating == rating);
        var read = await f.Service.GetByIdAsync(f.Match!.Id, f.UserId);
        Assert(read!.PersonalRating == rating && f.Match.JournalEntries.Single().PersonalRating == rating);
    });
}

foreach (var mode in new[] { "COMPETITIVE", "SOLO", "COOPERATIVE" }) foreach (var result in new[] { "Win", "Loss", "Draw", "Undefined" }) {
    if (mode == "COMPETITIVE" && result == "Loss") continue;
    await Check($"explicit {mode}/{result} persists per-player outcome and rereads", async () => {
        var f = new Fixture(); var other = Guid.NewGuid(); var third = Guid.NewGuid();
        var ids = mode == "SOLO" ? new List<Guid> { f.UserId } : new List<Guid> { f.UserId, other, third };
        var selected = mode != "COMPETITIVE" || result == "Undefined" ? new List<Guid>() : result == "Draw" ? new() { f.UserId, other } : new() { f.UserId };
        var response = await f.Service.CreateAsync(new CreateMatchDto { GameId = f.Game.Id, GameName = f.Game.Name, MatchDate = DateTime.UtcNow.AddMinutes(-1), PersonalRating = 0,
            PlayerIds = ids, GameMode = mode, Result = result, IsSoloGame = mode == "SOLO", ResultPlayerIds = selected }, f.UserId);
        Assert(response.GameMode == mode && response.Result == result && response.ResultSource == "Explicit");
        foreach (var p in response.Players) Assert(p.Outcome == (mode == "COMPETITIVE" && result != "Undefined" ? selected.Contains(p.UserId) ? result : "Loss" : result));
        Assert(mode != "COOPERATIVE" || response.WinnerId == null);
        Assert(result == "Win" || response.WinnerIds.Count == 0);
        Assert((await f.Service.GetByIdAsync(response.Id, f.UserId))!.Result == result);
    });
}
await Check("shared competitive victory persists both winners and no arbitrary WinnerId", async () => {
    var f = new Fixture(); var other = Guid.NewGuid();
    var response = await f.Service.CreateAsync(new CreateMatchDto { GameId = f.Game.Id, GameName = f.Game.Name, MatchDate = DateTime.UtcNow.AddMinutes(-1), PersonalRating = .5,
        PlayerIds = new() { f.UserId, other }, GameMode = "COMPETITIVE", Result = "Win", ResultPlayerIds = new() { f.UserId, other }, SharedVictoryAllowed = true }, f.UserId);
    Assert(response.WinnerIds.Count == 2 && response.WinnerId == null && response.Players.All(p => p.Outcome == "Win"));
});
foreach (var kind in new[] { "shared not allowed", "one draw", "outsider", "repeated selection", "competitive loss", "solo two", "team selection", "undefined selection", "solo flag", "bad mode", "bad result" }) {
    await Check($"explicit {kind} rejected before dependencies", async () => {
        var f = new Fixture(); var other = Guid.NewGuid();
        var mode = kind.StartsWith("solo") ? "SOLO" : kind == "team selection" ? "COOPERATIVE" : kind == "bad mode" ? "INVALID" : "COMPETITIVE";
        var result = kind == "one draw" ? "Draw" : kind == "competitive loss" ? "Loss" : kind == "undefined selection" ? "Undefined" : kind == "bad result" ? "INVALID" : "Win";
        var selection = kind == "shared not allowed" ? new List<Guid> { f.UserId, other } : kind == "repeated selection" ? new() { f.UserId, f.UserId } : kind == "outsider" ? new() { Guid.NewGuid() } : mode == "SOLO" ? new() : new() { f.UserId };
        var dto = new CreateMatchDto { GameId = f.Game.Id, GameName = f.Game.Name, MatchDate = DateTime.UtcNow.AddMinutes(-1), PersonalRating = 7.5, GameMode = mode, Result = result,
            IsSoloGame = kind == "solo two", PlayerIds = kind == "solo flag" ? new() { f.UserId } : new() { f.UserId, other }, ResultPlayerIds = selection };
        try { await f.Service.CreateAsync(dto, f.UserId); throw new Exception("Expected rejection"); } catch (ArgumentException) { Assert(f.Calls == 0 && f.Saved == 0); }
    });
}
await Check("legacy winner and solo flags remain unchanged and not promoted to explicit results", async () => {
    var f = new Fixture(); await f.Service.CreateAsync(f.Request(null), f.UserId);
    var read = await f.Service.GetByIdAsync(f.Match!.Id, f.UserId);
    Assert(read!.ResultSource == "Legacy" && read.Result == null && read.GameMode == null && read.Players.Single().Outcome == null);
});
await Check("shared classification distinguishes third-person victory, partial draw, team draw and legacy", () => {
    Assert(MatchOutcomeRules.SharedResult("COMPETITIVE", "Win", "Loss", "Loss") == "bothLost");
    Assert(MatchOutcomeRules.SharedResult("COMPETITIVE", "Draw", "Draw", "Loss") == "currentUserDraw");
    Assert(MatchOutcomeRules.SharedResult("COOPERATIVE", "Draw", "Draw", "Draw") == "teamDraw");
    Assert(MatchOutcomeRules.SharedResult(null, null, null, null) == "legacyUnknown");
    return Task.CompletedTask;
});

// ── Stage 5.1: «Avaliar depois», «por indicar» and the expansions of a match (EXP01) ──
await Check("«Avaliar depois»: no rating now, a diary entry waiting for it, all in one save", async () => {
    var f = new Fixture(); var dto = f.Make(rating: null, deferred: true, notes: "Para avaliar com calma");
    var response = await f.Service.CreateAsync(dto, f.UserId);
    Assert(f.Saved == 1 && f.Entries.Single().RatingDeferred && f.Entries.Single().PersonalRating == null);
    Assert(response.RatingDeferred && response.PersonalRating == null);
});
await Check("a rating and «Avaliar depois» together, or neither, are refused before any write", async () => {
    foreach (var (rating, deferred) in new (double?, bool?)[] { (7, true), (null, false), (null, null) }) {
        var f = new Fixture();
        try { await f.Service.CreateAsync(f.Make(rating: rating, deferred: deferred), f.UserId); throw new Exception("Expected rejection"); }
        catch (ArgumentException) { Assert(f.Calls == 0 && f.Saved == 0); }
    }
});
await Check("«por indicar» duration is stored without minutes", async () => {
    var f = new Fixture(); var response = await f.Service.CreateAsync(f.Make(method: "Pending"), f.UserId);
    Assert(f.Match!.DurationMethod == MeepleBoard.Domain.Enums.DurationMethod.Pending && response.DurationMethod == "Pending" && response.DurationInMinutes == null);
});
await Check("expansions are stored with the match in the same save and read back by name", async () => {
    var f = new Fixture(); var b = f.Expansion("Expansão B"); var a = f.Expansion("Expansão A");
    var response = await f.Service.CreateAsync(f.Make(expansions: new() { b.Id, a.Id }), f.UserId);
    Assert(f.Saved == 1 && f.Staged.Count == 0 && f.Stored[f.Match!.Id].Count == 2);
    Assert(response.Expansions.Select(e => e.Name).SequenceEqual(new[] { "Expansão A", "Expansão B" }));
    var read = await f.Service.GetByIdAsync(f.Match.Id, f.UserId);
    Assert(read!.Expansions.Count == 2 && read.Expansions.All(e => e.Id == a.Id || e.Id == b.Id));
});
await Check("expansions chosen by BGG id are resolved (imported) before the match is written, and stored with the local ones", async () => {
    var f = new Fixture(); var local = f.Expansion("Expansão local");
    var fromBgg = new Game("Expansão do BGG", "", null); fromBgg.SetBggId(926); fromBgg.SetBaseGame(f.Game);
    f.ListedByBgg[926] = fromBgg;
    var response = await f.Service.CreateAsync(f.Make(expansions: new() { local.Id }, expansionBggIds: new() { 926 }), f.UserId);
    Assert(f.Order.IndexOf("resolve") >= 0 && f.Order.IndexOf("resolve") < f.Order.IndexOf("add")); // resolved before the match is added
    Assert(f.Saved == 1 && f.Stored[f.Match!.Id].Count == 2 && response.Expansions.Count == 2); // both stored in the same save
    var refused = new Fixture();
    try { await refused.Service.CreateAsync(refused.Make(expansionBggIds: new() { 555 }), refused.UserId); throw new Exception("Expected refusal"); }
    catch (ArgumentException) { Assert(refused.Match == null && refused.Saved == 0); } // an unlisted BGG id stores nothing
});
await Check("an expansion of another game, a repeat or an unknown game is refused and nothing is stored", async () => {
    var other = new Game("Outro jogo", "", null);
    foreach (var make in new Func<Fixture, List<Guid>>[] { f => new() { f.Expansion("De outro jogo", other).Id }, f => { var e = f.Expansion("Repetida"); return new() { e.Id, e.Id }; }, _ => new() { Guid.NewGuid() } }) {
        var f = new Fixture(); var ids = make(f);
        try { await f.Service.CreateAsync(f.Make(expansions: ids), f.UserId); throw new Exception("Expected rejection"); }
        catch (ArgumentException) { Assert(f.Match == null && f.Saved == 0 && f.Stored.Count == 0); }
    }
});
await Check("only the creator corrects the expansions later; an empty list removes them", async () => {
    var f = new Fixture(); var a = f.Expansion("A"); var b = f.Expansion("B"); var other = Guid.NewGuid();
    await f.Service.CreateAsync(f.Make(other: other, expansions: new() { a.Id }), f.UserId);
    try { await f.Service.UpdateExpansionsAsync(f.Match!.Id, other, new[] { b.Id }); throw new Exception("Expected refusal"); }
    catch (UnauthorizedAccessException) { Assert(f.Stored[f.Match.Id].SequenceEqual(new[] { a.Id })); }
    await f.Service.UpdateExpansionsAsync(f.Match.Id, f.UserId, new[] { b.Id, a.Id });
    Assert(f.Stored[f.Match.Id].Count == 2);
    await f.Service.UpdateExpansionsAsync(f.Match.Id, f.UserId, Array.Empty<Guid>());
    Assert(f.Stored[f.Match.Id].Count == 0 && (await f.Service.GetByIdAsync(f.Match.Id, f.UserId))!.Expansions.Count == 0);
});
await Check("older matches have no expansions and no deferral: nothing is invented", async () => {
    var f = new Fixture(); await f.Service.CreateAsync(f.Request(null), f.UserId);
    var read = await f.Service.GetByIdAsync(f.Match!.Id, f.UserId);
    Assert(read!.Expansions.Count == 0 && !read.RatingDeferred && read.DurationMethod == null);
    Assert(System.Text.Json.JsonSerializer.Deserialize<CreateMatchDto>("{\"playerIds\":[]}")!.ExpansionIds == null);
});

var ruleOwner = Guid.NewGuid();
var ruleFriend = Guid.NewGuid();
(GameSessionService Service, List<GameSession> Sessions, List<GameSessionPlayer> Links) SessionRules(bool acceptedFriend = true) {
    var sessions = new List<GameSession>();
    var links = new List<GameSessionPlayer>();
    var sessionRepo = Stub.Create<IGameSessionRepository>((method, args) => method.Name switch {
        "AddAsync" => AddSession((GameSession)args![0]!),
        "SaveChangesAsync" => Task.CompletedTask,
        "GetByIdWithDetailsAsync" => Task.FromResult<GameSession?>(sessions.Single()),
        "GetByIdForUpdateAsync" or "GetByIdWithPlayersForUpdateAsync" => Task.FromResult<GameSession?>(sessions.Single()),
        _ => throw new Exception("Unexpected session dependency: " + method.Name)
    });
    Task AddSession(GameSession value) { sessions.Add(value); return Task.CompletedTask; }
    var players = Stub.Create<IGameSessionPlayerRepository>((method, args) => {
        if (method.Name == "GetBySessionAndUserAsync") return Task.FromResult<GameSessionPlayer?>(links.FirstOrDefault(p => p.SessionId == (Guid)args![0]! && p.UserId == (Guid)args[1]!));
        if (method.Name != "AddAsync") throw new Exception("Unexpected player dependency");
        var link = (GameSessionPlayer)args![0]!; links.Add(link); sessions.Single().Players.Add(link);
        return Task.CompletedTask;
    });
    var users = Stub.Create<IUserRepository>((method, args) => {
        if (method.Name != "GetByIdAsync") throw new Exception("Unexpected user dependency");
        return Task.FromResult<User?>(new User("Test", "test@example.test", "Local") { Id = (Guid)args![0]! });
    });
    var friends = Stub.Create<IFriendshipRepository>((method, args) => {
        if (method.Name != "ExistsAcceptedAsync") throw new Exception("Unexpected friend dependency");
        return Task.FromResult(acceptedFriend);
    });
    var mapper = new MapperConfiguration(c => c.AddProfile<MappingEntityToDto>()).CreateMapper();
    return (new GameSessionService(sessionRepo, players, users, mapper, friends, Stub.Create<IGameRepository>((method, _) => throw new Exception("Unexpected game dependency")), NoBlocks.Create()), sessions, links);
}
foreach (var ids in new List<Guid>?[] { null, new(), new() { ruleOwner }, new() { Guid.Empty, ruleOwner } }) {
    await Check("session without a distinct friend rejected before tracking writes", async () => {
        var f = SessionRules();
        try {
            await f.Service.CreateAsync(new MeepleBoard.Services.DTOs.CreateGameSessionDto { Name = "Test session", PlayerIds = ids! }, ruleOwner);
            throw new Exception("Expected missing friend rejection");
        } catch (ArgumentException ex) {
            Assert(ex.Message == "Seleciona pelo menos um amigo para criar a sessão");
            Assert(f.Sessions.Count == 0 && f.Links.Count == 0);
        }
    });
}
await Check("nonfriend session invite rejected before writes", async () => {
    var f = SessionRules(false);
    try {
        await f.Service.CreateAsync(new MeepleBoard.Services.DTOs.CreateGameSessionDto { Name = "Test session", PlayerIds = new() { ruleFriend } }, ruleOwner);
        throw new Exception("Expected nonfriend rejection");
    } catch (ArgumentException) { Assert(f.Sessions.Count == 0 && f.Links.Count == 0); }
});
await Check("friendship allows creation with pending invitation and deduplicates without counting organizer", async () => {
    var f = SessionRules();
    var dto = await f.Service.CreateAsync(new MeepleBoard.Services.DTOs.CreateGameSessionDto {
        Name = "Test session", ScheduledStartDate = DateTime.UtcNow.AddDays(1), PlayerIds = new() { ruleOwner, ruleFriend, ruleFriend }
    }, ruleOwner);
    Assert(f.Sessions.Count == 1 && f.Links.Count == 2);
    Assert(dto.Players.Single(p => p.UserId == ruleFriend).Status == MeepleBoard.Domain.Enums.GameSessionInviteStatus.Pending);
    Assert(dto.Players.Single(p => p.UserId == ruleOwner).IsOrganizer);
});
await Check("existing organizer-only session remains readable", async () => {
    var f = SessionRules();
    f.Sessions.Add(new GameSession("Legacy session", ruleOwner));
    var dto = await f.Service.GetByIdAsync(f.Sessions.Single().Id, ruleOwner);
    Assert(dto != null && dto.Name == "Legacy session");
});


await Check("later invitation requires accepted friendship before tracking writes", async () => {
    var f = SessionRules(false);
    f.Sessions.Add(new GameSession("Session friend rule", ruleOwner));
    try { await f.Service.InvitePlayerAsync(f.Sessions.Single().Id, ruleOwner, ruleFriend); throw new Exception("Expected rejection"); }
    catch (ArgumentException) { Assert(f.Links.Count == 0); }
});
await Check("later accepted friend invitation starts pending", async () => {
    var f = SessionRules(); f.Sessions.Add(new GameSession("Session friend rule", ruleOwner));
    await f.Service.InvitePlayerAsync(f.Sessions.Single().Id, ruleOwner, ruleFriend);
    Assert(f.Links.Count == 1 && f.Links.Single().Status == MeepleBoard.Domain.Enums.GameSessionInviteStatus.Pending);
});
foreach (var declined in new[] { false, true }) {
    await Check($"later duplicate {(declined ? "declined" : "pending")} invitation is not resent", async () => {
        var f = SessionRules(false); f.Sessions.Add(new GameSession("Session duplicate rule", ruleOwner));
        var existing = new GameSessionPlayer(f.Sessions.Single().Id, ruleFriend);
        if (declined) existing.Decline(); f.Links.Add(existing);
        try { await f.Service.InvitePlayerAsync(f.Sessions.Single().Id, ruleOwner, ruleFriend); throw new Exception("Expected duplicate rejection"); }
        catch (InvalidOperationException) { Assert(f.Links.Count == 1); }
    });
}
await Check("later invitation still requires the organizer", async () => {
    var f = SessionRules(); f.Sessions.Add(new GameSession("Session organizer rule", ruleOwner));
    try { await f.Service.InvitePlayerAsync(f.Sessions.Single().Id, Guid.NewGuid(), ruleFriend); throw new Exception("Expected organizer rejection"); }
    catch (InvalidOperationException) { Assert(f.Links.Count == 0); }
});

// ── Correcting the players of a saved match (PUT /matches/{id}/players) ──
async Task<(Fixture f, Guid other)> Saved2() {
    var f = new Fixture(); var other = Guid.NewGuid();
    await f.Service.CreateAsync(f.Make(other: other), f.UserId); f.Saved = 0; return (f, other);
}
UpdateMatchPlayersDto Players(List<Guid> ids, string mode = "COMPETITIVE", string? result = "Win", List<Guid>? winners = null, bool? scores = null, List<CreateMatchPlayerScoreDto>? values = null) =>
    new() { PlayerIds = ids, GameMode = mode, Result = result, ResultPlayerIds = winners, ScoresEnabled = scores, PlayerScores = values };
async Task Refused<T>(Fixture f, UpdateMatchPlayersDto dto, Guid? actor = null) where T : Exception {
    var before = f.Match!.MatchPlayers.Select(p => (p.UserId, p.Outcome, p.Score)).ToList(); var winner = f.Match.WinnerId;
    try { await f.Service.UpdatePlayersAsync(f.Match.Id, actor ?? f.UserId, dto); throw new Exception("Expected " + typeof(T).Name); }
    catch (T) { }
    Assert(f.Saved == 0 && f.Removing.Count == 0 && f.Match.WinnerId == winner);
    Assert(f.Match.MatchPlayers.Select(p => (p.UserId, p.Outcome, p.Score)).SequenceEqual(before));
}
await Check("players corrected with the result in one save: one replaced, the new winner set, the removed player gone", async () => {
    var (f, other) = await Saved2(); var third = Guid.NewGuid();
    var dto = await f.Service.UpdatePlayersAsync(f.Match!.Id, f.UserId, Players(new() { f.UserId, third }, winners: new() { third }));
    Assert(f.Saved == 1 && f.Match.MatchPlayers.Select(p => p.UserId).ToHashSet().SetEquals(new[] { f.UserId, third }));
    Assert(f.Match.WinnerId == third && f.Match.Result == "Win" && f.Match.GameMode == "COMPETITIVE");
    Assert(f.Match.MatchPlayers.Single(p => p.UserId == third).Outcome == "Win" && f.Match.MatchPlayers.Single(p => p.UserId == f.UserId).Outcome == "Loss");
    Assert(dto.Players.Count == 2 && dto.Players.All(p => p.UserId != other));
});
await Check("whoever registered stays; only they correct; the result is always stated again; nothing is written when refused", async () => {
    var (f, other) = await Saved2();
    await Refused<ArgumentException>(f, Players(new() { other, Guid.NewGuid() }, winners: new() { other }));
    await Refused<UnauthorizedAccessException>(f, Players(new() { f.UserId, other }, winners: new() { other }), actor: other);
    await Refused<ArgumentException>(f, Players(new() { f.UserId, other }, result: null));
});
await Check("winners, ties and teams must refer to the corrected players", async () => {
    var (f, other) = await Saved2(); var gone = Guid.NewGuid();
    await Refused<ArgumentException>(f, Players(new() { f.UserId, other }, winners: new() { gone }));
    await Refused<ArgumentException>(f, Players(new() { f.UserId, other }, result: "Draw", winners: new() { f.UserId }));
    await Refused<ArgumentException>(f, Players(new() { f.UserId, other, gone }, mode: "SOLO", result: "Win"));
    await f.Service.UpdatePlayersAsync(f.Match!.Id, f.UserId, Players(new() { f.UserId, other, gone }, mode: "COOPERATIVE", result: "Loss"));
    Assert(f.Match.MatchPlayers.Count == 3 && f.Match.MatchPlayers.All(p => p.Outcome == "Loss" && !p.IsWinner) && f.Match.WinnerId == null);
});
await Check("scores follow the corrected players: one each when enabled, none otherwise; a removed player's score leaves with them", async () => {
    var (f, other) = await Saved2(); var third = Guid.NewGuid();
    await Refused<ArgumentException>(f, Players(new() { f.UserId, third }, winners: new() { third }, scores: true, values: new() { new() { UserId = third, Score = 40 } }));
    await Refused<ArgumentException>(f, Players(new() { f.UserId, third }, winners: new() { third }, values: new() { new() { UserId = other, Score = 3 } }));
    await f.Service.UpdatePlayersAsync(f.Match!.Id, f.UserId, Players(new() { f.UserId, third }, winners: new() { third }, scores: true,
        values: new() { new() { UserId = third, Score = 40 }, new() { UserId = f.UserId, Score = 0 } }));
    Assert(f.Match.MatchPlayers.Single(p => p.UserId == third).Score == 40 && f.Match.MatchPlayers.Single(p => p.UserId == f.UserId).Score == 0);
    await f.Service.UpdatePlayersAsync(f.Match.Id, f.UserId, Players(new() { f.UserId, third }, winners: new() { third }, scores: false));
    Assert(f.Match.MatchPlayers.All(p => p.Score == null));
});
await Check("a removed player's diary entry is kept (no longer counted nor readable by them) and the game's rating is recomputed", async () => {
    var (f, other) = await Saved2();
    var entry = new MatchJournalEntry(f.Match!.Id, other); entry.Update(9, "nota", null); f.Match.JournalEntries.Add(entry);
    var recomputes = f.Recomputes;
    await f.Service.UpdatePlayersAsync(f.Match.Id, f.UserId, Players(new() { f.UserId, Guid.NewGuid() }, winners: new() { f.UserId }));
    Assert(f.Recomputes == recomputes + 1);
    Assert(f.Match.JournalEntries.Contains(entry) && f.Match.MatchPlayers.All(p => p.UserId != other));
    try { MatchService.RequireParticipant(f.Match, other); throw new Exception("Expected refusal"); } catch (UnauthorizedAccessException) { }
});

// The older single-player routes (DELETE …/players/{id}) keep the same guarantees.
async Task<(Fixture f, MatchPlayerService legacy, Guid peer, Guid third, List<MatchPlayer> deleted)> Legacy() {
    var f = new Fixture(); var peer = Guid.NewGuid(); var third = Guid.NewGuid();
    await f.Service.CreateAsync(f.Make(other: peer), f.UserId);
    await f.Service.UpdatePlayersAsync(f.Match!.Id, f.UserId, Players(new() { f.UserId, peer, third }, winners: new() { peer }));
    var deleted = new List<MatchPlayer>();
    var repo = Stub.Create<IMatchPlayerRepository>((m, a) => m.Name switch {
        "GetByMatchAndPlayerAsync" => Task.FromResult(f.Match.MatchPlayers.FirstOrDefault(p => p.UserId == (Guid)a![1]!)),
        "DeleteAsync" => Delete(deleted, (MatchPlayer)a![0]!),
        "CommitAsync" => Task.FromResult(1),
        _ => throw new Exception("Unexpected call: " + m.Name) });
    var matches = Stub.Create<IMatchRepository>((m, a) => m.Name == "GetByIdAsync" ? new ValueTask<Match?>(f.Match) : throw new Exception(m.Name));
    var legacy = new MatchPlayerService(repo, Stub.Create<IUserRepository>((m, a) => throw new Exception(m.Name)), matches,
        new MapperConfiguration(c => c.AddProfile<MappingEntityToDto>()).CreateMapper(), Microsoft.Extensions.Logging.Abstractions.NullLogger<MatchPlayerService>.Instance);
    return (f, legacy, peer, third, deleted);
}
static Task Delete(List<MatchPlayer> deleted, MatchPlayer p) { deleted.Add(p); return Task.CompletedTask; }
await Check("single-player removal: never whoever registered nor a winner (correct the result too); a loser may leave", async () => {
    var (f, legacy, peer, third, deleted) = await Legacy();
    foreach (var target in new[] { f.UserId, peer }) {
        try { await legacy.RemovePlayerFromMatchAsync(f.Match!.Id, target, f.UserId); throw new Exception("Expected refusal"); }
        catch (InvalidOperationException) { }
    }
    Assert(deleted.Count == 0);
    await legacy.RemovePlayerFromMatchAsync(f.Match!.Id, third, f.UserId);
    Assert(deleted.Single().UserId == third);
});


Console.WriteLine($"{passed} focused service/contract tests passed.");

class Fixture {
    public Guid UserId = Guid.NewGuid();
    public Game Game = new("Test game", "", null);
    public Match? Match;
    public int Saved, Calls;
    public List<MatchJournalEntry> Entries = new();
    public MatchService Service;
    public Fixture() {
        T Proxy<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class => Stub.Create<T>((m, a) => { Calls++; return handler(m, a); });
        T Unused<T>() where T : class => Proxy<T>((m, a) => throw new Exception($"Unexpected call: {m.Name}"));
        var matches = Proxy<IMatchRepository>((m, a) => m.Name switch {
            "AddAsync" => AddMatch((Match)a![0]!),
            "SaveChangesAsync" => Save(),
            "GetByIdAsync" => new ValueTask<Match?>(Match),
            "UpdateAsync" => Task.CompletedTask,
            // Expansions are staged and only stored by the save, as EF does.
            "SetExpansionsAsync" => Stage((Guid)a![0]!, (IReadOnlyCollection<Guid>)a[1]!),
            "GetExpansionsAsync" => Task.FromResult<IReadOnlyList<MatchExpansion>>(((IReadOnlyCollection<Guid>)a![0]!)
                .SelectMany(id => Stored.GetValueOrDefault(id, new()).Select(x => Row(id, x))).ToList()),
            _ => throw new Exception(m.Name)
        });
        var players = Proxy<IMatchPlayerRepository>((m, a) => {
            // A removal is only marked; the save applies it, as EF does.
            if (m.Name == "Remove") { Removing.Add((MatchPlayer)a![0]!); return null; }
            if (m.Name != "AddAsync") throw new Exception(m.Name);
            Match!.MatchPlayers.Add((MatchPlayer)a![0]!); return Task.CompletedTask;
        });
        var games = Proxy<IGameRepository>((m, a) => m.Name switch {
            "GetByIdAsync" => Task.FromResult<Game?>(Game),
            "GetByIdsAsync" => Task.FromResult<IReadOnlyList<Game>>(Known.Where(g => ((IEnumerable<Guid>)a![0]!).Contains(g.Id)).ToList()),
            // Registration recalculates the game's MeepleBoard rating through the single routine.
            "RecomputeMeepleBoardRatingAsync" => Recompute(),
            "UpdateAsync" => Task.CompletedTask,
            _ => throw new Exception(m.Name)
        });
        var journals = Proxy<ICampaignRepository>((m, a) => m.Name switch {
            "AddJournalEntryAsync" => AddEntry((MatchJournalEntry)a![0]!),
            "GetCampaignIdForMatchAsync" => Task.FromResult<Guid?>(null),
            "SaveChangesAsync" => Task.CompletedTask,
            _ => throw new Exception(m.Name)
        });
        var users = Proxy<IUserRepository>((m, a) => m.Name == "GetByIdAsync" ? Task.FromResult<User?>(null) : throw new Exception(m.Name));
        var mapper = new MapperConfiguration(c => c.AddProfile<MappingEntityToDto>()).CreateMapper();
        Service = new(matches, players, Unused<IGameSessionRepository>(), Unused<IGameSessionPlayerRepository>(), users, games,
            journals, Unused<IBGGService>(),
            // Expansions: no BGG list in these tests (an expansion of another game stays refused); anything else is unexpected.
            Proxy<IGameService>((m, a) => m.Name switch {
                "IsListedExpansionAsync" => Task.FromResult(false),
                // By BGG id: the stand-in "imports" the listed expansion now, before anything of the match is written.
                "ResolveMatchExpansionsAsync" => Resolve((IReadOnlyCollection<Guid>?)a![1], (IReadOnlyCollection<int>?)a[2]),
                _ => throw new Exception($"Unexpected call: {m.Name}") }),
            Unused<INotificationService>(), mapper, AllFriends.Create(), NoBlocks.Create());
    }
    Task AddEntry(MatchJournalEntry entry) { Entries.Add(entry); Match!.JournalEntries.Add(entry); return Task.CompletedTask; }
    Task AddMatch(Match match) { Match = match; Order.Add("add"); return Task.CompletedTask; }
    public List<string> Order = new();
    public Dictionary<int, Game> ListedByBgg = new();
    Task<List<Guid>> Resolve(IReadOnlyCollection<Guid>? ids, IReadOnlyCollection<int>? bggIds) {
        Order.Add("resolve");
        var result = (ids ?? []).ToList();
        foreach (var bggId in bggIds ?? []) {
            if (!ListedByBgg.TryGetValue(bggId, out var game)) throw new ArgumentException("A expansão indicada não é deste jogo.");
            Known.Add(game); result.Add(game.Id);
        }
        return Task.FromResult(result);
    }
    public int Recomputes;
    Task<bool> Recompute() { Recomputes++; return Task.FromResult(true); }
    public List<MatchPlayer> Removing = new();
    Task<int> Save() { Saved++; foreach (var p in Removing) Match!.MatchPlayers.Remove(p); Removing.Clear(); foreach (var (id, ids) in Staged) Stored[id] = ids.ToList(); Staged.Clear(); return Task.FromResult(1); }
    public Dictionary<Guid, List<Guid>> Staged = new(), Stored = new();
    public List<Game> Known = new();
    Task Stage(Guid id, IReadOnlyCollection<Guid> ids) { Staged[id] = ids.ToList(); return Task.CompletedTask; }
    MatchExpansion Row(Guid matchId, Guid expansionId) {
        var row = new MatchExpansion(matchId, expansionId);
        typeof(MatchExpansion).GetProperty("Expansion")!.SetValue(row, Known.Single(g => g.Id == expansionId));
        return row;
    }
    /// <summary>An expansion of the fixture game (or of another game), known to the game repository.</summary>
    public Game Expansion(string name, Game? of = null) { var e = new Game(name, "", null); e.SetBaseGame(of ?? Game); Known.Add(e); return e; }
    /// <summary>A valid solo request (or with a second player and a winner), changed only where the test says.</summary>
    public CreateMatchDto Make(double? rating = 7.5, bool? deferred = null, string? method = null, List<Guid>? expansions = null, Guid? other = null, string? notes = null, List<int>? expansionBggIds = null) => new() {
        ExpansionBggIds = expansionBggIds,
        GameId = Game.Id, GameName = Game.Name, PersonalRating = rating, RatingDeferred = deferred, MatchDate = DateTime.UtcNow.AddMinutes(-1),
        PlayerIds = other.HasValue ? new() { UserId, other.Value } : new() { UserId }, IsSoloGame = !other.HasValue,
        WinnerId = other.HasValue ? UserId : null, DurationMethod = method, ExpansionIds = expansions, Notes = notes
    };
    public CreateMatchDto Request(List<CreateMatchPlayerScoreDto>? scores, Guid? other = null) => new() {
        GameId = Game.Id, GameName = Game.Name, PersonalRating = 7.5, MatchDate = DateTime.UtcNow.AddMinutes(-1),
        PlayerIds = other.HasValue ? new() { UserId, other.Value } : new() { UserId },
        IsSoloGame = true, PlayerScores = scores
    };
}
public class Stub : DispatchProxy {
    public Func<MethodInfo, object?[]?, object?> Handler = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
    public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class {
        var proxy = DispatchProxy.Create<T, Stub>(); ((Stub)(object)proxy).Handler = handler; return proxy;
    }
}


/// <summary>Community rules are covered by Community.Tests: here nobody has blocked anybody.</summary>
public class NoBlocks : System.Reflection.DispatchProxy
{
    public static MeepleBoard.Domain.Interfaces.ICommunityRepository Create() => Create<MeepleBoard.Domain.Interfaces.ICommunityRepository, NoBlocks>();
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => m!.ReturnType == typeof(Task<bool>) ? Task.FromResult(false)
        : m.ReturnType == typeof(Task<IReadOnlyList<Guid>>) ? Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>())
        : throw new InvalidOperationException("Unexpected community call: " + m.Name);
}

/// <summary>Who may play together is covered by Community.Tests: here every pair is an accepted friendship.</summary>
public class AllFriends : System.Reflection.DispatchProxy
{
    public static IFriendshipRepository Create() => Create<IFriendshipRepository, AllFriends>();
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => m!.Name == "ExistsAcceptedAsync" ? Task.FromResult(true)
        : throw new InvalidOperationException("Unexpected friendship call: " + m.Name);
}
