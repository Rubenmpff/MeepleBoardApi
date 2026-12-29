using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Infra.Data.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Data;
using static MeepleBoard.Infra.Data.Repositories.CatalogTables;

namespace MeepleBoard.Infra.Data.Repositories
{
    /// <summary>
    /// SQL Server storage of catalogue imports (see <see cref="ICatalogImportRepository"/> and <see cref="CatalogTables"/>).
    /// Status numbers follow <see cref="CatalogImportStatus"/>: 0 Queued, 1 Staging, 2 Building, 3 ReadyToPublish,
    /// 4 Published, 5 RolledBack, 6 Failed, 7 Cancelled.
    /// </summary>
    public sealed class CatalogImportRepository : ICatalogImportRepository
    {
        private const int MaximumTokenLength = 100;
        private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);
        private readonly MeepleBoardDbContext _context;

        public CatalogImportRepository(MeepleBoardDbContext context) => _context = context;

        // ---------------------------------------------------------------- reads

        public Task<CatalogImportRun?> GetRunAsync(Guid runId, CancellationToken ct = default) =>
            _context.CatalogImportRuns.AsNoTracking().FirstOrDefaultAsync(x => x.Id == runId, ct);

        public Task<List<CatalogImportRun>> ListRunsAsync(int limit, CancellationToken ct = default) =>
            _context.CatalogImportRuns.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(Math.Clamp(limit, 1, 100)).ToListAsync(ct);

