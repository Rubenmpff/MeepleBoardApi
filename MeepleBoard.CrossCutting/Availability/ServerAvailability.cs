using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace MeepleBoard.CrossCutting.Availability
{
    /// <summary>
    /// Whether the start-up tasks that need the database (Hangfire storage, recurring jobs, seeders) have finished.
    /// Until then the API listens and answers, but only with «starting».
    /// </summary>
    public sealed class ServerReadiness
    {
        private volatile bool _ready;
        public bool IsReady => _ready;
        public void MarkReady() => _ready = true;
    }

    /// <summary>
    /// A short «SELECT 1». Results are cached and concurrent callers share one check, so health requests never
    /// become a stream of database queries (and never keep a paused database awake on their own).
    /// </summary>
    public sealed class DatabaseReadinessCheck
    {
        public static readonly TimeSpan HealthyFor = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan UnhealthyFor = TimeSpan.FromSeconds(3);

        private readonly Func<CancellationToken, Task<bool>> _probe;
        private readonly Func<DateTimeOffset> _now;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private (bool Healthy, DateTimeOffset Until)? _cached;

        public DatabaseReadinessCheck(string connectionString) : this(ct => ProbeAsync(connectionString, ct), () => DateTimeOffset.UtcNow) { }

        public DatabaseReadinessCheck(Func<CancellationToken, Task<bool>> probe, Func<DateTimeOffset> now)
        {
            _probe = probe;
            _now = now;
        }

        public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
        {
            if (_cached is { } hit && hit.Until > _now()) return hit.Healthy;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_cached is { } again && again.Until > _now()) return again.Healthy;
                bool healthy;
                try { healthy = await _probe(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch { healthy = false; }
                _cached = (healthy, _now() + (healthy ? HealthyFor : UnhealthyFor));
                return healthy;
            }
            finally { _gate.Release(); }
        }

        /// <summary>The start-up service reports a check it already made, so the next health request reuses it.</summary>
        public void Report(bool healthy) => _cached = (healthy, _now() + (healthy ? HealthyFor : UnhealthyFor));

        public static async Task<bool> ProbeAsync(string connectionString, CancellationToken cancellationToken)
        {
            // A fresh login every time (no pool): a paused or resuming database refuses logins, and a pooled connection
            // could hide that. Results are cached, so this costs one login per cache window at most.
            var builder = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 5, Pooling = false };
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand("SELECT 1", connection) { CommandTimeout = 5 };
            await command.ExecuteScalarAsync(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Health endpoints and the start-up gate. Answers carry only a status word: no versions, hosts, timings or errors.
    /// <list type="bullet">
    /// <item><c>/MeepleBoard/health/live</c>: the process answers (200); never touches the database.</item>
    /// <item><c>/MeepleBoard/health/ready</c>: 200 «ready»; 503 «starting» before start-up finished; 503 «unavailable»
    /// when, after start-up, the database does not answer.</item>
    /// <item>Any other API or dashboard request before start-up finished: 503 <c>server_starting</c> with Retry-After,
    /// before authentication, controllers or the database — so nothing was done and the client may send it again.</item>
    /// </list>
    /// </summary>
    public sealed class ServerAvailabilityMiddleware
    {
        public const string BasePath = "/MeepleBoard";
        public const int StartingRetryAfterSeconds = 5;
        public const int UnavailableRetryAfterSeconds = 10;

        private readonly RequestDelegate _next;
        public ServerAvailabilityMiddleware(RequestDelegate next) => _next = next;

        public async Task InvokeAsync(HttpContext context, ServerReadiness readiness, DatabaseReadinessCheck database)
        {
            var path = context.Request.Path;
            if (path.Equals(BasePath + "/health/live", StringComparison.OrdinalIgnoreCase))
            {
                await Write(context, 200, new { status = "live" });
                return;
            }
            if (path.Equals(BasePath + "/health/ready", StringComparison.OrdinalIgnoreCase))
            {
                if (!readiness.IsReady)
                    await Write(context, 503, new { status = "starting" }, StartingRetryAfterSeconds);
                else if (await database.IsHealthyAsync(context.RequestAborted))
                    await Write(context, 200, new { status = "ready" });
                else
                    await Write(context, 503, new { status = "unavailable" }, UnavailableRetryAfterSeconds);
                return;
            }
            if (!readiness.IsReady && (path.StartsWithSegments(BasePath) || path.StartsWithSegments("/hangfire")))
            {
                await Write(context, 503, new
                {
                    success = false,
                    code = "server_starting",
                    message = "O serviço está a iniciar. Tenta novamente dentro de momentos."
                }, StartingRetryAfterSeconds);
                return;
            }
            await _next(context);
        }

        internal static Task Write(HttpContext context, int status, object body, int? retryAfterSeconds = null)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.Headers.CacheControl = "no-store";
            if (retryAfterSeconds is int seconds) context.Response.Headers.RetryAfter = seconds.ToString();
            return context.Response.WriteAsync(JsonSerializer.Serialize(body));
        }
    }

    /// <summary>Database errors that mean «try again shortly» (paused, resuming, failing over or throttled).</summary>
    public static class TransientDatabaseError
    {
        // 40613 database unavailable (e.g. resuming), 40197/40501/49918-49920 service busy or reconfiguring,
        // 10928/10929 resource limits, 10053/10054/10060/233/64 connection lost, -2 timeout. Login or database-name
        // errors (18456, 4060) are left out on purpose: they are configuration problems, not «try again».
        private static readonly HashSet<int> Numbers = [40613, 40197, 40501, 49918, 49919, 49920, 10928, 10929, 10053, 10054, 10060, 233, 64, -2];

        public static bool Is(Exception? exception)
        {
            for (var e = exception; e != null; e = e.InnerException)
            {
                if (e is RetryLimitExceededException) return true;
                if (e is SqlException sql && sql.Errors.Cast<SqlError>().Any(error => Numbers.Contains(error.Number))) return true;
            }
            return false;
        }
    }

    public static class ServerAvailabilityExtensions
    {
        public static IServiceCollection AddServerAvailability(this IServiceCollection services, string connectionString)
        {
            services.AddSingleton<ServerReadiness>();
            services.AddSingleton(new DatabaseReadinessCheck(connectionString));
            return services;
        }

        /// <summary>Place it first, so health and «starting» answers skip rate limits, authentication and the database.</summary>
        public static IApplicationBuilder UseServerAvailability(this IApplicationBuilder app) =>
            app.UseMiddleware<ServerAvailabilityMiddleware>();
    }
}
