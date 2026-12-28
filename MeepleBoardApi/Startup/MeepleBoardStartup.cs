using Hangfire;
using MeepleBoard.CrossCutting.Availability;
using MeepleBoard.CrossCutting.IoC;
using MeepleBoard.Services.Catalog;
using MeepleBoard.Services.Job;
using Microsoft.Data.SqlClient;

namespace MeepleBoardApi.Startup
{
    /// <summary>A Hangfire server to start once the database is prepared.</summary>
    public sealed record HangfireServerDefinition(int WorkerCount, string[] Queues);

    /// <summary>
    /// The start-up work that needs the database, moved out of Program.cs so that nothing touches the database before
    /// Kestrel listens. Creating Hangfire's SQL storage opens a connection, so the storage, the dashboard, the recurring
    /// jobs and the Hangfire servers are all reached from here (or lazily after readiness), never while the host starts.
    /// </summary>
    public static class MeepleBoardStartup
    {
        private const string LockResource = "MeepleBoard:startup";

        public static StartupPlan CreatePlan(IServiceProvider services, string connectionString, IReadOnlyList<HangfireServerDefinition> servers, bool seedTestUsers)
        {
            var configuration = services.GetRequiredService<IConfiguration>();
            return new StartupPlan
            {
                DatabaseReachable = ct => DatabaseReadinessCheck.ProbeAsync(connectionString, ct),
                Prepare = async ct =>
                {
                    // One instance at a time: with several replicas, the check-then-create seeders and the job registration
                    // run serialised (the others wait, then find everything already there).
                    await using var lockConnection = new SqlConnection(connectionString);
                    await lockConnection.OpenAsync(ct);
                    await Exec(lockConnection, "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 120000; IF @r < 0 THROW 51000, 'startup lock not acquired', 1;", ct);
                    try
                    {
                        // Creates the SQL storage (and its schema when missing).
                        services.GetRequiredService<JobStorage>();
                        RegisterRecurringJobs(services.GetRequiredService<IRecurringJobManager>());
                        await UserSeeder.SeedRolesAsync(services);
                        if (seedTestUsers) await UserSeeder.SeedTestUsersAsync(services, configuration);
                        // Catalogue imports left active by a stopped instance continue from their checkpoint,
                        // whether or not anyone has the admin screen open.
                        await using (var scope = services.CreateAsyncScope())
                            await scope.ServiceProvider.GetRequiredService<ICatalogImportService>().RecoverAsync(ct);
                    }
                    finally
                    {
                        await Exec(lockConnection, "EXEC sp_releaseapplock @Resource = @res, @LockOwner = 'Session';", CancellationToken.None);
                    }
                },
                StartBackgroundWork = () =>
                {
                    var storage = services.GetRequiredService<JobStorage>();
                    var activator = services.GetRequiredService<JobActivator>();
                    var running = servers
                        .Select(s => new BackgroundJobServer(new BackgroundJobServerOptions { WorkerCount = s.WorkerCount, Queues = s.Queues, Activator = activator }, storage))
                        .ToList();
                    return new HangfireServers(running);
                },
            };
        }

        /// <summary>The same recurring jobs as before; AddOrUpdate and RemoveIfExists are idempotent.</summary>
        public static void RegisterRecurringJobs(IRecurringJobManager jobs)
        {
            // BggSearchTokenRebuildJob is not recurring: the full token rebuild is started manually or by an admin operation.
            jobs.AddOrUpdate<UserCleanupJob>("user-cleanup", job => job.ExecuteAsync(), Cron.Daily());
            jobs.AddOrUpdate<SessionCleanupJob>("session-cleanup", job => job.ExecuteAsync(CancellationToken.None), Cron.Hourly());
            // Ends sessions 24 h after their time (or at the chosen time, up to 48 h).
            jobs.AddOrUpdate<SessionAutoCloseJob>("session-auto-close", job => job.ExecuteAsync(CancellationToken.None), "*/5 * * * *");
            jobs.AddOrUpdate<MatchCleanupJob>("match-cleanup", job => job.ExecuteAsync(CancellationToken.None), Cron.Hourly());
            jobs.AddOrUpdate<BGGSyncJob>("bgg-sync", job => job.ExecuteAsync(CancellationToken.None), Cron.Daily());
            // The full BGG catalogue import is not recurring (an admin starts it with a new dump); remove any old schedule.
            jobs.RemoveIfExists("bgg-game-catalog-import");
        }

        private static async Task Exec(SqlConnection connection, string sql, CancellationToken ct)
        {
            await using var command = new SqlCommand(sql, connection) { CommandTimeout = 130 };
            command.Parameters.AddWithValue("@res", LockResource);
            await command.ExecuteNonQueryAsync(ct);
        }

        private sealed class HangfireServers(List<BackgroundJobServer> servers) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                foreach (var server in servers) server.SendStop();
                foreach (var server in servers) await Task.Run(server.Dispose);
            }
        }
    }
}