        public Task<CatalogImportRun?> FindBySha256Async(string sha256, CancellationToken ct = default) =>
            _context.CatalogImportRuns.AsNoTracking().Where(x => x.Sha256 == sha256).OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);

        public Task<List<AdminAuditEntry>> ListAuditAsync(int limit, CancellationToken ct = default) =>
            _context.AdminAuditEntries.AsNoTracking().OrderByDescending(x => x.OccurredAt).Take(Math.Clamp(limit, 1, 200)).ToListAsync(ct);

        public async Task<Dictionary<Guid, string>> GetUserNamesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
        {
            var ids = userIds.Where(x => x != Guid.Empty).Distinct().ToList();
            if (ids.Count == 0) return [];
            return await _context.Users.AsNoTracking().Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.UserName ?? string.Empty, ct);
        }

        public async Task<CatalogState> GetStateAsync(CancellationToken ct = default)
        {
            var publication = await _context.CatalogPublications.AsNoTracking().FirstAsync(x => x.Id == 1, ct);
            var (connection, close) = await OpenAsync(ct);
            try
            {
                var live = await CountAsync(connection, null, Catalog, ct);
                var previous = publication.PreviousAvailable ? await CountAsync(connection, null, Catalog + Old, ct) : 0;
                return new CatalogState(live, previous, publication.PreviousAvailable, publication.LiveRunId, publication.PreviousRunId, publication.PublishedAt);
            }
            finally { if (close) await connection.CloseAsync(); }
        }

        // ---------------------------------------------------------------- upload

        public async Task CreateRunAsync(CatalogImportRun run, byte[] file, AdminAuditEntry audit, CancellationToken ct = default)
        {
            var strategy = _context.Database.CreateExecutionStrategy();
            try
            {
                await strategy.ExecuteAsync(async () =>
                {
                    _context.ChangeTracker.Clear();
                    await using var transaction = await _context.Database.BeginTransactionAsync(ct);
                    _context.CatalogImportRuns.Add(run);
                    _context.CatalogImportFiles.Add(new CatalogImportFile(run.Id, file));
                    _context.AdminAuditEntries.Add(audit);
                    await _context.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                });
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                throw new CatalogImportException("import_in_progress");
            }
            finally
            {
                _context.ChangeTracker.Clear();
            }
        }

        // ---------------------------------------------------------------- worker steps

        public async Task<CatalogImportRun?> ClaimAsync(Guid runId, Guid workerToken, TimeSpan staleAfter, CancellationToken ct = default)
        {
            var claimed = await _context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.CatalogImportRuns
                   SET WorkerToken = {workerToken}, HeartbeatAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(),
                       Status = CASE WHEN Status = 0 THEN 1 ELSE Status END
                 WHERE Id = {runId} AND Status IN (0, 1, 2)
                   AND (WorkerToken IS NULL OR WorkerToken = {workerToken} OR HeartbeatAt IS NULL
                        OR HeartbeatAt < DATEADD(SECOND, -{(int)staleAfter.TotalSeconds}, SYSUTCDATETIME()));
                """, ct);
            return claimed == 1 ? await GetRunAsync(runId, ct) : null;
        }

        public async Task<byte[]?> GetFileAsync(Guid runId, CancellationToken ct = default) =>
            await _context.CatalogImportFiles.AsNoTracking().Where(x => x.RunId == runId).Select(x => x.Content).FirstOrDefaultAsync(ct);

        public async Task<bool> HeartbeatAsync(Guid runId, Guid workerToken, CancellationToken ct = default) =>
            await _context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.CatalogImportRuns SET HeartbeatAt = SYSUTCDATETIME()
                 WHERE Id = {runId} AND WorkerToken = {workerToken} AND Status IN (1, 2);
                """, ct) == 1;

        public async Task<bool> StageBatchAsync(Guid runId, Guid workerToken, IReadOnlyCollection<CatalogDumpRow> rows, int stagedLinesAfter, CancellationToken ct = default)
        {
            var (connection, close) = await OpenAsync(ct);
            try
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await ExecuteAsync(connection, transaction, """
                    CREATE TABLE #CatalogRows (BggId INT NOT NULL PRIMARY KEY, Name NVARCHAR(500) NOT NULL, NormalizedName NVARCHAR(500) NOT NULL,
                      YearPublished INT NULL, IsExpansion BIT NOT NULL, AverageRating REAL NULL, RatingsCount INT NULL, BggRank INT NULL);
                    """, ct);
                if (rows.Count > 0)
                {
                    var table = new DataTable();
                    table.Columns.Add("BggId", typeof(int));
                    table.Columns.Add("Name", typeof(string));
                    table.Columns.Add("NormalizedName", typeof(string));
                    table.Columns.Add("YearPublished", typeof(int));
                    table.Columns.Add("IsExpansion", typeof(bool));
                    table.Columns.Add("AverageRating", typeof(double));
                    table.Columns.Add("RatingsCount", typeof(int));
                    table.Columns.Add("BggRank", typeof(int));
                    foreach (var row in rows.GroupBy(x => x.BggId).Select(x => x.Last()))
                        table.Rows.Add(row.BggId, row.Name, row.NormalizedName, (object?)row.YearPublished ?? DBNull.Value, row.IsExpansion,
                            (object?)row.AverageRating ?? DBNull.Value, (object?)row.RatingsCount ?? DBNull.Value, (object?)row.BggRank ?? DBNull.Value);
                    using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction) { DestinationTableName = "#CatalogRows", BulkCopyTimeout = 300 };
                    foreach (DataColumn column in table.Columns) bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                    await bulkCopy.WriteToServerAsync(table, ct);
                }
                await using var merge = new SqlCommand("""
                    MERGE dbo.CatalogImportRows AS t
                    USING #CatalogRows AS s ON t.RunId = @run AND t.BggId = s.BggId
                    WHEN MATCHED THEN UPDATE SET Name = s.Name, NormalizedName = s.NormalizedName, YearPublished = s.YearPublished, IsExpansion = s.IsExpansion,
                         AverageRating = s.AverageRating, RatingsCount = s.RatingsCount, BggRank = s.BggRank
                    WHEN NOT MATCHED THEN INSERT (RunId, BggId, Name, NormalizedName, YearPublished, IsExpansion, AverageRating, RatingsCount, BggRank)
                         VALUES (@run, s.BggId, s.Name, s.NormalizedName, s.YearPublished, s.IsExpansion, s.AverageRating, s.RatingsCount, s.BggRank);
                    DROP TABLE #CatalogRows;
                    UPDATE dbo.CatalogImportRuns SET StagedLines = @lines, HeartbeatAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
                     WHERE Id = @run AND WorkerToken = @worker AND Status = 1;
                    SELECT @@ROWCOUNT;
                    """, connection, transaction) { CommandTimeout = 300 };
                merge.Parameters.Add(new SqlParameter("@run", SqlDbType.UniqueIdentifier) { Value = runId });
                merge.Parameters.Add(new SqlParameter("@worker", SqlDbType.UniqueIdentifier) { Value = workerToken });
                merge.Parameters.Add(new SqlParameter("@lines", SqlDbType.Int) { Value = stagedLinesAfter });
                var owned = (int)(await merge.ExecuteScalarAsync(ct))! == 1;
                if (!owned) { await transaction.RollbackAsync(ct); return false; }
                await transaction.CommitAsync(ct);
                return true;
            }
            finally { if (close) await connection.CloseAsync(); }
        }

        public async Task<bool> MarkStagedAsync(Guid runId, Guid workerToken, CancellationToken ct = default)
        {
            // One statement batch, so it is atomic without a client transaction (and safe to retry).
            var moved = await _context.Database.ExecuteSqlInterpolatedAsync($"""
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                UPDATE dbo.CatalogImportRuns SET Status = 2, StagedAt = SYSUTCDATETIME(), HeartbeatAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
                 WHERE Id = {runId} AND WorkerToken = {workerToken} AND Status = 1;
                IF @@ROWCOUNT = 1 DELETE FROM dbo.CatalogImportFiles WHERE RunId = {runId};
                COMMIT;
                SELECT 1;
                """, ct);
            var run = await GetRunAsync(runId, ct);
            return run is { Status: CatalogImportStatus.Building } && run.WorkerToken == workerToken;
        }

        public async Task<bool> BuildShadowAsync(Guid runId, Guid workerToken, CancellationToken ct = default)
        {
            var (connection, close) = await OpenAsync(ct);
            try
            {
                if (!await HeartbeatAsync(runId, workerToken, ct)) return false;
                // The shadow tables are rebuilt from scratch each time, so this step can always be repeated.
                await CloneAsync(connection, null, Catalog, Catalog + Next, ct);
                await CloneAsync(connection, null, Tokens, Tokens + Next, ct);
                await using (var fill = new SqlCommand($"""
                    INSERT {Name(Catalog + Next)} WITH (TABLOCK)
                           (Id, BggId, Name, NormalizedName, YearPublished, ThumbnailUrl, IsExpansion, MinPlayers, MaxPlayers, IsCooperative, SupportsCampaign,
                            AverageRating, RatingsCount, BggRank, CreatedAt, LastSyncedAt, DetailsSyncedAt)
                    SELECT COALESCE(l.Id, NEWID()), s.BggId, s.Name, s.NormalizedName, s.YearPublished, COALESCE(l.ThumbnailUrl, N''), s.IsExpansion, l.MinPlayers, l.MaxPlayers,
                           COALESCE(l.IsCooperative, 0), COALESCE(l.SupportsCampaign, 0), s.AverageRating, s.RatingsCount, s.BggRank,
                           COALESCE(l.CreatedAt, SYSUTCDATETIME()), SYSUTCDATETIME(), l.DetailsSyncedAt
                      FROM dbo.CatalogImportRows s LEFT JOIN {Name(Catalog)} l ON l.BggId = s.BggId
                     WHERE s.RunId = @run
                    UNION ALL
                    SELECT l.Id, l.BggId, l.Name, l.NormalizedName, l.YearPublished, l.ThumbnailUrl, l.IsExpansion, l.MinPlayers, l.MaxPlayers, l.IsCooperative,
                           l.SupportsCampaign, l.AverageRating, l.RatingsCount, l.BggRank, l.CreatedAt, l.LastSyncedAt, l.DetailsSyncedAt
                      FROM {Name(Catalog)} l
                     WHERE NOT EXISTS (SELECT 1 FROM dbo.CatalogImportRows s WHERE s.RunId = @run AND s.BggId = l.BggId);
                    """, connection) { CommandTimeout = 900 })
                {
                    fill.Parameters.Add(new SqlParameter("@run", SqlDbType.UniqueIdentifier) { Value = runId });
                    await fill.ExecuteNonQueryAsync(ct);
                }
                if (!await HeartbeatAsync(runId, workerToken, ct)) return false;
                var tokens = await WriteTokensAsync(connection, null, Catalog + Next, Tokens + Next, MaximumTokenLength, ct);

                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                await using var finish = new SqlCommand($"""
                    DECLARE @new INT = (SELECT COUNT(*) FROM dbo.CatalogImportRows s WHERE s.RunId = @run AND NOT EXISTS (SELECT 1 FROM {Name(Catalog)} l WHERE l.BggId = s.BggId));
                    DECLARE @staged INT = (SELECT COUNT(*) FROM dbo.CatalogImportRows WHERE RunId = @run);
                    DECLARE @rows INT = (SELECT COUNT(*) FROM {Name(Catalog + Next)});
                    UPDATE dbo.CatalogImportRuns
                       SET Status = 3, ReadyAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), WorkerToken = NULL, HeartbeatAt = NULL,
                           NewGames = @new, UpdatedGames = @staged - @new, KeptGames = @rows - @staged, CatalogRows = @rows, TokenRows = @tokens
                     WHERE Id = @run AND WorkerToken = @worker AND Status = 2;
                    IF @@ROWCOUNT = 1
                        INSERT dbo.AdminAuditEntries (Id, OccurredAt, ActorUserId, Action, TargetType, TargetId, Outcome, Details)
                        VALUES (NEWID(), SYSUTCDATETIME(), '00000000-0000-0000-0000-000000000000', 'catalog.import.ready', 'CatalogImportRun', @run, 'ok',
                                CONCAT('rows=', @rows, ';new=', @new, ';updated=', @staged - @new, ';kept=', @rows - @staged, ';tokens=', @tokens));
                    SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.CatalogImportRuns WHERE Id = @run AND Status = 3) THEN 1 ELSE 0 END;
                    """, connection, transaction) { CommandTimeout = 300 };
                finish.Parameters.Add(new SqlParameter("@run", SqlDbType.UniqueIdentifier) { Value = runId });
                finish.Parameters.Add(new SqlParameter("@worker", SqlDbType.UniqueIdentifier) { Value = workerToken });
                finish.Parameters.Add(new SqlParameter("@tokens", SqlDbType.Int) { Value = tokens });
                var ready = (int)(await finish.ExecuteScalarAsync(ct))! == 1;
                if (!ready) { await transaction.RollbackAsync(ct); return false; }
                await transaction.CommitAsync(ct);
                return true;
            }
            finally { if (close) await connection.CloseAsync(); }
        }

        public async Task MarkFailedAsync(Guid runId, Guid? workerToken, string errorCode, CancellationToken ct = default)
        {
            var code = errorCode.Length > 64 ? errorCode[..64] : errorCode;
            await _context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE dbo.CatalogImportRuns
                   SET Status = 6, ErrorCode = {code}, ActiveSlot = NULL, WorkerToken = NULL, HeartbeatAt = NULL, FinishedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
                 WHERE Id = {runId} AND Status IN (0, 1, 2, 3) AND ({workerToken} IS NULL OR WorkerToken = {workerToken});
                IF @@ROWCOUNT = 1
                    INSERT dbo.AdminAuditEntries (Id, OccurredAt, ActorUserId, Action, TargetType, TargetId, Outcome, Details)
                    VALUES (NEWID(), SYSUTCDATETIME(), '00000000-0000-0000-0000-000000000000', 'catalog.import.failed', 'CatalogImportRun', {runId}, 'failed', {code});
                """, ct);
        }

        // ---------------------------------------------------------------- publication (one transaction each)

        public async Task PublishAsync(Guid runId, Guid actorUserId, CancellationToken ct = default)
        {
            await InCatalogTransactionAsync(async (connection, transaction) =>
            {
                var expected = await ScalarAsync<int?>(connection, transaction,
                    "SELECT CatalogRows FROM dbo.CatalogImportRuns WITH (UPDLOCK, HOLDLOCK) WHERE Id = @run AND Status = 3;", ct, ("@run", runId));
                if (expected is null) throw new CatalogImportException("not_ready");
                var expectedTokens = await ScalarAsync<int>(connection, transaction, "SELECT TokenRows FROM dbo.CatalogImportRuns WHERE Id = @run;", ct, ("@run", runId));
                // The shadow must be exactly what was built and reviewed.
                if (await CountAsync(connection, transaction, Catalog + Next, ct) != expected || await CountAsync(connection, transaction, Tokens + Next, ct) != expectedTokens)
                    throw new CatalogImportException("shadow_changed");
                // Details enriched in the public catalogue after the shadow was built are carried over (the dump has no details).
                await ExecuteAsync(connection, transaction, $"""
                    UPDATE n SET ThumbnailUrl = l.ThumbnailUrl, MinPlayers = l.MinPlayers, MaxPlayers = l.MaxPlayers, IsCooperative = l.IsCooperative,
                                 SupportsCampaign = l.SupportsCampaign, DetailsSyncedAt = l.DetailsSyncedAt
                      FROM {Name(Catalog + Next)} n JOIN {Name(Catalog)} l ON l.BggId = n.BggId
                     WHERE l.DetailsSyncedAt IS NOT NULL AND (n.DetailsSyncedAt IS NULL OR l.DetailsSyncedAt > n.DetailsSyncedAt);
                    """, ct);
                await CloneAsync(connection, transaction, Catalog, Catalog + Old, ct);
                await CloneAsync(connection, transaction, Tokens, Tokens + Old, ct);
                await ExecuteAsync(connection, transaction, string.Concat(
                    Switch(Catalog, Catalog + Old), Switch(Catalog + Next, Catalog),
                    Switch(Tokens, Tokens + Old), Switch(Tokens + Next, Tokens)), ct, 180);
                var done = await ScalarAsync<int>(connection, transaction, """
                    UPDATE dbo.CatalogPublication SET PreviousRunId = LiveRunId, LiveRunId = @run, PreviousAvailable = 1, PublishedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME() WHERE Id = 1;
                    UPDATE dbo.CatalogImportRuns SET Status = 4, PublishedAt = SYSUTCDATETIME(), FinishedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME(), ActiveSlot = NULL
                     WHERE Id = @run AND Status = 3;
                    SELECT @@ROWCOUNT;
                    """, ct, ("@run", runId));
                if (done != 1) throw new CatalogImportException("not_ready");
                await InsertAuditAsync(connection, transaction, new AdminAuditEntry(actorUserId, "catalog.publish", "CatalogImportRun", runId, "ok", $"rows={expected}"), ct);
            }, "publish_failed", ct);
        }

        public async Task RollbackAsync(Guid actorUserId, CancellationToken ct = default)
        {
            await InCatalogTransactionAsync(async (connection, transaction) =>
            {
                await RefuseWhileImportActiveAsync(connection, transaction, ct);
                var liveRun = await ScalarAsync<Guid?>(connection, transaction,
                    "SELECT LiveRunId FROM dbo.CatalogPublication WITH (UPDLOCK, HOLDLOCK) WHERE Id = 1 AND PreviousAvailable = 1;", ct);
                if (liveRun is null || !await ExistsAsync(connection, transaction, Catalog + Old, ct) || !await ExistsAsync(connection, transaction, Tokens + Old, ct))
                    throw new CatalogImportException("no_previous");
                await CloneAsync(connection, transaction, Catalog, Catalog + Swap, ct);
                await CloneAsync(connection, transaction, Tokens, Tokens + Swap, ct);
                await ExecuteAsync(connection, transaction, string.Concat(
                    Switch(Catalog, Catalog + Swap), Switch(Catalog + Old, Catalog),
                    Switch(Tokens, Tokens + Swap), Switch(Tokens + Old, Tokens),
                    $"DROP TABLE {Name(Catalog + Swap)}; DROP TABLE {Name(Tokens + Swap)};"), ct, 180);
                await ScalarAsync<int>(connection, transaction, """
                    UPDATE dbo.CatalogImportRuns SET Status = 5, RolledBackAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME() WHERE Id = @live AND Status = 4;
                    UPDATE dbo.CatalogPublication SET LiveRunId = PreviousRunId, PreviousRunId = NULL, PreviousAvailable = 0, PublishedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME() WHERE Id = 1;
                    SELECT 1;
                    """, ct, ("@live", liveRun.Value));
                await InsertAuditAsync(connection, transaction, new AdminAuditEntry(actorUserId, "catalog.rollback", "CatalogImportRun", liveRun, "ok"), ct);
            }, "previous_incompatible", ct);
        }

        public async Task DiscardPreviousAsync(Guid actorUserId, CancellationToken ct = default)
        {
            await InCatalogTransactionAsync(async (connection, transaction) =>
            {
                await RefuseWhileImportActiveAsync(connection, transaction, ct);
                var previousRun = await ScalarAsync<Guid?>(connection, transaction,
                    "SELECT COALESCE(PreviousRunId, '00000000-0000-0000-0000-000000000000') FROM dbo.CatalogPublication WITH (UPDLOCK, HOLDLOCK) WHERE Id = 1 AND PreviousAvailable = 1;", ct);
                if (previousRun is null) throw new CatalogImportException("no_previous");
                foreach (var table in new[] { Catalog + Old, Tokens + Old })
                    if (await ExistsAsync(connection, transaction, table, ct)) await ExecuteAsync(connection, transaction, $"TRUNCATE TABLE {Name(table)};", ct);
                await ExecuteAsync(connection, transaction, "UPDATE dbo.CatalogPublication SET PreviousRunId = NULL, PreviousAvailable = 0, UpdatedAt = SYSUTCDATETIME() WHERE Id = 1;", ct);
                await InsertAuditAsync(connection, transaction, new AdminAuditEntry(actorUserId, "catalog.previous.discard", "CatalogImportRun",
                    previousRun == Guid.Empty ? null : previousRun, "ok"), ct);
            }, "discard_failed", ct);
        }

        public async Task CancelAsync(Guid runId, Guid actorUserId, CancellationToken ct = default)
        {
            var (connection, close) = await OpenAsync(ct);
            try
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                var previousStatus = await ScalarAsync<int?>(connection, transaction, """
                    DECLARE @was TABLE (Status INT);
                    UPDATE dbo.CatalogImportRuns SET Status = 7, ActiveSlot = NULL, WorkerToken = NULL, HeartbeatAt = NULL, FinishedAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
                    OUTPUT deleted.Status INTO @was
                     WHERE Id = @run AND Status IN (0, 1, 2, 3, 6);
                    DELETE FROM dbo.CatalogImportFiles WHERE RunId = @run;
                    SELECT Status FROM @was;
                    """, ct, ("@run", runId));
                if (previousStatus is null) throw new CatalogImportException("invalid_state");
                // A built shadow belongs to this run only while it held the active slot (ready to publish).
                if (previousStatus == 3 && await ExistsAsync(connection, transaction, Catalog + Next, ct))
                    await ExecuteAsync(connection, transaction, $"TRUNCATE TABLE {Name(Catalog + Next)}; IF OBJECT_ID(N'dbo.GameSearchToken_Next', N'U') IS NOT NULL TRUNCATE TABLE {Name(Tokens + Next)};", ct);
                await InsertAuditAsync(connection, transaction, new AdminAuditEntry(actorUserId, "catalog.import.cancel", "CatalogImportRun", runId, "ok"), ct);
                await transaction.CommitAsync(ct);
            }
            finally { if (close) await connection.CloseAsync(); }
        }

        public async Task ResumeAsync(Guid runId, Guid actorUserId, CancellationToken ct = default)
        {
            var (connection, close) = await OpenAsync(ct);
            try
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                int? resumed;
                try
                {
                    resumed = await ScalarAsync<int?>(connection, transaction, """
                        DECLARE @now TABLE (Status INT);
                        UPDATE r SET ActiveSlot = 1, ErrorCode = NULL, WorkerToken = NULL, HeartbeatAt = NULL, FinishedAt = NULL, UpdatedAt = SYSUTCDATETIME(),
                               Status = CASE WHEN r.StagedAt IS NOT NULL THEN 2 ELSE 0 END
                        OUTPUT inserted.Status INTO @now
                          FROM dbo.CatalogImportRuns r
                         WHERE r.Id = @run AND r.Status IN (3, 6)
                           AND (r.StagedAt IS NOT NULL OR EXISTS (SELECT 1 FROM dbo.CatalogImportFiles f WHERE f.RunId = r.Id));
                        SELECT Status FROM @now;
                        """, ct, ("@run", runId));
                }
                catch (SqlException ex) when (ex.Number is 2601 or 2627)
                {
                    throw new CatalogImportException("import_in_progress");
                }
                if (resumed is null)
                {
                    var exists = await ScalarAsync<int?>(connection, transaction, "SELECT Status FROM dbo.CatalogImportRuns WHERE Id = @run;", ct, ("@run", runId));
                    throw new CatalogImportException(exists is 6 ? "file_missing" : exists is null ? "run_not_found" : "invalid_state", exists is null ? 404 : 409);
                }
                await InsertAuditAsync(connection, transaction, new AdminAuditEntry(actorUserId, "catalog.import.resume", "CatalogImportRun", runId, "ok"), ct);
                await transaction.CommitAsync(ct);
            }
            finally { if (close) await connection.CloseAsync(); }
        }

        public async Task<int> PurgeStagingAsync(Guid runId, CancellationToken ct = default)
        {
            var total = 0;
            while (true)
            {
                var deleted = await _context.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE TOP (20000) r FROM dbo.CatalogImportRows r
                     WHERE r.RunId = {runId} AND EXISTS (SELECT 1 FROM dbo.CatalogImportRuns x WHERE x.Id = {runId} AND x.Status IN (4, 5, 7));
                    """, ct);
                total += deleted;
                if (deleted == 0) return total;
            }
        }

        public async Task<List<Guid>> FindInterruptedAsync(TimeSpan staleAfter, CancellationToken ct = default)
        {
            var limit = DateTime.UtcNow - staleAfter;
            return await _context.CatalogImportRuns.AsNoTracking()
                .Where(x => (x.Status == CatalogImportStatus.Queued || x.Status == CatalogImportStatus.Staging || x.Status == CatalogImportStatus.Building)
                            && (x.HeartbeatAt == null || x.HeartbeatAt < limit))
                .Select(x => x.Id).ToListAsync(ct);
        }

        public async Task AuditAsync(AdminAuditEntry entry, CancellationToken ct = default)
        {
            var (connection, close) = await OpenAsync(ct);
            try { await InsertAuditAsync(connection, null, entry, ct); }
            finally { if (close) await connection.CloseAsync(); }
        }

        public async Task<int> RebuildTokensAtomicallyAsync(CancellationToken ct = default)
        {
            var count = 0;
            await InCatalogTransactionAsync(async (connection, transaction) =>
            {
                await CloneAsync(connection, transaction, Tokens, Tokens + Swap, ct);
                count = await WriteTokensAsync(connection, transaction, Catalog, Tokens + Swap, MaximumTokenLength, ct);
                // Readers see the previous tokens or the new ones, never an empty or partial index.
                // Metadata only: the live table is emptied and refilled by switching the complete new set in, in one commit.
                await ExecuteAsync(connection, transaction, string.Concat(
                    $"TRUNCATE TABLE {Name(Tokens)};", Switch(Tokens + Swap, Tokens), $"DROP TABLE {Name(Tokens + Swap)};"), ct, 180);
            }, "rebuild_failed", ct);
            return count;
        }

        // ---------------------------------------------------------------- helpers

        private async Task<(SqlConnection Connection, bool Close)> OpenAsync(CancellationToken ct)
        {
            if (_context.Database.GetDbConnection() is not SqlConnection connection)
                throw new InvalidOperationException("Catalogue imports require SQL Server.");
            if (connection.State == ConnectionState.Open) return (connection, false);
            await connection.OpenAsync(ct);
            return (connection, true);
        }

        /// <summary>
        /// Runs <paramref name="work"/> in one transaction holding the exclusive catalogue lock. Any failure rolls
        /// everything back (catalogue, tokens, run status and audit); unknown SQL errors become <paramref name="failureCode"/>.
        /// </summary>
        private async Task InCatalogTransactionAsync(Func<SqlConnection, SqlTransaction, Task> work, string failureCode, CancellationToken ct)
        {
            var (connection, close) = await OpenAsync(ct);
            try
            {
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                try
                {
                    await ExecuteAsync(connection, transaction, "SET XACT_ABORT ON; SET LOCK_TIMEOUT 60000;", ct);
                    await AcquireLockAsync(connection, transaction, exclusive: true, LockTimeout, ct);
                    await work(connection, transaction);
                    await transaction.CommitAsync(ct);
                }
                catch (CatalogImportException)
                {
                    await SafeRollbackAsync(transaction);
                    throw;
                }
                catch (SqlException ex)
                {
                    await SafeRollbackAsync(transaction);
                    throw new CatalogImportException(ex.Number == 1222 ? "catalog_busy" : failureCode);
                }
                catch
                {
                    await SafeRollbackAsync(transaction);
                    throw;
                }
            }
            finally { if (close) await connection.CloseAsync(); }
        }

