// Password recovery and confirmation resends must not reveal whether an address has an account: the same status and
// body for an unknown address, an unconfirmed account and a confirmed one; the same «too many requests» for all of
// them; the per-account limits kept; real failures still failing. Production service and controller; in-memory fakes.
using System.Reflection;
using System.Text.Json;
using AutoMapper;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Implementations;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using MeepleBoardApi.Controllers;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

var passed = 0;
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
async Task Check(string name, Func<Task> action) { await action(); passed++; Console.WriteLine("PASS " + name); }

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
(int Status, string Body) Read(IActionResult result) => result switch
{
    ObjectResult o => (o.StatusCode ?? 200, JsonSerializer.Serialize(o.Value, json)),
    _ => throw new Exception("unexpected result " + result.GetType().Name)
};

await Check("recovery: unknown address, unconfirmed and confirmed accounts get the same 200 and body; only the confirmed one is emailed", async () => {
    var world = new World();
    world.Add("confirmada@example.test", confirmed: true);
    world.Add("porconfirmar@example.test", confirmed: false);
    var answers = new List<(int, string)>();
    foreach (var email in new[] { "ninguem@example.test", "porconfirmar@example.test", "confirmada@example.test" })
        answers.Add(Read(await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = email, IsMobile = true })));
    Assert(answers.All(a => a.Item1 == 200), "status: " + string.Join(",", answers.Select(a => a.Item1)));
    Assert(answers.Select(a => a.Item2).Distinct().Count() == 1, "bodies differ: " + string.Join(" | ", answers.Select(a => a.Item2)));
    Assert(answers[0].Item2.Contains("\"code\":\"email_request_accepted\""), "stable code missing: " + answers[0].Item2);
    Assert(world.Mail.Sent.SequenceEqual(new[] { "reset:confirmada@example.test" }), "sent: " + string.Join(",", world.Mail.Sent));
    Assert(world.Logs.Items.Count == 1, "the per-account count records only the email actually sent");
});

await Check("resend: unknown address, confirmed and unconfirmed accounts get the same 200 and body; only the unconfirmed one is emailed", async () => {
    var world = new World();
    world.Add("confirmada@example.test", confirmed: true);
    world.Add("porconfirmar@example.test", confirmed: false);
    var answers = new List<(int, string)>();
    foreach (var email in new[] { "ninguem@example.test", "confirmada@example.test", "porconfirmar@example.test" })
        answers.Add(Read(await world.Controller().ResendEmailConfirmation(new ResendConfirmationDto { Email = email, IsMobile = true })));
    Assert(answers.All(a => a.Item1 == 200), "status: " + string.Join(",", answers.Select(a => a.Item1)));
    Assert(answers.Select(a => a.Item2).Distinct().Count() == 1, "bodies differ: " + string.Join(" | ", answers.Select(a => a.Item2)));
    Assert(world.Mail.Sent.SequenceEqual(new[] { "confirmation:porconfirmar@example.test" }), "sent: " + string.Join(",", world.Mail.Sent));
});

await Check("60 s apart: a repeat within the minute gets the same 429 and body with or without an account, and sends nothing more", async () => {
    var world = new World();
    world.Add("confirmada@example.test", confirmed: true);
    foreach (var email in new[] { "ninguem@example.test", "confirmada@example.test" })
        await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = email });
    world.Clock = world.Clock.AddSeconds(30);
    var repeats = new List<(int, string)>();
    foreach (var email in new[] { "ninguem@example.test", "confirmada@example.test" })
        repeats.Add(Read(await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = email })));
    Assert(repeats.All(r => r.Item1 == 429), "status: " + string.Join(",", repeats.Select(r => r.Item1)));
    Assert(repeats[0].Item2 == repeats[1].Item2 && repeats[0].Item2.Contains("\"code\":\"too_many_requests\""), "bodies: " + string.Join(" | ", repeats.Select(r => r.Item2)));
    Assert(world.Mail.Sent.Count == 1, "a refused request still sent an email");
});

await Check("3 a day per address: the fourth request in a day is refused alike; the next day counts again", async () => {
    var world = new World();
    world.Add("confirmada@example.test", confirmed: true);
    var statuses = new Dictionary<string, List<int>> { ["ninguem@example.test"] = new(), ["confirmada@example.test"] = new() };
    for (var i = 0; i < 4; i++)
    {
        foreach (var email in statuses.Keys)
            statuses[email].Add(Read(await world.Controller().ResendEmailConfirmation(new ResendConfirmationDto { Email = email })).Status);
        world.Clock = world.Clock.AddMinutes(2);
    }
    Assert(statuses.Values.All(s => s.SequenceEqual(new[] { 200, 200, 200, 429 })), "statuses: " + string.Join(" / ", statuses.Select(kv => kv.Key + " " + string.Join(",", kv.Value))));
    world.Clock = world.Clock.AddDays(1);
    Assert(Read(await world.Controller().ResendEmailConfirmation(new ResendConfirmationDto { Email = "ninguem@example.test" })).Status == 200, "next day");
});

await Check("the address is compared trimmed and without case: «Ana@Example.test » and «ana@example.test» share the limit", async () => {
    var world = new World();
    await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = "Ana@Example.test " });
    Assert(Read(await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = "ana@example.test" })).Status == 429, "different keys");
});

