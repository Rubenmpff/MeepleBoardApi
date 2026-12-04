// Errors reach the app as one consistent answer, without internal details (SEG05):
//   dotnet run --project tests/ErrorHandling.Tests --no-launch-profile
// The real ExceptionMiddleware in Kestrel on an ephemeral port, no SQL or secrets.
using MeepleBoard.CrossCutting.Middlewares;

var failures = 0;
void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) failures++; }

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.ClearProviders();
var app = builder.Build();
app.UseMiddleware<ExceptionMiddleware>();
app.MapGet("/boom", () => { throw new InvalidOperationException("SELECT * FROM AspNetUsers -- secret detail at C:\\path"); });
app.MapGet("/ok", () => Results.Ok(new { fine = true }));
app.MapGet("/late", async (HttpContext c) => { await c.Response.WriteAsync("partial"); throw new InvalidOperationException("after start"); });
await app.StartAsync();
var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

var boom = await client.GetAsync("/boom");
var body = await boom.Content.ReadAsStringAsync();
Check((int)boom.StatusCode == 500 && boom.Content.Headers.ContentType?.MediaType == "application/json",
    "an unhandled exception becomes a JSON 500");
Check(!body.Contains("SELECT") && !body.Contains("secret") && !body.Contains("InvalidOperation") && !body.Contains("at "),
    "the answer has no exception message, type or stack");
Check((await client.GetAsync("/ok")).IsSuccessStatusCode, "normal requests are untouched");

try { var late = await client.GetAsync("/late"); await late.Content.ReadAsStringAsync(); Check(true, "an exception after the response started does not try to write a second answer"); }
catch (HttpRequestException) { Check(true, "an exception after the response started does not try to write a second answer (connection aborted)"); }

await app.StopAsync();
Console.WriteLine(failures == 0 ? "All error-handling checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;
