using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Infra.Data.Context;
using Microsoft.EntityFrameworkCore;

// 7.4 personal tags: private labels for the games of one's own collection. Every route reads and writes only the
// signed-in person's tags and entries; no other route (friends, shared collections, rankings, statistics) returns them.
// Not the diary tags of a match. Served by the normal API and the DeviceTests host alike.
public static class PersonalTagEndpoints
{
    public sealed record TagName(string? Name);
    public sealed record EntryTags(List<Guid>? TagIds);
    public sealed record TagView(Guid Id, string Name, List<Guid> GameIds);

    public static void Map(WebApplication app)
    {
        var tags = app.MapGroup("/MeepleBoard/users/me/tags").RequireAuthorization();

        tags.MapGet("", async (HttpContext http, MeepleBoardDbContext db) => Results.Ok(await Read(db, http.User.GetUserId())));

        tags.MapPost("", async (TagName body, HttpContext http, MeepleBoardDbContext db) => {
            var me = http.User.GetUserId();
            if (await db.PersonalTags.CountAsync(t => t.UserId == me) >= PersonalTag.MaxPerPerson)
                return Results.BadRequest(new { message = $"Podes ter até {PersonalTag.MaxPerPerson} etiquetas." });
            PersonalTag tag;
            try { tag = new PersonalTag(me, body.Name ?? ""); } catch (ArgumentException e) { return Results.BadRequest(new { message = e.Message }); }
            if (await Taken(db, me, tag.NormalizedName, null)) return Duplicate();
            db.PersonalTags.Add(tag);
            if (!await Save(db)) return Duplicate();
            return Results.Created($"/MeepleBoard/users/me/tags/{tag.Id}", new TagView(tag.Id, tag.Name, []));
        });

        tags.MapPatch("/{id:guid}", async (Guid id, TagName body, HttpContext http, MeepleBoardDbContext db) => {
            var me = http.User.GetUserId();
            var tag = await db.PersonalTags.FirstOrDefaultAsync(t => t.Id == id && t.UserId == me);
            if (tag == null) return NotFound();
            try { tag.Rename(body.Name); } catch (ArgumentException e) { return Results.BadRequest(new { message = e.Message }); }
            if (await Taken(db, me, tag.NormalizedName, id)) return Duplicate();
            if (!await Save(db)) return Duplicate();
            return Results.Ok((await Read(db, me)).Single(t => t.Id == id));
        });

        tags.MapDelete("/{id:guid}", async (Guid id, HttpContext http, MeepleBoardDbContext db) => {
            var me = http.User.GetUserId();
            // Its links go with it (cascade): the games stay in the collection.
            return await db.PersonalTags.Where(t => t.Id == id && t.UserId == me).ExecuteDeleteAsync() == 0 ? NotFound() : Results.NoContent();
        });

        // The tags of one game of the collection, replaced as a whole (none removes them all).
        app.MapPut("/MeepleBoard/users/me/games/{gameId:guid}/tags", async (Guid gameId, EntryTags body, HttpContext http, MeepleBoardDbContext db) => {
            var me = http.User.GetUserId();
            var entry = await db.UserGameLibraries.Where(l => l.UserId == me && l.GameId == gameId).Select(l => (Guid?)l.Id).FirstOrDefaultAsync();
            if (entry == null) return Results.NotFound(new { message = "Este jogo não está na tua coleção." });
            var wanted = (body.TagIds ?? []).Distinct().ToList();
            if (wanted.Count > PersonalTag.MaxPerGame) return Results.BadRequest(new { message = $"Um jogo pode ter até {PersonalTag.MaxPerGame} etiquetas." });
            if (await db.PersonalTags.CountAsync(t => t.UserId == me && wanted.Contains(t.Id)) != wanted.Count)
                return Results.BadRequest(new { message = "Etiqueta inválida." });
            // Replaced in one transaction, retried as a unit by the connection's execution strategy.
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () => {
                await using var tx = await db.Database.BeginTransactionAsync();
                await db.LibraryEntryTags.Where(x => x.LibraryEntryId == entry.Value).ExecuteDeleteAsync();
                db.LibraryEntryTags.AddRange(wanted.Select(t => new LibraryEntryTag(entry.Value, t)));
                await db.SaveChangesAsync();
                await tx.CommitAsync();
                db.ChangeTracker.Clear();
            });
            return Results.Ok(new EntryTags(wanted));
        }).RequireAuthorization();
    }

    // Each tag with the games of the collection that have it; the app filters the loaded collection with them.
    static async Task<List<TagView>> Read(MeepleBoardDbContext db, Guid me)
    {
        var rows = await db.PersonalTags.AsNoTracking().Where(t => t.UserId == me)
            .Select(t => new { t.Id, t.Name, Games = t.Entries.Where(e => e.LibraryEntry!.UserId == me).Select(e => e.LibraryEntry!.GameId).ToList() })
            .ToListAsync();
        return rows.OrderBy(t => t.Name, StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("pt-PT"), true))
            .Select(t => new TagView(t.Id, t.Name, t.Games)).ToList();
    }

    static Task<bool> Taken(MeepleBoardDbContext db, Guid me, string normalized, Guid? except) =>
        db.PersonalTags.AnyAsync(t => t.UserId == me && t.NormalizedName == normalized && t.Id != except);

    // The unique index settles a simultaneous duplicate.
    static async Task<bool> Save(MeepleBoardDbContext db)
    {
        try { await db.SaveChangesAsync(); return true; } catch (DbUpdateException) { return false; }
    }

    static IResult Duplicate() => Results.Conflict(new { message = "Já tens uma etiqueta com esse nome." });
    static IResult NotFound() => Results.NotFound(new { message = "Etiqueta não encontrada." });
}
