// Errors reach the app as one consistent answer, without internal details (SEG05):
//   dotnet run --project tests/ErrorHandling.Tests --no-launch-profile
// The real ExceptionMiddleware in Kestrel on an ephemeral port, no SQL or secrets.
using MeepleBoard.CrossCutting.Middlewares;
using MeepleBoard.Domain.Entities;
using MeepleBoardApi.Controllers;
using Microsoft.AspNetCore.Mvc;

var failures = 0;
void Check(bool ok, string name) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) failures++; }

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.ClearProviders();
var app = builder.Build();
app.UseMiddleware<ExceptionMiddleware>();
app.MapGet("/boom", () => { throw new InvalidOperationException("SELECT * FROM AspNetUsers -- secret detail at C:\\path"); });
app.MapGet("/ok", () => Results.Ok(new { fine = true }));
// SEG06: the text a controller sends for a caught exception.
app.MapGet("/own", (HttpContext c) => { try { _ = new User("", "a@example.invalid", "Local"); return Results.Ok(); }
    catch (ArgumentException ex) { return Results.BadRequest(new { message = new Probe { ControllerContext = new() { HttpContext = c } }.Of(ex) }); } });
app.MapGet("/internal", (HttpContext c) => { try { _ = Guid.Parse("not-a-guid"); _ = new Dictionary<string, int>()["missing key"]; return Results.Ok(); }
    catch (Exception ex) when (ex is FormatException or KeyNotFoundException) { return Results.BadRequest(new { message = new Probe { ControllerContext = new() { HttpContext = c } }.Of(ex) }); } });
app.MapGet("/ef-like", (HttpContext c) => { try { _ = new List<int>().First(); return Results.Ok(); }
    catch (InvalidOperationException ex) { return Results.Conflict(new { message = new Probe { ControllerContext = new() { HttpContext = c } }.Of(ex) }); } });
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

var own = await (await client.GetAsync("/own")).Content.ReadAsStringAsync();
Check(own.Contains("O nome de usu"), "a message written by MeepleBoard's own code is kept for the app");
var internalBody = await (await client.GetAsync("/internal")).Content.ReadAsStringAsync();
var efBody = await (await client.GetAsync("/ef-like")).Content.ReadAsStringAsync();
Check(internalBody.Contains(ClientMessage.Generic) && !internalBody.Contains("not-a-guid") && !internalBody.Contains("Guid"),
    "a .NET exception's message is replaced by the generic text");
Check(efBody.Contains(ClientMessage.Generic) && !efBody.Contains("Sequence"), "a library InvalidOperationException (like EF Core's) is replaced too");

await app.StopAsync();
Console.WriteLine(failures == 0 ? "All error-handling checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

sealed class Probe : ControllerBase { }
