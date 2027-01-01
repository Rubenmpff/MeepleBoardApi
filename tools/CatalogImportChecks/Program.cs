// Catalogue import checks against a real SQL Server (local only; CI has none).
//
// Creates a throwaway database on the DeviceTests SQL Server (.device-tests/sql-connection.txt), applies the migrations,
// runs the admin import end to end with synthetic BGG dumps, and drops the database at the end. It never touches the
// DeviceTests database itself, the dev environment or QA.
//
//   dotnet run --project tools/CatalogImportChecks --no-launch-profile [-- --rows 170000]
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Infra.Data.Context;
using MeepleBoard.Infra.Data.Repositories;
using MeepleBoard.Services.Catalog;
using MeepleBoard.Services.ExternalServices.Implementations;
using MeepleBoard.Services.ExternalServices.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;

var rows = args.SkipWhile(a => a != "--rows").Skip(1).Select(int.Parse).FirstOrDefault(170_000);
var root = FindRoot();
var master = new SqlConnectionStringBuilder(File.ReadAllText(Path.Combine(root, ".device-tests", "sql-connection.txt")).Trim());
var dbName = $"MeepleBoard_CatalogChecks_{Guid.NewGuid():N}"[..40];
var cs = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = dbName }.ConnectionString;
var failures = new List<string>();
var timings = new List<(string Step, double Seconds)>();
var started = Stopwatch.StartNew();

void Check(bool ok, string name)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
    if (!ok) failures.Add(name);
}

async Task<T> Timed<T>(string step, Func<Task<T>> work)
{
    var sw = Stopwatch.StartNew();
    var result = await work();
    timings.Add((step, sw.Elapsed.TotalSeconds));
    return result;
}
Task Time(string step, Func<Task> work) => Timed(step, async () => { await work(); return 0; });

async Task<bool> Refuses(string code, Func<Task> work)
{
    try { await work(); Console.WriteLine($"      (no error, expected {code})"); return false; }
    catch (CatalogImportException ex) { if (ex.Code != code) Console.WriteLine($"      (got {ex.Code}, expected {code})"); return ex.Code == code; }
}

