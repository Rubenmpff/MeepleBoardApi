using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Infra.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace MeepleBoard.Infra.Data.Repositories
{
    public class LegalRepository : ILegalRepository
    {
        private readonly MeepleBoardDbContext _context;
        public LegalRepository(MeepleBoardDbContext context) => _context = context;

        public async Task<IReadOnlyList<LegalDocument>> GetCurrentAsync(CancellationToken ct = default)
        {
            var all = await _context.LegalDocuments.AsNoTracking().ToListAsync(ct);
            return all.GroupBy(d => d.Kind).Select(g => g.OrderByDescending(d => d.PublishedAt).First()).OrderBy(d => d.Kind).ToList();
        }

        public async Task<IReadOnlyList<LegalDocument>> GetAllAsync(CancellationToken ct = default)
            => await _context.LegalDocuments.AsNoTracking().OrderBy(d => d.Kind).ThenByDescending(d => d.PublishedAt).ToListAsync(ct);

        public Task<bool> VersionExistsAsync(LegalDocumentKind kind, string version, CancellationToken ct = default)
            => _context.LegalDocuments.AnyAsync(d => d.Kind == kind && d.Version == version, ct);

        public async Task<IReadOnlyList<LegalAcceptance>> GetAcceptancesAsync(Guid userId, CancellationToken ct = default)
            => await _context.LegalAcceptances.AsNoTracking().Where(a => a.UserId == userId).OrderByDescending(a => a.AcceptedAt).ToListAsync(ct);

        public async Task AddDocumentAsync(LegalDocument document, CancellationToken ct = default) => await _context.LegalDocuments.AddAsync(document, ct);
        public async Task AddAcceptanceAsync(LegalAcceptance acceptance, CancellationToken ct = default) => await _context.LegalAcceptances.AddAsync(acceptance, ct);
        public Task SaveChangesAsync(CancellationToken ct = default) => _context.SaveChangesAsync(ct);
    }
}
