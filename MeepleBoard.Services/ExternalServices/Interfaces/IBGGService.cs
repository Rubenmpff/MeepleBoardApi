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
        /// The ranked suggestions BGG has for a query (one /search, then /thing for at most <paramref name="maxCandidates"/>
        /// best text matches), unpaged and uncached. Throws when BGG fails, so an outage is never mistaken for "no games".
        /// </summary>
        Task<List<GameSuggestionDto>> SearchSuggestionPoolAsync(string query, int maxCandidates, CancellationToken cancellationToken = default);
    }
}