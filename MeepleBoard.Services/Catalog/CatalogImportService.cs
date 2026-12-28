using Hangfire;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.ExternalServices.Interfaces;
using MeepleBoard.Services.Job;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeepleBoard.Services.Catalog
{
    /// <summary>What a worker pass ended with.</summary>
    public enum CatalogImportPass
    {
        /// <summary>Nothing left for a worker: ready to publish, failed, or no longer active.</summary>
        Finished,
        /// <summary>Another worker holds the run with a fresh heartbeat; look again once it could be stale.</summary>
        HeldElsewhere,
    }

    public interface ICatalogImportService
    {
        Task<CatalogImportRun> UploadAsync(Stream content, string fileName, Guid actorUserId, CancellationToken ct = default);
        Task<CatalogImportRun?> GetAsync(Guid runId, CancellationToken ct = default);
        Task<List<CatalogImportRun>> ListAsync(int limit, CancellationToken ct = default);
        Task<CatalogState> GetStateAsync(CancellationToken ct = default);
        Task<List<AdminAuditEntry>> ListAuditAsync(int limit, CancellationToken ct = default);
        Task ResumeAsync(Guid runId, Guid actorUserId, CancellationToken ct = default);
        Task CancelAsync(Guid runId, Guid actorUserId, CancellationToken ct = default);
        Task PublishAsync(Guid runId, Guid actorUserId, CancellationToken ct = default);
        Task RollbackAsync(Guid actorUserId, CancellationToken ct = default);
        Task DiscardPreviousAsync(Guid actorUserId, CancellationToken ct = default);

        /// <summary>The worker: stages the file from its checkpoint, then builds the shadow catalogue.</summary>
        Task<CatalogImportPass> ProcessAsync(Guid runId, CancellationToken ct = default);
        Task PurgeAsync(Guid runId, CancellationToken ct = default);

        /// <summary>Queues every run left active by a stopped instance (called on start-up, without any screen open).</summary>
        Task<int> RecoverAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// Admin-driven import of the BGG ranks dump: upload → staging → shadow build → explicit publication, with
    /// rollback to the previous catalogue. Every state change is audited in the same transaction as the change.
    /// </summary>
    public sealed class CatalogImportService : ICatalogImportService
    {
        private const int WorkerAttempts = 3;
        private readonly ICatalogImportRepository _repository;
        private readonly IBggGameCatalogImportService _reader;
        private readonly IBackgroundJobClient _jobs;
        private readonly IServiceScopeFactory _scopes;
        private readonly CatalogImportOptions _options;
        private readonly ILogger<CatalogImportService> _logger;

        public CatalogImportService(
            ICatalogImportRepository repository,
            IBggGameCatalogImportService reader,
            IBackgroundJobClient jobs,
            IServiceScopeFactory scopes,
            IOptions<CatalogImportOptions> options,
            ILogger<CatalogImportService> logger)
        {
            _repository = repository;
            _reader = reader;
            _jobs = jobs;
            _scopes = scopes;
            _options = options.Value;
            _logger = logger;
        }

        private TimeSpan StaleAfter => TimeSpan.FromSeconds(_options.StaleAfterSeconds);

        // ------------------------------------------------------------ admin actions

        public async Task<CatalogImportRun> UploadAsync(Stream content, string fileName, Guid actorUserId, CancellationToken ct = default)
        {
            var name = SafeFileName(fileName);
            CatalogDumpInspection inspection;
            try
            {
                inspection = _reader.Inspect(content, _options, ct);
            }
            catch (CatalogImportException ex)
            {
                await _repository.AuditAsync(new AdminAuditEntry(actorUserId, "catalog.import.upload", "CatalogImportRun", null, "rejected", $"{ex.Code};file={name}"), ct);
                throw;
            }

            var existing = await _repository.FindBySha256Async(inspection.Sha256, ct);
            if (existing is not null)
            {
                switch (existing.Status)
                {
                    case CatalogImportStatus.Published:
                        // A rolled-back or cancelled file may be sent again on purpose; only the public one is refused.
                        await _repository.AuditAsync(new AdminAuditEntry(actorUserId, "catalog.import.upload", "CatalogImportRun", existing.Id, "rejected", "already_imported"), ct);
                        throw new CatalogImportException("already_imported");
                    case CatalogImportStatus.Queued:
                    case CatalogImportStatus.Staging:
                    case CatalogImportStatus.Building:
                    case CatalogImportStatus.ReadyToPublish:
                        throw new CatalogImportException("import_in_progress");
                    case CatalogImportStatus.Failed:
                        // The same file again: continue the failed run from its checkpoint instead of starting over.
                        try
                        {
                            await ResumeAsync(existing.Id, actorUserId, ct);
                            return (await _repository.GetRunAsync(existing.Id, ct))!;
                        }
                        catch (CatalogImportException ex) when (ex.Code == "file_missing")
                        {
                            break; // nothing to continue from: a new run below
                        }
                }
            }

            content.Position = 0;
            var bytes = new byte[content.Length];
            await content.ReadExactlyAsync(bytes, ct);
            var run = new CatalogImportRun(actorUserId, name, bytes.LongLength, inspection.Sha256, inspection.TotalLines, inspection.ValidRows, inspection.InvalidRows);
            await _repository.CreateRunAsync(run, bytes, new AdminAuditEntry(actorUserId, "catalog.import.upload", "CatalogImportRun", run.Id, "ok",
                $"file={name};bytes={bytes.LongLength};lines={inspection.TotalLines};valid={inspection.ValidRows};invalid={inspection.InvalidRows};sha256={inspection.Sha256}"), ct);
            Enqueue(run.Id);
            return run;
        }

        public Task<CatalogImportRun?> GetAsync(Guid runId, CancellationToken ct = default) => _repository.GetRunAsync(runId, ct);
        public Task<List<CatalogImportRun>> ListAsync(int limit, CancellationToken ct = default) => _repository.ListRunsAsync(limit, ct);
        public Task<CatalogState> GetStateAsync(CancellationToken ct = default) => _repository.GetStateAsync(ct);
        public Task<List<AdminAuditEntry>> ListAuditAsync(int limit, CancellationToken ct = default) => _repository.ListAuditAsync(limit, ct);

        public async Task ResumeAsync(Guid runId, Guid actorUserId, CancellationToken ct = default)
        {
            await _repository.ResumeAsync(runId, actorUserId, ct);
            Enqueue(runId);
        }

        public async Task CancelAsync(Guid runId, Guid actorUserId, CancellationToken ct = default)
        {
            await _repository.CancelAsync(runId, actorUserId, ct);
            _jobs.Enqueue<BggGameCatalogImportJob>(job => job.PurgeAsync(runId, CancellationToken.None));
        }

        public async Task PublishAsync(Guid runId, Guid actorUserId, CancellationToken ct = default)
        {
            await _repository.PublishAsync(runId, actorUserId, ct);
            _jobs.Enqueue<BggGameCatalogImportJob>(job => job.PurgeAsync(runId, CancellationToken.None));
        }

        public Task RollbackAsync(Guid actorUserId, CancellationToken ct = default) => _repository.RollbackAsync(actorUserId, ct);
        public Task DiscardPreviousAsync(Guid actorUserId, CancellationToken ct = default) => _repository.DiscardPreviousAsync(actorUserId, ct);

        // ------------------------------------------------------------ worker

        public async Task<CatalogImportPass> ProcessAsync(Guid runId, CancellationToken ct = default)
        {
            var workerToken = Guid.NewGuid();
            for (var attempt = 1; ; attempt++)
            {
                var run = await _repository.ClaimAsync(runId, workerToken, StaleAfter, ct);
                if (run is null)
                {
                    var current = await _repository.GetRunAsync(runId, ct);
                    return current?.Status is CatalogImportStatus.Queued or CatalogImportStatus.Staging or CatalogImportStatus.Building
                        ? CatalogImportPass.HeldElsewhere
                        : CatalogImportPass.Finished;
                }

                await using var heartbeat = CatalogImportHeartbeat.Start(_scopes, _options, runId, workerToken, _logger);
                try
                {
                    if (run.Status == CatalogImportStatus.Staging && !await StageAsync(run, workerToken, ct))
                        return CatalogImportPass.Finished; // the run was taken over or cancelled
                    if (!await _repository.BuildShadowAsync(runId, workerToken, ct))
                        return CatalogImportPass.Finished;
                    _logger.LogInformation("Importação do catálogo {RunId} pronta a publicar.", runId);
                    return CatalogImportPass.Finished;
                }
                catch (CatalogImportException ex)
                {
                    _logger.LogWarning("Importação do catálogo {RunId} falhou: {Code}.", runId, ex.Code);
                    await _repository.MarkFailedAsync(runId, workerToken, ex.Code, CancellationToken.None);
                    return CatalogImportPass.Finished;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // The instance is stopping: the heartbeat goes stale and recovery resumes from the checkpoint.
                    throw;
                }
                catch (Exception ex) when (attempt < WorkerAttempts)
                {
                    _logger.LogWarning(ex, "Importação do catálogo {RunId}: tentativa {Attempt} falhou; nova tentativa.", runId, attempt);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Importação do catálogo {RunId} falhou após {Attempts} tentativas.", runId, attempt);
                    await _repository.MarkFailedAsync(runId, workerToken, "worker_error", CancellationToken.None);
                    return CatalogImportPass.Finished;
                }
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt * attempt), ct);
            }
        }

        private async Task<bool> StageAsync(CatalogImportRun run, Guid workerToken, CancellationToken ct)
        {
            var file = await _repository.GetFileAsync(run.Id, ct) ?? throw new CatalogImportException("file_missing");
            using var content = new MemoryStream(file, writable: false);
            var batch = new List<CatalogDumpRow>(_options.BatchSize);
            var lastLine = run.StagedLines;
            foreach (var (line, row) in _reader.Read(content, _options, ct))
            {
                if (line <= run.StagedLines) continue; // already staged before an interruption
                lastLine = line;
                if (row is not null) batch.Add(row);
                if (batch.Count < _options.BatchSize) continue;
                if (!await _repository.StageBatchAsync(run.Id, workerToken, batch, lastLine, ct)) return false;
                batch.Clear();
            }
            if (!await _repository.StageBatchAsync(run.Id, workerToken, batch, lastLine, ct)) return false;
            return await _repository.MarkStagedAsync(run.Id, workerToken, ct);
        }

        public async Task PurgeAsync(Guid runId, CancellationToken ct = default)
        {
            var deleted = await _repository.PurgeStagingAsync(runId, ct);
            if (deleted > 0) _logger.LogInformation("Importação do catálogo {RunId}: {Rows} linhas de staging removidas.", runId, deleted);
        }

        public async Task<int> RecoverAsync(CancellationToken ct = default)
        {
            // Every active run, also the ones whose heartbeat is still fresh: the job looks again once it could be stale.
            var runs = await _repository.FindInterruptedAsync(TimeSpan.Zero, ct);
            foreach (var runId in runs)
            {
                Enqueue(runId);
                await _repository.AuditAsync(new AdminAuditEntry(Guid.Empty, "catalog.import.recover", "CatalogImportRun", runId, "queued"), ct);
            }
            return runs.Count;
        }

        private void Enqueue(Guid runId) =>
            _jobs.Enqueue<BggGameCatalogImportJob>(job => job.RunAsync(runId, CancellationToken.None));

        private static string SafeFileName(string fileName)
        {
            var name = Path.GetFileName(fileName ?? string.Empty);
            name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (name.Length == 0) name = "dump";
            return name.Length > 255 ? name[..255] : name;
        }
    }
}
