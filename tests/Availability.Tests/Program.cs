// Server availability: health/readiness, the start-up gate and a real cold start (no SQL or secrets needed):
//   dotnet run --project tests/Availability.Tests --no-launch-profile
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using MeepleBoard.CrossCutting.Availability;
using MeepleBoard.CrossCutting.Middlewares;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

var failures = 0;
void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) failures++; }
static string[] Keys(string json) => JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
static string? Header(HttpResponseMessage r, string name) => r.Headers.TryGetValues(name, out var v) ? v.First() : null;

// ── 1. Middleware: live, ready, the gate, caching, and «unavailable» after start-up ──────────────────────────────
var now = DateTimeOffset.UtcNow;
var probes = 0;
var databaseUp = true;
var readiness = new ServerReadiness();
var database = new DatabaseReadinessCheck(async ct => { Interlocked.Increment(ref probes); await Task.Delay(50, ct); return databaseUp; }, () => now);
var handled = 0;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.ClearProviders();
builder.Services.AddSingleton(readiness);
builder.Services.AddSingleton(database);
var app = builder.Build();
app.UseMiddleware<ExceptionMiddleware>();
app.UseServerAvailability();
app.MapGet("/MeepleBoard/thing", () => { Interlocked.Increment(ref handled); return Results.Ok(new { fine = true }); });
app.MapPost("/MeepleBoard/auth/login", () => { Interlocked.Increment(ref handled); return Results.Ok(); });
app.MapGet("/MeepleBoard/transient", () => { throw new RetryLimitExceededException("SQL detail Server=secret", new TimeoutException()); });
app.MapGet("/MeepleBoard/boom", () => { throw new InvalidOperationException("boom"); });
app.MapGet("/swagger/v1/swagger.json", () => Results.Ok(new { openapi = "3" }));
await app.StartAsync();
var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

var live = await client.GetAsync("/MeepleBoard/health/live");
var liveBody = await live.Content.ReadAsStringAsync();
Check(live.StatusCode == HttpStatusCode.OK && liveBody == "{\"status\":\"live\"}" && probes == 0, "live answers 200 at once and never queries the database");

var starting = await client.GetAsync("/MeepleBoard/health/ready");
Check((int)starting.StatusCode == 503 && await starting.Content.ReadAsStringAsync() == "{\"status\":\"starting\"}" && Header(starting, "Retry-After") == "5",
    "before start-up finishes, ready is 503 «starting» with Retry-After: 5");
Check(probes == 0, "«starting» is answered without querying the database");

var gatedGet = await client.GetAsync("/MeepleBoard/thing");
var gatedPost = await client.PostAsync("/MeepleBoard/auth/login", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
var gatedBody = await gatedPost.Content.ReadAsStringAsync();
Check((int)gatedGet.StatusCode == 503 && (int)gatedPost.StatusCode == 503 && handled == 0,
    "API requests during start-up get 503 and never reach a handler (nothing was done: safe to send again)");
Check(gatedBody.Contains("\"code\":\"server_starting\"") && Header(gatedPost, "Retry-After") == "5", "the answer says server_starting with Retry-After");
Check((await client.GetAsync("/hangfire")).StatusCode == HttpStatusCode.ServiceUnavailable, "the Hangfire dashboard waits for start-up too (it opens the database)");
Check((await client.GetAsync("/swagger/v1/swagger.json")).IsSuccessStatusCode, "paths outside the API (swagger) are not gated");

readiness.MarkReady();
var ready = await client.GetAsync("/MeepleBoard/health/ready");
Check(ready.StatusCode == HttpStatusCode.OK && await ready.Content.ReadAsStringAsync() == "{\"status\":\"ready\"}" && Header(ready, "Retry-After") == null,
    "after start-up, ready is 200 «ready»");
Check(ready.Headers.CacheControl?.NoStore == true, "health answers are not cached by proxies (no-store)");
Check((await client.GetAsync("/MeepleBoard/thing")).IsSuccessStatusCode && handled == 1, "after start-up, requests reach the API normally");

probes = 0;
await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => client.GetAsync("/MeepleBoard/health/ready")));
Check(probes <= 1, $"20 ready requests within the cache window query the database at most once (queried {probes})");

