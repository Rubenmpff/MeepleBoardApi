using MeepleBoard.Services.Catalog;

using AutoMapper;
using Hangfire;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text;

namespace MeepleBoard.Services.Implementations
{
    /// <summary>
    /// Serviço de aplicação responsável por coordenar operações de leitura, escrita,
    /// importação e sincronização de jogos. Faz a ponte entre o repositório e serviços externos como o BGG.
    /// </summary>
    public class GameService : IGameService
    {
        private readonly IGameRepository _gameRepository;
        private readonly IBGGService _bggService;
        private readonly IGameSearchCatalogService _gameSearchCatalogService;
        private readonly IBackgroundJobClient _backgroundJobs;
        private readonly IMemoryCache _cache;
        private readonly IMapper _mapper;
        private readonly ILogger<GameService> _logger;

        private static readonly TimeSpan LazyEnrichmentThrottle =
            TimeSpan.FromMinutes(10);

        private readonly BggSearchFallback _bggSearchFallback;
        private readonly BggGameDetails _bggGameDetails;
        private readonly BggExpansionLinks _bggExpansionLinks;

        public GameService(
            IGameRepository gameRepository,
            IBGGService bggService,
            IGameSearchCatalogService gameSearchCatalogService,
            IBackgroundJobClient backgroundJobs,
            IMemoryCache cache,
            IMapper mapper,
            ILogger<GameService> logger,
            BggSearchFallback bggSearchFallback,
            BggGameDetails bggGameDetails,
            BggExpansionLinks bggExpansionLinks)
        {
            _bggSearchFallback = bggSearchFallback;
            _bggGameDetails = bggGameDetails;
            _bggExpansionLinks = bggExpansionLinks;
            _gameRepository =
                gameRepository ??
                throw new ArgumentNullException(
                    nameof(gameRepository));

            _bggService =
                bggService ??
                throw new ArgumentNullException(
                    nameof(bggService));

            _gameSearchCatalogService =
                gameSearchCatalogService ??
                throw new ArgumentNullException(
                    nameof(gameSearchCatalogService));

            _backgroundJobs =
                backgroundJobs ??
                throw new ArgumentNullException(
                    nameof(backgroundJobs));

            _cache =
                cache ??
                throw new ArgumentNullException(
                    nameof(cache));

            _mapper =
                mapper ??
                throw new ArgumentNullException(
                    nameof(mapper));

            _logger =
                logger ??
                throw new ArgumentNullException(
                    nameof(logger));
        }


        // -----------------------------------------------------------------------------
        // MÉTODO PÚBLICO CENTRAL – GetOrCreateMinimalGameAsync
        // Garante que o jogo existe na BD com o mínimo necessário.
        // Usado por MatchService, UserGameLibraryService, e qualquer outro serviço
        // que precise de uma referência local ao jogo sem importar tudo do BGG.
        // REGRA: só guarda quando há interação real (partida, biblioteca, comentário).
        // Pesquisas NUNCA chamam este método — apenas interações reais.
        // -----------------------------------------------------------------------------

        public async Task<Game> GetOrCreateMinimalGameAsync(
            int bggId,
            CancellationToken ct = default)
        {
            var existing =
                await _gameRepository.GetGameByBggIdAsync(
                    bggId,
                    ct);

            if (existing != null)
            {
                _logger.LogInformation(
                    "✅ Jogo já existe na BD (BggId: {BggId})",
                    bggId);

                return existing;
            }

            var bggGame =
                await _bggService.GetGameByIdAsync(
                    bggId.ToString(),
                    ct);

            if (bggGame == null)
            {
                throw new KeyNotFoundException(
                    $"Jogo com BggId {bggId} não encontrado no BGG.");
            }

            var game = new Game(
                bggGame.Name,
                "",
                bggGame.ImageUrl,
                bggGame.SupportsSoloMode);

            game.SetBggId(bggGame.BggId);
            game.ApproveGame();

            ApplyBggPlayerCountIfValid(
                game,
                bggGame.MinPlayers,
                bggGame.MaxPlayers,
                bggGame.Name,
                bggId);

            game.SetCooperative(
                bggGame.IsCooperative);

            game.SetBggSheet(
                bggGame.MinPlayTime,
                bggGame.MaxPlayTime,
                bggGame.PlayingTime,
                bggGame.MinAge,
                bggGame.AverageWeight);

            game.SetSupportsCampaign(
                bggGame.SupportsCampaign);

            ApplyBggCommunity(game, bggGame);

            game.SetAverageRating(
                bggGame.AverageRating);

            game.SetUsersRatedCount(
                bggGame.UsersRatedCount);

            if (bggGame.IsExpansion &&
                bggGame.BaseGameBggId.HasValue)
            {
                game.SetBaseGameBggId(
                    bggGame.BaseGameBggId);
            }

            await _gameRepository.AddAsync(
                game,
                ct);

            await _gameRepository.CommitAsync(ct);

            _logger.LogInformation(
                "💾 Jogo guardado na BD: {Name} (BggId: {BggId}) | Solo: {Solo} | Coop: {Coop} | {Min}-{Max} jogadores",
                game.Name,
                bggId,
                game.SupportsSoloMode,
                game.IsCooperative,
                game.MinPlayers,
                game.MaxPlayers);

            return game;
        }


        // Public lists: pages of 1 to 50 games and a bounded index, so no request reads the whole catalogue.
        public const int MaxPageSize = 50;
        private const int MaxPageIndex = 10_000;

        private static (int Index, int Size) Page(int pageIndex, int pageSize) =>
            (Math.Clamp(pageIndex, 0, MaxPageIndex), Math.Clamp(pageSize, 1, MaxPageSize));

        public async Task<PagedResponse<GameDto>> GetAllAsync(
            int pageIndex,
            int pageSize,
            CancellationToken ct = default)
        {
            (pageIndex, pageSize) = Page(pageIndex, pageSize);

            var total =
                await _gameRepository.CountAsync(ct);

            var pagedGames =
                await _gameRepository.GetAllAsync(
                    pageIndex,
                    pageSize,
                    ct);

            return new PagedResponse<GameDto>(
                _mapper.Map<IReadOnlyList<GameDto>>(pagedGames),
                total,
                pageSize,
                pageIndex);
        }


        public async Task<int> RecomputeAllMeepleBoardScoresAsync(
            CancellationToken ct = default)
        {
            var allGames =
                await _gameRepository.GetAllAsync(
                    0,
                    int.MaxValue,
                    ct);

            // Same routine as every change: official matches only, one rating per experience; ratings are only read.
            var updated = 0;
            foreach (var game in allGames)
            {
                if (await _gameRepository.RecomputeMeepleBoardRatingAsync(game.Id, ct)) updated++;
            }

            _logger.LogInformation(
                "🏆 Recompute de MeepleBoardScore: {Updated}/{Total} jogos atualizados.",
                updated,
                allGames.Count);

            return updated;
        }


        public async Task<PagedResponse<GameDto>> GetRankingsAsync(
            int pageIndex,
            int pageSize,
            CancellationToken ct = default)
        {
            return await GetRankingsAsync(
                pageIndex,
                pageSize,
                "meepleboard",
                ct);
        }