Console.WriteLine($"Base de dados descartável: {dbName} ({rows} linhas por dump)");
await ExecMaster($"CREATE DATABASE [{dbName}]; ALTER DATABASE [{dbName}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;");
try
{
    var jobs = new RecordingJobs();
    var options = new CatalogImportOptions { StaleAfterSeconds = 3, HeartbeatSeconds = 1 };
    var faults = new Faults();
    var services = new ServiceCollection()
        .AddLogging(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
        .AddDbContext<MeepleBoardDbContext>(o => o.UseSqlServer(cs, sql =>
        {
            sql.CommandTimeout(120);
            sql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null); // as in the API
        }))
        .AddSingleton<IOptions<CatalogImportOptions>>(Options.Create(options))
        .AddSingleton<IBggGameCatalogImportService, BggGameCatalogImportService>()
        .AddScoped<CatalogImportRepository>()
        .AddScoped<ICatalogImportRepository>(sp => new FaultyRepository(sp.GetRequiredService<CatalogImportRepository>(), faults))
        .AddScoped<IGameSearchCatalogRepository, GameSearchCatalogRepository>()
        .AddScoped<ICatalogImportService, CatalogImportService>()
        .AddSingleton<IBackgroundJobClient>(jobs);
    await using var provider = services.BuildServiceProvider();

    await Time("migrations", async () =>
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MeepleBoardDbContext>().Database.MigrateAsync();
    });

    // A user and other application data, to prove the import touches nothing but the catalogue.
    Guid admin;
    await using (var scope = provider.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<MeepleBoardDbContext>();
        var user = new User("catalog_admin", "catalog_admin@example.invalid", "Local");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        admin = user.Id;
    }
    var appData = await AppDataChecksum();

    var dumpA = Dump(rows, seed: 1, extra: 0);
    var dumpB = Dump(rows, seed: 2, extra: 2000);
    var zipA = Zip(dumpA);
    Console.WriteLine($"Dump A: {dumpA.Length / 1048576.0:F1} MB CSV, ZIP {zipA.Length / 1048576.0:F1} MB; dump B: {dumpB.Length / 1048576.0:F1} MB CSV");

    async Task<T> Use<T>(Func<ICatalogImportService, Task<T>> work)
    {
        await using var scope = provider.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<ICatalogImportService>());
    }
    Task Do(Func<ICatalogImportService, Task> work) => Use(async s => { await work(s); return 0; });
    Task<CatalogImportRun> Upload(byte[] file, string name) => Use(s => s.UploadAsync(new MemoryStream(file), name, admin));
    Task<CatalogImportRun?> Get(Guid id) => Use(s => s.GetAsync(id));
    Task<CatalogImportPass> Process(Guid id, CancellationToken ct = default) => Use(s => s.ProcessAsync(id, ct));
    async Task<int> SearchCount(string term)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGameSearchCatalogRepository>().CountAsync(term);
    }

    // ---------------------------------------------------------------- 1. first import (empty catalogue)
    var runA = await Timed("upload A (zip, validação + SHA-256)", () => Upload(zipA, "boardgames_ranks.zip"));
    Check(runA.Status == CatalogImportStatus.Queued && runA.ValidRows == rows && jobs.Runs.Contains(runA.Id), "upload válido fica em fila e agenda o job");
    Check(await Refuses("import_in_progress", () => Upload(dumpB, "b.csv")), "segunda importação recusada enquanto há uma ativa");
    Check(await Refuses("import_in_progress", () => Upload(zipA, "again.zip")), "mesmo ficheiro recusado enquanto está ativo");
    await Time("staging + shadow A", () => Process(runA.Id));
    runA = (await Get(runA.Id))!;
    Check(runA.Status == CatalogImportStatus.ReadyToPublish && runA.NewGames == rows && runA.CatalogRows == rows, "A pronto a publicar, com contagens");
    Check(await Count("GameSearchCatalog") == 0, "nada é público antes de publicar");
    Check(await Count("CatalogImportFiles") == 0, "ficheiro original apagado depois do staging");
    await Time("publicação A", () => Do(s => s.PublishAsync(runA.Id, admin)));
    Check(await Count("GameSearchCatalog") == rows && await Count("GameSearchToken") == runA.TokenRows, "A publicado: catálogo e tokens completos");
    await Time("limpeza do staging A", () => Do(s => s.PurgeAsync(runA.Id)));
    Check(await Count("CatalogImportRows") == 0, "staging limpo após publicar");
    Check(await Refuses("already_imported", () => Upload(zipA, "same.zip")), "ficheiro já publicado é recusado (SHA-256)");
    var found = await SearchCount("dragon");
    Check(found > 0, $"pesquisa encontra jogos publicados ({found} para «dragon»)");
    await using (var scope = provider.CreateAsyncScope())
    {
        var ids = await scope.ServiceProvider.GetRequiredService<IGameSearchCatalogRepository>().GetMatchingBggIdsAsync("dragon");
        Check(ids.Count == found && ids.Distinct().Count() == ids.Count, $"IDs do catálogo para «dragon» coincidem com a contagem ({ids.Count}), sem repetidos — base da junção sem duplicados com o BGG");
    }

    // Enriched details and a game the next dump no longer lists: both must survive.
    var enrichedId = await Scalar<int>("SELECT TOP 1 BggId FROM dbo.GameSearchCatalog ORDER BY BggId");
    await Exec($"UPDATE dbo.GameSearchCatalog SET ThumbnailUrl = 'https://example.invalid/a.png', MinPlayers = 2, MaxPlayers = 4, DetailsSyncedAt = SYSUTCDATETIME() WHERE BggId = {enrichedId};");
    await Exec("INSERT dbo.GameSearchCatalog (Id, BggId, Name, NormalizedName, ThumbnailUrl, IsExpansion, IsCooperative, SupportsCampaign, CreatedAt, LastSyncedAt) VALUES (NEWID(), 999999999, N'Só no catálogo', N'so no catalogo', N'', 0, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME());");
    var liveA = await Count("GameSearchCatalog");

    // ---------------------------------------------------------------- 2. interruption and resume of B
    var runB = await Upload(dumpB, "boardgames_ranks_b.csv");
    using (var stop = new CancellationTokenSource())
    {
        faults.CancelAfterBatches = (8, stop);
        try { await Process(runB.Id, stop.Token); } catch (OperationCanceledException) { }
        faults.CancelAfterBatches = null;
    }
    runB = (await Get(runB.Id))!;
    Check(runB.Status == CatalogImportStatus.Staging && runB.StagedLines > 0 && runB.StagedLines < runB.TotalLines, $"interrupção a meio do staging: checkpoint {runB.StagedLines}/{runB.TotalLines}");
    Check(await Count("GameSearchCatalog") == liveA, "catálogo público intacto durante a importação interrompida");
    Check(await Process(runB.Id) == CatalogImportPass.HeldElsewhere, "outro worker não toma o trabalho enquanto o heartbeat está fresco");
    var recovered = await Use(s => s.RecoverAsync());
    Check(recovered == 1 && jobs.Runs.Count(x => x == runB.Id) >= 2, "recuperação no arranque volta a pôr a importação em fila");
    await Task.Delay(TimeSpan.FromSeconds(options.StaleAfterSeconds + 1));
    await Time("retoma B (a partir do checkpoint) + shadow", () => Process(runB.Id));
    runB = (await Get(runB.Id))!;
    var stagedB = await Scalar<int>($"SELECT COUNT(*) FROM dbo.CatalogImportRows WHERE RunId = '{runB.Id}'");
    Check(runB.Status == CatalogImportStatus.ReadyToPublish && stagedB == rows + 2000, $"retoma sem duplicados ({stagedB} linhas em staging)");
    Check(runB.NewGames == 2000 && runB.UpdatedGames == rows && runB.KeptGames == 1, $"B: {runB.NewGames} novos, {runB.UpdatedGames} atualizados, {runB.KeptGames} mantido");

    // ---------------------------------------------------------------- 3. enrichment between build and publication
    var lateId = await Scalar<int>("SELECT TOP 1 BggId FROM dbo.GameSearchCatalog WHERE BggId > 1000 ORDER BY BggId");
    await Exec($"UPDATE dbo.GameSearchCatalog SET ThumbnailUrl = 'https://example.invalid/late.png', DetailsSyncedAt = DATEADD(MINUTE, 1, SYSUTCDATETIME()) WHERE BggId = {lateId};");

    // ---------------------------------------------------------------- 4. publication failure is atomic
    await Exec("CREATE TRIGGER dbo.TR_Test_FailPublish ON dbo.CatalogPublication AFTER UPDATE AS THROW 50999, 'forced failure', 1;");
    var auditBefore = await Count("AdminAuditEntries");
    Check(await Refuses("publish_failed", () => Do(s => s.PublishAsync(runB.Id, admin))), "falha forçada na publicação é reportada");
    Check(await Count("GameSearchCatalog") == liveA && (await Get(runB.Id))!.Status == CatalogImportStatus.ReadyToPublish
          && await Count("AdminAuditEntries") == auditBefore && await Count("GameSearchCatalog_Next") == rows + 2001,
          "falha na publicação: catálogo, tokens, estado e auditoria ficam como estavam");
    await Exec("DROP TRIGGER dbo.TR_Test_FailPublish;");

    // ---------------------------------------------------------------- 5. publication under concurrent searches and enrichment
    var tokensA = await Count("GameSearchToken");
    using (var readers = new CancellationTokenSource())
    {
        var observed = SearchWhile(provider, readers.Token);
        await Task.Delay(2000);
        // An enrichment commit holding the shared lock: the publication waits for it instead of interleaving.
        var holder = HoldSharedLock(TimeSpan.FromSeconds(2));
        await Task.Delay(200);
        var sw = Stopwatch.StartNew();
        await Time("publicação B (com leituras e enriquecimento em curso)", () => Do(s => s.PublishAsync(runB.Id, admin)));
        Check(sw.Elapsed >= TimeSpan.FromSeconds(1.5), $"publicação esperou pelo commit do enriquecimento ({sw.Elapsed.TotalSeconds:F1} s)");
        await holder;
        await Task.Delay(2000);
        readers.Cancel();
        var seen = await observed;
        var allowed = new HashSet<(int, int)> { (liveA, tokensA), (rows + 2001, (await Get(runB.Id))!.TokenRows) };
        Check(seen.Errors == 0 && seen.Snapshots.SetEquals(allowed) && seen.Orphans == 0,
              $"pesquisas concorrentes viram só o catálogo antigo ou o novo ({seen.Queries} consultas, {seen.Snapshots.Count} estados distintos, {seen.Errors} erros, {seen.Retries} deadlocks repetidos)");
    }
    Check(await Count("GameSearchCatalog") == rows + 2001, "B publicado (inclui o jogo que só existia no catálogo)");
    Check(await Scalar<int>($"SELECT COUNT(*) FROM dbo.GameSearchCatalog WHERE BggId = {enrichedId} AND ThumbnailUrl IS NOT NULL AND MinPlayers = 2") == 1, "detalhes enriquecidos antes da importação preservados");
    Check(await Scalar<int>($"SELECT COUNT(*) FROM dbo.GameSearchCatalog WHERE BggId = {lateId} AND ThumbnailUrl LIKE '%late.png'") == 1, "enriquecimento feito entre a preparação e a publicação preservado");
    Check(await Scalar<int>("SELECT COUNT(*) FROM dbo.GameSearchToken t WHERE NOT EXISTS (SELECT 1 FROM dbo.GameSearchCatalog c WHERE c.BggId = t.BggId)") == 0, "tokens coerentes com o catálogo");

    // ---------------------------------------------------------------- 6. rollback, once
    await Time("reposição (rollback)", () => Do(s => s.RollbackAsync(admin)));
    Check(await Count("GameSearchCatalog") == liveA && await Count("GameSearchToken") == tokensA, "rollback repõe o catálogo e os tokens anteriores");
    Check((await Get(runB.Id))!.Status == CatalogImportStatus.RolledBack, "importação B marcada como revertida");
    Check(await Refuses("no_previous", () => Do(s => s.RollbackAsync(admin))), "segundo rollback recusado");

    // ---------------------------------------------------------------- 7. failed run, same file resumes; then discard previous
    var runB2 = await Upload(dumpB, "b-again.csv");
    faults.FailBuild = true;
    await Process(runB2.Id);
    faults.FailBuild = false;
    Check((await Get(runB2.Id))!.Status == CatalogImportStatus.Failed, "falha na preparação deixa a importação como falhada");
    var resumed = await Upload(dumpB, "b-again.csv");
    Check(resumed.Id == runB2.Id && resumed.Status == CatalogImportStatus.Building, "reenviar o mesmo ficheiro retoma a importação falhada (sem novo staging)");
    await Process(runB2.Id);
    Check((await Get(runB2.Id))!.Status == CatalogImportStatus.ReadyToPublish && await Scalar<int>($"SELECT COUNT(*) FROM dbo.CatalogImportRows WHERE RunId = '{runB2.Id}'") == rows + 2000, "retoma da falhada termina sem duplicados");
    await Do(s => s.PublishAsync(runB2.Id, admin));

    // ---------------------------------------------------------------- 8. cancel; no rollback while an import is active
    var runC = await Upload(Dump(rows / 4, seed: 3, extra: 500), "c.csv");
    Check(await Refuses("import_in_progress", () => Do(s => s.RollbackAsync(admin))) && await Refuses("import_in_progress", () => Do(s => s.DiscardPreviousAsync(admin))),
          "rollback e descarte recusados enquanto há uma importação ativa");
    await Do(s => s.CancelAsync(runC.Id, admin));
    await Do(s => s.PurgeAsync(runC.Id));
    Check((await Get(runC.Id))!.Status == CatalogImportStatus.Cancelled && await Count("CatalogImportFiles") == 0, "cancelar liberta a vez e apaga o ficheiro");
    Check(await Process(runC.Id) == CatalogImportPass.Finished && await Scalar<int>($"SELECT COUNT(*) FROM dbo.CatalogImportRows WHERE RunId = '{runC.Id}'") == 0, "importação cancelada não é processada");
    // The purge jobs the API would queue after each publication.
    foreach (var published in new[] { runB.Id, runB2.Id }) await Do(s => s.PurgeAsync(published));
    Check(await Count("CatalogImportRows") == 0, "staging das importações publicadas limpo pelo job de limpeza");

    await Do(s => s.DiscardPreviousAsync(admin));
    var state = await Use(s => s.GetStateAsync());
    Check(!state.PreviousAvailable && await Count("GameSearchCatalog_Old") == 0 && await Count("GameSearchCatalog") == rows + 2001, "descartar a versão anterior liberta o espaço e mantém o catálogo público");
    Check(await Refuses("no_previous", () => Do(s => s.RollbackAsync(admin))), "sem versão anterior não há rollback");

    // ---------------------------------------------------------------- 9. bad files never reach the database
    Check(await Refuses("csv_header", () => Upload(Encoding.UTF8.GetBytes("a,b,c\n1,2,3\n"), "bad.csv")), "CSV sem as colunas do dump recusado");
    Check(await Scalar<int>("SELECT COUNT(*) FROM dbo.AdminAuditEntries WHERE Outcome = 'rejected' AND Details LIKE 'csv_header%'") == 1, "upload recusado fica auditado");

    // ---------------------------------------------------------------- 10. atomic token rebuild under searches
    using (var readers = new CancellationTokenSource())
    {
        var observed = SearchWhile(provider, readers.Token);
        int rebuilt = 0;
        await Time("reconstrução atómica dos tokens", async () =>
        {
            await using var scope = provider.CreateAsyncScope();
            rebuilt = await scope.ServiceProvider.GetRequiredService<ICatalogImportRepository>().RebuildTokensAtomicallyAsync();
        });
        readers.Cancel();
        var seen = await observed;
        Check(rebuilt == await Count("GameSearchToken") && seen.Errors == 0 && seen.Snapshots.All(x => x.Tokens == rebuilt), $"reconstrução dos tokens nunca expõe um índice parcial ({seen.Queries} consultas)");
    }

    // ---------------------------------------------------------------- 11. audit is append-only
    var auditCount = await Count("AdminAuditEntries");
    Check(!await TrySql("UPDATE dbo.AdminAuditEntries SET Outcome = 'x';") && !await TrySql("DELETE FROM dbo.AdminAuditEntries;") && await Count("AdminAuditEntries") == auditCount,
          $"auditoria não aceita UPDATE nem DELETE ({auditCount} entradas)");
    var actions = await Strings("SELECT DISTINCT Action FROM dbo.AdminAuditEntries");
    Check(new[] { "catalog.import.upload", "catalog.import.ready", "catalog.publish", "catalog.rollback", "catalog.import.failed", "catalog.import.resume", "catalog.previous.discard", "catalog.import.cancel", "catalog.import.recover" }.All(actions.Contains),
          "cada operação fica auditada: " + string.Join(", ", actions.Order()));

    // ---------------------------------------------------------------- 12. other data untouched
    Check(await AppDataChecksum() == appData, "dados da aplicação fora do catálogo inalterados");

    // ---------------------------------------------------------------- measurements
    Console.WriteLine();
    Console.WriteLine("Medições (SQL Server local, dados sintéticos):");
    foreach (var (step, seconds) in timings) Console.WriteLine($"  {step,-58} {seconds,7:F2} s");
    foreach (var line in await Strings("""
        SELECT CONCAT(t.name, ': ', SUM(CASE WHEN p.index_id IN (0, 1) THEN p.rows ELSE 0 END), ' linhas, ',
                      CAST(SUM(a.used_pages) * 8 / 1024.0 AS DECIMAL(9, 1)), ' MB')
          FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id JOIN sys.allocation_units a ON a.container_id = p.partition_id
         WHERE t.name LIKE 'GameSearch%' OR t.name LIKE 'CatalogImport%'
         GROUP BY t.name ORDER BY t.name
        """)) Console.WriteLine("  " + line);
    foreach (var line in await Strings("SELECT CONCAT(type_desc, ': ', CAST(size * 8 / 1024.0 AS DECIMAL(9, 1)), ' MB alocados') FROM sys.database_files"))
        Console.WriteLine("  " + line);
    Console.WriteLine($"  memória máxima do processo: {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0:F0} MB (0 em macOS: medir com /usr/bin/time -l)");
    Console.WriteLine($"  total: {started.Elapsed.TotalSeconds:F0} s");
}
finally
{
    SqlConnection.ClearAllPools();
    await ExecMaster($"IF DB_ID('{dbName}') IS NOT NULL BEGIN ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{dbName}]; END");
    Console.WriteLine($"Base de dados {dbName} apagada.");
}

