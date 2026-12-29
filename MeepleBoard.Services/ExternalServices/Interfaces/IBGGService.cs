using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Mapping.Dtos;

namespace MeepleBoard.Services.Interfaces
{
    public interface IBGGService
    {
        Task<GameDto?> GetGameByNameAsync(string gameName, CancellationToken cancellationToken = default);

        Task<GameDto?> GetGameByIdAsync(string gameId, CancellationToken cancellationToken = default);

        Task<List<GameDto>> GetHotGamesAsync(CancellationToken cancellationToken = default);

        Task<List<GameDto>> GetGamesByIdsAsync(List<string> ids, CancellationToken cancellationToken = default);

        Task<List<GameDto>> SearchGamesAsync(string gameName, CancellationToken cancellationToken = default);

        Task<List<GameSuggestionDto>> SearchGameSuggestionsAsync(string query, int offset = 0, int limit = 10, CancellationToken cancellationToken = default);

        /// <summary>
        /// Every game BGG's /search finds for a query (one request), with only what /search gives: id, name, year and
        /// whether it is an expansion. Ordered by text match; at most <paramref name="maxItems"/> (Truncated says so).
        /// Uncached; throws when BGG fails, so an outage is never mistaken for "no games".
        /// </summary>
        Task<BggSearchListing> SearchListingAsync(string query, int maxItems, CancellationToken cancellationToken = default);

        /// <summary>Cover, players, rating and type of these games (/thing, 20 per request). Uncached; throws when BGG fails.</summary>
        Task<List<GameSuggestionDto>> GetSuggestionDetailsAsync(IReadOnlyCollection<int> bggIds, CancellationToken cancellationToken = default);

        /// <summary>The expansions BGG links to this base game (id and name only, one /thing). Uncached; throws when BGG fails.</summary>
        Task<List<GameSuggestionDto>> GetExpansionLinksAsync(int baseGameBggId, CancellationToken cancellationToken = default);
    }

    /// <summary>What BGG's /search found: <c>Truncated</c> when there were more games than the limit kept.</summary>
    public sealed record BggSearchListing(IReadOnlyList<GameSuggestionDto> Games, bool Truncated);
}