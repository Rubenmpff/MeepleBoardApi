using MeepleBoard.Domain.Entities;
using MeepleBoard.Infra.Data.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

// No SQL connection, secrets or external service is used by these host/schema checks.
int checks=0;
void Check(bool value,string message){if(!value)throw new Exception(message);Console.WriteLine("PASS "+message);checks++;}
foreach(var environment in new[]{"Production","Development","QA","DeviceTests"}){
 var builder=WebApplication.CreateEmptyBuilder(new WebApplicationOptions{EnvironmentName=environment,Args=[]});
 builder.WebHost.UseKestrel();
 builder.Services.AddLogging();builder.Services.AddRouting();builder.Services.AddFriendRankings();await using var app=builder.Build();
 FriendRankingEndpoints.Map(app);
 var endpoints=((Microsoft.AspNetCore.Routing.IEndpointRouteBuilder)app).DataSources.SelectMany(d=>d.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToList();
 var ranking=endpoints.Single(e=>e.RoutePattern.RawText=="/MeepleBoard/friend-rankings/games/{gameId:guid}");
 Check(endpoints.Count==11 && endpoints.All(e=>e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>()!=null)
  && ranking.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>()?.PolicyName=="world-ranking-read","route group registered in "+environment+", every route authenticated, ranking reads rate-limited");
}
using(var db=new MeepleBoardDbContext(new DbContextOptionsBuilder<MeepleBoardDbContext>().UseSqlServer("Server=unused;Database=unused;User ID=unused;Password=unused").Options)){
 Check(!db.Database.HasPendingModelChanges(),"EF model matches migration snapshot without opening SQL");
 var migrations=db.GetService<IMigrationsAssembly>();var key=migrations.Migrations.Keys.Single(k=>k.EndsWith("_AddFriendRankings"));
 var migration=migrations.CreateMigration(migrations.Migrations[key],db.Database.ProviderName!);
 Check(migration.UpOperations.OfType<CreateTableOperation>().Count()==4&&migration.UpOperations.All(o=>o is CreateTableOperation or CreateIndexOperation),"migration adds only four tables and indexes; no historical updates");
 var publicKey=migrations.Migrations.Keys.Single(k=>k.EndsWith("_AddPublicRankingConsent"));
 var publicMigration=migrations.CreateMigration(migrations.Migrations[publicKey],db.Database.ProviderName!);
 Check(publicMigration.UpOperations.Count==4 && publicMigration.UpOperations.OfType<AddColumnOperation>().All(c=>c.Table=="FriendRankingPreferences"&&c.IsNullable) && publicMigration.UpOperations.OfType<AddColumnOperation>().Count()==2 && publicMigration.UpOperations.OfType<CreateIndexOperation>().Count()==2,"public extension adds nullable consent columns and indexes only, never updates existing visibility");
 Check(db.Model.FindEntityType(typeof(FriendRankingPreference))!.FindProperty("Visibility")!.GetDefaultValue()!.Equals("Off"),"public extension preserves the Off database default");
 var declaration=db.Model.FindEntityType(typeof(FriendRankingDeclaration))!;
 Check(declaration.FindPrimaryKey()!.Properties.Select(p=>p.Name).SequenceEqual(new[]{"MatchId","UserId"}),"one declaration per person and match");
 Check(db.Model.FindEntityType(typeof(FriendRankingMatchState))!.FindProperty("Version")!.IsConcurrencyToken,"match revisions carry a SQL concurrency token");
}
Console.WriteLine($"{checks} friend ranking host/schema checks passed.");