now += DatabaseReadinessCheck.HealthyFor + TimeSpan.FromSeconds(1);
databaseUp = false;
var unavailable = await client.GetAsync("/MeepleBoard/health/ready");
Check((int)unavailable.StatusCode == 503 && await unavailable.Content.ReadAsStringAsync() == "{\"status\":\"unavailable\"}" && Header(unavailable, "Retry-After") == "10",
    "a database failure after start-up is «unavailable» (Retry-After: 10), distinct from «starting»");
Check((await client.GetAsync("/MeepleBoard/thing")).IsSuccessStatusCode, "after start-up the gate stays open: a later database failure does not block every request");

var transient = await client.GetAsync("/MeepleBoard/transient");
var transientBody = await transient.Content.ReadAsStringAsync();
Check((int)transient.StatusCode == 503 && transientBody.Contains("\"code\":\"server_unavailable\"") && Header(transient, "Retry-After") == "10",
    "a transient database error in a request becomes 503 server_unavailable with Retry-After");
Check(!transientBody.Contains("Server=") && !transientBody.Contains("SQL") && !transientBody.Contains("Retry"), "it carries no internal detail");
Check((int)(await client.GetAsync("/MeepleBoard/boom")).StatusCode == 500, "other exceptions stay a generic 500");

foreach (var (body, name) in new[] { (liveBody, "live"), (await ready.Content.ReadAsStringAsync(), "ready") })
    Check(Keys(body).SequenceEqual(["status"]), $"{name} exposes only a status word");
Check(Keys(gatedBody).SequenceEqual(["code", "message", "success"]), "the «starting» answer has only success, code and message");
await app.StopAsync();

// ── 2. StartupInitializer: retries with backoff, prepares again after a failure, stops cleanly ─────────────────
async Task<bool> WaitFor(Func<bool> condition, int ms = 5000) { var sw = Stopwatch.StartNew(); while (!condition() && sw.ElapsedMilliseconds < ms) await Task.Delay(10); return condition(); }

var reachCalls = 0; var prepares = 0; var started = 0; var disposed = 0; var waits = new List<int>();
var r2 = new ServerReadiness();
var plan = new StartupPlan
{
    DatabaseReachable = _ => Task.FromResult(++reachCalls >= 3),
    Prepare = _ => { if (++prepares == 1) throw new InvalidOperationException("seeding raced"); return Task.CompletedTask; },
    StartBackgroundWork = () => { started++; return new Disposable(() => disposed++); },
    Backoff = attempt => { waits.Add(attempt); return TimeSpan.Zero; },
};
var initializer = new StartupInitializer(plan, r2, new DatabaseReadinessCheck(_ => Task.FromResult(true), () => DateTimeOffset.UtcNow), NullLogger<StartupInitializer>.Instance);
await initializer.StartAsync(CancellationToken.None);
Check(await WaitFor(() => r2.IsReady), "start-up keeps trying until the database answers, then marks the server ready");
Check(reachCalls == 4 && prepares == 2 && waits.SequenceEqual([0, 1, 2]),
    $"two unreachable attempts and one failed preparation are retried, preparing again from the start (reach {reachCalls}, prepare {prepares})");
Check(started == 1, "background work (Hangfire servers) starts once, only after preparation succeeded");
await initializer.StopAsync(CancellationToken.None);
Check(disposed == 1, "background work is stopped on shutdown");
Check(new StartupPlan { DatabaseReachable = _ => Task.FromResult(true), Prepare = _ => Task.CompletedTask }.Backoff(0) == TimeSpan.FromSeconds(2)
      && new StartupPlan { DatabaseReachable = _ => Task.FromResult(true), Prepare = _ => Task.CompletedTask }.Backoff(9) == TimeSpan.FromSeconds(30),
    "default backoff starts at 2 s and is capped at 30 s");

var r3 = new ServerReadiness();
var never = new StartupInitializer(new StartupPlan { DatabaseReachable = _ => Task.FromResult(false), Prepare = _ => Task.CompletedTask, Backoff = _ => TimeSpan.FromMinutes(10) },
    r3, new DatabaseReadinessCheck(_ => Task.FromResult(false), () => DateTimeOffset.UtcNow), NullLogger<StartupInitializer>.Instance);
