using Hangfire;
using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Catalog;
using MeepleBoard.Services.Job;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MeepleBoardApi.Controllers
{
    /// <summary>
    /// Endpoints administrativos relacionados com a manutenção
    /// do catálogo BGG.
    /// </summary>
    [ApiController]
    [Route("MeepleBoard/admin/bgg/catalog")]
    [Authorize(Roles = "Admin")]
    public class BggCatalogAdminController : ControllerBase
    {
        /// <summary>Upload cap of the endpoint: the configured file limit (50 MB by default) plus multipart overhead.</summary>
        private const long MaxRequestBytes = 51L * 1024 * 1024;

        private readonly IBackgroundJobClient _backgroundJobs;
        private readonly ICatalogImportService _imports;
        private readonly ICatalogImportRepository _repository;
        private readonly ILogger<BggCatalogAdminController> _logger;

        public BggCatalogAdminController(
            IBackgroundJobClient backgroundJobs,
            ICatalogImportService imports,
            ICatalogImportRepository repository,
            ILogger<BggCatalogAdminController> logger)
        {
            _imports = imports;
            _repository = repository;
            _backgroundJobs =
                backgroundJobs ??
                throw new ArgumentNullException(
                    nameof(backgroundJobs));

            _logger =
                logger ??
                throw new ArgumentNullException(
                    nameof(logger));
        }

        [HttpPost("enrich")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        public IActionResult EnrichCatalog(
            [FromQuery] int batchSize = 100)
        {
            var safeBatchSize =
                Math.Clamp(
                    batchSize,
                    1,
                    500);

            var jobId =
                _backgroundJobs.Enqueue<BggCatalogDetailsEnrichmentJob>(
                    job => job.ExecuteAsync(
                        safeBatchSize,
                        CancellationToken.None));

            _logger.LogInformation(
                "Job de enriquecimento do catálogo BGG {JobId} " +
                "colocado em fila por {User}. Batch: {BatchSize}.",
                jobId,
                User.Identity?.Name ?? "desconhecido",
                safeBatchSize);

            return Accepted(
                new
                {
                    message =
                        "Enriquecimento do catálogo BGG colocado em fila.",
                    jobId,
                    batchSize =
                        safeBatchSize
                });
        }

        // ----------------------------------------------------------------- dump imports
        // Every action below is admin-only through the controller's [Authorize(Roles = "Admin")], whatever the app shows.
        // The audit is read-only here: no endpoint changes or deletes it (the table also refuses UPDATE and DELETE).

        /// <summary>Uploads the BGG ranks dump (CSV or ZIP with one CSV). It is validated, then staged and built in the background.</summary>
        [HttpPost("imports")]
        [RequestSizeLimit(MaxRequestBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> Upload(IFormFile? file, CancellationToken ct)
        {
            if (file is null || file.Length == 0) return BadRequest(new { code = "file_missing" });
            var tempPath = Path.Combine(Path.GetTempPath(), $"meepleboard-catalog-{Guid.NewGuid():N}.upload");
            try
            {
                await using var temp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
                await file.CopyToAsync(temp, ct);
                var run = await _imports.UploadAsync(temp, file.FileName, User.GetUserId(), ct);
                return Accepted(ToDto(run));
            }
            catch (CatalogImportException ex) { return Problem(ex); }
        }

        [HttpGet("imports")]
        public async Task<IActionResult> ListImports([FromQuery] int limit = 20, CancellationToken ct = default) =>
            Ok((await _imports.ListAsync(limit, ct)).Select(ToDto));

        [HttpGet("imports/{id:guid}")]
        public async Task<IActionResult> GetImport(Guid id, CancellationToken ct) =>
            await _imports.GetAsync(id, ct) is { } run ? Ok(ToDto(run)) : NotFound(new { code = "run_not_found" });

        [HttpPost("imports/{id:guid}/resume")]
        public Task<IActionResult> Resume(Guid id, CancellationToken ct) => Act(() => _imports.ResumeAsync(id, User.GetUserId(), ct), id, ct);

        [HttpPost("imports/{id:guid}/cancel")]
        public Task<IActionResult> Cancel(Guid id, CancellationToken ct) => Act(() => _imports.CancelAsync(id, User.GetUserId(), ct), id, ct);

        [HttpPost("imports/{id:guid}/publish")]
        public Task<IActionResult> Publish(Guid id, CancellationToken ct) => Act(() => _imports.PublishAsync(id, User.GetUserId(), ct), id, ct);

        /// <summary>Restores the catalogue that was public before the last publication (once).</summary>
        [HttpPost("rollback")]
        public Task<IActionResult> Rollback(CancellationToken ct) => Act(() => _imports.RollbackAsync(User.GetUserId(), ct), null, ct);

        /// <summary>Frees the space of the previous catalogue; rollback is no longer possible.</summary>
        [HttpPost("previous/discard")]
        public Task<IActionResult> DiscardPrevious(CancellationToken ct) => Act(() => _imports.DiscardPreviousAsync(User.GetUserId(), ct), null, ct);

        [HttpGet("state")]
        public async Task<IActionResult> State(CancellationToken ct)
        {
            var state = await _imports.GetStateAsync(ct);
            var active = (await _imports.ListAsync(10, ct)).FirstOrDefault(x => x.ActiveSlot is not null);
            return Ok(new
            {
                liveGames = state.LiveGames,
                previousGames = state.PreviousGames,
                previousAvailable = state.PreviousAvailable,
                liveRunId = state.LiveRunId,
                previousRunId = state.PreviousRunId,
                publishedAt = state.PublishedAt,
                activeImport = active is null ? null : ToDto(active),
            });
        }

        [HttpGet("audit")]
        public async Task<IActionResult> Audit([FromQuery] int limit = 50, CancellationToken ct = default)
        {
            var entries = await _imports.ListAuditAsync(limit, ct);
            var names = await _repository.GetUserNamesAsync(entries.Select(x => x.ActorUserId).ToList(), ct);
            return Ok(entries.Select(x => new
            {
                id = x.Id,
                occurredAt = x.OccurredAt,
                action = x.Action,
                outcome = x.Outcome,
                targetId = x.TargetId,
                details = x.Details,
                actor = x.ActorUserId == Guid.Empty ? null : names.GetValueOrDefault(x.ActorUserId),
                system = x.ActorUserId == Guid.Empty,
            }));
        }

        private async Task<IActionResult> Act(Func<Task> action, Guid? runId, CancellationToken ct)
        {
            try
            {
                await action();
            }
            catch (CatalogImportException ex)
            {
                return Problem(ex);
            }
            if (runId is { } id && await _imports.GetAsync(id, ct) is { } run) return Ok(ToDto(run));
            var state = await _imports.GetStateAsync(ct);
            return Ok(new { liveGames = state.LiveGames, previousGames = state.PreviousGames, previousAvailable = state.PreviousAvailable });
        }

        private ObjectResult Problem(CatalogImportException ex)
        {
            _logger.LogInformation("Operação do catálogo recusada: {Code}.", ex.Code);
            return StatusCode(ex.StatusCode, new { code = ex.Code });
        }

        private static object ToDto(CatalogImportRun run) => new
        {
            id = run.Id,
            fileName = run.FileName,
            fileSize = run.FileSize,
            sha256 = run.Sha256,
            status = run.Status.ToString(),
            totalLines = run.TotalLines,
            validRows = run.ValidRows,
            invalidRows = run.InvalidRows,
            stagedLines = run.StagedLines,
            newGames = run.NewGames,
            updatedGames = run.UpdatedGames,
            keptGames = run.KeptGames,
            catalogRows = run.CatalogRows,
            tokenRows = run.TokenRows,
            errorCode = run.ErrorCode,
            createdAt = run.CreatedAt,
            updatedAt = run.UpdatedAt,
            stagedAt = run.StagedAt,
            readyAt = run.ReadyAt,
            publishedAt = run.PublishedAt,
            rolledBackAt = run.RolledBackAt,
            finishedAt = run.FinishedAt,
        };
    }
}