Console.WriteLine(failures.Count == 0 ? "\nTodas as verificações passaram." : $"\n{failures.Count} verificação(ões) falharam:\n - " + string.Join("\n - ", failures));
return failures.Count == 0 ? 0 : 1;

// ====================================================================== helpers

async Task ExecMaster(string sql)
{
    await using var c = new SqlConnection(new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
    await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 120 };
    await cmd.ExecuteNonQueryAsync();
}

async Task Exec(string sql)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    // CREATE TRIGGER must start its batch; the connection already runs with QUOTED_IDENTIFIER ON.
    await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
    await cmd.ExecuteNonQueryAsync();
}

async Task<bool> TrySql(string sql)
{
    try { await Exec(sql); return true; } catch (SqlException) { return false; }
}

async Task<T> Scalar<T>(string sql)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
    return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T));
}

async Task<List<string>> Strings(string sql)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c);
    await using var r = await cmd.ExecuteReaderAsync();
    var list = new List<string>();
    while (await r.ReadAsync()) list.Add(r.GetString(0));
    return list;
}

Task<int> Count(string table) =>
    Scalar<int>($"IF OBJECT_ID(N'dbo.[{table}]', N'U') IS NULL SELECT 0 ELSE SELECT COUNT(*) FROM dbo.[{table}]");

