using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeepleBoard.Infra.Data.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.AspNetCore.WebUtilities;

public static partial class FriendRankingEndpoints
{
    // Process-local encrypted cursors: no IDs, blocked totals or revision fingerprints exposed to clients.
    static readonly byte[] CursorKey = RandomNumberGenerator.GetBytes(32);
    sealed record PageState(Guid Actor,Guid Game,string Metric,string Period,string Zone,int Limit,int Offset,DateTime AsOf,string Revision);
    static string Seal(PageState state) {
        var plain=JsonSerializer.SerializeToUtf8Bytes(state);var nonce=RandomNumberGenerator.GetBytes(12);var cipher=new byte[plain.Length];var tag=new byte[16];
        using var aes=new AesGcm(CursorKey,16);aes.Encrypt(nonce,plain,cipher,tag);
        return WebEncoders.Base64UrlEncode(nonce.Concat(tag).Concat(cipher).ToArray());
    }
    static PageState Open(string token) {
        try {
            if(token.Length>4096)throw new Exception();var bytes=WebEncoders.Base64UrlDecode(token);if(bytes.Length<29)throw new Exception();
            var plain=new byte[bytes.Length-28];using var aes=new AesGcm(CursorKey,16);aes.Decrypt(bytes.AsSpan(0,12),bytes.AsSpan(28),bytes.AsSpan(12,16),plain);
            return JsonSerializer.Deserialize<PageState>(plain)??throw new Exception();
        }catch{throw new Fault(409,"A lista mudou. Atualiza para continuar.");}
    }
    public static Task<IResult> ReadRanking(MeepleBoardDbContext db,Guid actor,Guid game,string metric,string period,string zone,int offset,int limit,string scope,string? cursor) {
        if(scope is not ("friends" or "world"))throw new Fault(400,"Âmbito inválido.");
        if(scope=="friends") {if(cursor!=null)throw new Fault(400,"Continuação inválida.");return Ranking(db,actor,game,metric,period,zone,offset,limit);}
        return WorldRanking(db,actor,game,metric,period,zone,offset,limit,cursor);
    }
    static async Task<IResult> WorldRanking(MeepleBoardDbContext db,Guid actor,Guid game,string metric,string period,string zone,int offset,int limit,string? cursor) {
        ValidatePage(offset,limit);if(offset!=0 || metric is not ("matches" or "wins"))throw new Fault(400,"Medida ou paginação inválida.");
        var now=DateTime.UtcNow;
        _=Bounds(period,zone,now); // Validate input; worldwide calendar boundaries are shared, never observer-dependent.
        zone="UTC";
        var page=cursor==null?null:Open(cursor);
        if(page!=null && (page.Actor!=actor||page.Game!=game||page.Metric!=metric||page.Period!=period||page.Zone!=zone||page.Limit!=limit||page.AsOf>now||now-page.AsOf>TimeSpan.FromMinutes(10)))throw new Fault(409,"A lista mudou. Atualiza para continuar.");
        var asOf=page?.AsOf??now;var (start,end)=Bounds(period,zone,asOf);
        var pref=await db.FriendRankingPreferences.AsNoTracking().SingleOrDefaultAsync(p=>p.UserId==actor);var visibility=pref?.Visibility??"Off";
        if(visibility=="Off") {if(page!=null)throw new Fault(409,"A visibilidade mudou. Atualiza a lista.");return Results.Ok(new{scope="world",timeZone="UTC",visibility,items=Array.Empty<RankingRow>(),myRow=(RankingRow?)null,total=(int?)null,empty=true,nextCursor=(string?)null,start,endExclusive=end,asOf});}
        await using var command=db.Database.GetDbConnection().CreateCommand();command.Transaction=db.Database.CurrentTransaction!.GetDbTransaction();command.CommandTimeout=30;
        void Param(string name,object? value,DbType type){var p=command.CreateParameter();p.ParameterName=name;p.DbType=type;p.Value=value??DBNull.Value;command.Parameters.Add(p);}
        Param("@actor",actor,DbType.Guid);Param("@game",game,DbType.Guid);Param("@now",now,DbType.DateTime2);Param("@start",start,DbType.DateTime2);Param("@end",end,DbType.DateTime2);Param("@wins",metric=="wins",DbType.Boolean);Param("@skip",page?.Offset??0,DbType.Int32);Param("@take",limit+1,DbType.Int32);
        command.CommandText=WorldSql;
        var rows=new List<RankingRow>();RankingRow? own=null;string revision;
        await using(var reader=await command.ExecuteReaderAsync()) {
            await reader.ReadAsync();revision=Convert.ToHexString((byte[])reader.GetValue(0));
            if(page!=null && page.Revision!=revision)throw new Fault(409,"A lista mudou. Atualiza para continuar.");
            await reader.NextResultAsync();
            RankingRow Read()=>new(reader.GetGuid(0),reader.GetString(1),reader.GetInt32(2),reader.GetInt32(3),reader.GetInt32(4),checked((int)reader.GetInt64(5)),reader.GetGuid(0)==actor);
            while(await reader.ReadAsync())rows.Add(Read());
            await reader.NextResultAsync();if(await reader.ReadAsync())own=Read();
        }
        // Private comparison: own aggregate only, never given an invented world position.
        if(own==null) {
            var t=await (from d in db.FriendRankingDeclarations.AsNoTracking()
                join m in db.Matches on d.MatchId equals m.Id join s in db.FriendRankingMatchStates on m.Id equals s.MatchId
                join p in db.MatchPlayers on new{d.MatchId,d.UserId} equals new{p.MatchId,p.UserId}
                where d.UserId==actor && d.ParticipationRevision==s.ParticipationRevision && m.GameId==game && m.MatchDate<end && (start==null||m.MatchDate>=start) && (metric!="wins"||m.GameMode=="COMPETITIVE")
                select new{valid=d.ResultRevision==s.ResultRevision && (m.Result=="Win"||m.Result=="Draw"||m.Result=="Loss") && (p.Outcome=="Win"||p.Outcome=="Draw"||p.Outcome=="Loss") && !db.FriendRankingContests.Any(c=>c.MatchId==m.Id&&c.Status=="Open"),win=p.Outcome=="Win"&&m.GameMode=="COMPETITIVE"})
                .GroupBy(x=>1).Select(g=>new{matches=g.Count(),results=g.Count(x=>x.valid),wins=g.Count(x=>x.valid&&x.win)}).SingleOrDefaultAsync();
            own=new(actor,"Tu",t?.matches??0,t?.results??0,t?.wins??0,null,true);
        }
        var more=rows.Count>limit;if(more)rows.RemoveAt(rows.Count-1);
        var next=more?Seal(new(actor,game,metric,period,zone,limit,(page?.Offset??0)+limit,asOf,revision)):null;
        return Results.Ok(new{scope="world",timeZone="UTC",visibility,items=rows,myRow=own,total=(int?)null,empty=rows.Count==0,nextCursor=next,start,endExclusive=end,asOf});
    }

