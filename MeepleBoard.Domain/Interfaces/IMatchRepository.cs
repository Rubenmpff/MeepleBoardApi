using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Enums;

namespace MeepleBoard.Domain.Interfaces
{
    public interface IMatchRepository
    {
        Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken = default);
        ValueTask<Match?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetAllAsync(int pageIndex = 0, int pageSize = 10, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetPageForUserAsync(Guid userId, int pageIndex, int pageSize, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetByUserIdAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetByGameIdAsync(Guid gameId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetMatchesByPeriodAsync(DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetOpenJournalMatchesAsync(CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetRecentMatchesSinceAsync(int count, DateTime? startDate = null, CancellationToken cancellationToken = default);
        Task<int> GetTotalMatchesByGameAsync(Guid gameId, CancellationToken cancellationToken = default);

        // ✅ Projecções optimizadas
        Task<(Guid? GameId, string Name, string Date, string Winner, string? ImageUrl, string? GameMode, string? Result, List<string> WinnerNames)?> GetLastMatchProjectionForUserAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetPendingJournalMatchesForUserAsync(Guid userId, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Match>> GetMatchHistoryByGameForUserAsync(Guid gameId, Guid userId, CancellationToken cancellationToken = default);

        // ✅ Retorna lista de ratings — double? não funciona como tipo genérico EF Core
        Task<IReadOnlyList<double>> GetRatingsForGameByUserAsync(Guid gameId, Guid userId, CancellationToken cancellationToken = default);

        /// <summary>
        /// Número de partidas registadas por este utilizador, e a data da última,
        /// agrupado por jogo. Usado para "Já joguei" automático e para "há X dias".
        /// </summary>
        Task<IReadOnlyDictionary<Guid, (int Count, DateTime LastPlayed)>> GetPlayCountsByGameForUserAsync(
            Guid userId, CancellationToken cancellationToken = default);

        Task AddAsync(Match match, CancellationToken cancellationToken = default);
        Task UpdateAsync(Match match, CancellationToken cancellationToken = default);

        /// <summary>Expansions used in these matches, with their games (read only).</summary>
        Task<IReadOnlyList<MatchExpansion>> GetExpansionsAsync(IReadOnlyCollection<Guid> matchIds, CancellationToken cancellationToken = default);

        /// <summary>Stages the match's expansions as exactly these (added, kept or removed); saved with the next SaveChanges.</summary>
        Task SetExpansionsAsync(Guid matchId, IReadOnlyCollection<Guid> expansionIds, CancellationToken cancellationToken = default);
        Task DeleteAsync(Guid id, Guid? gameId = null, CancellationToken cancellationToken = default);
        Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

        /// <summary>The match this creator already saved with this request key, and its request fingerprint (idempotency).</summary>
        Task<(Guid Id, string? Fingerprint)?> FindByClientRequestAsync(Guid creatorId, Guid clientRequestId, CancellationToken cancellationToken = default);

        /// <summary>Forgets the changes of a save that failed, so the request can be answered from what is stored.</summary>
        void DiscardPendingChanges();

        /// <summary>Every match of a game, read now (nothing cached), as the duration statistics need it.</summary>
        Task<IReadOnlyList<DurationRow>> GetDurationRowsForGameAsync(Guid gameId, Guid viewerId, CancellationToken cancellationToken = default);
    }

    /// <summary>One match of a game, as the duration statistics need it. Never leaves the server.</summary>
    public sealed record DurationRow(
        Guid MatchId, Guid? CreatorId, int? Minutes, DurationMethod? Method, bool Solo, int Players,
        bool ViewerPlayed, bool EveryoneShares);
}