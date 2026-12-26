using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;

namespace MeepleBoard.Services.Implementations
{
    /// <summary>
    /// C12/D8: legal documents by version and who accepted which version. Acceptance is recorded only from the person's
    /// own action, for an exact current version: accepting an older or unknown version is refused, and accounts that
    /// existed before a document are asked at their next entry — nothing is ever recorded for them in advance.
    /// </summary>
    public class LegalService : ILegalService
    {
        public const string StaleVersion = "Esta versão já não é a atual. Revê o documento e aceita a versão em vigor.";
        private readonly ILegalRepository _repo;
        public LegalService(ILegalRepository repo) => _repo = repo;

        private static LegalDocumentDto Map(LegalDocument d) => new(d.Id, d.Kind.ToString(), d.Version, d.Title, d.Url, d.RequiresAcceptance, d.PublishedAt);

        public async Task<IReadOnlyList<LegalDocumentDto>> GetCurrentAsync(CancellationToken ct = default)
            => (await _repo.GetCurrentAsync(ct)).Select(Map).ToList();

        public async Task<LegalStatusDto> GetStatusAsync(Guid userId, CancellationToken ct = default)
        {
            var current = await _repo.GetCurrentAsync(ct);
            var accepted = await _repo.GetAcceptancesAsync(userId, ct);
            var items = current.Select(d =>
            {
                var exact = accepted.FirstOrDefault(a => a.LegalDocumentId == d.Id);
                var latest = accepted.FirstOrDefault(a => a.Kind == d.Kind);
                return new LegalStatusItemDto(Map(d), exact != null, (exact ?? latest)?.AcceptedAt, (exact ?? latest)?.Version);
            }).ToList();
            return new LegalStatusDto(items, items.Any(i => i.Document.RequiresAcceptance && !i.Accepted));
        }

        public async Task AcceptAsync(Guid userId, IReadOnlyCollection<Guid> documentIds, string source, CancellationToken ct = default)
        {
            if (userId == Guid.Empty || documentIds.Count == 0) throw new ArgumentException("Indica os documentos aceites.");
            var current = (await _repo.GetCurrentAsync(ct)).Where(d => d.RequiresAcceptance).ToDictionary(d => d.Id);
            if (documentIds.Any(id => !current.ContainsKey(id))) throw new InvalidOperationException(StaleVersion);
            var already = (await _repo.GetAcceptancesAsync(userId, ct)).Select(a => a.LegalDocumentId).ToHashSet();
            foreach (var id in documentIds.Distinct().Where(id => !already.Contains(id)))
                await _repo.AddAcceptanceAsync(new LegalAcceptance(userId, current[id], source), ct);
            await _repo.SaveChangesAsync(ct);
        }

        public async Task<IReadOnlyList<LegalDocumentDto>> GetAllAsync(CancellationToken ct = default)
            => (await _repo.GetAllAsync(ct)).Select(Map).ToList();

        public async Task<LegalDocumentDto> PublishAsync(Guid adminId, PublishLegalDocumentDto dto, CancellationToken ct = default)
        {
            if (!Enum.TryParse<LegalDocumentKind>(dto.Kind, true, out var kind)) throw new ArgumentException("Tipo de documento desconhecido.");
            var document = new LegalDocument(kind, dto.Version, dto.Title, dto.Url, dto.RequiresAcceptance, adminId);
            if (await _repo.VersionExistsAsync(kind, document.Version, ct)) throw new InvalidOperationException("Essa versão já foi publicada.");
            await _repo.AddDocumentAsync(document, ct);
            await _repo.SaveChangesAsync(ct);
            return Map(document);
        }
    }
}