    // Aggregate/rank globally in SQL; the application receives only a visible page and its own row.
    // Revision includes consent, names, totals and the viewer's policy; hash stays inside the encrypted cursor.
    public const string WorldSql="""
        SET NOCOUNT ON;
        WITH Eligible AS (
          SELECT d.UserId, m.Id, p.Outcome, m.GameMode,
            CASE WHEN d.ResultRevision=s.ResultRevision AND m.Result IN ('Win','Loss','Draw') AND p.Outcome IN ('Win','Loss','Draw')
              AND NOT EXISTS (SELECT 1 FROM FriendRankingContests c WHERE c.MatchId=m.Id AND c.Status='Open') THEN 1 ELSE 0 END AS Valid
          FROM Matches m
          JOIN FriendRankingDeclarations d ON d.MatchId=m.Id
          JOIN FriendRankingMatchStates s ON s.MatchId=m.Id AND s.ParticipationRevision=d.ParticipationRevision
          JOIN MatchPlayers p ON p.MatchId=d.MatchId AND p.UserId=d.UserId
          WHERE m.GameId=@game AND m.MatchDate<@end AND (@start IS NULL OR m.MatchDate>=@start) AND (@wins=0 OR m.GameMode='COMPETITIVE')
        ), Totals AS (
          SELECT UserId, COUNT(*) AS Matches, SUM(Valid) AS Results,
            SUM(CASE WHEN Valid=1 AND Outcome='Win' AND GameMode='COMPETITIVE' THEN 1 ELSE 0 END) AS Wins
          FROM Eligible GROUP BY UserId
        )
        SELECT t.UserId, COALESCE(u.UserName,N'Jogador') AS Name, t.Matches, t.Results, t.Wins, pref.UpdatedAt,
          RANK() OVER(ORDER BY CASE WHEN @wins=1 THEN t.Wins ELSE t.Matches END DESC) AS Position
        INTO #WorldRanks
        FROM Totals t JOIN AspNetUsers u ON u.Id=t.UserId
        JOIN FriendRankingPreferences pref ON pref.UserId=u.Id AND pref.Visibility='Public' AND pref.PublicConsentAt IS NOT NULL AND pref.PublicConsentVersion='public-v1'
        WHERE u.DeletedAt IS NULL AND (u.SuspendedAt IS NULL OR u.SuspendedUntil IS NOT NULL AND u.SuspendedUntil<=@now);
        SELECT HASHBYTES('SHA2_256',
          COALESCE(CONVERT(varbinary(max),(SELECT UserId,Name,Matches,Results,Wins,UpdatedAt,Position FROM #WorldRanks ORDER BY UserId FOR XML RAW,BINARY BASE64)),0x)+
          COALESCE(CONVERT(varbinary(max),(SELECT BlockerId,BlockedId FROM UserBlocks WHERE BlockerId=@actor OR BlockedId=@actor ORDER BY BlockerId,BlockedId FOR XML RAW,BINARY BASE64)),0x)+
          COALESCE(CONVERT(varbinary(max),(SELECT Visibility,UpdatedAt FROM FriendRankingPreferences WHERE UserId=@actor FOR XML RAW,BINARY BASE64)),0x)) AS Revision;
        SELECT UserId,Name,Matches,Results,Wins,Position FROM #WorldRanks r
        WHERE NOT EXISTS(SELECT 1 FROM UserBlocks b WHERE b.BlockerId=@actor AND b.BlockedId=r.UserId OR b.BlockerId=r.UserId AND b.BlockedId=@actor)
        ORDER BY Position,Name,UserId OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
        SELECT UserId,Name,Matches,Results,Wins,Position FROM #WorldRanks WHERE UserId=@actor;
        DROP TABLE #WorldRanks;
        """;
}