        public async Task<PagedResponse<GameDto>> GetRankingsAsync(
            int pageIndex,
            int pageSize,
            string source,
            CancellationToken ct = default)
        {
            (pageIndex, pageSize) = Page(pageIndex, pageSize);

            var (items, total) =
                source == "bgg"
                    ? await _gameRepository.GetRankedByBggRatingAsync(
                        pageIndex,
                        pageSize,
                        ct)
                    : await _gameRepository.GetRankedByMeepleBoardScoreAsync(
                        pageIndex,
                        pageSize,
                        ct);

            var dtos = _mapper.Map<IReadOnlyList<GameDto>>(items);
            // Same mean, same position: 1 + games with a higher mean (counts and name only order the tie).
            if (source != "bgg")
                foreach (var dto in dtos.Where(d => d.MeepleBoardScore.HasValue))
                    dto.MeepleBoardRank = 1 + await _gameRepository.CountRankedAboveAsync(dto.MeepleBoardScore!.Value, ct);

            return new PagedResponse<GameDto>(
                dtos,
                total,
                pageSize,
                pageIndex);
        }


        public async Task<PagedResponse<GameDto>> GetPersonalRankingsAsync(
            Guid userId,
            int pageIndex,
            int pageSize,
            CancellationToken ct = default)
        {
            var (items, total) =
                await _gameRepository.GetPersonalRankingsAsync(
                    userId,
                    pageIndex,
                    pageSize,
                    ct);

            var dtos = items
                .Select(x =>
                {
                    var dto =
                        _mapper.Map<GameDto>(x.Game);

                    dto.PersonalAverageRating =
                        x.Rating;

                    return dto;
                })
                .ToList();

            return new PagedResponse<GameDto>(
                dtos,
                total,
                pageSize,
                pageIndex);
        }


        public async Task<GameDto?> GetByIdAsync(
            Guid id,
            CancellationToken cancellationToken = default)
        {
            var game =
                await _gameRepository.GetByIdAsync(
                    id,
                    cancellationToken);

            if (game == null)
                return null;

            var dto =
                _mapper.Map<GameDto>(game);

            if (game.IsExpansion &&
                game.BaseGameId.HasValue)
            {
                dto.BaseGameId =
                    game.BaseGameId;
            }
            else
            {
                var expansions =
                    await _gameRepository
                        .GetExpansionsForBaseGameAsync(
                            id,
                            cancellationToken);

                dto.Expansions =
                    _mapper.Map<List<GameDto>>(
                        expansions);
            }

            return dto;
        }


        public async Task<GameDto?> GetByNameAsync(
            string name,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException(
                    "O nome do jogo não pode estar vazio.");
            }

            var trimmedName =
                name.Trim();

            _logger.LogInformation(
                "🔎 Buscando jogo por nome: {Name}",
                trimmedName);

            var game =
                await _gameRepository.GetByNameAsync(
                    trimmedName,
                    cancellationToken);

            return game != null
                ? _mapper.Map<GameDto>(game)
                : null;
        }


        public async Task<GameDto?> GetOrImportByNameAsync(
            string name,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException(
                    "O nome do jogo não pode estar vazio.");
            }

            var trimmed =
                name.Trim();

            var local =
                await _gameRepository.GetByNameAsync(
                    trimmed,
                    ct);

            if (local != null)
            {
                return _mapper.Map<GameDto>(local);
            }

            var bgg =
                await _bggService.GetGameByNameAsync(
                    trimmed,
                    ct);

            if (bgg?.BggId is null)
                return null;

            var entity =
                await ImportGameRecursiveAsync(
                    bgg.BggId.Value,
                    ct);

