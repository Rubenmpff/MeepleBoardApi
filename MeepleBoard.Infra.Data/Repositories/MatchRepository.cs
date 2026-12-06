using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Infra.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace MeepleBoard.Infra.Data.Repositories
{
    public class MatchRepository : IMatchRepository
    {
        private readonly MeepleBoardDbContext _context;

        public MatchRepository(MeepleBoardDbContext context)
        {
            _context = context;
        }

        // ── GetById — inclui tudo para detalhe/avaliação ──────────────────────
        public async ValueTask<Match?> GetByIdAsync(
            Guid id, CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers).ThenInclude(mp => mp.User)
                .Include(m => m.Winner)
                .Include(m => m.JournalEntries)
                .AsSplitQuery()
                .AsNoTrackingWithIdentityResolution()
                .FirstOrDefaultAsync(m => m.Id == id, cancellationToken);
        }

        // ── Projecção: última partida do utilizador ───────────────────────────
        // Devolve tuplo simples — repositório não conhece DTOs (arquitectura limpa)
        public async Task<(Guid? GameId, string Name, string Date, string Winner, string? ImageUrl, string? GameMode, string? Result, List<string> WinnerNames)?> GetLastMatchProjectionForUserAsync(
            Guid userId, CancellationToken cancellationToken = default)
        {
            var result = await _context.Matches
                .Where(m => m.MatchPlayers.Any(mp => mp.UserId == userId))
                .OrderByDescending(m => m.MatchDate)
                .Select(m => new
                {
                    GameId = m.Game != null ? (Guid?)m.Game.Id : null,
                    Name = m.Game != null ? m.Game.Name : "Desconhecido",
                    Date = m.MatchDate.ToString("yyyy-MM-dd"),
                    Winner = m.Winner != null ? m.Winner.UserName ?? "" : "",
                    m.GameMode, m.Result,
                    WinnerNames = m.MatchPlayers.Where(p => p.Outcome == "Win").Select(p => p.User != null ? p.User.UserName ?? "Nome do vencedor indisponível" : "Nome do vencedor indisponível").ToList(),
                    ImageUrl = m.Game != null ? m.Game.ImageUrl : null,
                })
                .AsNoTracking()
                .FirstOrDefaultAsync(cancellationToken);

            if (result == null) return null;
            return (result.GameId, result.Name, result.Date, result.Winner, result.ImageUrl, result.GameMode, result.Result, result.WinnerNames);
        }

        // ── Projecção: partidas pendentes de avaliação ────────────────────────
        public async Task<IReadOnlyList<Match>> GetPendingJournalMatchesForUserAsync(
            Guid userId, CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Where(m =>
                    m.MatchPlayers.Any(mp => mp.UserId == userId) &&
                    !m.JournalEntries.Any(e => e.UserId == userId && e.PersonalRating != null) &&
                    // Open diaries, and the ratings this person chose to give later («Avaliar depois»), also once closed.
                    (m.JournalStatus == MatchJournalStatus.Open || m.JournalEntries.Any(e => e.UserId == userId && e.RatingDeferred)))
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers).ThenInclude(mp => mp.User)
                .Include(m => m.JournalEntries)
                .AsSplitQuery()
                .AsNoTrackingWithIdentityResolution()
                .OrderByDescending(m => m.MatchDate)
                .ToListAsync(cancellationToken);
        }

        // ── Projecção: historial por jogo/utilizador ──────────────────────────
        public async Task<IReadOnlyList<Match>> GetMatchHistoryByGameForUserAsync(
            Guid gameId, Guid userId, CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Where(m =>
                    m.GameId == gameId &&
                    m.MatchPlayers.Any(mp => mp.UserId == userId))
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers).ThenInclude(mp => mp.User)
                .Include(m => m.Winner)
                .AsSplitQuery()
                .AsNoTrackingWithIdentityResolution()
                .OrderByDescending(m => m.MatchDate)
                .ToListAsync(cancellationToken);
        }

        // ── Projecção: ratings por jogo/utilizador ───────────────────────────
        // ✅ Retorna lista de doubles — double? não funciona como tipo genérico EF Core
        //
        // Une duas fontes (as mesmas da média MeepleBoard, GameRepository.RecomputeMeepleBoardRatingAsync, mas sem
        // excluir partidas não oficiais: «A tua média» inclui todas):
        //   1. MatchJournalEntry — a fonte normal, a avaliação do utilizador no diário
        //   2. Match.PersonalRating (legado) — só para partidas sem NENHUMA entrada
        //      de diário ainda, para não perder avaliações antigas órfãs
        public async Task<IReadOnlyList<double>> GetRatingsForGameByUserAsync(
            Guid gameId, Guid userId, CancellationToken cancellationToken = default)
        {
            var journalRatings = _context.MatchJournalEntries
                .Where(e =>
                    e.UserId == userId &&
                    e.PersonalRating.HasValue &&
                    e.Match!.GameId == gameId &&
                    e.Match.MatchPlayers.Any(p => p.UserId == userId))
                .Select(e => (double)e.PersonalRating!.Value);

            var legacyMatchRatings = _context.Matches
                .Where(m =>
                    m.GameId == gameId &&
                    m.PersonalRating != null &&
                    !m.JournalEntries.Any() &&
                    m.MatchPlayers.Any(mp => mp.UserId == userId))
                .Select(m => m.PersonalRating!.Value);

            return await journalRatings.Concat(legacyMatchRatings).ToListAsync(cancellationToken);
        }

        // ── "Já joguei" automático ───────────────────────────────────────────

        public async Task<IReadOnlyDictionary<Guid, (int Count, DateTime LastPlayed)>> GetPlayCountsByGameForUserAsync(
            Guid userId, CancellationToken cancellationToken = default)
        {
            var stats = await _context.MatchPlayers
                .AsNoTracking()
                .Where(mp => mp.UserId == userId)
                .GroupBy(mp => mp.Match!.GameId)
                .Select(g => new
                {
                    GameId = g.Key,
                    Count = g.Count(),
                    LastPlayed = g.Max(mp => mp.Match!.MatchDate),
                })
                .ToListAsync(cancellationToken);

            return stats.ToDictionary(x => x.GameId, x => (x.Count, x.LastPlayed));
        }

        // ── Queries standard ──────────────────────────────────────────────────

        public async Task<IReadOnlyList<Match>> GetAllAsync(
            int pageIndex = 0, int pageSize = 10,
            CancellationToken cancellationToken = default)
        {
            if (pageIndex < 0) pageIndex = 0;
            if (pageSize <= 0) pageSize = 10;

            return await _context.Matches
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers).ThenInclude(mp => mp.User)
                .AsSplitQuery()
                .AsNoTrackingWithIdentityResolution()
                .OrderByDescending(m => m.MatchDate)
                .Skip(pageIndex * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<Match>> GetPageForUserAsync(Guid userId, int pageIndex, int pageSize, CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Where(m => m.MatchPlayers.Any(p => p.UserId == userId))
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers).ThenInclude(p => p.User)
                .AsSplitQuery().AsNoTrackingWithIdentityResolution()
                .OrderByDescending(m => m.MatchDate)
                .Skip(pageIndex * pageSize).Take(pageSize)
                .ToListAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<Match>> GetByUserIdAsync(
            Guid userId, CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Where(m => m.MatchPlayers.Any(mp => mp.UserId == userId))
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers).ThenInclude(mp => mp.User)
                .AsSplitQuery()
                .AsNoTrackingWithIdentityResolution()
                .OrderByDescending(m => m.MatchDate)
                .ToListAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<Match>> GetByGameIdAsync(
            Guid gameId, CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Where(m => m.GameId == gameId)
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers).ThenInclude(mp => mp.User)
                .AsSplitQuery()
                .AsNoTrackingWithIdentityResolution()
                .OrderByDescending(m => m.MatchDate)
                .ToListAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<Match>> GetMatchesByPeriodAsync(
            DateTime startDate, DateTime endDate,
            CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Where(m => m.MatchDate >= startDate && m.MatchDate <= endDate)
                .Include(m => m.Game)
                .AsNoTrackingWithIdentityResolution()
                .OrderByDescending(m => m.MatchDate)
                .ToListAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<Match>> GetOpenJournalMatchesAsync(
            CancellationToken cancellationToken = default)
        {
            return await _context.Matches
                .Where(m => m.JournalStatus == MatchJournalStatus.Open)
                .Include(m => m.Game)
                .Include(m => m.MatchPlayers)
                .Include(m => m.JournalEntries)
                .AsSplitQuery()
                .AsNoTrackingWithIdentityResolution()
                .ToListAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<Match>> GetRecentMatchesSinceAsync(
            int count = 10, DateTime? startDate = null,
            CancellationToken cancellationToken = default)
        {
            var query = _context.Matches.AsQueryable();
            if (startDate.HasValue)
                query = query.Where(m => m.MatchDate >= startDate.Value);

            return await query
                .Include(m => m.Game)
                .OrderByDescending(m => m.MatchDate)
                .Take(count)
                .AsNoTrackingWithIdentityResolution()
                .ToListAsync(cancellationToken);
        }

        public Task<int> GetTotalMatchesByGameAsync(
            Guid gameId, CancellationToken cancellationToken = default)
            => _context.Matches.AsNoTracking().CountAsync(m => m.GameId == gameId, cancellationToken);

        public async Task<IReadOnlyList<DurationRow>> GetDurationRowsForGameAsync(Guid gameId, Guid viewerId, CancellationToken cancellationToken = default)
            // Mode: the explicit mode; matches recorded before it existed use their stored solo flag (never a catalogue guess).
            => await _context.Matches.AsNoTracking().Where(m => m.GameId == gameId)
                .Select(m => new DurationRow(m.Id, m.CreatorId, m.DurationInMinutes, m.DurationMethod,
                    m.GameMode != null ? m.GameMode == "SOLO" : m.IsSoloGame, m.MatchPlayers.Count,
                    m.MatchPlayers.Any(p => p.UserId == viewerId),
                    m.MatchPlayers.Any() && m.MatchPlayers.All(p => p.User!.ContributesDurationStats)))
                .ToListAsync(cancellationToken);

        public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken = default)
            => _context.Matches.AnyAsync(m => m.Id == id, cancellationToken);

        // ── Escrita ───────────────────────────────────────────────────────────

        public async Task AddAsync(Match match, CancellationToken cancellationToken = default)
            => await _context.Matches.AddAsync(match, cancellationToken);

        public async Task<IReadOnlyList<MatchExpansion>> GetExpansionsAsync(IReadOnlyCollection<Guid> matchIds, CancellationToken cancellationToken = default)
        {
            if (matchIds.Count == 0) return Array.Empty<MatchExpansion>();
            return await _context.MatchExpansions.AsNoTracking().Include(x => x.Expansion)
                .Where(x => matchIds.Contains(x.MatchId)).ToListAsync(cancellationToken);
        }

        public async Task SetExpansionsAsync(Guid matchId, IReadOnlyCollection<Guid> expansionIds, CancellationToken cancellationToken = default)
        {
            var current = await _context.MatchExpansions.Where(x => x.MatchId == matchId).ToListAsync(cancellationToken);
            _context.MatchExpansions.RemoveRange(current.Where(x => !expansionIds.Contains(x.ExpansionId)));
            foreach (var id in expansionIds.Where(id => current.All(x => x.ExpansionId != id)))
                await _context.MatchExpansions.AddAsync(new MatchExpansion(matchId, id), cancellationToken);
        }

        public async Task UpdateAsync(Match match, CancellationToken cancellationToken = default)
        {
            // Attach only the match; related users and private journals remain read-only.
            _context.Entry(match).State = EntityState.Modified;
            if (match.Result != null)
            {
                foreach (var player in match.MatchPlayers.ToList())
                {
                    var stored = await _context.MatchPlayers.FindAsync(new object[] { player.Id }, cancellationToken);
                    if (stored != null && player.Outcome != null && stored.Outcome != player.Outcome)
                        stored.SetOutcome(player.Outcome);
                }
            }
            // The service/job owns SaveChanges and its affected-row count.
        }

        public async Task DeleteAsync(
            Guid id, Guid? gameId = null,
            CancellationToken cancellationToken = default)
        {
            if (gameId.HasValue)
            {
                var matches = await _context.Matches
                    .Where(m => m.GameId == gameId.Value)
                    .ToListAsync(cancellationToken);
                if (matches.Any())
                    _context.Matches.RemoveRange(matches);
            }
            else
            {
                var match = await _context.Matches.FindAsync(new object[] { id }, cancellationToken);
                if (match == null) throw new KeyNotFoundException("A partida não foi encontrada.");
                _context.Matches.Remove(match);
            }
        }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            => _context.SaveChangesAsync(cancellationToken);

        public async Task<(Guid Id, string? Fingerprint)?> FindByClientRequestAsync(Guid creatorId, Guid clientRequestId, CancellationToken cancellationToken = default)
        {
            var row = await _context.Matches.AsNoTracking()
                .Where(m => m.CreatorId == creatorId && m.ClientRequestId == clientRequestId)
                .Select(m => new { m.Id, m.ClientRequestFingerprint })
                .FirstOrDefaultAsync(cancellationToken);
            return row == null ? null : (row.Id, row.ClientRequestFingerprint);
        }

        public void DiscardPendingChanges() => _context.ChangeTracker.Clear();
    }
}
