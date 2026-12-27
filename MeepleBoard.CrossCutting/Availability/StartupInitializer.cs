using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeepleBoard.CrossCutting.Availability
{
    /// <summary>What the API must do with the database before it takes requests.</summary>
    public sealed class StartupPlan
    {
        /// <summary>A short connection test; false or an exception means «not yet».</summary>
        public required Func<CancellationToken, Task<bool>> DatabaseReachable { get; init; }

        /// <summary>Idempotent preparation (job storage, recurring jobs, seeders); runs again from the start after a failure.</summary>
        public required Func<CancellationToken, Task> Prepare { get; init; }

        /// <summary>Background processing that needs a prepared database (Hangfire servers); stopped on shutdown.</summary>
        public Func<IAsyncDisposable>? StartBackgroundWork { get; init; }

        /// <summary>Wait before attempt <c>n + 1</c>: 2, 4, 8, 15, then every 30 s.</summary>
        public Func<int, TimeSpan> Backoff { get; init; } = attempt => TimeSpan.FromSeconds(attempt switch { 0 => 2, 1 => 4, 2 => 8, 3 => 15, _ => 30 });
    }

    /// <summary>
    /// Runs the start-up plan in the background, so Kestrel listens at once and answers «starting» while a paused
    /// database resumes. Retries with backoff until it succeeds or the host stops; then marks the server ready.
    /// </summary>
    public sealed class StartupInitializer : BackgroundService
    {
        private readonly StartupPlan _plan;
        private readonly ServerReadiness _readiness;
        private readonly DatabaseReadinessCheck _database;
        private readonly ILogger<StartupInitializer> _logger;
        private IAsyncDisposable? _backgroundWork;

        public StartupInitializer(StartupPlan plan, ServerReadiness readiness, DatabaseReadinessCheck database, ILogger<StartupInitializer> logger)
        {
            _plan = plan;
            _readiness = readiness;
            _database = database;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var clock = Stopwatch.StartNew();
            for (var attempt = 0; !stoppingToken.IsCancellationRequested; attempt++)
            {
                try
                {
                    if (!await _plan.DatabaseReachable(stoppingToken)) throw new TimeoutException("database not reachable");
                    _database.Report(true);
                    await _plan.Prepare(stoppingToken);
                    _backgroundWork = _plan.StartBackgroundWork?.Invoke();
                    _readiness.MarkReady();
                    _logger.LogInformation("Arranque concluído em {Seconds:0.0} s ({Attempts} tentativa(s)).", clock.Elapsed.TotalSeconds, attempt + 1);
                    return;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _database.Report(false);
                    var delay = _plan.Backoff(attempt);
                    _logger.LogWarning("Arranque: base de dados ainda indisponível ({Reason}); tentativa {Attempt}, nova tentativa em {Delay} s.",
                        Describe(ex), attempt + 1, delay.TotalSeconds);
                    try { await Task.Delay(delay, stoppingToken); }
                    catch (OperationCanceledException) { return; }
                }
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            if (_backgroundWork != null) await _backgroundWork.DisposeAsync();
        }

        // The log names the kind of failure only (no connection details).
        private static string Describe(Exception ex) => ex is SqlException sql ? $"SQL {sql.Number}" : ex.GetType().Name;
    }
}