            return entity == null
                ? null
                : _mapper.Map<GameDto>(entity);
        }


        private async Task TryLinkExpansionsAsync(
            Game baseGame,
            CancellationToken cancellationToken)
        {
            if (!baseGame.BGGId.HasValue)
                return;

            var expansions =
                await _gameRepository
                    .GetExpansionsWithBaseGameBggIdAsync(
                        baseGame.BGGId.Value,
                        cancellationToken);

            foreach (var expansion in expansions)
            {
                if (expansion.BaseGameId ==
                    baseGame.Id)
                {
                    continue;
                }

                expansion.SetBaseGame(baseGame);

                await _gameRepository.UpdateAsync(
                    expansion,
                    cancellationToken);
            }

            await _gameRepository.CommitAsync(
                cancellationToken);
        }


        public async Task<GameDto?> ImportByBggIdAsync(
            int bggId,
            CancellationToken ct = default)
        {
            var entity =
                await ImportGameRecursiveAsync(
                    bggId,
                    ct);

            return entity == null
                ? null
                : _mapper.Map<GameDto>(entity);
        }


        // ============================================================================
        // SEARCH
        // ============================================================================

        public async Task<List<GameSuggestionDto>> SearchSuggestionsAsync(
            string query,
            int offset = 0,
            int limit = 10,
            bool? isExpansion = null,
            int? playerCount = null,
            double? minBggRating = null,
            string sort = "relevance",
            CancellationToken ct = default)
        {
            return await SearchSuggestionsCoreAsync(
                query,
                offset,
                limit,
                isExpansion,
                playerCount,
                minBggRating,
                sort,
                ct);
        }


        public async Task<int> CountSuggestionsAsync(
            string query,
            bool? isExpansion = null,
            int? playerCount = null,
            double? minBggRating = null,
            string sort = "relevance",
            CancellationToken ct = default) =>
            (await CountSuggestionsWithMetaAsync(query, isExpansion, playerCount, minBggRating, sort, ct)).Total;

        public async Task<SuggestionCount> CountSuggestionsWithMetaAsync(
            string query,
            bool? isExpansion = null,
            int? playerCount = null,
            double? minBggRating = null,
            string sort = "relevance",
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(query)) return new SuggestionCount(0, SuggestionSearchMeta.None);
            var normalizedQuery = NormalizeSearchText(query);
            if (string.IsNullOrWhiteSpace(normalizedQuery)) return new SuggestionCount(0, SuggestionSearchMeta.None);
            var safePlayerCount = NormalizePlayerCountFilter(playerCount);
            var safeMinBggRating = NormalizeMinimumBggRatingFilter(minBggRating);
            var normalizedSort = NormalizeSearchSort(sort);
            // One character searches only local games (the same pool, filters and relevance cut as the pages); longer ones
            // the same plan as the pages: the catalogue, then local games and live BGG results it does not have.
            if (normalizedQuery.Length < 2)
            {
                var local = await SearchLocalGamesAsync(query.Trim(), isExpansion, 0, 100, ct);
                return new SuggestionCount(FilterSortAndPageLocalSuggestions(local.Where(g => g.BGGId.HasValue).Select(MapLocalGameToSuggestion),
                    normalizedQuery, 0, 100, isExpansion, safePlayerCount, safeMinBggRating, normalizedSort).Count, SuggestionSearchMeta.None);
            }
            var plan = await SearchPlanAsync(normalizedQuery, query.Trim(), isExpansion, safePlayerCount, safeMinBggRating, normalizedSort, ct);
            return new SuggestionCount(plan.CatalogCount + plan.Extras.Count, plan.Meta);
        }

        /// <summary>Shows the local game (its id, cover, MeepleBoard data) in place of a suggestion that already exists locally.</summary>
        private async Task<List<GameSuggestionDto>> OverlayLocalGamesAsync(IReadOnlyList<GameSuggestionDto> page, string query, bool? isExpansion, CancellationToken ct)
        {
            if (page.Count == 0) return [];
            var local = await SearchLocalGamesAsync(query, isExpansion, 0, 100, ct);
            var byBggId = local.Where(g => g.BGGId.HasValue).GroupBy(g => g.BGGId!.Value).ToDictionary(g => g.Key, g => MapLocalGameToSuggestion(g.First()));
            return page.Select(x => byBggId.TryGetValue(x.BggId, out var mine) ? mine : x).ToList();
        }


        public async Task<List<GameSuggestionDto>> SearchExpansionSuggestionsAsync(
            string query,
            int offset = 0,
            int limit = 10,
            int? playerCount = null,
            double? minBggRating = null,
            string sort = "relevance",
            CancellationToken cancellationToken = default)
        {
            return await SearchSuggestionsCoreAsync(
                query,
                offset,
                limit,
                isExpansion: true,
                playerCount,
                minBggRating,
                sort,
                cancellationToken);
        }


        /// <summary>Expansions of a base game: the same list as the match registration (local, then BGG's links), cached and rate-limited.</summary>
        public async Task<List<GameSuggestionDto>> GetExpansionSuggestionsForBaseAsync(
            Guid baseGameId,
            CancellationToken cancellationToken = default) =>
            (await GetMatchExpansionOptionsAsync(baseGameId, cancellationToken)).Expansions;

        public async Task<List<GameSuggestionDto>> GetMatchExpansionsAsync(Guid baseGameId, CancellationToken cancellationToken = default) =>
            (await GetMatchExpansionOptionsAsync(baseGameId, cancellationToken)).Expansions;

        /// <summary>
        /// The expansions that can be indicated in a match of this game (EXP01): the local ones compatible with it, plus
        /// the ones BGG links to it that are not imported yet (id null; imported when the match is saved). BGG is asked
        /// only for signed-in people and cached; when it is not reached, the local ones still come, with External saying so.
        /// </summary>
        public async Task<MatchExpansionOptions> GetMatchExpansionOptionsAsync(Guid baseGameId, CancellationToken cancellationToken = default)
        {
            var baseGame = await _gameRepository.GetByIdAsync(baseGameId, cancellationToken)
                ?? throw new KeyNotFoundException("Jogo base não encontrado.");
            if (baseGame.IsExpansion) return new MatchExpansionOptions([], BggReach.Off);

            var local = await _gameRepository.GetExpansionsForBaseGameAsync(baseGameId, cancellationToken);
            if (baseGame.BGGId is int bggId)
                local.AddRange(await _gameRepository.GetExpansionsWithBaseGameBggIdAsync(bggId, cancellationToken));
            var compatible = local.Where(g => g.IsExpansionOf(baseGame)).DistinctBy(g => g.Id).ToList();

            var links = baseGame.BGGId is int baseBggId
                ? await _bggExpansionLinks.GetAsync(baseBggId, cancellationToken)
                : new BggExpansionList(BggReach.Off, []);
            // An expansion of several base games is imported under one of them: BGG's links make it compatible here too.
            var known = compatible.Where(g => g.BGGId.HasValue).Select(g => g.BGGId!.Value).ToHashSet();
            var linkedLocal = await _gameRepository.GetByBggIdsAsync(
                links.Expansions.Where(l => !known.Contains(l.BggId)).Select(l => l.BggId).ToList(), cancellationToken);
            compatible.AddRange(linkedLocal.Where(g => g.Id != baseGame.Id));
            known.UnionWith(linkedLocal.Where(g => g.BGGId.HasValue).Select(g => g.BGGId!.Value));

            var options = compatible.Select(MapLocalGameToSuggestion)
                .Concat(links.Expansions.Where(l => !known.Contains(l.BggId)).Select(l => { var copy = l.Copy(); copy.Id = null; return copy; }))
                .DistinctBy(e => e.BggId > 0 ? $"bgg:{e.BggId}" : e.Id)
                .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            return new MatchExpansionOptions(options, links.Reach);
        }

        /// <summary>
        /// Local ids of the expansions chosen for a match of this game: the ones given by id, and the ones given by BGG id
        /// (imported now if needed, before any database write of the match). Each must be compatible: linked to the game
        /// locally, or listed by BGG among its expansions. Throws <see cref="ArgumentException"/> otherwise.
        /// </summary>
        public async Task<List<Guid>> ResolveMatchExpansionsAsync(Game baseGame, IReadOnlyCollection<Guid>? ids, IReadOnlyCollection<int>? bggIds, CancellationToken cancellationToken = default)
        {
            var result = (ids ?? []).ToList();
            var requested = (bggIds ?? []).Where(id => id > 0).Distinct().ToList();
            if (requested.Count == 0) return result;
            if (requested.Count + result.Count > MatchExpansion.MaxPerMatch)
                throw new ArgumentException($"Uma partida pode indicar até {MatchExpansion.MaxPerMatch} expansões.");
            if (baseGame.BGGId is not int baseBggId) throw new ArgumentException("Este jogo não tem expansões do BoardGameGeek.");

            var links = await _bggExpansionLinks.GetAsync(baseBggId, cancellationToken, requireSignedIn: false);
            var existing = (await _gameRepository.GetByBggIdsAsync(requested, cancellationToken))
                .Where(g => g.BGGId.HasValue).GroupBy(g => g.BGGId!.Value).ToDictionary(g => g.Key, g => g.First());
            foreach (var bggId in requested)
            {
                var listed = links.Expansions.Any(l => l.BggId == bggId);
                if (!existing.TryGetValue(bggId, out var game))
                {
                    if (!listed)
                        throw new ArgumentException(links.Reach == BggReach.Ok
                            ? "A expansão indicada não é deste jogo."
                            : "Não foi possível confirmar a expansão no BoardGameGeek. Tenta de novo daqui a pouco.");
                    var imported = await ImportByBggIdAsync(bggId, cancellationToken)
                        ?? throw new ArgumentException("Não foi possível importar a expansão do BoardGameGeek. Tenta de novo daqui a pouco.");
                    game = await _gameRepository.GetByIdAsync(imported.Id, cancellationToken)
                        ?? throw new ArgumentException("Expansão não encontrada.");
                }
                if (!game.IsExpansionOf(baseGame) && !listed) throw new ArgumentException($"«{game.Name}» não é uma expansão de «{baseGame.Name}».");
                result.Add(game.Id);
            }
            return result;
        }

        /// <summary>Whether BGG lists this game among the expansions of the base game (cached; false when BGG is not reached).</summary>
        public async Task<bool> IsListedExpansionAsync(Game baseGame, Game expansion, CancellationToken cancellationToken = default) =>
            baseGame.BGGId is int baseBggId && expansion.BGGId is int bggId
            && (await _bggExpansionLinks.GetAsync(baseBggId, cancellationToken, requireSignedIn: false)).Expansions.Any(l => l.BggId == bggId);

        public async Task<List<GameSuggestionDto>> SearchBaseGameSuggestionsAsync(
            string query,
            int offset = 0,
            int limit = 10,
            int? playerCount = null,
            double? minBggRating = null,
            string sort = "relevance",
            CancellationToken cancellationToken = default)
        {
            return await SearchSuggestionsCoreAsync(
                query,
                offset,
                limit,
                isExpansion: false,
                playerCount,
                minBggRating,
                sort,
                cancellationToken);
        }


        // ============================================================================
        // SEARCH HELPERS
        // ============================================================================

        private static GameSuggestionDto MapLocalGameToSuggestion(
            Game game)
        {
            return new GameSuggestionDto
            {
                Id =
                    game.Id.ToString(),

                BggId =
                    game.BGGId ?? 0,

                Name =
                    game.Name,

                YearPublished =
                    game.YearPublished,

                ImageUrl =
                    game.ImageUrl,

                IsExpansion =
                    game.IsExpansion,

                MinPlayers =
                    game.MinPlayers,

                MaxPlayers =
                    game.MaxPlayers,

                SupportsSoloMode =
                    game.SupportsSoloMode,

                IsCooperative =
                    game.IsCooperative,

                SupportsCampaign =
                    game.SupportsCampaign,

                AverageRating =
                    game.AverageRating,

                MeepleBoardScore =
                    game.MeepleBoardScore,

                RatingsCount =
                    game.UsersRatedCount
            };
        }


        public async Task<SuggestionPage> SearchSuggestionPageAsync(
            string query,
            int offset,
            int limit,
            bool? isExpansion,
            int? playerCount,
            double? minBggRating,
            string sort,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return SuggestionPage.Empty;
            }

            var normalizedQuery =
                NormalizeSearchText(query);

            if (string.IsNullOrWhiteSpace(normalizedQuery))
            {
                return SuggestionPage.Empty;
            }

            var trimmedQuery =
                query.Trim();

            var safeOffset =
                Math.Max(
                    0,
                    offset);

            var safeLimit =
                Math.Clamp(
                    limit,
                    1,
                    50);

            var safePlayerCount =
                NormalizePlayerCountFilter(
                    playerCount);

            var safeMinBggRating =
                NormalizeMinimumBggRatingFilter(
                    minBggRating);

            var normalizedSort =
                NormalizeSearchSort(
                    sort);

            /*
             * Um carácter:
             *
             * O catálogo completo não é consultado, por decisão de performance.
             * Mantemos apenas a pesquisa sobre Games reais locais.
             *
             * Como esta tabela é muito menor do que o catálogo BGG, podemos
             * recolher um conjunto local limitado, aplicar filtros/ordenação
             * em memória e paginar no fim.
             */
            if (normalizedQuery.Length < 2)
            {
                var localOnly =
                    await SearchLocalGamesAsync(
                        trimmedQuery,
                        isExpansion,
                        0,
                        100,
                        cancellationToken);

                var localResult =
                    FilterSortAndPageLocalSuggestions(
                        localOnly
                            .Where(g => g.BGGId.HasValue)
                            .Select(MapLocalGameToSuggestion),
                        normalizedQuery,
                        safeOffset,
                        safeLimit,
                        isExpansion,
                        safePlayerCount,
                        safeMinBggRating,
                        normalizedSort);

                _logger.LogInformation(
                    "🔎 SearchSuggestions '{Query}': {LocalCount} locais + 0 catálogo -> {ResultCount} resultados.",
                    query,
                    localOnly.Count,
                    localResult.Count);

                return new SuggestionPage(localResult, SuggestionSearchMeta.None);
            }

            /*
             * Dois ou mais caracteres: o catálogo primeiro (ordem, filtros e páginas em SQL), depois o que ele não tem —
             * jogos locais e resultados do BGG em tempo real — juntos por BGG id, sem repetições, com os mesmos filtros
             * e a mesma ordem (SearchPlanAsync). O total (CountSuggestionsAsync) usa exatamente o mesmo plano.
             */
            var plan = await SearchPlanAsync(normalizedQuery, trimmedQuery, isExpansion, safePlayerCount, safeMinBggRating, normalizedSort, cancellationToken);
            var result = new List<GameSuggestionDto>(safeLimit);
            if (safeOffset < plan.CatalogCount)
            {
                var catalogResults = await _gameSearchCatalogService.SearchAsync(
                    trimmedQuery,
                    offset: safeOffset,
                    limit: Math.Min(safeLimit, plan.CatalogCount - safeOffset),
                    isExpansion: isExpansion,
                    playerCount: safePlayerCount,
                    minBggRating: safeMinBggRating,
                    sort: normalizedSort,
                    cancellationToken: cancellationToken);
                // Capas em falta: só uma tarefa Hangfire (fila bgg-catalog); a resposta nunca espera pelo BGG.
                ScheduleMissingCatalogEnrichment(catalogResults);
                result.AddRange(await OverlayLocalGamesAsync(catalogResults, trimmedQuery, isExpansion, cancellationToken));
            }
            if (result.Count < safeLimit)
            {
                var extrasOffset = Math.Max(0, safeOffset - plan.CatalogCount);
                result.AddRange(await WithBggDetailsAsync(plan.Extras.Skip(extrasOffset).Take(safeLimit - result.Count).ToList(), cancellationToken));
            }

            _logger.LogInformation(
                "🔎 SearchSuggestions '{Query}': catálogo={CatalogCount}, extra={ExtraCount} (BGG {Reach}), página={ResultCount}, sort={Sort}, jogadores={PlayerCount}, ratingMin={MinRating}, expansão={IsExpansion}.",
                query, plan.CatalogCount, plan.Extras.Count, plan.Meta.External, result.Count, normalizedSort, safePlayerCount, safeMinBggRating, isExpansion);
            return new SuggestionPage(result, plan.Meta);
        }

        private async Task<List<GameSuggestionDto>> SearchSuggestionsCoreAsync(
            string query, int offset, int limit, bool? isExpansion, int? playerCount, double? minBggRating, string sort,
            CancellationToken cancellationToken) =>
            (await SearchSuggestionPageAsync(query, offset, limit, isExpansion, playerCount, minBggRating, sort, cancellationToken)).Items;

        private sealed record SearchPlan(int CatalogCount, IReadOnlyList<GameSuggestionDto> Extras, SuggestionSearchMeta Meta);
        private sealed record SearchExtras(IReadOnlyList<GameSuggestionDto> Items, SuggestionSearchMeta Meta);

        /// <summary>
        /// What a search of two or more letters shows, in order: the catalogue's matches, then the extras — local games
        /// the catalogue lacks and the live BGG results it lacks (signed-in people, three or more letters), merged by BGG id
        /// (the local game wins). Filters BGG's /search cannot answer (players, rating) are never guessed: those BGG games
        /// are left out and counted in the meta; a sort by popularity or rating puts the BGG games it cannot rank last,
        /// also counted. The extras are cached for two minutes per query, filters, sort and BGG reach.
        /// </summary>
        private async Task<SearchPlan> SearchPlanAsync(
            string normalizedQuery, string query, bool? isExpansion, int? playerCount, double? minBggRating, string sort,
            CancellationToken cancellationToken)
        {
            var catalogCount = await _gameSearchCatalogService.CountAsync(query, isExpansion, playerCount, minBggRating, cancellationToken);
            var bgg = await _bggSearchFallback.GetAsync(normalizedQuery, query, cancellationToken);
            var key = $"search-extras:{normalizedQuery}|{isExpansion}|{playerCount}|{minBggRating}|{sort}|{bgg.Reach}";
            if (_cache.TryGetValue(key, out SearchExtras? cached) && cached is not null)
                return new SearchPlan(catalogCount, cached.Items, cached.Meta);

            var local = (await SearchLocalGamesAsync(query, isExpansion, 0, 100, cancellationToken))
                .Where(g => g.BGGId.HasValue).Select(MapLocalGameToSuggestion).ToList();
            var localIds = local.Select(g => g.BggId).ToHashSet();
            var external = bgg.Pool.Where(g => !localIds.Contains(g.BggId) && (isExpansion == null || g.IsExpansion == isExpansion.Value)).ToList();
            // Only the catalogue's own matches for this text are dropped: a game it has under another name still shows.
            var inCatalog = catalogCount == 0 && !await CatalogKnowsAnyAsync(query, cancellationToken)
                ? []
                : await _gameSearchCatalogService.GetMatchingBggIdsAsync(query, cancellationToken);
            local.RemoveAll(g => inCatalog.Contains(g.BggId));
            external.RemoveAll(g => inCatalog.Contains(g.BggId));

            var filtersNeedDetails = playerCount.HasValue || minBggRating.HasValue;
            var sortNeedsDetails = sort is "most_known" or "bgg_rating";
            List<GameSuggestionDto> items;
            int excluded = 0, unsorted = 0;
            if (filtersNeedDetails)
            {
                items = FilterSortAndPageLocalSuggestions(local, normalizedQuery, 0, int.MaxValue, isExpansion, playerCount, minBggRating, sort);
                excluded = external.Count;
            }
            else if (sortNeedsDetails)
            {
                items = FilterSortAndPageLocalSuggestions(local, normalizedQuery, 0, int.MaxValue, isExpansion, null, null, sort);
                var rest = FilterSortAndPageLocalSuggestions(external, normalizedQuery, 0, int.MaxValue, isExpansion, null, null, "relevance");
                unsorted = rest.Count;
                items.AddRange(rest);
            }
            else
            {
                items = FilterSortAndPageLocalSuggestions(local.Concat(external), normalizedQuery, 0, int.MaxValue, isExpansion, null, null, sort);
            }

            var extras = new SearchExtras(items, new SuggestionSearchMeta(bgg.Reach, excluded, unsorted, bgg.Truncated));
            _cache.Set(key, extras, TimeSpan.FromMinutes(2));
            return new SearchPlan(catalogCount, extras.Items, extras.Meta);
        }

        /// <summary>Whether the catalogue has any title match at all (whatever the filters): when not, nothing in it can repeat.</summary>
        private async Task<bool> CatalogKnowsAnyAsync(string query, CancellationToken cancellationToken) =>
            await _gameSearchCatalogService.CountAsync(query, null, null, null, cancellationToken) > 0;

        /// <summary>Cover, players and rating of the BGG games on this page only (cached per game); name, year and type stay as listed.</summary>
        private async Task<List<GameSuggestionDto>> WithBggDetailsAsync(List<GameSuggestionDto> page, CancellationToken cancellationToken)
        {
            var listed = page.Where(g => string.IsNullOrEmpty(g.Id)).Select(g => g.BggId).ToList();
            if (listed.Count == 0) return page;
            var details = await _bggGameDetails.GetAsync(listed, cancellationToken);
            return page.Select(g =>
            {
                if (!string.IsNullOrEmpty(g.Id) || !details.TryGetValue(g.BggId, out var detail)) return g;
                var shown = detail.Copy();
                shown.Name = g.Name;
                shown.YearPublished = g.YearPublished ?? detail.YearPublished;
                shown.IsExpansion = g.IsExpansion;
                return shown;
            }).ToList();
        }


        /// <summary>
        /// Agenda em background o enriquecimento de resultados do catálogo
        /// que ainda não possuem capa.
        ///
        /// Esta operação nunca cria entidades Game reais.
        ///
        /// O enqueue do Hangfire é deliberadamente pequeno e não faz qualquer
        /// chamada ao BoardGameGeek dentro do request de pesquisa.
        /// </summary>
        private void ScheduleMissingCatalogEnrichment(
            IReadOnlyCollection<GameSuggestionDto> catalogResults)
        {
            if (catalogResults.Count == 0)
            {
                return;
            }

            var idsToEnrich =
                new List<int>();

            foreach (var suggestion in catalogResults)
            {
                if (suggestion.BggId <= 0 ||
                    !string.IsNullOrWhiteSpace(
                        suggestion.ImageUrl))
                {
                    continue;
                }

                var cacheKey =
                    $"bgg:catalog-lazy-enrichment:{suggestion.BggId}";

                if (_cache.TryGetValue(
                        cacheKey,
                        out _))
                {
                    continue;
                }

                /*
                 * Marcamos antes do enqueue para impedir que requests
                 * concorrentes criem vários jobs para o mesmo BGG ID.
                 */
                _cache.Set(
                    cacheKey,
                    true,
                    LazyEnrichmentThrottle);

                idsToEnrich.Add(
                    suggestion.BggId);
            }

            if (idsToEnrich.Count == 0)
            {
                return;
            }

            var ids =
                idsToEnrich
                    .Distinct()
                    .Take(50)
                    .ToArray();

            try
            {
                var jobId =
                    _backgroundJobs.Enqueue<
                        MeepleBoard.Services.Job.BggCatalogSearchEnrichmentJob>(
                        job => job.ExecuteAsync(
                            ids,
                            CancellationToken.None));

                _logger.LogDebug(
                    "Enriquecimento lazy BGG colocado em fila. " +
                    "Job {JobId}; {Count} jogos.",
                    jobId,
                    ids.Length);
            }
            catch (Exception ex)
            {
                /*
                 * Se nem sequer conseguirmos criar o job, removemos o throttle
                 * para permitir nova tentativa numa pesquisa seguinte.
                 *
                 * Uma falha de enriquecimento nunca deve impedir a pesquisa.
                 */
                foreach (var id in ids)
                {
                    _cache.Remove(
                        $"bgg:catalog-lazy-enrichment:{id}");
                }

                _logger.LogWarning(
                    ex,
                    "Não foi possível colocar o enriquecimento lazy do catálogo BGG em fila.");
            }
        }


        private async Task<IReadOnlyList<Game>> SearchLocalGamesAsync(
            string query,
            bool? isExpansion,
            int offset,
            int limit,
            CancellationToken cancellationToken)
        {
            if (isExpansion == true)
            {
                return await _gameRepository.SearchExpansionsByNameAsync(
                    query,
                    offset,
                    limit,
                    cancellationToken);
            }

            if (isExpansion == false)
            {
                return await _gameRepository.SearchBaseGamesByNameAsync(
                    query,
                    offset,
                    limit,
                    cancellationToken);
            }

            return await _gameRepository.SearchByNameAsync(
                query,
                offset,
                limit,
                cancellationToken);
        }


        private static List<GameSuggestionDto> FilterSortAndPageLocalSuggestions(
            IEnumerable<GameSuggestionDto> source,
            string normalizedQuery,
            int offset,
            int limit,
            bool? isExpansion,
            int? playerCount,
            double? minBggRating,
            string sort)
        {
            var filtered =
                source
                    .Where(x =>
                        x != null)
                    .Where(x =>
                        isExpansion == null ||
                        x.IsExpansion == isExpansion.Value)
                    .Where(x =>
                        !string.IsNullOrWhiteSpace(
                            x.Name))
                    .Where(x =>
                        MatchesPlayerCount(
                            x,
                            playerCount))
                    .Where(x =>
                        MatchesMinimumBggRating(
                            x,
                            minBggRating))
                    .GroupBy(
                        GetSuggestionDeduplicationKey)
                    .Select(group =>
                        group
                            .OrderByDescending(
                                HasLocalId)
                            .ThenByDescending(x =>
                                x.RatingsCount ?? 0)
                            .First())
                    .ToList();

            IEnumerable<GameSuggestionDto> ordered =
                sort switch
                {
                    "most_known" =>
                        filtered
                            .OrderByDescending(x =>
                                x.RatingsCount ?? 0)
                            .ThenBy(x =>
                                x.Name),

                    "bgg_rating" =>
                        filtered
                            .OrderByDescending(x =>
                                x.AverageRating ?? 0)
                            .ThenByDescending(x =>
                                x.RatingsCount ?? 0)
                            .ThenBy(x =>
                                x.Name),

                    "year_desc" =>
                        filtered
                            .OrderByDescending(x =>
                                x.YearPublished ?? int.MinValue)
                            .ThenByDescending(x =>
                                x.RatingsCount ?? 0)
                            .ThenBy(x =>
                                x.Name),

                    "name_asc" =>
                        filtered
                            .OrderBy(x =>
                                x.Name),

                    _ =>
                        filtered
                            .Select(game =>
                                new
                                {
                                    Game = game,
                                    Score =
                                        CalculateSearchScore(
                                            game,
                                            normalizedQuery)
                                })
                            .Where(x =>
                                x.Score > double.MinValue)
                            .OrderByDescending(x =>
                                x.Score)
                            .ThenByDescending(x =>
                                HasLocalId(x.Game))
                            .ThenByDescending(x =>
                                x.Game.RatingsCount ?? 0)
                            .ThenBy(x =>
                                x.Game.IsExpansion)
                            .ThenBy(x =>
                                x.Game.Name)
                            .Select(x =>
                                x.Game)
                };

            return ordered
                .Skip(offset)
                .Take(limit)
                .ToList();
        }


        private static bool MatchesPlayerCount(
            GameSuggestionDto game,
            int? playerCount)
        {
            if (!playerCount.HasValue)
            {
                return true;
            }

            if (!game.MinPlayers.HasValue ||
                !game.MaxPlayers.HasValue)
            {
                return false;
            }

            if (playerCount.Value == 5)
            {
                return game.MaxPlayers.Value >= 5;
            }

            return game.MinPlayers.Value <= playerCount.Value &&
                   game.MaxPlayers.Value >= playerCount.Value;
        }


        private static bool MatchesMinimumBggRating(
            GameSuggestionDto game,
            double? minBggRating)
        {
            if (!minBggRating.HasValue)
            {
                return true;
            }

            return game.AverageRating.HasValue &&
                   game.AverageRating.Value >= minBggRating.Value;
        }


        private static int? NormalizePlayerCountFilter(
            int? playerCount)
        {
            return playerCount is >= 1 and <= 5
                ? playerCount
                : null;
        }


        private static double? NormalizeMinimumBggRatingFilter(
            double? minBggRating)
        {
            return minBggRating is >= 0 and <= 10
                ? minBggRating
                : null;
        }


        private static string NormalizeSearchSort(
            string? sort)
        {
            return sort?
                .Trim()
                .ToLowerInvariant() switch
            {
                "most_known" => "most_known",
                "bgg_rating" => "bgg_rating",
                "year_desc" => "year_desc",
                "name_asc" => "name_asc",
                _ => "relevance"
            };
        }


        private static string GetSuggestionDeduplicationKey(
            GameSuggestionDto suggestion)
        {
            if (suggestion.BggId > 0)
            {
                return
                    $"bgg:{suggestion.BggId}";
            }

            var normalizedName =
                NormalizeSearchText(
                    suggestion.Name);

            return
                $"name:{normalizedName}:{suggestion.YearPublished?.ToString() ?? "unknown"}";
        }


        private static int HasLocalId(
            GameSuggestionDto suggestion)
        {
            return
                !string.IsNullOrWhiteSpace(
                    suggestion.Id)
                    ? 1
                    : 0;
        }


        /// <summary>
        /// Conta apenas resultados fortes e distintos para decidir se vale a pena
        /// recorrer ao BGG como fallback.
        ///
        /// Um resultado é considerado forte quando:
        /// - o nome é exatamente igual à pesquisa; ou
        /// - o nome começa pelo termo pesquisado.
        ///
        /// Resultados onde o termo aparece apenas a meio do nome não impedem
        /// uma chamada ao BGG. Exemplo: pesquisar "ro" não deve considerar
        /// "Thunder Road" forte apenas porque "Road" começa por "ro".
        /// </summary>






        private static double CalculateSearchScore(
            GameSuggestionDto game,
            string normalizedQuery)
        {
            var normalizedName =
                NormalizeSearchText(
                    game.Name);

            if (string.IsNullOrWhiteSpace(
                normalizedName))
            {
                return double.MinValue;
            }

            double score = 0;

            /*
             * MATCH EXATO
             *
             * "root" -> Root
             */
            if (normalizedName ==
                normalizedQuery)
            {
                score += 100_000;
            }

            /*
             * PREFIX MATCH
             *
             * "ro" -> Root
             * "ro" -> Robinson Crusoe
             * "ro" -> Roll Player
             */
            else if (
                normalizedName.StartsWith(
                    normalizedQuery,
                    StringComparison.Ordinal))
            {
                /*
                 * Todos os prefix matches pertencem ao mesmo nível textual.
                 *
                 * Não penalizamos o comprimento total do nome:
                 * títulos legítimos e populares como
                 * "Robinson Crusoe: Adventures on the Cursed Island"
                 * não devem perder relevância apenas por serem maiores.
                 *
                 * A ordenação dentro deste nível fica a cargo da
                 * popularidade, rating e restantes critérios abaixo.
                 */
                score += 50_000;
            }

            /*
             * INÍCIO DE UMA PALAVRA
             *
             * "gal" -> Roll for the Galaxy
             */
            else if (
                StartsAnyWordWith(
                    normalizedName,
                    normalizedQuery))
            {
                score += 25_000;
            }

            /*
             * CONTAINS
             */
            else if (
                normalizedName.Contains(
                    normalizedQuery,
                    StringComparison.Ordinal))
            {
                score += 10_000;

                var position =
                    normalizedName.IndexOf(
                        normalizedQuery,
                        StringComparison.Ordinal);

                score -=
                    Math.Max(
                        0,
                        position)
                    * 50;
            }
            else
            {
                return double.MinValue;
            }

            // Jogos base recebem pequena preferência.
            if (game.IsExpansion)
            {
                score -= 2_500;
            }
            else
            {
                score += 1_000;
            }

            // Popularidade BGG.
            if (game.RatingsCount is > 0)
            {
                score +=
                    Math.Log10(
                        game.RatingsCount.Value + 1)
                    * 600;
            }

            // Rating apenas como desempate.
            if (game.AverageRating is > 0)
            {
                score +=
                    game.AverageRating.Value
                    * 25;
            }

            // Pequeno bónus para Game real local.
            if (HasLocalId(game) == 1)
            {
                score += 100;
            }

            return score;
        }


        private static bool StartsAnyWordWith(
            string normalizedName,
            string normalizedQuery)
        {
            return normalizedName
                .Split(
                    ' ',
                    StringSplitOptions.RemoveEmptyEntries)
                .Any(word =>
                    word.StartsWith(
                        normalizedQuery,
                        StringComparison.Ordinal));
        }


        private static string NormalizeSearchText(
            string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            var normalized =
                value
                    .Trim()
                    .ToLowerInvariant()
                    .Normalize(
                        NormalizationForm.FormD);

            var builder =
                new StringBuilder(
                    normalized.Length);

            foreach (var character in normalized)
            {
                var category =
                    CharUnicodeInfo
                        .GetUnicodeCategory(
                            character);

                if (category !=
                    UnicodeCategory.NonSpacingMark)
                {
                    builder.Append(
                        character);
                }
            }

            return string.Join(
                " ",
                builder
                    .ToString()
                    .Normalize(
                        NormalizationForm.FormC)
                    .Split(
                        ' ',
                        StringSplitOptions.RemoveEmptyEntries));
        }


        public async Task<IReadOnlyList<GameDto>> GetPendingApprovalAsync(
            CancellationToken cancellationToken = default)
        {
            var games =
                await _gameRepository
                    .GetPendingApprovalAsync(
                        cancellationToken);

            return _mapper.Map<
                IReadOnlyList<GameDto>>(
                    games);
        }


        public async Task<bool> ExistsByIdAsync(
            Guid id,
            CancellationToken cancellationToken = default)
        {
            return
                await _gameRepository.GetByIdAsync(
                    id,
                    cancellationToken) != null;
        }


        public async Task<bool> ExistsByNameAsync(
            string name,
            CancellationToken cancellationToken = default)
        {
            return await _gameRepository.ExistsByNameAsync(
                name.Trim(),
                cancellationToken);
        }


        public async Task<Guid> AddAsync(
            GameDto gameDto,
            CancellationToken cancellationToken = default)
        {
            if (await _gameRepository.ExistsByNameAsync(
                gameDto.Name,
                cancellationToken))
            {
                throw new ArgumentException(
                    "Já existe um jogo com este nome.");
            }

            var newGame =
                new Game(
                    gameDto.Name,
                    gameDto.Description,
                    gameDto.ImageUrl,
                    gameDto.SupportsSoloMode);

            if (gameDto.BggId.HasValue)
            {
                newGame.SetBggId(
                    gameDto.BggId);
            }

            newGame.ApproveGame();

            await _gameRepository.AddAsync(
                newGame,
                cancellationToken);

            await _gameRepository.CommitAsync(
                cancellationToken);

            return newGame.Id;
        }


        public async Task<int> UpdateAsync(
            GameDto gameDto,
            CancellationToken cancellationToken = default)
        {
            var existingGame =
                await _gameRepository.GetByIdAsync(
                    gameDto.Id,
                    cancellationToken)
                ?? throw new KeyNotFoundException(
                    "Jogo não encontrado.");

            existingGame.UpdateDetails(
                gameDto.Name,
                gameDto.Description,
                gameDto.ImageUrl,
                gameDto.SupportsSoloMode);

            await _gameRepository.UpdateAsync(
                existingGame,
                cancellationToken);

            return await _gameRepository.CommitAsync(
                cancellationToken);
        }


        public async Task<int> DeleteAsync(
            Guid id,
            CancellationToken cancellationToken = default)
        {
            var game =
                await _gameRepository.GetByIdAsync(
                    id,
                    cancellationToken)
                ?? throw new KeyNotFoundException(
                    "Jogo não encontrado.");

            await _gameRepository.DeleteAsync(
                game,
                cancellationToken);

            return await _gameRepository.CommitAsync(
                cancellationToken);
        }


        public async Task<int> ApproveGameAsync(
            Guid gameId,
            CancellationToken cancellationToken = default)
        {
            var game =
                await _gameRepository.GetByIdAsync(
                    gameId,
                    cancellationToken)
                ?? throw new KeyNotFoundException(
                    "Jogo não encontrado.");

            game.ApproveGame();

            await _gameRepository.UpdateAsync(
                game,
                cancellationToken);

            return await _gameRepository.CommitAsync(
                cancellationToken);
        }


        public async Task<IReadOnlyList<GameDto>> GetRecentlyPlayedAsync(
            int limit,
            CancellationToken cancellationToken = default)
        {
            var games =
                await _gameRepository
                    .GetRecentlyPlayedAsync(
                        limit,
                        cancellationToken);

            return _mapper.Map<
                IReadOnlyList<GameDto>>(
                    games);
        }


        public async Task<IReadOnlyList<GameDto>> GetMostSearchedAsync(
            int limit,
            CancellationToken cancellationToken = default)
        {
            var games =
                await _gameRepository
                    .GetMostSearchedAsync(
                        limit,
                        cancellationToken);

            return _mapper.Map<
                IReadOnlyList<GameDto>>(
                    games);
        }


        // -----------------------------------------------------------------------------
        // MÉTODO PRIVADO CENTRAL – Importação explícita
        // -----------------------------------------------------------------------------

        private async Task<Game?> ImportGameRecursiveAsync(
            int bggId,
            HashSet<int> visited,
            CancellationToken ct)
        {
            if (visited.Contains(bggId))
            {
                _logger.LogInformation(
                    "🔁 BGG ID {BggId} já visitado. Evitando loop.",
                    bggId);

                return await _gameRepository
                    .GetGameByBggIdAsync(
                        bggId,
                        ct);
            }

            visited.Add(bggId);

            var existing =
                await _gameRepository
                    .GetGameByBggIdAsync(
                        bggId,
                        ct);

            if (existing != null)
            {
                _logger.LogInformation(
                    "✅ Jogo já existente no DB: {GameName} (BGG ID: {BggId})",
                    existing.Name,
                    bggId);

                return existing;
            }

            var bgg =
                await _bggService.GetGameByIdAsync(
                    bggId.ToString(),
                    ct);

            if (bgg == null)
            {
                _logger.LogWarning(
                    "❌ Nenhum jogo encontrado no BGG com o ID {BggId}",
                    bggId);

                return null;
            }

            _logger.LogInformation(
                "📦 Jogo encontrado no BGG: {Name} (ID: {BggId}) - Expansão: {IsExpansion}",
                bgg.Name,
                bgg.BggId,
                bgg.IsExpansion);

            var game =
                new Game(
                    bgg.Name,
                    bgg.Description,
                    bgg.ImageUrl,
                    bgg.SupportsSoloMode);

            game.SetBggId(
                bgg.BggId);

            game.ApproveGame();

            game.SetAverageRating(
                bgg.AverageRating);

            game.SetBggRanking(
                bgg.BggRanking);

            game.SetUsersRatedCount(
                bgg.UsersRatedCount);

            ApplyBggPlayerCountIfValid(
                game,
                bgg.MinPlayers,
                bgg.MaxPlayers,
                bgg.Name,
                bgg.BggId);

            game.SetCooperative(
                bgg.IsCooperative);

            game.SetBggSheet(
                bgg.MinPlayTime,
                bgg.MaxPlayTime,
                bgg.PlayingTime,
                bgg.MinAge,
                bgg.AverageWeight);

            game.SetSupportsCampaign(
                bgg.SupportsCampaign);

            ApplyBggCommunity(game, bgg);

            game.UpdateBggStats(
                bgg.Description,
                bgg.ImageUrl,
                bgg.BggRanking,
                bgg.AverageRating,
                bgg.YearPublished,
                usersRatedCount:
                    bgg.UsersRatedCount);

            if (bgg.IsExpansion &&
                bgg.BaseGameBggId.HasValue)
            {
                _logger.LogInformation(
                    "🔧 Importando jogo base para expansão '{Name}' (BaseGameBggId: {BaseId})",
                    bgg.Name,
                    bgg.BaseGameBggId.Value);

                var baseGame =
                    await ImportGameRecursiveAsync(
                        bgg.BaseGameBggId.Value,
                        visited,
                        ct);

                if (baseGame != null)
                {
                    game.SetBaseGame(
                        baseGame);
                }
                else
                {
                    game.SetBaseGameBggId(
                        bgg.BaseGameBggId);

                    _logger.LogWarning(
                        "⚠️ Jogo base não foi importado para expansão '{Name}'",
                        bgg.Name);
                }
            }

            await _gameRepository.AddAsync(
                game,
                ct);

            await _gameRepository.CommitAsync(
                ct);

            _logger.LogInformation(
                "💾 Jogo salvo no banco de dados: {Name} (BGG ID: {BggId})",
                game.Name,
                game.BGGId);

            if (!bgg.IsExpansion)
            {
                _logger.LogInformation(
                    "🔍 Tentando ligar expansões órfãs ao jogo base '{Name}'",
                    game.Name);

                await TryLinkExpansionsAsync(
                    game,
                    ct);
            }

            return game;
        }


        private Task<Game?> ImportGameRecursiveAsync(
            int bggId,
            CancellationToken ct)
        {
            return ImportGameRecursiveAsync(
                bggId,
                new HashSet<int>(),
                ct);
        }


        /// <summary>
        /// Aplica os limites de jogadores vindos do BGG apenas quando são coerentes.
        ///
        /// Dados externos podem ocasionalmente vir incompletos ou inconsistentes.
        /// A entidade Game continua a proteger a regra de domínio min <= max;
        /// aqui apenas impedimos que um valor inválido do BGG interrompa uma
        /// sincronização inteira.
        ///
        /// Regras:
        /// - valores <= 0 são tratados como desconhecidos (null);
        /// - se min e max existirem e min > max, os valores são ignorados;
        /// - em updates, ignorar significa preservar os valores locais existentes;
        /// - em criações, o Game permanece sem limites de jogadores até existir
        ///   informação válida.
        /// </summary>
        private void ApplyBggPlayerCountIfValid(
            Game targetGame,
            int? minPlayers,
            int? maxPlayers,
            string? sourceGameName,
            int? bggId)
        {
            var normalizedMin =
                minPlayers.HasValue &&
                minPlayers.Value > 0
                    ? minPlayers
                    : null;

            var normalizedMax =
                maxPlayers.HasValue &&
                maxPlayers.Value > 0
                    ? maxPlayers
                    : null;

            if (normalizedMin.HasValue &&
                normalizedMax.HasValue &&
                normalizedMin.Value > normalizedMax.Value)
            {
                _logger.LogWarning(
                    "BGG devolveu limites de jogadores inconsistentes para '{Name}' " +
                    "(BGG ID: {BggId}): MinPlayers={MinPlayers}, MaxPlayers={MaxPlayers}. " +
                    "Os limites foram ignorados e a sincronização continuará.",
                    sourceGameName ?? targetGame.Name,
                    bggId,
                    minPlayers,
                    maxPlayers);

                return;
            }

            targetGame.SetPlayerCount(
                normalizedMin,
                normalizedMax);
        }


        public async Task<bool> UpdateFromBggAsync(
            GameDto game,
            CancellationToken cancellationToken = default)
        {
            if (!game.BggId.HasValue)
            {
                _logger.LogWarning(
                    "Jogo '{GameId}' sem BGG ID. Atualização não possível.",
                    game.Id);

                return false;
            }

            var existingGame =
                await _gameRepository.GetGameByBggIdAsync(
                    game.BggId.Value,
                    cancellationToken);

            if (existingGame == null)
            {
                _logger.LogWarning(
                    "Jogo local com BGG ID '{BggId}' não encontrado.",
                    game.BggId.Value);

                return false;
            }

            existingGame.UpdateDetails(
                game.Name,
                game.Description,
                game.ImageUrl,
                game.SupportsSoloMode);

            ApplyBggPlayerCountIfValid(
                existingGame,
                game.MinPlayers,
                game.MaxPlayers,
                game.Name,
                game.BggId.Value);

            existingGame.SetCooperative(
                game.IsCooperative);

            existingGame.SetBggSheet(
                game.MinPlayTime,
                game.MaxPlayTime,
                game.PlayingTime,
                game.MinAge,
                game.AverageWeight);

            existingGame.SetSupportsCampaign(
                game.SupportsCampaign);

            ApplyBggCommunity(existingGame, game);

            existingGame.SetBggRanking(
                game.BggRanking);

            existingGame.SetAverageRating(
                game.AverageRating);

            existingGame.SetUsersRatedCount(
                game.UsersRatedCount);

            await _gameRepository.UpdateAsync(
                existingGame,
                cancellationToken);

            await _gameRepository.CommitAsync(
                cancellationToken);

            _logger.LogInformation(
                "Jogo '{Name}' sincronizado com sucesso com o BGG.",
                existingGame.Name);

            return true;
        }

        /// <summary>
        /// Votes, categories, mechanics, designers and publishers come in the same /thing reading (no extra request).
        /// Only a DTO read from BGG's XML carries them (<see cref="GameDto.BggLinks"/> set); anything else keeps what is stored.
        /// </summary>
        private static void ApplyBggCommunity(Game target, GameDto bgg)
        {
            if (bgg.BggLinks == null) return;
            target.SetBggCommunity(bgg.PlayerVotes, bgg.PlayerPollVotes, bgg.BggOtherPolls, bgg.BggLinks);
        }

    }
}