await never.StartAsync(CancellationToken.None);
var stop = Stopwatch.StartNew();
await never.StopAsync(CancellationToken.None);
Check(stop.ElapsedMilliseconds < 2000 && !r3.IsReady, "while waiting for the database, shutdown is immediate and the server never claims ready");

// ── 3. Program.cs: nothing that opens the database runs before Kestrel listens ──────────────────────────────────
var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
var program = File.ReadAllText(Path.Combine(repository, "MeepleBoardApi/Program.cs"));
var beforeRun = program[..program.IndexOf("app.Run();", StringComparison.Ordinal)];
Check(!program.Contains("AddHangfireServer") && !beforeRun.Contains("RecurringJob.") && !beforeRun.Contains("UserSeeder.") && !beforeRun.Contains("app.UseHangfireDashboard"),
    "Program.cs starts no Hangfire server, recurring-job registration, seeder or eager dashboard before listening");
Check(program.Contains("app.UseServerAvailability();") && program.Contains("AddHostedService<StartupInitializer>()"), "the availability middleware and the start-up service are wired");

// ── 4. Cold start: the real API with an unreachable database listens at once and says «starting» ───────────────
var port = FreePort();
var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
var api = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "MeepleBoardApi.dll"), "--contentRoot", Path.Combine(repository, "MeepleBoardApi")])
{
    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
};
api.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
api.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
// 10.255.255.1 is not routable: every connection attempt hangs until its timeout, like a database that is still resuming.
api.Environment["ConnectionStrings__DefaultConnection"] = "Server=10.255.255.1,1433;Database=ColdStart;User ID=none;Password=none;Connect Timeout=5;Encrypt=False";
api.Environment["JWT_KEY"] = secret;
api.Environment["HangfireDashboard__Username"] = "cold-start-check";
api.Environment["HangfireDashboard__Password"] = secret;
using var process = Process.Start(api)!;
var output = new System.Text.StringBuilder();
process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
process.BeginOutputReadLine(); process.BeginErrorReadLine();
try
{
    var cold = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(3) };
    var clock = Stopwatch.StartNew();
    HttpResponseMessage? first = null;
    while (clock.Elapsed < TimeSpan.FromSeconds(30) && first == null && !process.HasExited)
    {
        try { first = await cold.GetAsync("/MeepleBoard/health/live"); } catch (HttpRequestException) { await Task.Delay(200); } catch (TaskCanceledException) { }
    }
    // Start-up of the .NET process itself is included; what matters is that it does not wait for the database (5 s+ per try).
    Check(first?.StatusCode == HttpStatusCode.OK, $"cold start: live answers while the database is unreachable (after {clock.Elapsed.TotalSeconds:0.0} s)");
    var coldReady = await cold.GetAsync("/MeepleBoard/health/ready");
    Check((int)coldReady.StatusCode == 503 && await coldReady.Content.ReadAsStringAsync() == "{\"status\":\"starting\"}", "cold start: ready is «starting», not a hang or a connection error");
    var login = await cold.PostAsync("/MeepleBoard/auth/login", new StringContent("{\"email\":\"a@example.invalid\",\"password\":\"x\"}", System.Text.Encoding.UTF8, "application/json"));
    Check((int)login.StatusCode == 503 && (await login.Content.ReadAsStringAsync()).Contains("server_starting"), "cold start: a login gets 503 server_starting at once");
    Check((await cold.GetAsync("/hangfire")).StatusCode == HttpStatusCode.ServiceUnavailable, "cold start: the dashboard does not open the database before start-up");
    string Log() { lock (output) return output.ToString(); }
    var retried = await WaitFor(() => Log().Contains("Arranque: base de dados ainda indisponível"), 15000);
    var log = Log();
    Check(retried, "cold start: start-up retries the database in the background (logged)");
    Check(!log.Contains("10.255.255.1") && !log.Contains(secret) && !log.Contains("Password="), "cold start: the log carries no connection details or secrets");
}
finally
{
    if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
}

Console.WriteLine(failures == 0 ? "All availability checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

sealed class Disposable(Action onDispose) : IAsyncDisposable
{
    public ValueTask DisposeAsync() { onDispose(); return ValueTask.CompletedTask; }
}