/// <summary>Row count and checksum of every table outside the catalogue import (users, games, matches, …).</summary>
async Task<string> AppDataChecksum()
{
    var tables = await Strings("""
        SELECT name FROM sys.tables
         WHERE name NOT LIKE 'GameSearch%' AND name NOT LIKE 'CatalogImport%' AND name NOT IN ('CatalogPublication', 'AdminAuditEntries', '__EFMigrationsHistory')
         ORDER BY name
        """);
    var parts = new List<string>();
    foreach (var t in tables)
    {
        var columns = await Strings($"SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.[{t}]') AND system_type_id NOT IN (34, 35, 99, 241) ORDER BY column_id");
        var list = string.Join(", ", columns.Select(c => $"[{c}]"));
        parts.Add($"{t}:{await Scalar<long>($"SELECT COUNT_BIG(*) FROM dbo.[{t}]")}:{await Scalar<int>($"SELECT ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM({list})), 0) FROM dbo.[{t}]")}");
    }
    return string.Join("|", parts);
}

/// <summary>
/// Reads catalogue and token counts in one statement, over and over, while something else changes them; a deadlock
/// (1205) is retried as the API's EF retry strategy does. Also runs the API's own search, which must never fail.
/// </summary>
async Task<(int Queries, int Errors, int Orphans, HashSet<(int Catalog, int Tokens)> Snapshots, int Retries)> SearchWhile(IServiceProvider provider, CancellationToken stop)
{
    int queries = 0, errors = 0, orphans = 0, retries = 0;
    var seen = new HashSet<(int, int)>();
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    while (!stop.IsCancellationRequested)
    {
        try
        {
            await using var cmd = new SqlCommand("""
                SELECT (SELECT COUNT(*) FROM dbo.GameSearchCatalog), (SELECT COUNT(*) FROM dbo.GameSearchToken),
                       (SELECT COUNT(*) FROM dbo.GameSearchToken t WHERE NOT EXISTS (SELECT 1 FROM dbo.GameSearchCatalog g WHERE g.BggId = t.BggId)),
                       (SELECT COUNT(*) FROM dbo.GameSearchCatalog WHERE NormalizedName LIKE N'dragon%')
                """, c) { CommandTimeout = 60 };
            await using var r = await cmd.ExecuteReaderAsync(CancellationToken.None);
            await r.ReadAsync();
            seen.Add((r.GetInt32(0), r.GetInt32(1)));
            orphans += r.GetInt32(2);
            queries++;
        }
        catch (SqlException ex) when (ex.Number == 1205) { retries++; }
        catch (SqlException ex) { errors++; Console.WriteLine($"      leitura falhou: erro {ex.Number}: {ex.Message.Split('.')[0]}"); }
        try
        {
            await using var scope = provider.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IGameSearchCatalogRepository>();
            if (await repo.CountAsync("dragon") <= 0 || (await repo.SearchAsync("dragon", 0, 10)).Count == 0) errors++;
            queries++;
        }
        catch (Exception ex) { errors++; Console.WriteLine($"      pesquisa da API falhou: {ex.GetType().Name}: {ex.Message.Split('.')[0]}"); }
    }
    return (queries, errors, orphans, seen, retries);
}

