using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Enums;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Infra.Data.Context;
using MeepleBoard.Services.ExternalServices.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

// DeviceTests only: fresh people for one verifier run (tools/DeviceTestApi/disposable.cjs), never the iPhone walkthrough
// accounts. A run declares who exists and how they relate (accepted friendships, pending requests, administrators,
// collection privacy and entries, duration sharing); the people are recorded in disposable-people.json and removed with
// everything they made when the run ends, even when it fails. People left by an interrupted run are swept on the next
// one. Endpoints answer only on the Mac itself; credentials are returned only there.
public static class DisposableFixture {
    const string RecordFile = "disposable-people.json";
    public const string ResourcePrefix = "https://example.org/meepleboard-device-test/disposable/";

    public sealed record PersonSpec(string Role, bool Admin = false, string? Privacy = null, bool? Contributes = null, List<LibrarySpec>? Library = null, bool Unconfirmed = false);
    public sealed record LibrarySpec(string Game, string Status, decimal? Price = null);
    // Keep: people for a manual validation (the iPhone), never swept; removed only by DELETE /fixture.
    public sealed record PeopleRequest(string Label, List<PersonSpec> People, List<List<string>>? Friends = null, List<List<string>>? Pending = null, bool Keep = false);
    public sealed record LegacyMatch(string Game, List<Guid> Players, Guid? Creator, double? Rating, string? Tags);
    public sealed record RankingFixtureEdit(Guid MatchId,string Kind,string Value);
    public sealed record ShareCardPeople(Guid Author, Guid Participant);
    public sealed record MatchRecordsPeople(Guid Author);
    const string CardGamePrefix = ResourcePrefix + "share-card/";
    const string MatchRecordsPrefix = ResourcePrefix + "match-records/";
    public sealed record Recorded(Guid Id, string Label, DateTime CreatedAt, bool Keep = false);

    const int CatalogSearchFirst = 980_000_000, CatalogSearchLast = 980_099_999;
    static async Task<int> RemoveCatalogSearch(MeepleBoardDbContext db) {
        await db.GameSearchTokens.Where(t => t.BggId >= CatalogSearchFirst && t.BggId <= CatalogSearchLast).ExecuteDeleteAsync();
        return await db.GameSearchCatalog.Where(g => g.BggId >= CatalogSearchFirst && g.BggId <= CatalogSearchLast).ExecuteDeleteAsync();
    }

