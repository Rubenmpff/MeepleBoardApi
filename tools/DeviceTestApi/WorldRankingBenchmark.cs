using System.Data;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

// Synthetic SQL only, in one transaction always rolled back. No prepared person is read or modified.
public static class WorldRankingBenchmark
{
    public static async Task Run(string connection,string dataPath) {
        await using var sql=new SqlConnection(connection);await sql.OpenAsync();
        if(sql.Database!="MeepleBoard_DeviceTests" || sql.DataSource!="127.0.0.1,14339")throw new Exception("Local DeviceTests only");
        await using var tx=(SqlTransaction)await sql.BeginTransactionAsync(IsolationLevel.Serializable);
        var messages=new List<string>();sql.InfoMessage+=(_,e)=>messages.Add(e.Message);
        async Task<SqlCommand> Command(string text) {var c=sql.CreateCommand();c.Transaction=tx;c.CommandTimeout=180;c.CommandText=text;await Task.CompletedTask;return c;}
        var game=Guid.NewGuid();var other=Guid.NewGuid();var actor=Guid.NewGuid();
        try {
            await using(var seed=await Command("""
                SET NOCOUNT ON; SET XACT_ABORT ON;
                CREATE TABLE #People(N int PRIMARY KEY,Id uniqueidentifier);
                WITH N AS(SELECT TOP (2000) ROW_NUMBER() OVER(ORDER BY (SELECT NULL)) AS N FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                INSERT #People SELECT N,CASE WHEN N=1 THEN @actor ELSE NEWID() END FROM N;
                INSERT AspNetUsers(Id,UserName,NormalizedUserName,EmailConfirmed,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount,CreatedAt,Provider,LibraryPrivacy,ContributesDurationStats)
                SELECT Id,CONCAT('Synthetic ',N),CONCAT('BENCH-',CONVERT(varchar(36),Id)),0,0,0,0,0,SYSUTCDATETIME(),'Synthetic',0,0 FROM #People;
                INSERT Games(Id,Name,Description,ImageUrl,IsApproved,IsCooperative,SupportsSoloMode,CreatedAt,MeepleBoardRaters,MeepleBoardRatingsCount)
                VALUES(@game,'Synthetic rankings','Synthetic benchmark only','',1,0,0,SYSUTCDATETIME(),0,0),(@other,'Synthetic other','Synthetic benchmark only','',1,0,0,SYSUTCDATETIME(),0,0);
                INSERT FriendRankingPreferences(UserId,Visibility,UpdatedAt,PublicConsentAt,PublicConsentVersion)
                SELECT Id,'Public',SYSUTCDATETIME(),SYSUTCDATETIME(),'public-v1' FROM #People;
                CREATE TABLE #BenchMatches(Id uniqueidentifier PRIMARY KEY,UserId uniqueidentifier,GameId uniqueidentifier,Day int,Outcome nvarchar(16));
                WITH N AS(SELECT TOP (200000) CONVERT(int,ROW_NUMBER() OVER(ORDER BY (SELECT NULL))) AS N FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                INSERT #BenchMatches SELECT NEWID(),p.Id,CASE WHEN n.N<=100000 THEN @game ELSE @other END,n.N%730,CASE WHEN (n.N/2000)%3=0 THEN 'Win' ELSE 'Loss' END
                FROM N JOIN #People p ON p.N=(n.N-1)%2000+1;
                INSERT Matches(Id,GameId,MatchDate,CreatedAt,CreatorId,GameMode,Result,IsSoloGame)
                SELECT Id,GameId,DATEADD(day,-Day-1,SYSUTCDATETIME()),SYSUTCDATETIME(),UserId,'COMPETITIVE',Outcome,0 FROM #BenchMatches;
                INSERT MatchPlayers(Id,MatchId,UserId,CreatedAt,IsWinner,Outcome)
                SELECT NEWID(),Id,UserId,SYSUTCDATETIME(),CASE WHEN Outcome='Win' THEN 1 ELSE 0 END,Outcome FROM #BenchMatches;
                INSERT FriendRankingMatchStates(MatchId,ParticipationRevision,ResultRevision) SELECT Id,1,1 FROM #BenchMatches;
                INSERT FriendRankingDeclarations(MatchId,UserId,ParticipationRevision,ResultRevision,UpdatedAt) SELECT Id,UserId,1,1,SYSUTCDATETIME() FROM #BenchMatches;
                """)) {
                seed.Parameters.AddWithValue("@actor",actor);seed.Parameters.AddWithValue("@game",game);seed.Parameters.AddWithValue("@other",other);await seed.ExecuteNonQueryAsync();
            }
            var results=new List<object>();
            foreach(var wins in new[]{false,true})foreach(var filtered in new[]{false,true})foreach(var skip in new[]{0,990,1980}) {
                var times=new List<double>();var reads=new List<int>();int returned=0;
                for(int run=0;run<4;run++) {
                    messages.Clear();await using var cmd=await Command("SET STATISTICS IO ON; SET STATISTICS TIME ON;\n"+FriendRankingEndpoints.WorldSql+"\nSET STATISTICS IO OFF; SET STATISTICS TIME OFF;");
                    cmd.Parameters.AddWithValue("@actor",actor);cmd.Parameters.AddWithValue("@game",game);cmd.Parameters.AddWithValue("@now",DateTime.UtcNow);cmd.Parameters.AddWithValue("@start",filtered?DateTime.UtcNow.AddDays(-30):DBNull.Value);cmd.Parameters.AddWithValue("@end",DateTime.UtcNow);cmd.Parameters.AddWithValue("@wins",wins);cmd.Parameters.AddWithValue("@skip",skip);cmd.Parameters.AddWithValue("@take",31);
                    var sw=Stopwatch.StartNew();await using(var reader=await cmd.ExecuteReaderAsync()){int resultSet=0;do{int count=0;while(await reader.ReadAsync())count++;if(resultSet++==1)returned=count;}while(await reader.NextResultAsync());}sw.Stop();
                    if(run>0){times.Add(sw.Elapsed.TotalMilliseconds);reads.Add(messages.SelectMany(x=>Regex.Matches(x,@"logical reads (\d+)").Select(m=>int.Parse(m.Groups[1].Value))).Sum());}
                }
                results.Add(new{metric=wins?"wins":"matches",period=filtered?"30days":"all",offset=skip,limit=30,ms=times.Select(x=>Math.Round(x,1)),logicalReads=reads,returned});
            }
            // Actual plan for the exact endpoint SQL, with a narrow date range.
            await using(var plan=await Command("SET STATISTICS XML ON;\n"+FriendRankingEndpoints.WorldSql+"\nSET STATISTICS XML OFF;")) {
                plan.Parameters.AddWithValue("@actor",actor);plan.Parameters.AddWithValue("@game",game);plan.Parameters.AddWithValue("@now",DateTime.UtcNow);plan.Parameters.AddWithValue("@start",DateTime.UtcNow.AddDays(-30));plan.Parameters.AddWithValue("@end",DateTime.UtcNow);plan.Parameters.AddWithValue("@wins",true);plan.Parameters.AddWithValue("@skip",990);plan.Parameters.AddWithValue("@take",31);
                var plans=new List<string>();await using var reader=await plan.ExecuteReaderAsync();do{while(await reader.ReadAsync())if(reader.FieldCount==1 && reader.GetValue(0) is string xml && xml.Contains("ShowPlanXML"))plans.Add(xml);}while(await reader.NextResultAsync());
                await File.WriteAllTextAsync(Path.Combine(dataPath,"world-rankings-query-plan.xml"),string.Join("\n",plans));
                Console.WriteLine("Actual plans captured: "+plans.Count+"; date index referenced: "+plans.Any(x=>x.Contains("IX_Matches_GameId_MatchDate")));
            }
            // Friends scope through the endpoint's own EF query: 300 friends among 50,000 more accounts with no relation.
            await using(var friends=await Command("""
                SET NOCOUNT ON;
                WITH N AS(SELECT TOP (48000) ROW_NUMBER() OVER(ORDER BY (SELECT NULL)) AS N FROM sys.all_objects a CROSS JOIN sys.all_objects b)
                INSERT AspNetUsers(Id,UserName,NormalizedUserName,EmailConfirmed,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount,CreatedAt,Provider,LibraryPrivacy,ContributesDurationStats)
                SELECT NEWID(),CONCAT('Synthetic stranger ',N),CONCAT('BENCH-STRANGER-',N),0,0,0,0,0,SYSUTCDATETIME(),'Synthetic',0,0 FROM N;
                INSERT Friendships(Id,UserAId,UserBId,InitiatorId,Status,CreatedAt)
                SELECT TOP (300) NEWID(),@actor,UserId,@actor,1,SYSUTCDATETIME() FROM (SELECT DISTINCT d.UserId FROM FriendRankingDeclarations d JOIN Matches m ON m.Id=d.MatchId WHERE m.GameId=@game AND d.UserId<>@actor) f;
                """)) {friends.Parameters.AddWithValue("@actor",actor);friends.Parameters.AddWithValue("@game",game);await friends.ExecuteNonQueryAsync();}
            await using var db=new MeepleBoard.Infra.Data.Context.MeepleBoardDbContext(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<MeepleBoard.Infra.Data.Context.MeepleBoardDbContext>().UseSqlServer(sql).Options);
            await db.Database.UseTransactionAsync(tx);
            var friendResults=new List<object>();
            foreach(var metric in new[]{"matches","wins"})foreach(var period in new[]{"all","30days"}) {
                var times=new List<double>();int people=0;
                for(int run=0;run<4;run++) {
                    var sw=Stopwatch.StartNew();
                    var answer=await FriendRankingEndpoints.ReadRanking(db,actor,game,metric,period,"UTC",0,30,"friends",null);sw.Stop();
                    people=(int)(answer as Microsoft.AspNetCore.Http.IValueHttpResult)!.Value!.GetType().GetProperty("total")!.GetValue((answer as Microsoft.AspNetCore.Http.IValueHttpResult)!.Value)!;
                    if(run>0)times.Add(sw.Elapsed.TotalMilliseconds);
                }
                friendResults.Add(new{metric,period,limit=30,ms=times.Select(x=>Math.Round(x,1)),people});
            }
            var report=new{people=2000,matchesInGame=100000,matchesOtherGame=100000,cache="one warmup then three measured SQL executions per case; no aggregate application cache",results,
                friends=new{accounts=50000,friendsWithMatches=300,friendResults}};
            await File.WriteAllTextAsync(Path.Combine(dataPath,"world-rankings-benchmark.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine(JsonSerializer.Serialize(report));
        }finally {await tx.RollbackAsync();Console.WriteLine("Synthetic users, games, matches and declarations rolled back; prepared data untouched.");}
    }
}
