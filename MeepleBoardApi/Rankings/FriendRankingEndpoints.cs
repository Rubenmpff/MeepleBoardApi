using System.Data;
using System.Security.Claims;
using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Infra.Data.Context;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;

// Player rankings (RK01), served by the normal API and the DeviceTests host alike. It never changes journals or publications.
public static partial class FriendRankingEndpoints
{
    public sealed record Preference(string Visibility, string? ConsentVersion = null);
    public sealed record Confirmation(Guid MatchId, long ParticipationRevision, long ResultRevision, bool ConfirmParticipation, bool ConfirmResult);
    public sealed record Batch(List<Confirmation> Items);
    public sealed record Removal(Guid MatchId, bool Participation, bool Result);
    public sealed record RemoveBatch(List<Removal> Items);
    public sealed record ContestRequest(long ResultRevision, string Reason, string? Detail);
    public sealed record Correction(long ParticipationRevision,long ResultRevision,string Mode,string Result,List<Guid> ResultPlayerIds,bool SharedVictoryAllowed);
    public sealed record Resolution(long ResultRevision, string Action);
    sealed class Fault(int status, string message, object? affected = null) : Exception(message) { public int Status = status; public object? Affected = affected; }
    sealed record Person(Guid UserId, string Name);
    sealed record Totals(Guid UserId, int Matches, int Results, int Wins);
    public sealed record RankingRow(Guid UserId, string Name, int Matches, int Results, int Wins, int? Position, bool IsMe);