/// <summary>
        /// Restoring or discarding the previous catalogue while an import is staged or built would leave that import's
        /// shadow based on a catalogue that is no longer public; the admin publishes or cancels it first.
        /// </summary>
        private static async Task RefuseWhileImportActiveAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken ct)
        {
            if (await ScalarAsync<int>(connection, transaction, "SELECT COUNT(*) FROM dbo.CatalogImportRuns WITH (UPDLOCK, HOLDLOCK) WHERE ActiveSlot IS NOT NULL;", ct) > 0)
                throw new CatalogImportException("import_in_progress");
        }

                private static async Task SafeRollbackAsync(SqlTransaction transaction)
        {
            try { if (transaction.Connection is not null) await transaction.RollbackAsync(); } catch (InvalidOperationException) { } catch (SqlException) { }
        }

        private static async Task<T> ScalarAsync<T>(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
        {
            await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 300 };
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            var result = await command.ExecuteScalarAsync(ct);
            if (result is null or DBNull) return default!;
            var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)(type == typeof(Guid) ? result : Convert.ChangeType(result, type));
        }

        private static async Task InsertAuditAsync(SqlConnection connection, SqlTransaction? transaction, AdminAuditEntry entry, CancellationToken ct)
        {
            await using var command = new SqlCommand("""
                INSERT dbo.AdminAuditEntries (Id, OccurredAt, ActorUserId, Action, TargetType, TargetId, Outcome, Details)
                VALUES (@id, @at, @actor, @action, @targetType, @targetId, @outcome, @details);
                """, connection, transaction);
            command.Parameters.Add(new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = entry.Id });
            command.Parameters.Add(new SqlParameter("@at", SqlDbType.DateTime2) { Value = entry.OccurredAt });
            command.Parameters.Add(new SqlParameter("@actor", SqlDbType.UniqueIdentifier) { Value = entry.ActorUserId });
            command.Parameters.Add(new SqlParameter("@action", SqlDbType.VarChar, 64) { Value = entry.Action });
            command.Parameters.Add(new SqlParameter("@targetType", SqlDbType.VarChar, 64) { Value = entry.TargetType });
            command.Parameters.Add(new SqlParameter("@targetId", SqlDbType.UniqueIdentifier) { Value = (object?)entry.TargetId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter("@outcome", SqlDbType.VarChar, 32) { Value = entry.Outcome });
            command.Parameters.Add(new SqlParameter("@details", SqlDbType.NVarChar, AdminAuditEntry.MaxDetails) { Value = (object?)entry.Details ?? DBNull.Value });
            await command.ExecuteNonQueryAsync(ct);
        }
    }
}