/// <summary>Holds the catalogue lock in shared mode, as an enrichment commit does, for a while.</summary>
async Task HoldSharedLock(TimeSpan duration)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
    await using (var cmd = new SqlCommand("DECLARE @r int; EXEC @r = sp_getapplock @Resource = 'MeepleBoard:catalog', @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 5000; IF @r < 0 THROW 51000, 'no lock', 1;", c, tx))
        await cmd.ExecuteNonQueryAsync();
    await Task.Delay(duration);
    await tx.CommitAsync();
}

static byte[] Dump(int count, int seed, int extra)
{
    // Real column layout of boardgames_ranks.csv; ids fixed (seed 1) so dumps share games; names with accents and quotes.
    string[] words = ("the of and a in to dragon castle quest legends city empire island war space trains ticket ride realm lost ruins " +
                      "spirit root crew mission deep sea adventure café château señor über königsberg expansion edition deluxe big box " +
                      "second anniversary chronicles saga rise fall age steam iron wild frontier").Split(' ');
    var ids = new Random(1).GetItems(Enumerable.Range(1, 460_000).ToArray(), count * 2).Distinct().Take(count).ToList();
    ids.AddRange(Enumerable.Range(500_000, extra));
    ids.Sort();
    var random = new Random(seed);
    var sb = new StringBuilder("id,name,yearpublished,rank,bayesaverage,average,usersrated,is_expansion,abstracts_rank,cgs_rank,childrensgames_rank,familygames_rank,partygames_rank,strategygames_rank,thematic_rank,wargames_rank\r\n");
    var rank = 0;
    foreach (var id in ids)
    {
        var name = string.Join(' ', Enumerable.Range(0, random.Next(1, 6)).Select(_ => { var w = random.GetItems(words, 1)[0]; return char.ToUpperInvariant(w[0]) + w[1..]; }));
        if (random.NextDouble() < 0.1) name = $"\"{name}: \"\"{random.GetItems(words, 1)[0]}\"\"\"";
        var rated = random.NextDouble() < 0.6 ? random.Next(0, 5000) : 0;
        sb.Append(id).Append(',').Append(name).Append(',').Append(random.Next(1950, 2027)).Append(',')
          .Append(rated >= 30 ? ++rank : 0).Append(",0,").Append(rated > 0 ? (random.NextDouble() * 9 + 1).ToString("F5", System.Globalization.CultureInfo.InvariantCulture) : "0")
          .Append(',').Append(rated).Append(',').Append(random.NextDouble() < 0.3 ? 1 : 0).Append(",,,,,,,,\r\n");
    }
    return new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
}

