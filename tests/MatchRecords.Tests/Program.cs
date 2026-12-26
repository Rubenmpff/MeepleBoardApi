// Match records (stage 5.1): expansions used in a match, «por indicar» duration and «Avaliar depois»; the idempotent
// registration key. Domain rules and the request fingerprint; no database (the unique index is checked in DeviceTests).
using MeepleBoard.Domain.Entities;
using static MeepleBoard.Domain.Enums.DurationMethod;

var passed = 0;
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
void Check(string name, Action action) { action(); passed++; Console.WriteLine("PASS " + name); }
void Throws<T>(Action action, string message) where T : Exception { try { action(); } catch (T) { return; } throw new Exception(message); }

var catan = new Game("Catan", "base", null);
var seafarers = new Game("Catan: Navegadores", "expansão", null); seafarers.SetBaseGame(catan);
var cities = new Game("Catan: Cidades e Cavaleiros", "expansão", null); cities.SetBaseGame(catan);
var wingspan = new Game("Wingspan", "base", null);
var europe = new Game("Wingspan: Europa", "expansão", null); europe.SetBaseGame(wingspan);

Check("an expansion belongs to its base game, by id or by the base game's BGG id; never to another game nor to itself", () => {
    Assert(seafarers.IsExpansionOf(catan) && !europe.IsExpansionOf(catan) && !catan.IsExpansionOf(catan), "by id");
    catan.SetBggId(13);
    var imported = new Game("Catan: Mercadores e Bárbaros", "expansão", null); imported.SetBaseGameBggId(13);
    Assert(imported.IsExpansionOf(catan) && !imported.IsExpansionOf(wingspan), "by BGG id of the base game");
});

Check("a match keeps only expansions of its game, each once; unknown games and repeats are refused", () => {
    var ids = MatchExpansion.Validate(catan, new[] { seafarers.Id, cities.Id }, new[] { seafarers, cities });
    Assert(ids.Count == 2 && ids.Contains(seafarers.Id) && ids.Contains(cities.Id), "two expansions kept");
    Assert(MatchExpansion.Validate(catan, Array.Empty<Guid>(), Array.Empty<Game>()).Count == 0, "none indicated is valid (older matches)");
    Throws<ArgumentException>(() => MatchExpansion.Validate(catan, new[] { europe.Id }, new[] { europe }), "another game's expansion");
    Throws<ArgumentException>(() => MatchExpansion.Validate(catan, new[] { catan.Id }, new[] { catan }), "the base game itself");
    Throws<ArgumentException>(() => MatchExpansion.Validate(catan, new[] { seafarers.Id, seafarers.Id }, new[] { seafarers }), "repeated");
    Throws<ArgumentException>(() => MatchExpansion.Validate(catan, new[] { Guid.NewGuid() }, Array.Empty<Game>()), "unknown game");
    Throws<ArgumentException>(() => MatchExpansion.Validate(catan, Enumerable.Range(0, MatchExpansion.MaxPerMatch + 1).Select(_ => Guid.NewGuid()).ToList(), Array.Empty<Game>()), "too many");
    Throws<ArgumentException>(() => new MatchExpansion(Guid.Empty, seafarers.Id), "empty match id");
});

Check("«por indicar» has no minutes, is distinct from «Não sei» and from older matches without a method, and can be filled in later", () => {
    var m = new Match(catan.Id, DateTime.UtcNow.AddHours(-1));
    Assert(m.DurationMethod == null && m.DurationInMinutes == null, "a new match starts like an older one: nothing stated");
    m.SetDuration(null, Pending); Assert(m.DurationMethod == Pending && m.DurationInMinutes == null, "pending kept");
    Assert(Pending != Unknown && (int)Pending == 4 && (int)Unknown == 3, "stored values of existing methods unchanged");
    Throws<ArgumentException>(() => m.SetDuration(40, Pending), "pending with minutes");
    m.SetDuration(55, Measured); Assert(m.DurationMethod == Measured && m.DurationInMinutes == 55, "filled in later");
    m.SetDuration(null, Unknown); Assert(m.DurationMethod == Unknown, "or «Não sei»");
});

Check("«Avaliar depois»: the entry waits without a rating; the rating is then saved once and the deferral ends", () => {
    var entry = new MatchJournalEntry(Guid.NewGuid(), Guid.NewGuid());
    entry.Update(null, "Boa partida", null); entry.DeferRating();
    Assert(entry.RatingDeferred && entry.PersonalRating == null && entry.Notes == "Boa partida", "deferred with notes");
    entry.Update(0, "Boa partida", null);
    Assert(entry.PersonalRating == 0 && !entry.RatingDeferred, "zero is a rating and ends the deferral");
    Throws<InvalidOperationException>(() => entry.Update(8, null, null), "the rating cannot change once saved");
    Throws<InvalidOperationException>(() => entry.DeferRating(), "a rated match cannot be deferred");
    var older = new MatchJournalEntry(Guid.NewGuid(), Guid.NewGuid());
    Assert(!older.RatingDeferred, "entries made before this change are not deferred");
});

Check("a request key: one per draft; the fingerprint ignores the key and changes with any field", () => {
    MeepleBoard.Services.Mapping.Dtos.CreateMatchDto Req(Guid? key, int minutes) => new() { ClientRequestId = key, GameId = catan.Id, GameName = "Catan",
        MatchDate = new DateTime(2026, 12, 6, 20, 0, 0, DateTimeKind.Utc), PlayerIds = new() { Guid.Parse("11111111-1111-1111-1111-111111111111") }, DurationInMinutes = minutes };
    var of = MeepleBoard.Services.Implementations.MatchRequestFingerprint.Of;
    var first = of(Req(Guid.NewGuid(), 40));
    Assert(first.Length == 64 && first == of(Req(Guid.NewGuid(), 40)) && first == of(Req(null, 40)), "same request, same fingerprint, whatever the key");
    Assert(first != of(Req(Guid.NewGuid(), 41)), "other data, other fingerprint");
    var m = new Match(catan.Id, DateTime.UtcNow.AddHours(-1));
    Assert(m.ClientRequestId == null && m.ClientRequestFingerprint == null, "matches without a key (older clients) stay as before");
    Throws<ArgumentException>(() => m.SetClientRequest(Guid.Empty, first), "empty key");
    Throws<ArgumentException>(() => m.SetClientRequest(Guid.NewGuid(), "short"), "invalid fingerprint");
    var key = Guid.NewGuid(); m.SetClientRequest(key, first);
    Assert(m.ClientRequestId == key && m.ClientRequestFingerprint == first, "stored");
    Throws<InvalidOperationException>(() => m.SetClientRequest(Guid.NewGuid(), first), "a match keeps its key");
    Assert(new MeepleBoard.Services.Implementations.MatchRequestConflictException(Guid.NewGuid()) is InvalidOperationException, "a reused key is a conflict (409)");
});

Console.WriteLine($"{passed} checks passed");
