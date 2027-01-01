using MeepleBoard.Domain.Entities;
using MeepleBoard.Services.Catalog;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Mapping.Dtos;

public interface IGameService
{
    // Leitura / Pesquisa
    Task<PagedResponse<GameDto>> GetAllAsync(
        int pageIndex,
        int pageSize,
        CancellationToken ct = default);

    /// <summary>
    /// Jogos ordenados pela nota interna do MeepleBoard
    /// (média das avaliações dos jogadores).
    /// </summary>
    Task<PagedResponse<GameDto>> GetRankingsAsync(
        int pageIndex,
        int pageSize,
        CancellationToken ct = default);

    /// <summary>
    /// Jogos ordenados por "meepleboard" (nota interna)
    /// ou "bgg" (nota média do BGG).
    /// </summary>
    Task<PagedResponse<GameDto>> GetRankingsAsync(
        int pageIndex,
        int pageSize,
        string source,
        CancellationToken ct = default);

    /// <summary>
    /// Ranking pessoal: só os jogos que o utilizador avaliou,
    /// pela média das suas próprias notas.
    /// </summary>
    Task<PagedResponse<GameDto>> GetPersonalRankingsAsync(
        Guid userId,
        int pageIndex,
        int pageSize,
        CancellationToken ct = default);

    /// <summary>
    /// Recalcula o MeepleBoardScore de todos os jogos a partir das avaliações
    /// já existentes no diário.
    /// </summary>
    Task<int> RecomputeAllMeepleBoardScoresAsync(
        CancellationToken ct = default);

    Task<GameDto?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<GameDto?> GetByNameAsync(
        string name,
        CancellationToken cancellationToken = default);

    Task<List<GameSuggestionDto>> SearchBaseGameSuggestionsAsync(
        string query,
        int offset = 0,
        int limit = 10,
        int? playerCount = null,
        double? minBggRating = null,
        string sort = "relevance",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pesquisa sugestões combinando jogos locais e GameSearchCatalog.
    ///
    /// A filtragem e ordenação devem acontecer antes da paginação para que
    /// infinite scroll, filtros e ordenação sejam consistentes em todas as páginas.
    ///
    /// isExpansion:
    /// - null  = jogos base + expansões;
    /// - false = apenas jogos base;
    /// - true  = apenas expansões.
    ///
    /// sort:
    /// - relevance
    /// - most_known
    /// - bgg_rating
    /// - year_desc
    /// - name_asc
    /// </summary>
    Task<List<GameSuggestionDto>> SearchSuggestionsAsync(
        string query,
        int offset = 0,
        int limit = 10,
        bool? isExpansion = null,
        int? playerCount = null,
        double? minBggRating = null,
        string sort = "relevance",
        CancellationToken ct = default);

    /// <summary>FILT-TOTAL01: total of SearchSuggestionsAsync for the same query and filters (the page does not change it; sort only for one-character local searches).</summary>
    Task<int> CountSuggestionsAsync(
        string query,
        bool? isExpansion = null,
        int? playerCount = null,
        double? minBggRating = null,
        string sort = "relevance",
        CancellationToken ct = default);

    Task<List<GameSuggestionDto>> SearchExpansionSuggestionsAsync(
        string query,
        int offset = 0,
        int limit = 10,
        int? playerCount = null,
        double? minBggRating = null,
        string sort = "relevance",
        CancellationToken cancellationToken = default);

    Task<List<GameSuggestionDto>> GetExpansionSuggestionsForBaseAsync(
        Guid baseGameId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The expansions that can be indicated in a match of this game (EXP01), in name order: the local ones compatible
    /// with it and the ones BGG links to it that are not imported yet (id null). No BGG search by name.
    /// </summary>
    Task<List<GameSuggestionDto>> GetMatchExpansionsAsync(Guid baseGameId, CancellationToken cancellationToken = default);

    /// <summary>Same list as <see cref="GetMatchExpansionsAsync"/>, saying whether BGG was reached ("none" vs "unknown").</summary>
    Task<MatchExpansionOptions> GetMatchExpansionOptionsAsync(Guid baseGameId, CancellationToken cancellationToken = default);

    /// <summary>Local ids of the expansions chosen by id or by BGG id (imported if needed, before the match is written).</summary>
    Task<List<Guid>> ResolveMatchExpansionsAsync(Game baseGame, IReadOnlyCollection<Guid>? ids, IReadOnlyCollection<int>? bggIds, CancellationToken cancellationToken = default);

    /// <summary>Whether BGG lists this game among the expansions of the base game (cached; false when BGG is not reached).</summary>
    Task<bool> IsListedExpansionAsync(Game baseGame, Game expansion, CancellationToken cancellationToken = default);

    /// <summary>A page of suggestions with what the search could not do (filters BGG cannot answer, BGG not reached).</summary>
    Task<SuggestionPage> SearchSuggestionPageAsync(string query, int offset, int limit, bool? isExpansion, int? playerCount, double? minBggRating, string sort, CancellationToken cancellationToken);

    /// <summary>The total of <see cref="SearchSuggestionPageAsync"/> for the same query, filters and sort, with the same meta.</summary>
    Task<SuggestionCount> CountSuggestionsWithMetaAsync(string query, bool? isExpansion = null, int? playerCount = null, double? minBggRating = null, string sort = "relevance", CancellationToken ct = default);

    // Garante que o jogo existe na BD com dados mínimos (sem Description).
    // Usado por MatchService e UserGameLibraryService em interações reais.
    // Pesquisas NUNCA chamam este método.
    Task<Game> GetOrCreateMinimalGameAsync(
        int bggId,
        CancellationToken ct = default);

    // Importações
    Task<GameDto?> GetOrImportByNameAsync(
        string name,
        CancellationToken cancellationToken = default);

    Task<GameDto?> ImportByBggIdAsync(
        int bggId,
        CancellationToken cancellationToken = default);

    Task<bool> UpdateFromBggAsync(
        GameDto game,
        CancellationToken cancellationToken = default);

    // Existência
    Task<bool> ExistsByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<bool> ExistsByNameAsync(
        string name,
        CancellationToken cancellationToken = default);

    // Escrita
    Task<Guid> AddAsync(
        GameDto gameDto,
        CancellationToken cancellationToken = default);

    Task<int> UpdateAsync(
        GameDto gameDto,
        CancellationToken cancellationToken = default);

    Task<int> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<int> ApproveGameAsync(
        Guid gameId,
        CancellationToken cancellationToken = default);

    // Estatísticas
    Task<IReadOnlyList<GameDto>> GetRecentlyPlayedAsync(
        int limit,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GameDto>> GetMostSearchedAsync(
        int limit,
        CancellationToken cancellationToken = default);

    // Moderação
    Task<IReadOnlyList<GameDto>> GetPendingApprovalAsync(
        CancellationToken cancellationToken = default);
}