static byte[] Zip(byte[] csv)
{
    using var ms = new MemoryStream();
    using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
    {
        using var s = zip.CreateEntry("boardgames_ranks.csv", CompressionLevel.Optimal).Open();
        s.Write(csv);
    }
    return ms.ToArray();
}

static string FindRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, ".device-tests"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException(".device-tests not found");
}

/// <summary>Hangfire stand-in: records what would be queued; the checks run the work themselves.</summary>
sealed class RecordingJobs : IBackgroundJobClient
{
    public List<Guid> Runs { get; } = [];
    public string Create(Job job, IState state)
    {
        if (job.Method.Name == "RunAsync") Runs.Add((Guid)job.Args[0]);
        return Guid.NewGuid().ToString("N");
    }
    public bool ChangeState(string jobId, IState state, string expectedState) => true;
}

sealed class Faults
{
    public (int Batches, CancellationTokenSource Source)? CancelAfterBatches;
    public bool FailBuild;
    public int Batches;
}

/// <summary>The real repository with injectable interruptions (instance stopping mid-staging) and build failures.</summary>
sealed class FaultyRepository(CatalogImportRepository inner, Faults faults) : ICatalogImportRepository
{
    public Task<bool> StageBatchAsync(Guid runId, Guid workerToken, IReadOnlyCollection<CatalogDumpRow> rows, int stagedLinesAfter, CancellationToken ct = default)
    {
        if (faults.CancelAfterBatches is { } c && ++faults.Batches >= c.Batches) { faults.Batches = 0; c.Source.Cancel(); }
        return inner.StageBatchAsync(runId, workerToken, rows, stagedLinesAfter, ct);
    }
    public Task<bool> BuildShadowAsync(Guid runId, Guid workerToken, CancellationToken ct = default) =>
        faults.FailBuild ? throw new CatalogImportException("forced_build_failure") : inner.BuildShadowAsync(runId, workerToken, ct);

