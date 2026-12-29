using MeepleBoard.Domain.Entities;

namespace MeepleBoard.Domain.Interfaces
{
    /// <summary>One validated line of the BGG ranks dump, ready for staging.</summary>
    public sealed record CatalogDumpRow(int BggId, string Name, string NormalizedName, int? YearPublished, bool IsExpansion, double? AverageRating, int? RatingsCount, int? BggRank);

    public sealed record CatalogState(int LiveGames, int PreviousGames, bool PreviousAvailable, Guid? LiveRunId, Guid? PreviousRunId, DateTime? PublishedAt);

    /// <summary>
    /// Storage of catalogue imports. Every state change is a conditional update (status and worker checked in the
    /// same statement), and the steps that touch the public catalogue run in one transaction with the run status
    /// and the audit entry.
    /// </summary>
    public interface ICatalogImportRepository
    {
        Task<CatalogImportRun?> GetRunAsync(Guid runId, CancellationToken ct = default);
        Task<List<CatalogImportRun>> ListRunsAsync(int limit, CancellationToken ct = default);
        /// <summary>Most recent run of this file, if any.</summary>
        Task<CatalogImportRun?> FindBySha256Async(string sha256, CancellationToken ct = default);
        Task<CatalogState> GetStateAsync(CancellationToken ct = default);
        Task<List<AdminAuditEntry>> ListAuditAsync(int limit, CancellationToken ct = default);

        /// <summary>Creates the run with its file and audit entry; refused with "import_in_progress" if another import is active.</summary>
        Task CreateRunAsync(CatalogImportRun run, byte[] file, AdminAuditEntry audit, CancellationToken ct = default);

        /// <summary>Takes the run for one worker, unless another worker sent a heartbeat within <paramref name="staleAfter"/>.</summary>
        Task<CatalogImportRun?> ClaimAsync(Guid runId, Guid workerToken, TimeSpan staleAfter, CancellationToken ct = default);
        Task<byte[]?> GetFileAsync(Guid runId, CancellationToken ct = default);
        /// <summary>Stages a batch and moves the resume point in one transaction; false if the worker lost the run.</summary>
        Task<bool> StageBatchAsync(Guid runId, Guid workerToken, IReadOnlyCollection<CatalogDumpRow> rows, int stagedLinesAfter, CancellationToken ct = default);
        Task<bool> HeartbeatAsync(Guid runId, Guid workerToken, CancellationToken ct = default);
        /// <summary>Staging complete: the file is deleted and the run moves to Building.</summary>
        Task<bool> MarkStagedAsync(Guid runId, Guid workerToken, CancellationToken ct = default);
        /// <summary>Fills the shadow catalogue and its tokens from staging (live rows not in the dump are kept); the run becomes ReadyToPublish.</summary>
        Task<bool> BuildShadowAsync(Guid runId, Guid workerToken, CancellationToken ct = default);
        /// <summary>Records a failure: the run keeps its staging (to resume) and releases the active slot.</summary>
        Task MarkFailedAsync(Guid runId, Guid? workerToken, string errorCode, CancellationToken ct = default);

        /// <summary>Atomic: switch catalogue and tokens, keep the previous one, mark the run Published and audit, in one transaction.</summary>
        Task PublishAsync(Guid runId, Guid actorUserId, CancellationToken ct = default);
        /// <summary>Atomic: restore the previous catalogue, mark the run RolledBack and audit.</summary>
        Task RollbackAsync(Guid actorUserId, CancellationToken ct = default);
        Task DiscardPreviousAsync(Guid actorUserId, CancellationToken ct = default);
        Task CancelAsync(Guid runId, Guid actorUserId, CancellationToken ct = default);
        /// <summary>A failed run takes the active slot again and returns to the step where it stopped.</summary>
        Task ResumeAsync(Guid runId, Guid actorUserId, CancellationToken ct = default);
        /// <summary>Deletes the staging rows of runs that ended (published, cancelled), in small batches.</summary>
        Task<int> PurgeStagingAsync(Guid runId, CancellationToken ct = default);

        /// <summary>Runs in Queued, Staging or Building with no heartbeat for <paramref name="staleAfter"/> (their worker stopped).</summary>
        Task<List<Guid>> FindInterruptedAsync(TimeSpan staleAfter, CancellationToken ct = default);
        Task AuditAsync(AdminAuditEntry entry, CancellationToken ct = default);

        /// <summary>User names of audit actors (missing ids are simply absent).</summary>
        Task<Dictionary<Guid, string>> GetUserNamesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default);

        /// <summary>Rebuilds the public tokens from the live catalogue in one transaction (searches see the old set until the commit).</summary>
        Task<int> RebuildTokensAtomicallyAsync(CancellationToken ct = default);
    }
}