    // Revision invalidation on every match write, 409 for revision conflicts in the match controllers, and the
    // per-person limit on worldwide reads. Needs UseRateLimiter after authentication.
    public static IServiceCollection AddFriendRankings(this IServiceCollection services)
    {
        services.AddScoped<RankingRevisionInterceptor>();
        services.AddDbContext<MeepleBoardDbContext>((sp, options) => options.AddInterceptors(sp.GetRequiredService<RankingRevisionInterceptor>()));
        services.Configure<MvcOptions>(o => o.Filters.Add<RankingConcurrencyFilter>());
        services.AddRateLimiter(o => {
            o.RejectionStatusCode = 429;
            o.AddPolicy("world-ranking-read", context => {
                var actor = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
                return context.Request.Query["scope"] == "world"
                    ? RateLimitPartition.GetFixedWindowLimiter("world:" + actor, _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true })
                    : RateLimitPartition.GetNoLimiter("friends:" + actor);
            });
        });
        return services;
    }

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/MeepleBoard/friend-rankings").RequireAuthorization();
        group.AddEndpointFilter(async (context, next) => {
            try {
                var db = context.HttpContext.RequestServices.GetRequiredService<MeepleBoardDbContext>();
                var id = context.HttpContext.User.GetUserId(); var now = DateTime.UtcNow;
                if (!await db.Users.AnyAsync(u=>u.Id==id && u.DeletedAt==null && (u.SuspendedAt==null || u.SuspendedUntil!=null && u.SuspendedUntil<=now))) return Results.Forbid();
                return await next(context);
            } catch(Fault e) { return Results.Json(new {message=e.Message, affected=e.Affected},statusCode:e.Status); }
              catch(ArgumentException e) { return Results.BadRequest(new {message=e.Message}); }
              catch(DbUpdateConcurrencyException) { return Results.Conflict(new {message="A partida mudou. Revê os dados antes de confirmar."}); }
              catch(DbUpdateException) { return Results.Conflict(new {message="Os dados mudaram. Atualiza e tenta novamente."}); }
        });
        group.MapGet("/availability",()=>Results.Ok(new {available=true}));
        group.MapGet("/preferences",async (ClaimsPrincipal user,MeepleBoardDbContext db)=> Results.Ok(new {visibility=await db.FriendRankingPreferences.Where(x=>x.UserId==user.GetUserId()).Select(x=>x.Visibility).SingleOrDefaultAsync() ?? "Off"}));
        group.MapPut("/preferences",async (Preference body,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            if (body.Visibility is not ("Off" or "Private" or "Friends" or "Public")) throw new Fault(400,"Escolhe uma visibilidade válida.");
            if(body.Visibility=="Public" && body.ConsentVersion!="public-v1") throw new Fault(400,"Revê o alcance público antes de guardar.");
            var id=user.GetUserId(); var pref=await db.FriendRankingPreferences.FindAsync(id);
            if(pref==null){pref=new(){UserId=id};db.FriendRankingPreferences.Add(pref);} pref.Visibility=body.Visibility;pref.UpdatedAt=DateTime.UtcNow;
            if(body.Visibility=="Public"){pref.PublicConsentAt=pref.UpdatedAt;pref.PublicConsentVersion=body.ConsentVersion;}
            await db.SaveChangesAsync();return Results.Ok(new {visibility=pref.Visibility});
        }));
        group.MapGet("/games/{gameId:guid}",async (Guid gameId,string? metric,string? period,string? timeZone,int? offset,int? limit,string? scope,string? cursor,ClaimsPrincipal user,MeepleBoardDbContext db)=>
            await Write(db,user.GetUserId(),()=>ReadRanking(db,user.GetUserId(),gameId,metric??"matches",period??"year",timeZone??"UTC",offset??0,limit??30,scope??"friends",cursor))).RequireRateLimiting("world-ranking-read");
        group.MapGet("/history",async(Guid? gameId,string? period,string? timeZone,int? offset,int? limit,bool? includeConfirmed,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            var id=user.GetUserId(); var skip=offset??0;var take=limit??20;ValidatePage(skip,take);
            var (start,end)=Bounds(period??"all",timeZone??"UTC",DateTime.UtcNow);
            var query=db.Matches.Where(m=>m.MatchPlayers.Any(p=>p.UserId==id) && (gameId==null || m.GameId==gameId) && m.MatchDate<end && (start==null || m.MatchDate>=start));
            if(includeConfirmed!=true) query=query.Where(m=>!db.FriendRankingDeclarations.Any(d=>d.MatchId==m.Id && d.UserId==id &&
                db.FriendRankingMatchStates.Any(s=>s.MatchId==m.Id && s.ParticipationRevision==d.ParticipationRevision &&
                    (m.Result==null || m.Result=="Undefined" || d.ResultRevision==s.ResultRevision))));
            var total=await query.CountAsync();var matches=await query.Include(m=>m.Game).Include(m=>m.MatchPlayers).ThenInclude(p=>p.User)
                .OrderByDescending(m=>m.MatchDate).ThenBy(m=>m.Id).Skip(skip).Take(take).ToListAsync();
            var items=new List<object>();foreach(var match in matches)items.Add(await Review(db,match,id));
            await db.SaveChangesAsync();return Results.Ok(new {items,total,offset=skip,limit=take});
        }));
        group.MapGet("/matches/{id:guid}",async(Guid id,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            var match=await OwnMatch(db,id,user.GetUserId());var review=await Review(db,match,user.GetUserId());await db.SaveChangesAsync();return Results.Ok(review);
        }));
        group.MapPost("/confirmations",async(Batch body,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            if(body.Items==null || body.Items.Count is <1 or >50 || body.Items.Select(x=>x.MatchId).Distinct().Count()!=body.Items.Count) throw new Fault(400,"Escolhe entre 1 e 50 partidas diferentes.");
            var id=user.GetUserId();var work=new List<(Confirmation Item,FriendRankingMatchState State)>();var changed=new List<Guid>();
            foreach(var item in body.Items.OrderBy(x=>x.MatchId)){
                if(!item.ConfirmParticipation && !item.ConfirmResult) throw new Fault(400,"Escolhe o que queres confirmar.");
                var match=await OwnMatch(db,item.MatchId,id);var state=await State(db,item.MatchId);
                if(state.ParticipationRevision!=item.ParticipationRevision || state.ResultRevision!=item.ResultRevision){changed.Add(item.MatchId);continue;}
                var declaration=await db.FriendRankingDeclarations.FindAsync(item.MatchId,id);
                if(item.ConfirmResult){
                    if(!item.ConfirmParticipation && declaration?.ParticipationRevision!=state.ParticipationRevision)throw new Fault(400,"Confirma primeiro que jogaste esta partida.");
                    if(!Known(match,id))throw new Fault(400,"Esta partida não tem um resultado explícito para confirmar.");
                    if(await db.FriendRankingContests.AnyAsync(c=>c.MatchId==item.MatchId && c.Status=="Open"))throw new Fault(409,"O resultado está por resolver.",new[]{item.MatchId});
                }
                work.Add((item,state));
            }
            if(changed.Count>0)throw new Fault(409,"Algumas partidas mudaram. Nenhuma confirmação foi guardada.",changed);
            foreach(var (item,state) in work){
                var d=await db.FriendRankingDeclarations.FindAsync(item.MatchId,id);
                if(d==null){d=new(){MatchId=item.MatchId,UserId=id};db.FriendRankingDeclarations.Add(d);}
                if(item.ConfirmParticipation)d.ParticipationRevision=state.ParticipationRevision;
                if(item.ConfirmResult)d.ResultRevision=state.ResultRevision;
                d.UpdatedAt=DateTime.UtcNow;
            }
            await db.SaveChangesAsync();return Results.Ok(new {confirmed=work.Count});
        }));
        group.MapPost("/declarations/remove",async(RemoveBatch body,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            if(body.Items==null || body.Items.Count is <1 or >50)throw new Fault(400,"Escolhe entre 1 e 50 partidas.");
            foreach(var item in body.Items.OrderBy(x=>x.MatchId)){
                await OwnMatch(db,item.MatchId,user.GetUserId());var d=await db.FriendRankingDeclarations.FindAsync(item.MatchId,user.GetUserId());if(d==null)continue;
                if(item.Participation){d.ParticipationRevision=null;d.ResultRevision=null;}
                else if(item.Result)d.ResultRevision=null;
                d.UpdatedAt=DateTime.UtcNow;
            }await db.SaveChangesAsync();return Results.Ok(new {removed=body.Items.Count});
        }));
        group.MapPost("/matches/{id:guid}/correction",async(Guid id,Correction body,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            var m=await OwnMatch(db,id,user.GetUserId());
            if(m.CreatorId!=user.GetUserId())throw new Fault(403,"Só quem registou a partida pode corrigir o resultado.");
            var state=await State(db,id);
            if(state.ParticipationRevision!=body.ParticipationRevision || state.ResultRevision!=body.ResultRevision)throw new Fault(409,"A partida mudou. Revê a correção.");
            var outcomes=MatchOutcomeRules.Resolve(body.Mode,body.Result,m.MatchPlayers.Select(p=>p.UserId),body.ResultPlayerIds,body.SharedVictoryAllowed,m.GameSessionId.HasValue);
            m.SetExplicitResult(body.Mode,body.Result,body.SharedVictoryAllowed,outcomes);
            foreach(var p in m.MatchPlayers)p.SetOutcome(outcomes[p.UserId]);
            await db.SaveChangesAsync();return Results.Ok(new {state.ResultRevision});
        }));
        group.MapPost("/matches/{id:guid}/contests",async(Guid id,ContestRequest body,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            var actor=user.GetUserId();await OwnMatch(db,id,actor);var state=await State(db,id);
            if(body.ResultRevision!=state.ResultRevision)throw new Fault(409,"A partida mudou. Revê o resultado.");
            if(body.Reason is not ("Result" or "Mode" or "Players") || body.Detail?.Length>300)throw new Fault(400,"Indica um motivo válido, com até 300 caracteres.");
            var open=await db.FriendRankingContests.Where(c=>c.MatchId==id && c.Status=="Open").ToListAsync();
            if(open.Any(c=>c.ActorId==actor))throw new Fault(409,"Já tens uma contestação aberta nesta partida.");
            if(open.Count==0)state.ResultRevision++; // A fresh explicit declaration is required after closure.
            var contest=new FriendRankingContest{MatchId=id,ActorId=actor,OpenedRevision=state.ResultRevision,Reason=body.Reason,Detail=body.Detail?.Trim()};
            db.FriendRankingContests.Add(contest);await db.SaveChangesAsync();return Results.Ok(new {contest.Id,resultRevision=state.ResultRevision});
        }));
        group.MapPost("/contests/{id:guid}/close",async(Guid id,Resolution body,ClaimsPrincipal user,MeepleBoardDbContext db)=>await Write(db,user.GetUserId(),async()=>{
            var contest=await db.FriendRankingContests.SingleOrDefaultAsync(c=>c.Id==id)??throw new Fault(404,"Contestação indisponível.");
            if(contest.ActorId!=user.GetUserId())throw new Fault(403,"Só podes resolver ou retirar a tua própria contestação.");
            await OwnMatch(db,contest.MatchId,user.GetUserId());var state=await State(db,contest.MatchId);
            if(state.ResultRevision!=body.ResultRevision)throw new Fault(409,"A partida mudou. Revê a correção.");
            if(body.Action is not ("Resolve" or "Withdraw"))throw new Fault(400,"Escolhe resolver ou retirar.");
            if(contest.Status!="Open")return Results.Ok(new {contest.Status});
            if(body.Action=="Resolve" && state.ResultRevision<=contest.OpenedRevision)throw new Fault(409,"Ainda não existe uma correção do resultado para resolver.");
            contest.Status=body.Action=="Resolve"?"Resolved":"Withdrawn";contest.ClosedAt=DateTime.UtcNow;contest.ClosedRevision=state.ResultRevision;
            await db.SaveChangesAsync();return Results.Ok(new {contest.Status});
        }));
    }

    static async Task<IResult> Write(MeepleBoardDbContext db,Guid actor,Func<Task<IResult>> operation)=>await db.Database.CreateExecutionStrategy().ExecuteAsync(async()=>{
        db.ChangeTracker.Clear(); // Execution-strategy retries must never reuse entities from a rolled-back attempt.
        await using var transaction=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try{
            var now=DateTime.UtcNow;
            if(!await db.Users.FromSqlInterpolated($"SELECT * FROM [AspNetUsers] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {actor}")
                .AsNoTracking().AnyAsync(u=>u.DeletedAt==null && (u.SuspendedAt==null || u.SuspendedUntil!=null && u.SuspendedUntil<=now)))
                throw new Fault(403,"Conta indisponível.");
            var result=await operation();await transaction.CommitAsync();return result;}
        catch{await transaction.RollbackAsync();db.ChangeTracker.Clear();throw;}
    });
    static async Task<Match> OwnMatch(MeepleBoardDbContext db,Guid id,Guid actor)
    {
        var match=await db.Matches.FromSqlInterpolated($"SELECT * FROM [Matches] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}").Include(m=>m.Game).Include(m=>m.MatchPlayers).ThenInclude(p=>p.User).SingleOrDefaultAsync(m=>m.Id==id)??throw new Fault(404,"Partida indisponível.");
        if(!match.MatchPlayers.Any(p=>p.UserId==actor))throw new Fault(403,"Só participantes podem aceder a estes dados.");return match;
    }
    static async Task<FriendRankingMatchState> State(MeepleBoardDbContext db,Guid id)
    {
        var state=db.FriendRankingMatchStates.Local.FirstOrDefault(s=>s.MatchId==id)??await db.FriendRankingMatchStates.FromSqlInterpolated($"SELECT * FROM [FriendRankingMatchStates] WITH (UPDLOCK, HOLDLOCK) WHERE [MatchId] = {id}").SingleOrDefaultAsync();if(state!=null)return state;
        state=new(){MatchId=id};db.FriendRankingMatchStates.Add(state);await db.SaveChangesAsync();return state;
    }
    static bool Known(Match m,Guid actor)=>m.GameMode is "COMPETITIVE" or "SOLO" or "COOPERATIVE" && m.Result is "Win" or "Loss" or "Draw" && m.MatchPlayers.Single(p=>p.UserId==actor).Outcome is "Win" or "Loss" or "Draw";
    static async Task<object> Review(MeepleBoardDbContext db,Match match,Guid actor)
    {
        var state=await State(db,match.Id);var d=await db.FriendRankingDeclarations.FindAsync(match.Id,actor);
        var contests=await db.FriendRankingContests.AsNoTracking().Where(c=>c.MatchId==match.Id && c.Status=="Open").Select(c=>new {c.Id,c.Reason,c.Detail,c.OpenedRevision,isMine=c.ActorId==actor,canResolve=c.ActorId==actor && c.OpenedRevision<state.ResultRevision}).ToListAsync();
        return new {matchId=match.Id,match.GameId,gameName=match.Game!.Name,matchDate=DateTime.SpecifyKind(match.MatchDate,DateTimeKind.Utc),match.GameMode,ownOutcome=Known(match,actor)?match.MatchPlayers.Single(p=>p.UserId==actor).Outcome:"Undefined",
            canCorrect=match.CreatorId==actor,result=match.Result??"Undefined",sharedVictoryAllowed=match.SharedVictoryAllowed==true,
            players=match.MatchPlayers.OrderBy(p=>p.Id).Select(p=>new {p.UserId,p.Outcome,name=p.User?.DeletedAt!=null?"Conta eliminada":p.User?.UserName??"Jogador"}),
            state.ParticipationRevision,state.ResultRevision,participationConfirmed=d?.ParticipationRevision==state.ParticipationRevision,
            resultConfirmed=d?.ParticipationRevision==state.ParticipationRevision && d?.ResultRevision==state.ResultRevision && contests.Count==0,
            contested=contests.Count>0,contests};
    }
    static void ValidatePage(int offset,int limit){if(offset<0 || limit is <1 or >50)throw new Fault(400,"Paginação inválida.");}
    static (DateTime? Start,DateTime End) Bounds(string period,string zone,DateTime now)
    {
        TimeZoneInfo tz;try{tz=TimeZoneInfo.FindSystemTimeZoneById(zone);}catch{throw new Fault(400,"Fuso horário inválido.");}
        return period switch {"all"=>(null,now),"30days"=>(now.AddHours(-720),now),"year"=>(TimeZoneInfo.ConvertTimeToUtc(new DateTime(TimeZoneInfo.ConvertTimeFromUtc(now,tz).Year,1,1,0,0,0,DateTimeKind.Unspecified),tz),now),_=>throw new Fault(400,"Período inválido.")};
    }
    static async Task<IResult> Ranking(MeepleBoardDbContext db,Guid actor,Guid game,string metric,string period,string zone,int offset,int limit)
    {
        ValidatePage(offset,limit);if(metric is not ("matches" or "wins"))throw new Fault(400,"Medida inválida.");
        var now=DateTime.UtcNow;var (start,end)=Bounds(period,zone,now);
        var visibility=await db.FriendRankingPreferences.Where(p=>p.UserId==actor).Select(p=>p.Visibility).SingleOrDefaultAsync()??"Off";
        if(visibility=="Off")return Results.Ok(new {visibility,items=Array.Empty<RankingRow>(),myRow=(RankingRow?)null,total=0,empty=true,start,endExclusive=end,asOf=now});
        // From the actor's friendships (index seeks), never a pass over every account.
        var candidates=await db.Friendships.AsNoTracking().Where(f=>f.Status==FriendshipStatus.Accepted && (f.UserAId==actor || f.UserBId==actor))
            .Select(f=>f.UserAId==actor?f.UserBId:f.UserAId).ToListAsync();
        candidates.Add(actor);
        var people=await db.Users.AsNoTracking().Where(u=>candidates.Contains(u.Id) && u.DeletedAt==null && (u.SuspendedAt==null || u.SuspendedUntil!=null && u.SuspendedUntil<=now) &&
            (u.Id==actor || db.FriendRankingPreferences.Any(p=>p.UserId==u.Id && (p.Visibility=="Friends" || p.Visibility=="Public" && p.PublicConsentAt!=null && p.PublicConsentVersion=="public-v1")) &&
            !db.UserBlocks.Any(b=>b.BlockerId==actor && b.BlockedId==u.Id || b.BlockerId==u.Id && b.BlockedId==actor)))
            .Select(u=>new Person(u.Id,u.UserName??"Jogador")).ToListAsync();
        var ids=people.Select(p=>p.UserId).ToList();
        var data=await (from d in db.FriendRankingDeclarations.AsNoTracking()
            join m in db.Matches on d.MatchId equals m.Id
            join s in db.FriendRankingMatchStates on m.Id equals s.MatchId
            join p in db.MatchPlayers on new{MatchId=d.MatchId,UserId=d.UserId} equals new{p.MatchId,p.UserId}
            where ids.Contains(d.UserId) && d.ParticipationRevision==s.ParticipationRevision && m.GameId==game && m.MatchDate<end && (start==null || m.MatchDate>=start) && (metric!="wins" || m.GameMode=="COMPETITIVE")
            select new {d.UserId,valid=d.ResultRevision==s.ResultRevision && (m.Result=="Win" || m.Result=="Loss" || m.Result=="Draw") && (p.Outcome=="Win" || p.Outcome=="Loss" || p.Outcome=="Draw") &&
                !db.FriendRankingContests.Any(c=>c.MatchId==m.Id && c.Status=="Open"),win=p.Outcome=="Win" && m.GameMode=="COMPETITIVE"})
            .GroupBy(x=>x.UserId).Select(g=>new Totals(g.Key,g.Count(),g.Count(x=>x.valid),g.Count(x=>x.valid && x.win))).ToListAsync();
        var rows=people.Select(p=>{var t=data.Find(x=>x.UserId==p.UserId);return new RankingRow(p.UserId,p.Name,t?.Matches??0,t?.Results??0,t?.Wins??0,null,p.UserId==actor);}).Where(r=>r.Matches>0).ToList();
        int Value(RankingRow r)=>metric=="wins"?r.Wins:r.Matches;
        var noFriends=!rows.Any(r=>!r.IsMe);
        rows=rows.Select(r=>r with{Position=noFriends?null:1+rows.Count(other=>Value(other)>Value(r))}).OrderByDescending(Value).ThenBy(r=>r.Name,StringComparer.OrdinalIgnoreCase).ThenBy(r=>r.UserId).ToList();
        var own=rows.Find(r=>r.IsMe)??new RankingRow(actor,people.Find(p=>p.UserId==actor)?.Name??"Tu",0,0,0,null,true);
        return Results.Ok(new {visibility,items=noFriends?Array.Empty<RankingRow>():rows.Skip(offset).Take(limit).ToArray(),myRow=own,total=noFriends?0:rows.Count,empty=noFriends,start,endExclusive=end,asOf=now});
    }
}
