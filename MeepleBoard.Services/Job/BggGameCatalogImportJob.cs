using Hangfire;
using MeepleBoard.Services.Catalog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MeepleBoard.Services.Job
{
    /// <summary>
    /// Background part of the admin catalogue import (queue <c>bgg-catalog</c>, one worker shared with the token rebuild).
    /// It only stages and builds: publication is always an explicit admin action. Hangfire retries are off because the
    /// service retries transient errors itself and resumes from its checkpoint after an interruption.
    /// </summary>
    [Queue("bgg-catalog")]
    public class BggGameCatalogImportJob
    {
        private readonly ICatalogImportService _service;
        private readonly IBackgroundJobClient _jobs;
        private readonly CatalogImportOptions _options;
        private readonly ILogger<BggGameCatalogImportJob> _logger;

        public BggGameCatalogImportJob(ICatalogImportService service, IBackgroundJobClient jobs, IOptions<CatalogImportOptions> options, ILogger<BggGameCatalogImportJob> logger)
        {
            _service = service;
            _jobs = jobs;
            _options = options.Value;
            _logger = logger;
        }

        [AutomaticRetry(Attempts = 0)]
        public async Task RunAsync(Guid runId, CancellationToken cancellationToken)
        {
            var pass = await _service.ProcessAsync(runId, cancellationToken);
            if (pass == CatalogImportPass.HeldElsewhere)
            {
                // Another worker reported recently. Look again once its heartbeat could be stale: if it stopped, this takes over.
                _logger.LogInformation("Importação do catálogo {RunId} em curso noutro worker; nova verificação agendada.", runId);
                _jobs.Schedule<BggGameCatalogImportJob>(job => job.RunAsync(runId, CancellationToken.None), TimeSpan.FromSeconds(_options.StaleAfterSeconds + 10));
            }
        }

        [AutomaticRetry(Attempts = 2)]
        public Task PurgeAsync(Guid runId, CancellationToken cancellationToken) => _service.PurgeAsync(runId, cancellationToken);
    }
}