await Check("the per-account limits kept in EmailResendLogs still apply (e.g. after a restart) and answer like the per-address one", async () => {
    var world = new World();
    var user = world.Add("confirmada@example.test", confirmed: true);
    for (var i = 0; i < 3; i++) world.Logs.Items.Add(new EmailResendLog { UserId = user.Id, Reason = "reset", SentAt = DateTime.UtcNow.AddHours(-3 + i) });
    var limited = Read(await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = "confirmada@example.test" }));
    var fresh = new World();
    await fresh.Controller().ForgotPassword(new ForgotPasswordDto { Email = "ninguem@example.test" });
    var throttled = Read(await fresh.Controller().ForgotPassword(new ForgotPasswordDto { Email = "ninguem@example.test" }));
    Assert(limited == throttled, $"per-account {limited} vs per-address {throttled}");
    Assert(world.Mail.Sent.Count == 0, "sent despite the daily limit");
});

await Check("a real failure is not turned into the accepted answer: the email service error propagates", async () => {
    var world = new World();
    world.Add("confirmada@example.test", confirmed: true);
    world.Mail.Fail = true;
    var failed = false;
    try { await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = "confirmada@example.test" }); }
    catch (InvalidOperationException) { failed = true; }
    Assert(failed, "the failure was hidden");
});

await Check("an empty address is still refused with 400, the same for everyone", async () => {
    var world = new World();
    Assert(Read(await world.Controller().ForgotPassword(new ForgotPasswordDto { Email = " " })).Status == 400, "forgot");
    Assert(world.Controller().ResendEmailConfirmation(new ResendConfirmationDto { Email = "" }).Result is BadRequestObjectResult, "resend");
});

Console.WriteLine($"{passed} passed");

sealed class World
{
    public DateTime Clock = new(2026, 10, 22, 10, 0, 0, DateTimeKind.Utc);
    public readonly Users Accounts = new();
    public readonly Mail Mail = new();
    public readonly Logs Logs = new();
    private readonly EmailRequestThrottle _throttle;
    public World() => _throttle = new EmailRequestThrottle(() => Clock);
    public User Add(string email, bool confirmed)
    {
        var user = new User(email.Split('@')[0], email, "Local") { EmailConfirmed = confirmed };
        Accounts.Items.Add(user);
        return user;
    }
    public AuthController Controller()
    {
        var service = new AuthService(Accounts, Mail, Throwing<ITokenService>(), NullLogger<AuthService>.Instance, Logs, Throwing<IMapper>(), _throttle);
        return new AuthController(service, Throwing<ITokenService>(), Accounts, Mail, NullLogger<AuthController>.Instance);
    }
    static T Throwing<T>() where T : class => DispatchProxy.Create<T, Unused>();
}

public class Unused : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => throw new NotSupportedException(method?.Name);
}

sealed class Users : UserManager<User>
{
    public readonly List<User> Items = new();
    public Users() : base(new Store(), Microsoft.Extensions.Options.Options.Create(new IdentityOptions()), null!, [], [], null!, new IdentityErrorDescriber(), null!, NullLogger<UserManager<User>>.Instance) { }
    public override Task<User?> FindByEmailAsync(string email) =>
        Task.FromResult(Items.FirstOrDefault(u => string.Equals(u.Email, email.Trim(), StringComparison.OrdinalIgnoreCase)));
    public override Task<string> GeneratePasswordResetTokenAsync(User user) => Task.FromResult("reset-token");
    public override Task<string> GenerateEmailConfirmationTokenAsync(User user) => Task.FromResult("confirmation-token");

    sealed class Store : IUserStore<User>
    {
        public void Dispose() { }
        public Task<string> GetUserIdAsync(User user, CancellationToken c) => Task.FromResult(user.Id.ToString());
        public Task<string?> GetUserNameAsync(User user, CancellationToken c) => Task.FromResult(user.UserName);
        public Task SetUserNameAsync(User user, string? name, CancellationToken c) => throw new NotSupportedException();
        public Task<string?> GetNormalizedUserNameAsync(User user, CancellationToken c) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(User user, string? name, CancellationToken c) => throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(User user, CancellationToken c) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(User user, CancellationToken c) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(User user, CancellationToken c) => throw new NotSupportedException();
        public Task<User?> FindByIdAsync(string id, CancellationToken c) => throw new NotSupportedException();
        public Task<User?> FindByNameAsync(string name, CancellationToken c) => throw new NotSupportedException();
    }
}

sealed class Mail : IEmailService
{
    public readonly List<string> Sent = new();
    public bool Fail;
    public Task SendConfirmationEmailAsync(string recipientEmail, string recipientName, string confirmationLink) => Record("confirmation:" + recipientEmail);
    public Task SendPasswordResetEmailAsync(string recipientEmail, string recipientName, string resetLink) => Record("reset:" + recipientEmail);
    public Task SendAccountDeletionLinkAsync(string recipientEmail, string recipientName, string confirmationLink) => throw new NotSupportedException();
    public Task SendAccountDeletedAsync(string recipientEmail, string recipientName) => throw new NotSupportedException();
    Task Record(string what)
    {
        if (Fail) throw new InvalidOperationException("email provider unavailable");
        Sent.Add(what);
        return Task.CompletedTask;
    }
}

sealed class Logs : IEmailResendLogRepository
{
    public readonly List<EmailResendLog> Items = new();
    public Task AddAsync(EmailResendLog log) { Items.Add(log); return Task.CompletedTask; }
    public Task<int> CountResendsTodayAsync(Guid userId, string reason) =>
        Task.FromResult(Items.Count(l => l.UserId == userId && l.Reason == reason && l.SentAt.Date == DateTime.UtcNow.Date));
    public Task<DateTime?> GetLastResendTimeAsync(Guid userId, string reason) =>
        Task.FromResult(Items.Where(l => l.UserId == userId && l.Reason == reason).Select(l => (DateTime?)l.SentAt).Max());
}