    static string Password() => "aA1!" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));

    public static void Map(WebApplication app, string dataPath) {
        var group = app.MapGroup("/device-test/disposable").AddEndpointFilter(async (context, next) =>
            context.HttpContext.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip) ? await next(context) : Results.NotFound());
        var path = Path.Combine(dataPath, RecordFile);
        var gate = new SemaphoreSlim(1, 1);
        async Task<List<Recorded>> Read() => File.Exists(path) ? JsonSerializer.Deserialize<List<Recorded>>(await File.ReadAllTextAsync(path))! : [];
        async Task Write(List<Recorded> list) => await File.WriteAllTextAsync(path, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));

        group.MapPost("/people", async (PeopleRequest r, UserManager<User> users, MeepleBoardDbContext db) => {
            if (r.People.Count == 0 || r.People.Select(p => p.Role).Distinct().Count() != r.People.Count) return Results.BadRequest(new { message = "Distinct roles required." });
            var stamp = Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();
            var label = new string(r.Label.Where(char.IsLetterOrDigit).Take(12).ToArray()).ToLowerInvariant();
            var made = new Dictionary<string, object>(); var ids = new Dictionary<string, Guid>();
            await gate.WaitAsync();
            try {
                var record = await Read();
                foreach (var p in r.People) {
                    var role = new string(p.Role.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
                    var email = $"desc-{label}-{role}-{stamp}@meepleboard.test"; var password = Password();
                    var user = new User($"Teste-{role}-{stamp}", email, "Local") { EmailConfirmed = !p.Unconfirmed }; // ERR01: an unconfirmed person on request
                    var created = await users.CreateAsync(user, password);
                    if (!created.Succeeded) return Results.Problem(string.Join(",", created.Errors.Select(e => e.Code)));
                    await users.AddToRoleAsync(user, "User");
                    if (p.Admin) await users.AddToRoleAsync(user, "Admin");
                    record.Add(new(user.Id, label, DateTime.UtcNow, r.Keep));
                    ids[p.Role] = user.Id;
                    made[p.Role] = new { id = user.Id, email, password, userName = user.UserName };
                }
                await Write(record);
            } finally { gate.Release(); }
            // Relationships and preferences, written as the app would leave them.
            foreach (var p in r.People) {
                var user = await db.Users.SingleAsync(u => u.Id == ids[p.Role]);
                if (p.Privacy != null) user.SetLibraryPrivacy(Enum.Parse<LibraryPrivacy>(p.Privacy));
                if (p.Contributes != null) user.SetContributesDurationStats(p.Contributes.Value);
                foreach (var l in p.Library ?? []) {
                    var game = await db.Games.SingleAsync(g => g.Name == l.Game);
                    db.UserGameLibraries.Add(new UserGameLibrary(user.Id, game.Id, Enum.Parse<GameLibraryStatus>(l.Status), l.Price));
                }
            }
            void Link(List<string> pair, FriendshipStatus status) {
                var (from, to) = (ids[pair[0]], ids[pair[1]]);
                var (a, b) = from.CompareTo(to) < 0 ? (from, to) : (to, from);
                db.Friendships.Add(new Friendship { Id = Guid.NewGuid(), UserAId = a, UserBId = b, InitiatorId = from, Status = status, CreatedAt = DateTime.UtcNow });
            }
            foreach (var pair in r.Friends ?? []) Link(pair, FriendshipStatus.Accepted);
            foreach (var pair in r.Pending ?? []) Link(pair, FriendshipStatus.Pending);
            await db.SaveChangesAsync();
            return Results.Ok(new { stamp, people = made });
        });

        // A session of these people moved in time (the API only schedules in the future): for the automatic end.
        group.MapPost("/sessions/{id:guid}/schedule", async (Guid id, DateTime scheduledStartDate, DateTime? acceptedAt, DateTime? endDate, MeepleBoardDbContext db) => {
            var recorded = (await Read()).Select(x => x.Id).ToHashSet();
            var session = await db.GameSessions.Include(s => s.Players).SingleOrDefaultAsync(s => s.Id == id);
            if (session == null || !recorded.Contains(session.OrganizerId)) return Results.NotFound();
            Set(session, "ScheduledStartDate", scheduledStartDate.ToUniversalTime());
            if (acceptedAt != null) foreach (var p in session.Players.Where(p => !p.IsOrganizer && p.Status == GameSessionInviteStatus.Accepted)) Set(p, "RespondedAt", acceptedAt.Value.ToUniversalTime());
            // Stage 6.4: an ended session (closed at endDate), e.g. more than 48 h ago for the forgotten-match window.
            if (endDate != null) Set(session, "EndDate", endDate.Value.ToUniversalTime());
            await db.SaveChangesAsync();
            return Results.Ok(new { session.Status, session.AutoCloseAt });
        });

        // NOT01: the notifications that would have reached these push tokens (kind only; never the text).
        group.MapGet("/notifications", (string tokens) => {
            var wanted = tokens.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            return Results.Ok(OfflineNotifications.Sent.Where(x => wanted.Contains(x.Token)).Select(x => new { token = x.Token, type = x.Type }));
        });
        // What SQL holds for these people: blocks, reports, suspension, sessions (refresh tokens counted, never shown).
        // The host has no LastActive middleware: a verifier marks disposable people as active now (online indicator).
        group.MapPost("/active", async (List<Guid> ids, MeepleBoardDbContext db) => {
            var recorded = (await Read()).Select(x => x.Id).ToHashSet();
            if (ids.Any(id => !recorded.Contains(id))) return Results.BadRequest(new { message = "Only disposable people." });
            var now = DateTime.UtcNow;
            await db.Users.Where(u => ids.Contains(u.Id)).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastActiveAt, now));
            return Results.Ok();
        });

        group.MapPost("/state", async (List<Guid> ids, MeepleBoardDbContext db) => {
            var recorded = (await Read()).Select(x => x.Id).ToHashSet();
            if (ids.Any(id => !recorded.Contains(id))) return Results.BadRequest(new { message = "Only disposable people." });
            return Results.Ok(new {
                blocks = await db.UserBlocks.AsNoTracking().Where(b => ids.Contains(b.BlockerId) || ids.Contains(b.BlockedId)).Select(b => new { b.BlockerId, b.BlockedId }).ToListAsync(),
                friendships = await db.Friendships.AsNoTracking().Where(f => ids.Contains(f.UserAId) && ids.Contains(f.UserBId)).Select(f => new { f.UserAId, f.UserBId, Status = f.Status.ToString() }).ToListAsync(),
                userReports = await db.UserReports.AsNoTracking().Where(r => ids.Contains(r.ReporterId) || ids.Contains(r.ReportedUserId))
                    .Select(r => new { r.ReporterId, r.ReportedUserId, r.Reason, hasDetail = r.Detail != null, open = r.ResolvedAt == null, r.Outcome }).ToListAsync(),
                photoReports = await db.PhotoReports.AsNoTracking().Where(r => ids.Contains(r.ReporterId))
                    .Select(r => new { r.ReporterId, r.JournalEntryId, r.Reason, open = r.ResolvedAt == null, r.Outcome }).ToListAsync(),
                users = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.SuspendedAt, u.SuspendedUntil, u.SuspensionReason,
                    u.SuspensionLiftedAt, u.TokensRevokedAt, refreshTokens = db.RefreshTokens.Count(t => t.UserId == u.Id),
                    activeRefreshTokens = db.RefreshTokens.Count(t => t.UserId == u.Id && !t.IsRevoked), hasPushToken = u.ExpoPushToken != null }).ToListAsync(),
            });
        });

        // A suspension's end cannot be waited for: the end moves to a minute ago, as if the period had passed.
        group.MapPost("/expire-suspension/{person:guid}", async (Guid person, MeepleBoardDbContext db) => {
            if ((await Read()).All(x => x.Id != person)) return Results.NotFound();
            var until = DateTime.UtcNow.AddMinutes(-1);
            var changed = await db.Users.Where(u => u.Id == person && u.SuspendedAt != null && u.SuspendedUntil != null)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.SuspendedUntil, until));
            return changed == 1 ? Results.NoContent() : Results.Conflict();
        });

        // Rankings fixtures are restricted to this verifier's ledger label, never the prepared walkthrough people.
        group.MapPost("/rankings-world", async (List<Guid> people, MeepleBoardDbContext db) => {
            var allowed=(await Read()).Where(x=>x.Label=="rankings").Select(x=>x.Id).ToHashSet();
            if(people.Count!=5 || people.Distinct().Count()!=5 || people.Any(x=>!allowed.Contains(x)))return Results.BadRequest();
            var longNames=new[]{"Maria Leonor de Albuquerque e Vasconcelos", "Francisco Miguel de Oliveira e Sá da Costa"};
            for(var index=0;index<longNames.Length;index++){
                var person=await db.Users.SingleAsync(u=>u.Id==people[index+1]);
                person.UserName=longNames[index]+" "+Guid.NewGuid().ToString("N")[..4];person.NormalizedUserName=person.UserName.ToUpperInvariant();
            }
            var marker=ResourcePrefix+"rankings/"+people[0].ToString("D");
            var game=new Game("Mesa dos Rankings "+Guid.NewGuid().ToString("N")[..6],marker,null,true);
            var other=new Game("Outro jogo dos Rankings",marker,null,true);db.Games.AddRange(game,other);
            var ids=new Dictionary<string,Guid>();
            void Add(string key,Guid a,Guid? b,string? mode="COMPETITIVE",string result="Win",int age=3){
                var m=new Match(game.Id,DateTime.UtcNow.AddDays(-age));m.SetCreator(a);m.UpdateMatchDetails("PRIVATE RANKING PLACE","PRIVATE RANKING SUMMARY",60);
                var own=new MatchPlayer(m.Id,a);own.UpdateScore(0);m.MatchPlayers.Add(own);
                var outcomes=new Dictionary<Guid,string>{{a,result}};
                if(b is {} second){var p=new MatchPlayer(m.Id,second);p.UpdateScore(9999);m.MatchPlayers.Add(p);outcomes[second]=mode=="COOPERATIVE"||result=="Draw"?result:result=="Win"?"Loss":result=="Loss"?"Win":"Undefined";}
                if(mode!=null){m.SetExplicitResult(mode,mode=="COMPETITIVE"&&result=="Loss"?"Win":result,false,outcomes);foreach(var p in m.MatchPlayers)p.SetOutcome(outcomes[p.UserId]);}else own.SetWinner(true);
                var journal=new MatchJournalEntry(m.Id,a);journal.Update(7.5,"PRIVATE RANKING NOTE","PRIVATE RANKING TAG");m.JournalEntries.Add(journal);
                db.Matches.Add(m);ids[key]=m.Id;
            }
            Add("win",people[0],people[1]);Add("loss",people[0],people[1],result:"Loss");Add("draw",people[0],people[1],result:"Draw");
            Add("unknown",people[0],people[1],result:"Undefined");Add("solo",people[0],null,"SOLO");Add("coop",people[0],people[1],"COOPERATIVE");
            Add("legacy",people[0],people[1],null);Add("old",people[0],people[1],age:400);
            Add("friendWin",people[2],people[3]);Add("friendLoss",people[2],people[3],result:"Loss");
            await db.SaveChangesAsync();return Results.Ok(new {gameId=game.Id,otherGameId=other.Id,ids});
        });
        group.MapPost("/rankings-edit",async(RankingFixtureEdit r,MeepleBoardDbContext db)=>{
            var allowed=(await Read()).Where(x=>x.Label=="rankings").Select(x=>x.Id).ToHashSet();
            var m=await db.Matches.Include(x=>x.MatchPlayers).SingleOrDefaultAsync(x=>x.Id==r.MatchId);
            if(m==null||m.CreatorId==null||!allowed.Contains(m.CreatorId.Value)||m.MatchPlayers.Any(p=>!allowed.Contains(p.UserId)))return Results.BadRequest();
            var players=m.MatchPlayers.ToList();
            if(r.Kind=="result" || r.Kind=="mode"){
                var mode=r.Kind=="mode"?r.Value:m.GameMode??"COMPETITIVE";var result=r.Kind=="result"?r.Value:m.Result??"Win";
                var outcomes=players.ToDictionary(p=>p.UserId,p=>p.UserId==m.CreatorId?result:mode=="COOPERATIVE"||result=="Draw"?result:result=="Win"?"Loss":"Win");
                m.SetExplicitResult(mode,result,false,outcomes);foreach(var p in players)p.SetOutcome(outcomes[p.UserId]);
            } else if(r.Kind=="date")m.SetMatchDate(m.MatchDate.AddHours(-1));
            else if(r.Kind=="date-exact"){
                if(!DateTime.TryParse(r.Value,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal|System.Globalization.DateTimeStyles.AdjustToUniversal,out var date))return Results.BadRequest();
                m.SetMatchDate(date);
            }
            else if(r.Kind=="game"){if(!Guid.TryParse(r.Value,out var gameId)||!await db.Games.AnyAsync(g=>g.Id==gameId&&g.Description.StartsWith(ResourcePrefix+"rankings/")))return Results.BadRequest();m.SetGameId(gameId);}
            else if(r.Kind=="score")players[0].UpdateScore(players[0].Score==0?1:0);
            else if(r.Kind=="notes"){m.UpdateMatchDetails("PRIVATE CHANGED PLACE","PRIVATE CHANGED SUMMARY",80);var j=await db.MatchJournalEntries.FirstAsync(x=>x.MatchId==m.Id);j.Update(j.PersonalRating,"PRIVATE CHANGED NOTE","PRIVATE CHANGED TAG");}
            else if(r.Kind=="remove"){var p=players.FirstOrDefault(p=>p.UserId!=m.CreatorId);if(p==null)return Results.BadRequest();db.MatchPlayers.Remove(p);}
            else if(r.Kind=="add"){if(!Guid.TryParse(r.Value,out var who)||!allowed.Contains(who)||players.Any(p=>p.UserId==who))return Results.BadRequest();var added=new MatchPlayer(m.Id,who);db.MatchPlayers.Add(added);m.MatchPlayers.Add(added);}
            else return Results.BadRequest();
            await db.SaveChangesAsync();return Results.Ok();
        });
        group.MapPost("/rankings-audit",async(List<Guid> people,MeepleBoardDbContext db)=>{
            var allowed=(await Read()).Where(x=>x.Label=="rankings").Select(x=>x.Id).ToHashSet();if(people.Count==0||people.Any(x=>!allowed.Contains(x)))return Results.BadRequest();
            var ids=await db.Matches.Where(m=>m.CreatorId!=null&&people.Contains(m.CreatorId.Value)).Select(m=>m.Id).ToListAsync();
            // All these reads execute against the isolated SQL Server, including the schema sanity check.
            var sqlTables=await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.tables WHERE name IN ('FriendRankingPreferences','FriendRankingDeclarations','FriendRankingMatchStates','FriendRankingContests')").SingleAsync();
            return Results.Ok(new {sqlTables,preferences=await db.FriendRankingPreferences.Where(x=>people.Contains(x.UserId)).ToListAsync(),
                declarations=await db.FriendRankingDeclarations.Where(x=>people.Contains(x.UserId)).ToListAsync(),states=await db.FriendRankingMatchStates.Where(x=>ids.Contains(x.MatchId)).Select(x=>new{x.MatchId,x.ParticipationRevision,x.ResultRevision}).ToListAsync(),
                contests=await db.FriendRankingContests.Where(x=>ids.Contains(x.MatchId)).ToListAsync(),journals=await db.MatchJournalEntries.Where(x=>ids.Contains(x.MatchId)).Select(x=>new{x.MatchId,x.PersonalRating,x.Notes,x.Tags}).ToListAsync()});
        });

        // Isolated card scenarios: new games and matches, bound to recorded disposable people only.
        group.MapPost("/share-card-scenarios", async (ShareCardPeople r, MeepleBoardDbContext db) => {
            var recorded = (await Read()).Where(p => p.Label == "sharecard").Select(p => p.Id).ToHashSet();
            if (r.Author == r.Participant || !recorded.Contains(r.Author) || !recorded.Contains(r.Participant))
                return Results.BadRequest(new { message = "Only distinct disposable people." });
            var marker = CardGamePrefix + r.Author.ToString("D");
            var stamp = Guid.NewGuid().ToString("N")[..6];
            var game = new Game("Mesa do Cartão " + stamp, marker, null, true);
            var longGame = new Game("A Grande Expedição: Os Guardiões do Reino das Nuvens — Uma Aventura à Mesa " + stamp, marker, null, true);
            db.Games.AddRange(game, longGame);
            var start = DateTime.UtcNow.AddDays(-12);
            var ids = new Dictionary<string, Guid>();
            Match Add(string key, int day, string? mode = "COMPETITIVE", string outcome = "Win", int? score = 94, int? minutes = 70, DurationMethod? method = DurationMethod.Measured, bool longTitle = false) {
                var m = new Match(longTitle ? longGame.Id : game.Id, start.AddDays(day)); m.SetCreator(r.Author);
                m.UpdateMatchDetails("PRIVATE CARD LOCATION", "PRIVATE CARD SUMMARY", minutes); m.SetDuration(minutes, method);
                var outcomes = new Dictionary<Guid, string> { [r.Author] = outcome, [r.Participant] = mode == "COOPERATIVE" || outcome == "Draw" ? outcome : outcome == "Win" ? "Loss" : "Undefined" };
                if (mode != null) m.SetExplicitResult(mode, outcome, false, outcomes);
                var own = new MatchPlayer(m.Id, r.Author); own.UpdateScore(score);
                var other = new MatchPlayer(m.Id, r.Participant); other.UpdateScore(10000);
                if (mode != null) { own.SetOutcome(outcomes[r.Author]); other.SetOutcome(outcomes[r.Participant]); }
                else own.SetWinner(true); // deliberately untrusted legacy result
                m.MatchPlayers.Add(own); m.MatchPlayers.Add(other);
                var diary = new MatchJournalEntry(m.Id, r.Author); diary.Update(7, "PRIVATE CARD NOTE", "PRIVATE CARD TAG");
                m.JournalEntries.Add(diary); db.Matches.Add(m); ids[key] = m.Id; return m;
            }
            Add("earlier", 0); Add("second", 1); Add("normal", 2); Add("later", 3);
            Add("unknown", 4, outcome: "Undefined"); Add("draw", 5, outcome: "Draw");
            Add("cooperative", 6, mode: "COOPERATIVE"); Add("zero", 7, score: 0);
            Add("noDuration", 8, score: null, minutes: null, method: DurationMethod.Unknown);
            Add("estimated", 9, minutes: 35, method: DurationMethod.Estimated);
            Add("longTitle", 10, longTitle: true); Add("legacy", 10, mode: null);
            await db.SaveChangesAsync();
            return Results.Ok(new { ids, gameId = game.Id, longGameId = longGame.Id });
        });

        // Stage 5.1: a new base game with two expansions, and another game with one of its own, for one disposable author.
        group.MapPost("/match-records-games", async (MatchRecordsPeople r, MeepleBoardDbContext db) => {
            if ((await Read()).All(p => p.Id != r.Author)) return Results.BadRequest(new { message = "Only disposable people." });
            var marker = MatchRecordsPrefix + r.Author.ToString("D");
            var stamp = Guid.NewGuid().ToString("N")[..6];
            var game = new Game("Mesa das Expansões " + stamp, marker, null, true);
            var first = new Game("Mesa das Expansões: Primeira " + stamp, marker, null); first.SetBaseGame(game);
            var second = new Game("Mesa das Expansões: Segunda " + stamp, marker, null); second.SetBaseGame(game);
            var other = new Game("Outra Mesa " + stamp, marker, null, true);
            var foreign = new Game("Outra Mesa: Expansão " + stamp, marker, null); foreign.SetBaseGame(other);
            // Stage 6.1: two games with a catalogue playing time (30–45 and 90–150 min) for the collection's duration filter.
            var shortGame = new Game("Mesa Rápida " + stamp, marker, null, true); shortGame.SetBggSheet(30, 45, null, null, null);
            var longGame = new Game("Mesa Longa " + stamp, marker, null, true); longGame.SetBggSheet(90, 150, null, null, null);
            db.Games.AddRange(game, first, second, other, foreign, shortGame, longGame);
            await db.SaveChangesAsync();
            return Results.Ok(new { game = new { id = game.Id, name = game.Name }, first = first.Id, second = second.Id, other = new { id = other.Id, name = other.Name }, foreign = foreign.Id,
                timed = new[] { new { id = shortGame.Id, name = shortGame.Name, minPlayTime = shortGame.MinPlayTime, maxPlayTime = shortGame.MaxPlayTime }, new { id = longGame.Id, name = longGame.Name, minPlayTime = longGame.MinPlayTime, maxPlayTime = longGame.MaxPlayTime } } });
        });

        // Phases 3–4: the games of the newest local BGG sample (.device-tests/bgg-sample-*.xml), imported by the API's own
        // import (GameService.ImportByBggIdAsync) with BGG answered by the sample: nothing is asked to BGG. A game that
        // already exists (Wingspan) is reused as it is; a new one is marked for this author and removed with the run.
        group.MapPost("/bgg-sample-games", async (MatchRecordsPeople r, IServiceProvider services, MeepleBoardDbContext db) => {
            if ((await Read()).All(p => p.Id != r.Author)) return Results.BadRequest(new { message = "Only disposable people." });
            var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.device-tests"));
            var sample = Directory.Exists(dir) ? Directory.GetFiles(dir, "bgg-sample-*.xml").OrderByDescending(f => f).FirstOrDefault() : null;
            if (sample == null) return Results.NotFound(new { message = "No BGG sample in .device-tests." });
            var doc = System.Xml.Linq.XDocument.Load(sample);
            using var http = new HttpClient(new SampleHandler(doc)) { BaseAddress = new Uri("https://bgg-sample.invalid/xmlapi2/") };
            var bgg = new BGGService(http, Microsoft.Extensions.Logging.Abstractions.NullLogger<BGGService>.Instance,
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            using var scope = services.CreateScope();
            var import = ActivatorUtilities.CreateInstance<MeepleBoard.Services.Implementations.GameService>(scope.ServiceProvider, (MeepleBoard.Services.Interfaces.IBGGService)bgg);
            var marker = MatchRecordsPrefix + r.Author.ToString("D");
            var games = new List<object>();
            foreach (var item in doc.Root!.Elements("item")) {
                var bggId = int.Parse(item.Attribute("id")!.Value);
                var existed = await db.Games.AnyAsync(g => g.BGGId == bggId);
                var dto = await import.ImportByBggIdAsync(bggId);
                if (dto == null) continue;
                if (!existed) {
                    var game = await db.Games.SingleAsync(g => g.Id == dto.Id);
                    db.Entry(game).Property(nameof(Game.Description)).CurrentValue = marker;
                }
                games.Add(new { id = dto.Id, bggId, name = dto.Name, created = !existed });
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { sample = Path.GetFileName(sample), games });
        });

        // FILT-TOTAL01: disposable catalogue rows for the search total. Reserved BggIds (980000000+, far above BGG's), a
        // unique name prefix per run, word tokens like the real index; leftovers of an interrupted run are removed first.
        group.MapPost("/catalog-search", async (MatchRecordsPeople r, MeepleBoardDbContext db) => {
            if ((await Read()).All(p => p.Id != r.Author)) return Results.BadRequest(new { message = "Only disposable people." });
            await RemoveCatalogSearch(db);
            var prefix = "zdt" + Guid.NewGuid().ToString("N")[..8];
            for (var i = 0; i < 130; i++) {
                var bgg = CatalogSearchFirst + i;
                var name = $"{prefix} Catálogo Descartável {i}";
                db.GameSearchCatalog.Add(new GameSearchCatalog(bgg, name, $"{prefix} catalogo descartavel {i}", 2000 + i % 25, null,
                    isExpansion: i % 3 == 0, minPlayers: i % 7 == 0 ? null : 1 + i % 3, maxPlayers: i % 7 == 0 ? null : 2 + i % 5,
                    isCooperative: i % 4 == 0, supportsCampaign: false, averageRating: i % 11 == 0 ? null : 5 + i % 40 / 10.0, ratingsCount: i * 7, bggRank: null));
                var words = new[] { prefix, "catalogo", "descartavel", i.ToString() };
                for (short position = 1; position < words.Length; position++) db.GameSearchTokens.Add(new GameSearchToken(bgg, words[position], position));
            }
            await db.SaveChangesAsync();
            return Results.Ok(new { prefix, rows = 130 });
        });
        group.MapDelete("/catalog-search", async (MeepleBoardDbContext db) => Results.Ok(new { removed = await RemoveCatalogSearch(db) }));

        // A match as older versions stored it: rating and tags on the match itself, no diary entries. With or without a
        // known author (CreatorId), between disposable people only.
        group.MapPost("/legacy-match", async (LegacyMatch r, MeepleBoardDbContext db, IGameRepository games) => {
            var recorded = (await Read()).Select(x => x.Id).ToHashSet();
            if (r.Players.Count == 0 || r.Players.Any(p => !recorded.Contains(p)) || (r.Creator is { } c && !r.Players.Contains(c))) return Results.BadRequest(new { message = "Only disposable people." });
            var game = await db.Games.SingleAsync(g => g.Name == r.Game);
            var match = new Match(game.Id, DateTime.UtcNow.AddDays(-400));
            if (r.Creator is { } creator) match.SetCreator(creator);
            match.SetJournalData(r.Rating, null, r.Tags);
            db.Matches.Add(match);
            foreach (var p in r.Players) db.MatchPlayers.Add(new MatchPlayer(match.Id, p));
            await db.SaveChangesAsync();
            await games.RecomputeMeepleBoardRatingAsync(game.Id);
            return Results.Ok(new { id = match.Id });
        });

        // Read-only: every stored diary photo file, whether a diary entry still references it, and whose entry it is
        // (walkthrough accounts, validation people, other DeviceTests people). File names and counts only.
        group.MapGet("/photo-inventory", async (MeepleBoardDbContext db) => {
            var directory = Path.Combine(dataPath, "photos");
            var walkthrough = JsonSerializer.Deserialize<List<TestAccount>>(await File.ReadAllTextAsync(Path.Combine(dataPath, "accounts.json")))!.Select(a => a.Id).ToHashSet();
            var kept = (await Read()).Where(x => x.Keep).Select(x => x.Id).ToHashSet();
            var entries = await db.MatchJournalEntries.AsNoTracking().Where(e => e.PhotoUrlsJson != null).Select(e => new { e.UserId, e.PhotoUrlsJson }).ToListAsync();
            var owners = new Dictionary<string, string>();
            foreach (var e in entries)
                foreach (var url in JsonSerializer.Deserialize<List<string>>(e.PhotoUrlsJson!) ?? [])
                    owners[Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath)] = walkthrough.Contains(e.UserId) ? "roteiro" : kept.Contains(e.UserId) ? "validação" : "outros";
            var files = Directory.Exists(directory) ? Directory.GetFiles(directory).Select(Path.GetFileName).ToList() : [];
            return Results.Ok(files.Select(f => new { file = f, owner = owners.GetValueOrDefault(Path.GetFileNameWithoutExtension(f!)!, "sem referência"),
                modified = File.GetLastWriteTimeUtc(Path.Combine(directory, f!)) }).OrderBy(x => x.modified));
        });

        // Everything these people made, then the accounts. Only ids recorded by /people.
        group.MapDelete("/fixture", async (string people, MeepleBoardDbContext db, UserManager<User> users, IGameRepository games, IPhotoStorageService photos) => {
            var ids = people.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToList();
            await gate.WaitAsync();
            try {
                var record = await Read();
                if (ids.Any(id => record.All(x => x.Id != id))) return Results.BadRequest(new { message = "Only disposable people." });
                var removed = await Remove(db, users, games, photos, ids, record.Any(x => ids.Contains(x.Id) && x.Label != "rankings"));
                await Write(record.Where(x => !removed.Contains(x.Id)).ToList());
                return Results.Ok(new { removed = removed.Count });
            } finally { gate.Release(); }
        });

        // People left by runs that were interrupted (older than the given minutes, so a run in progress is never touched).
        group.MapPost("/sweep", async (int? olderThanMinutes, MeepleBoardDbContext db, UserManager<User> users, IGameRepository games, IPhotoStorageService photos) => {
            await gate.WaitAsync();
            try {
                var record = await Read();
                var limit = DateTime.UtcNow.AddMinutes(-(olderThanMinutes ?? 30));
                var stale = record.Where(x => x.CreatedAt < limit && !x.Keep).Select(x => x.Id).ToList();
                var removed = stale.Count == 0 ? [] : await Remove(db, users, games, photos, stale, record.Any(x => stale.Contains(x.Id) && x.Label != "rankings"));
                await Write(record.Where(x => !removed.Contains(x.Id)).ToList());
                return Results.Ok(new { removed = removed.Count });
            } finally { gate.Release(); }
        });
    }

    static async Task<List<Guid>> Remove(MeepleBoardDbContext db, UserManager<User> users, IGameRepository gamesRepository, IPhotoStorageService photos, List<Guid> everyone, bool removeUnownedResourceFixtures) {
        var matches = await db.Matches.Where(m => m.MatchPlayers.Any(p => everyone.Contains(p.UserId)) || (m.CreatorId != null && everyone.Contains(m.CreatorId.Value))).Select(m => m.Id).ToListAsync();
        // The stored files of the diary photos that go with these matches (otherwise they stay behind as orphans).
        var files = (await db.MatchJournalEntries.AsNoTracking().Where(e => matches.Contains(e.MatchId)).ToListAsync()).SelectMany(e => e.PhotoUrls).ToList();
        var games = await db.Matches.Where(m => matches.Contains(m.Id)).Select(m => m.GameId).Distinct().ToListAsync();
        // C12/D8: legal versions published by these (administrator) people go, with every acceptance of them, so a run never
        // leaves a version that would ask the roteiro accounts to accept it; their own acceptances go with them (cascade).
        var documents = await db.LegalDocuments.Where(d => everyone.Contains(d.PublishedById)).Select(d => d.Id).ToListAsync();
        await db.LegalAcceptances.Where(a => documents.Contains(a.LegalDocumentId) || everyone.Contains(a.UserId)).ExecuteDeleteAsync();
        await db.LegalDocuments.Where(d => documents.Contains(d.Id)).ExecuteDeleteAsync();
        await db.CampaignMatches.Where(c => matches.Contains(c.MatchId)).ExecuteDeleteAsync();
        await db.Matches.Where(m => matches.Contains(m.Id)).ExecuteDeleteAsync();
        await db.GameSessions.Where(s => everyone.Contains(s.OrganizerId) || s.Players.Any(p => everyone.Contains(p.UserId))).ExecuteDeleteAsync();
        await db.Campaigns.Where(c => everyone.Contains(c.CreatorId) || c.Members.Any(m => everyone.Contains(m.UserId))).ExecuteDeleteAsync();
        await db.PhotoReports.Where(r => everyone.Contains(r.ReporterId)).ExecuteDeleteAsync();
        await db.UserReports.Where(r => everyone.Contains(r.ReporterId) || everyone.Contains(r.ReportedUserId)).ExecuteDeleteAsync();
        await db.UserBlocks.Where(b => everyone.Contains(b.BlockerId) || everyone.Contains(b.BlockedId)).ExecuteDeleteAsync();
        await db.ExperienceReports.Where(r => everyone.Contains(r.ReporterId)).ExecuteDeleteAsync();
        await db.GameResourceReports.Where(r => everyone.Contains(r.UserId)).ExecuteDeleteAsync();
        await db.GameResources.Where(r => r.SuggestedById != null && everyone.Contains(r.SuggestedById.Value)).ExecuteDeleteAsync();
        // Rankings create no resource fixtures: their cleanup must not sweep another validation set's URLs.
        if (removeUnownedResourceFixtures) await db.GameResources.Where(r => r.Url.StartsWith(ResourcePrefix)).ExecuteDeleteAsync();
        await db.Friendships.Where(f => everyone.Contains(f.UserAId) || everyone.Contains(f.UserBId)).ExecuteDeleteAsync();
        await db.PersonalTags.Where(t => everyone.Contains(t.UserId)).ExecuteDeleteAsync();
        await db.UserGameLibraries.Where(l => everyone.Contains(l.UserId)).ExecuteDeleteAsync();
        await db.RefreshTokens.Where(t => everyone.Contains(t.UserId)).ExecuteDeleteAsync();
        await db.EmailResendLogs.Where(l => everyone.Contains(l.UserId)).ExecuteDeleteAsync();
        foreach (var game in games) await gamesRepository.RecomputeMeepleBoardRatingAsync(game);
        var cardMarkers = everyone.SelectMany(id => new[]{CardGamePrefix + id.ToString("D"),ResourcePrefix + "rankings/" + id.ToString("D"),MatchRecordsPrefix + id.ToString("D")}).ToArray();
        // Never remove an existing catalogue game or one still referenced by anyone. Expansions first: they point to their base game.
        await db.Games.Where(g => cardMarkers.Contains(g.Description) && g.BaseGameId != null && !g.Matches.Any() && !g.UserGameLibraries.Any()).ExecuteDeleteAsync();
        await db.Games.Where(g => cardMarkers.Contains(g.Description) && !g.Matches.Any() && !g.UserGameLibraries.Any()).ExecuteDeleteAsync();
        foreach (var file in files) { try { await photos.DeleteAsync(file); } catch { /* already gone */ } }
        var removed = new List<Guid>();
        foreach (var id in everyone) {
            var user = await users.FindByIdAsync(id.ToString());
            if (user == null || (await users.DeleteAsync(user)).Succeeded) removed.Add(id);
        }
        return removed;
    }

    static void Set(object target, string property, object? value) =>
        target.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
}

/// <summary>Answers /thing like BGG, from a saved sample: only the items asked for.</summary>
sealed class SampleHandler(System.Xml.Linq.XDocument sample) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var ids = (query["id"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var items = sample.Root!.Elements("item").Where(i => ids.Contains(i.Attribute("id")?.Value ?? ""));
        var xml = new System.Xml.Linq.XElement("items", items).ToString();
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(xml) });
    }
}
