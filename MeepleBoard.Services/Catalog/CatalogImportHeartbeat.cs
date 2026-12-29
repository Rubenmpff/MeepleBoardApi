using MeepleBoard.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeepleBoard.Services.Catalog
{
    /// <summary>
    /// While a worker holds a run, renews its heartbeat on its own scope and connection, beside the worker's long SQL
    /// statements. A run whose heartbeat stops (the instance stopped) is taken over by recovery from its checkpoint.
    /// </summary>
    public sealed class CatalogImportHeartbeat : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private CatalogImportHeartbeat(IServiceScopeFactory scopes, TimeSpan every, Guid runId, Guid workerToken, ILogger logger) =>
            _loop = Task.Run(() => LoopAsync(scopes, every, runId, workerToken, logger, _stop.Token));

        public static CatalogImportHeartbeat Start(IServiceScopeFactory scopes, CatalogImportOptions options, Guid runId, Guid workerToken, ILogger logger) =>
            new(scopes, TimeSpan.FromSeconds(Math.Max(1, options.HeartbeatSeconds)), runId, workerToken, logger);

        private static async Task LoopAsync(IServiceScopeFactory scopes, TimeSpan every, Guid runId, Guid workerToken, ILogger logger, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<ICatalogImportRepository>().HeartbeatAsync(runId, workerToken, stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Heartbeat da importação {RunId} falhou; nova tentativa.", runId);
                }
                try { await Task.Delay(every, stop); } catch (OperationCanceledException) { return; }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _loop; } catch { /* already logged */ }
            _stop.Dispose();
        }
    }
}
