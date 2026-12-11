using MeepleBoard.Domain.Entities;

namespace MeepleBoard.Domain.Interfaces
{
    public interface ILegalRepository
    {
        /// <summary>The current (latest published) version of each kind.</summary>
        Task<IReadOnlyList<LegalDocument>> GetCurrentAsync(CancellationToken ct = default);
        Task<IReadOnlyList<LegalDocument>> GetAllAsync(CancellationToken ct = default);
        Task<bool> VersionExistsAsync(LegalDocumentKind kind, string version, CancellationToken ct = default);
        Task<IReadOnlyList<LegalAcceptance>> GetAcceptancesAsync(Guid userId, CancellationToken ct = default);
        Task AddDocumentAsync(LegalDocument document, CancellationToken ct = default);
        Task AddAcceptanceAsync(LegalAcceptance acceptance, CancellationToken ct = default);
        Task SaveChangesAsync(CancellationToken ct = default);
    }
}
