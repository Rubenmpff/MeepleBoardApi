// Failed sign-ins and the client address (SEG03), without SQL, secrets or network beyond loopback:
//   dotnet run --project tests/LoginProtection.Tests --no-launch-profile
// 1. LoginAttemptGuard on its own, with a controlled clock.
// 2. The real RateLimiting section of MeepleBoardApi/appsettings.json, behind the same ClientAddress setup as
//    Program.cs, in Kestrel on an ephemeral port: each rule matches its real route, and X-Forwarded-For cannot be
//    used to escape the limits, locally or behind a trusted proxy.
using AspNetCoreRateLimit;
using MeepleBoard.Services.Implementations;
using MeepleBoardApi;

var failures = 0;
void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) failures++; }

// ---------- 1. The guard ----------
{
    var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    var guard = new LoginAttemptGuard(() => now);
    const string person = "ana@example.invalid", attacker = "198.51.100.9", home = "203.0.113.5";

    guard.RecordSuccess(person, home); // the person signs in as usual from home
    for (var i = 0; i < LoginAttemptGuard.PairLimit; i++) guard.RecordFailure(person, attacker);
    Check(!guard.IsAllowed(person, attacker), "5 failures from one client block that client for that address");
    Check(guard.IsAllowed(person, home), "the person keeps signing in from their own connection");
    Check(guard.IsAllowed(" ANA@example.invalid ", "192.0.2.1"), "another, new client is not blocked by someone else's failures");

    var nobody = "ninguem@example.invalid";
    for (var i = 0; i < LoginAttemptGuard.PairLimit; i++) guard.RecordFailure(nobody, attacker);
    Check(!guard.IsAllowed(nobody, attacker), "an address without an account is limited exactly like one with an account");

    // Guessing from many clients: the address-wide ceiling stops new clients, never the usual one.
    for (var i = 0; i < LoginAttemptGuard.AccountLimit; i++) guard.RecordFailure(person, $"192.0.2.{i + 10}");
    Check(!guard.IsAllowed(person, "192.0.2.250"), "20 failures from many clients block new clients for that address");
    Check(guard.IsAllowed(person, home), "the client that signed in before is still allowed during that block");

    now += LoginAttemptGuard.Block + TimeSpan.FromSeconds(1);
    Check(guard.IsAllowed(person, attacker) && guard.IsAllowed(person, "192.0.2.250"), "the blocks end after 15 minutes");

    var fresh = new LoginAttemptGuard(() => now);
    for (var i = 0; i < LoginAttemptGuard.PairLimit - 1; i++) fresh.RecordFailure(person, home);
    fresh.RecordSuccess(person, home);
    fresh.RecordFailure(person, home);
    Check(fresh.IsAllowed(person, home), "a successful sign-in clears that client's earlier failures");
}

// ---------- 2. Rate limits and client address over HTTP ----------
var settings = FindAppSettings();

async Task<(WebApplication app, HttpClient client)> Start(bool trustProxy)
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
    builder.Configuration.Sources.Clear();
    builder.Configuration.AddJsonFile(settings, optional: false);
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [ClientAddress.TrustSetting] = trustProxy.ToString() });
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    var services = builder.Services;
    services.Configure<IpRateLimitOptions>(builder.Configuration.GetSection("RateLimiting"));
    services.Configure<IpRateLimitPolicies>(builder.Configuration.GetSection("RateLimiting"));
    services.AddMemoryCache();
    services.AddInMemoryRateLimiting();
    services.AddSingleton<IRateLimitConfiguration, RateLimitConfiguration>();
    services.AddClientAddress(builder.Configuration);
    var app = builder.Build();
    app.UseForwardedHeaders();
    app.UseIpRateLimiting();
    app.MapPost("/MeepleBoard/auth/{action}", (HttpContext c) => Results.Ok(new { ip = c.Connection.RemoteIpAddress?.ToString(), scheme = c.Request.Scheme }));
    app.MapGet("/MeepleBoard/auth/confirm-email", () => Results.Ok());
    await app.StartAsync();
    return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
}

async Task<int[]> Statuses(HttpClient client, string method, string path, int count, Func<int, string?>? forwardedFor = null)
{
    var result = new int[count];
    for (var i = 0; i < count; i++)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        if (forwardedFor?.Invoke(i) is { } value) request.Headers.TryAddWithoutValidation("X-Forwarded-For", value);
        result[i] = (int)(await client.SendAsync(request)).StatusCode;
    }
    return result;
}

bool LimitedAfter(int[] statuses, int limit) => statuses.Take(limit).All(s => s == 200) && statuses.Skip(limit).All(s => s == 429);

{
    var (app, client) = await Start(trustProxy: false);
    foreach (var (method, path, limit) in new[] {
        ("POST", "/MeepleBoard/auth/login", 5), ("POST", "/MeepleBoard/auth/register", 10),
        ("POST", "/MeepleBoard/auth/forgot-password", 10), ("POST", "/MeepleBoard/auth/resend-confirmation", 10),
        ("POST", "/MeepleBoard/auth/reset-password", 3), ("GET", "/MeepleBoard/auth/confirm-email", 5) })
        Check(LimitedAfter(await Statuses(client, method, path, limit + 1), limit), $"{method} {path}: {limit} allowed, then 429 (the rule matches the real route)");

    var (app2, client2) = await Start(trustProxy: false);
    Check(LimitedAfter(await Statuses(client2, "POST", "/MeepleBoard/auth/login", 6, i => $"10.0.0.{i}"), 5),
        "without a trusted proxy, a different X-Forwarded-For on each request does not escape the login limit");
    await app.StopAsync(); await app2.StopAsync();
}

{
    var (app, client) = await Start(trustProxy: true);
    Check(LimitedAfter(await Statuses(client, "POST", "/MeepleBoard/auth/login", 6, i => $"10.0.0.{i}, 203.0.113.7"), 5),
        "behind the proxy, values injected to the left are ignored: the limit follows the address the proxy appended");
    Check(LimitedAfter(await Statuses(client, "POST", "/MeepleBoard/auth/login", 6, _ => "203.0.113.8"), 5),
        "behind the proxy, each real client has its own counter");

    var request = new HttpRequestMessage(HttpMethod.Post, "/MeepleBoard/auth/refresh-token") { Content = new StringContent("{}") };
    request.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.1, 203.0.113.9:5123");
    request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
    var body = await (await client.SendAsync(request)).Content.ReadAsStringAsync();
    Check(body.Contains("\"ip\":\"203.0.113.9\"") && body.Contains("\"scheme\":\"https\""),
        "behind the proxy, the client address is the last hop (port removed) and links use https");
    await app.StopAsync();
}

Console.WriteLine(failures == 0 ? "All login-protection checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

static string FindAppSettings()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        var candidate = Path.Combine(dir.FullName, "MeepleBoardApi", "appsettings.json");
        if (File.Exists(candidate) && Directory.Exists(Path.Combine(dir.FullName, "tests"))) return candidate;
    }
    throw new FileNotFoundException("MeepleBoardApi/appsettings.json");
}
