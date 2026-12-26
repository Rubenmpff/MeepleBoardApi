// C12/D8: legal documents by version and acceptance by the person — exact current versions only, never retroactive,
// privacy informative, a new version asks again. LegalService over an in-memory repository; no database.
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Implementations;
using MeepleBoard.Services.Mapping.Dtos;

var passed = 0;
void Assert(bool value, string message) { if (!value) throw new Exception(message); }
async Task Check(string name, Func<Task> action) { await action(); passed++; Console.WriteLine("PASS " + name); }
async Task Throws<T>(Func<Task> action, string message) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception(message); }

var repo = new MemoryLegal();
var legal = new LegalService(repo);
Guid admin = Guid.NewGuid(), ana = Guid.NewGuid(), old = Guid.NewGuid();
PublishLegalDocumentDto Doc(string kind, string version, bool requires = true) => new() { Kind = kind, Version = version, Title = kind + " " + version, Url = "https://example.invalid/" + kind + "/" + version, RequiresAcceptance = requires };

await Check("with no document published nothing is pending and nothing is recorded for anyone", async () => {
    var status = await legal.GetStatusAsync(old);
    Assert(!status.Pending && status.Documents.Count == 0 && repo.Acceptances.Count == 0, "nothing");
});

await Check("publishing: https only, a version once per kind; privacy is informative (never requires acceptance)", async () => {
    await Throws<ArgumentException>(() => legal.PublishAsync(admin, new() { Kind = "Terms", Version = "1", Title = "T", Url = "http://example.invalid" }), "https only");
    await legal.PublishAsync(admin, Doc("Terms", "2026-12-01"));
    await legal.PublishAsync(admin, Doc("CommunityRules", "2026-12-01"));
    var privacy = await legal.PublishAsync(admin, Doc("Privacy", "2026-12-01", requires: true));
    Assert(!privacy.RequiresAcceptance, "privacy never accepted");
    await Throws<InvalidOperationException>(() => legal.PublishAsync(admin, Doc("Terms", "2026-12-01")), "the same version twice");
});

await Check("an existing account is asked, never given an acceptance it did not make", async () => {
    var status = await legal.GetStatusAsync(old);
    Assert(status.Pending, "pending at the next entry");
    Assert(status.Documents.Where(d => d.Document.RequiresAcceptance).All(d => !d.Accepted && d.AcceptedAt == null), "nothing accepted");
    Assert(repo.Acceptances.All(a => a.UserId != old), "no record");
});

await Check("accepting the exact current versions records version, moment and source; again changes nothing", async () => {
    var current = (await legal.GetCurrentAsync()).Where(d => d.RequiresAcceptance).Select(d => d.Id).ToList();
    await legal.AcceptAsync(ana, current, "prompt");
    await legal.AcceptAsync(ana, current, "prompt");
    var mine = repo.Acceptances.Where(a => a.UserId == ana).ToList();
    Assert(mine.Count == 2 && mine.All(a => a.Version == "2026-12-01" && a.Source == "prompt" && a.AcceptedAt <= DateTime.UtcNow), "two documents, once each");
    Assert(!(await legal.GetStatusAsync(ana)).Pending, "nothing pending");
});

await Check("a new version that requires acceptance asks again; the old acceptance stays as history; an old version is refused", async () => {
    var before = (await legal.GetCurrentAsync()).Single(d => d.Kind == "Terms").Id;
    await Task.Delay(5);
    await legal.PublishAsync(admin, Doc("Terms", "2027-01-15"));
    var status = await legal.GetStatusAsync(ana);
    Assert(status.Pending, "asked again");
    var terms = status.Documents.Single(d => d.Document.Kind == "Terms");
    Assert(!terms.Accepted && terms.AcceptedVersion == "2026-12-01", "says which version was accepted before");
    await Throws<InvalidOperationException>(() => legal.AcceptAsync(ana, new[] { before }, "prompt"), "an old version is not current");
    await Throws<InvalidOperationException>(() => legal.AcceptAsync(ana, new[] { Guid.NewGuid() }, "prompt"), "an unknown document");
    var privacy = (await legal.GetCurrentAsync()).Single(d => d.Kind == "Privacy").Id;
    await Throws<InvalidOperationException>(() => legal.AcceptAsync(ana, new[] { privacy }, "prompt"), "privacy is not accepted");
});

await Check("a version published without requiring acceptance does not ask anyone again", async () => {
    var rules = (await legal.GetCurrentAsync()).Where(d => d.RequiresAcceptance).Select(d => d.Id).ToList();
    await legal.AcceptAsync(ana, rules, "prompt");
    await Task.Delay(5);
    await legal.PublishAsync(admin, Doc("CommunityRules", "2027-02-01-correcao", requires: false));
    Assert(!(await legal.GetStatusAsync(ana)).Pending, "an editorial correction asks nobody");
});

Console.WriteLine($"{passed} legal acceptance checks passed");

sealed class MemoryLegal : ILegalRepository
{
    public readonly List<LegalDocument> Documents = new();
    public readonly List<LegalAcceptance> Acceptances = new();
    public Task<IReadOnlyList<LegalDocument>> GetCurrentAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<LegalDocument>>(Documents.GroupBy(d => d.Kind).Select(g => g.OrderByDescending(d => d.PublishedAt).First()).OrderBy(d => d.Kind).ToList());
    public Task<IReadOnlyList<LegalDocument>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LegalDocument>>(Documents.ToList());
    public Task<bool> VersionExistsAsync(LegalDocumentKind kind, string version, CancellationToken ct = default) => Task.FromResult(Documents.Any(d => d.Kind == kind && d.Version == version));
    public Task<IReadOnlyList<LegalAcceptance>> GetAcceptancesAsync(Guid userId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<LegalAcceptance>>(Acceptances.Where(a => a.UserId == userId).OrderByDescending(a => a.AcceptedAt).ToList());
    public Task AddDocumentAsync(LegalDocument document, CancellationToken ct = default) { Documents.Add(document); return Task.CompletedTask; }
    public Task AddAcceptanceAsync(LegalAcceptance acceptance, CancellationToken ct = default) { Acceptances.Add(acceptance); return Task.CompletedTask; }
    public Task SaveChangesAsync(CancellationToken ct = default) => Task.CompletedTask;
}