    public Task<CatalogImportRun?> GetRunAsync(Guid runId, CancellationToken ct = default) => inner.GetRunAsync(runId, ct);
    public Task<List<CatalogImportRun>> ListRunsAsync(int limit, CancellationToken ct = default) => inner.ListRunsAsync(limit, ct);
    public Task<CatalogImportRun?> FindBySha256Async(string sha256, CancellationToken ct = default) => inner.FindBySha256Async(sha256, ct);
    public Task<CatalogState> GetStateAsync(CancellationToken ct = default) => inner.GetStateAsync(ct);
    public Task<List<AdminAuditEntry>> ListAuditAsync(int limit, CancellationToken ct = default) => inner.ListAuditAsync(limit, ct);
    public Task CreateRunAsync(CatalogImportRun run, byte[] file, AdminAuditEntry audit, CancellationToken ct = default) => inner.CreateRunAsync(run, file, audit, ct);
    public Task<CatalogImportRun?> ClaimAsync(Guid runId, Guid workerToken, TimeSpan staleAfter, CancellationToken ct = default) => inner.ClaimAsync(runId, workerToken, staleAfter, ct);
    public Task<byte[]?> GetFileAsync(Guid runId, CancellationToken ct = default) => inner.GetFileAsync(runId, ct);
    public Task<bool> HeartbeatAsync(Guid runId, Guid workerToken, CancellationToken ct = default) => inner.HeartbeatAsync(runId, workerToken, ct);
    public Task<bool> MarkStagedAsync(Guid runId, Guid workerToken, CancellationToken ct = default) => inner.MarkStagedAsync(runId, workerToken, ct);
    public Task MarkFailedAsync(Guid runId, Guid? workerToken, string errorCode, CancellationToken ct = default) => inner.MarkFailedAsync(runId, workerToken, errorCode, ct);
    public Task PublishAsync(Guid runId, Guid actorUserId, CancellationToken ct = default) => inner.PublishAsync(runId, actorUserId, ct);
    public Task RollbackAsync(Guid actorUserId, CancellationToken ct = default) => inner.RollbackAsync(actorUserId, ct);
    public Task DiscardPreviousAsync(Guid actorUserId, CancellationToken ct = default) => inner.DiscardPreviousAsync(actorUserId, ct);
    public Task CancelAsync(Guid runId, Guid actorUserId, CancellationToken ct = default) => inner.CancelAsync(runId, actorUserId, ct);
    public Task ResumeAsync(Guid runId, Guid actorUserId, CancellationToken ct = default) => inner.ResumeAsync(runId, actorUserId, ct);
    public Task<int> PurgeStagingAsync(Guid runId, CancellationToken ct = default) => inner.PurgeStagingAsync(runId, ct);
    public Task<List<Guid>> FindInterruptedAsync(TimeSpan staleAfter, CancellationToken ct = default) => inner.FindInterruptedAsync(staleAfter, ct);
    public Task AuditAsync(AdminAuditEntry entry, CancellationToken ct = default) => inner.AuditAsync(entry, ct);
    public Task<Dictionary<Guid, string>> GetUserNamesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default) => inner.GetUserNamesAsync(userIds, ct);
    public Task<int> RebuildTokensAtomicallyAsync(CancellationToken ct = default) => inner.RebuildTokensAtomicallyAsync(ct);
}
