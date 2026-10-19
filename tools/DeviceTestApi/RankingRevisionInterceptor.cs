using MeepleBoard.Domain.Entities;
using MeepleBoard.Infra.Data.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

// Registered only by DeviceTestApi. All tracked match write paths share this atomic invalidation.
public sealed class RankingRevisionInterceptor : SaveChangesInterceptor
{
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (data.Context is not MeepleBoardDbContext db) return result;
        db.ChangeTracker.DetectChanges();
        var participation = new HashSet<Guid>(); var outcomes = new HashSet<Guid>();
        foreach (var e in db.ChangeTracker.Entries<Match>().ToList())
        {
            if (e.State != EntityState.Modified) continue;
            var stored = await e.GetDatabaseValuesAsync(ct);
            bool Changed(params string[] names) => stored != null && names.Any(n => !Equals(stored[n], e.Property(n).CurrentValue));
            if (Changed(nameof(Match.GameId), nameof(Match.MatchDate))) participation.Add(e.Entity.Id);
            if (Changed(nameof(Match.GameMode), nameof(Match.Result), nameof(Match.SharedVictoryAllowed))) outcomes.Add(e.Entity.Id);
        }
        foreach (var e in db.ChangeTracker.Entries<MatchPlayer>().ToList())
        {
            if(e.State is EntityState.Added or EntityState.Deleted) outcomes.Add(e.Entity.MatchId);
            else if(e.State==EntityState.Modified)
            {
                var stored=await e.GetDatabaseValuesAsync(ct);
                if(stored!=null && new[]{nameof(MatchPlayer.UserId),nameof(MatchPlayer.Outcome)}.Any(n=>!Equals(stored[n],e.Property(n).CurrentValue))) outcomes.Add(e.Entity.MatchId);
            }
        }
        outcomes.UnionWith(participation);
        // Only already-reviewed matches have state rows; no confirmation is ever backfilled.
        if (outcomes.Count > 0)
        {
            var states = await db.FriendRankingMatchStates.Where(s => outcomes.Contains(s.MatchId)).ToListAsync(ct);
            foreach (var state in states) { if (db.Entry(state).State == EntityState.Deleted) continue; state.ResultRevision++; if (participation.Contains(state.MatchId)) state.ParticipationRevision++; }
            foreach (var player in db.ChangeTracker.Entries<MatchPlayer>().Where(e=>e.State is EntityState.Added or EntityState.Deleted).Select(e=>e.Entity).ToList())
            {
                var declaration = await db.FriendRankingDeclarations.FindAsync(new object[]{player.MatchId,player.UserId},ct);
                if(declaration!=null){declaration.ParticipationRevision=null;declaration.ResultRevision=null;}
            }
        }
        var deleted = db.ChangeTracker.Entries<User>().Where(e => e.State == EntityState.Deleted ||
            e.State == EntityState.Modified && e.Entity.DeletedAt != null && e.Property(nameof(User.DeletedAt)).OriginalValue == null).Select(e=>e.Entity.Id).ToList();
        if (deleted.Count > 0)
        {
            db.FriendRankingDeclarations.RemoveRange(await db.FriendRankingDeclarations.Where(x=>deleted.Contains(x.UserId)).ToListAsync(ct));
            db.FriendRankingPreferences.RemoveRange(await db.FriendRankingPreferences.Where(x=>deleted.Contains(x.UserId)).ToListAsync(ct));
            foreach (var contest in await db.FriendRankingContests.Where(x=>x.ActorId!=null && deleted.Contains(x.ActorId.Value)).ToListAsync(ct))
            { contest.ActorId=null; contest.Detail=null; } // Keep only the unresolved integrity state, never an erased identity.
        }
        return result;
    }
}

// Existing match controllers also report the new revision conflicts as 409 in this host only.
public sealed class RankingConcurrencyFilter : Microsoft.AspNetCore.Mvc.Filters.IExceptionFilter
{
    public void OnException(Microsoft.AspNetCore.Mvc.Filters.ExceptionContext context)
    {
        if(context.Exception is not DbUpdateConcurrencyException)return;
        context.Result=new Microsoft.AspNetCore.Mvc.ConflictObjectResult(new {message="A partida mudou. Revê os dados antes de guardar."});
        context.ExceptionHandled=true;
    }
}
