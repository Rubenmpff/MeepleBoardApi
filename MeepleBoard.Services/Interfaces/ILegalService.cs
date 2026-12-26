using MeepleBoard.Services.Mapping.Dtos;

namespace MeepleBoard.Services.Interfaces
{
    public interface ILegalService
    {
        Task<IReadOnlyList<LegalDocumentDto>> GetCurrentAsync(CancellationToken ct = default);
        Task<LegalStatusDto> GetStatusAsync(Guid userId, CancellationToken ct = default);
        Task AcceptAsync(Guid userId, IReadOnlyCollection<Guid> documentIds, string source, CancellationToken ct = default);
        Task<IReadOnlyList<LegalDocumentDto>> GetAllAsync(CancellationToken ct = default);
        Task<LegalDocumentDto> PublishAsync(Guid adminId, PublishLegalDocumentDto dto, CancellationToken ct = default);
    }
}
