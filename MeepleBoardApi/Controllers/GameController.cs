using MeepleBoard.Services.Catalog;
using AutoMapper;
using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MeepleBoardApi.Controllers
{
    [ApiController]
    [Route("MeepleBoard/game")]
    public class GameController : ControllerBase
    {
        private readonly IGameService _gameService;
        private readonly IMapper _mapper;
        private readonly ILogger<GameController> _logger;

        public GameController(
            IGameService gameService,
            IMapper mapper,
            ILogger<GameController> logger)
        {
            _gameService = gameService;
            _mapper = mapper;
            _logger = logger;
        }

        /// <summary>
        /// Retorna todos os jogos cadastrados no sistema com suporte a paginação.
        /// </summary>
        [HttpGet]
        [ProducesResponseType(typeof(PagedResponse<GameDto>), 200)]
        [ProducesResponseType(204)]
        public async Task<IActionResult> GetAll(
            int pageIndex = 0,
            int pageSize = 10,
            CancellationToken cancellationToken = default)
        {
            var result =
                await _gameService.GetAllAsync(
                    pageIndex,
                    pageSize,
                    cancellationToken);

            if (result.Data == null ||
                result.Data.Count == 0)
            {
                return NoContent();
            }

            return Ok(result);
        }

        /// <summary>
        /// Ranking de jogos ordenado pela fonte escolhida.
        /// </summary>
        [HttpGet("rankings")]
        [ProducesResponseType(typeof(PagedResponse<GameDto>), 200)]
        [ProducesResponseType(204)]
        public async Task<IActionResult> GetRankings(
            int pageIndex = 0,
            int pageSize = 20,
            string source = "meepleboard",
            CancellationToken cancellationToken = default)
        {
            var result =
                await _gameService.GetRankingsAsync(
                    pageIndex,
                    pageSize,
                    source,
                    cancellationToken);

            if (result.Data == null ||
                result.Data.Count == 0)
            {
                return NoContent();
            }

            return Ok(result);
        }

        /// <summary>
        /// Ranking pessoal do utilizador autenticado.
        /// </summary>
        [HttpGet("rankings/mine")]
        [Authorize]
        public async Task<IActionResult> GetMyRankings(
            int pageIndex = 0,
            int pageSize = 20,
            CancellationToken cancellationToken = default)
        {
            var userId = User.GetUserId();

            var result =
                await _gameService.GetPersonalRankingsAsync(
                    userId,
                    pageIndex,
                    pageSize,
                    cancellationToken);

            if (result.Data == null ||
                result.Data.Count == 0)
            {
                return NoContent();
            }

            return Ok(result);
        }

        /// <summary>
        /// Recalcula o MeepleBoardScore de todos os jogos.
        /// </summary>
        [HttpPost("rankings/recompute")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> RecomputeRankings(
            CancellationToken cancellationToken = default)
        {
            var updated =
                await _gameService.RecomputeAllMeepleBoardScoresAsync(
                    cancellationToken);

            return Ok(new { updated });
        }

        /// <summary>
        /// Procura um jogo pelo nome na base local e, se necessário,
        /// executa uma importação explícita do BGG.
        /// </summary>
        // May import from BGG and write to the catalogue, so it needs an account.
        [Authorize]
        [HttpGet("search")]
        [ProducesResponseType(typeof(GameDto), 200)]
        [ProducesResponseType(404)]
        [ProducesResponseType(400)]
        public async Task<IActionResult> SearchOrImport(
            [FromQuery] string name,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return BadRequest(
                    "O nome do jogo é obrigatório.");
            }

            var game =
                await _gameService.GetOrImportByNameAsync(
                    name,
                    cancellationToken);

            if (game == null)
            {
                return NotFound(
                    $"Jogo '{name}' não encontrado no BGG.");
            }

            return Ok(game);
        }

        /// <summary>
        /// Importa explicitamente um jogo pelo BGG ID.
        /// </summary>
        [Authorize]
        [HttpPost("import/{bggId:int}")]
        [ProducesResponseType(typeof(GameDto), 200)]
        [ProducesResponseType(404)]
        public async Task<ActionResult<GameDto>> ImportByBggId(
            int bggId,
            CancellationToken cancellationToken)
        {
            var game =
                await _gameService.ImportByBggIdAsync(
                    bggId,
                    cancellationToken);

            if (game == null)
            {
                return NotFound(
                    $"Jogo com BGG ID {bggId} não encontrado.");
            }

            return Ok(game);
        }

        /// <summary>
        /// Pesquisa apenas jogos base.
        ///
        /// Catálogo, jogos locais e (com sessão iniciada) resultados do BGG em tempo real, sem repetições.
        /// </summary>
        [HttpGet("base-search")]
        [ProducesResponseType(typeof(List<GameSuggestionDto>), 200)]
        public async Task<IActionResult> SearchBaseGamesWithFallback(
            [FromQuery] string query,
            [FromQuery] int offset = 0,
            [FromQuery] int limit = 10,
            [FromQuery] int? playerCount = null,
            [FromQuery] double? minBggRating = null,
            [FromQuery] string sort = "relevance",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return Ok(
                    Array.Empty<GameSuggestionDto>());
            }

            try
            {
                var page = await _gameService.SearchSuggestionPageAsync(query, offset, limit, false, playerCount, minBggRating, sort, cancellationToken);
                WriteSearchMeta(page.Meta);
                return Ok(page.Items);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(
                    "Pesquisa de jogos base cancelada pelo cliente: {Query}",
                    query);

                return new EmptyResult();
            }
        }

        /// <summary>
        /// Pesquisa sugestões de jogos e expansões.
        ///
        /// Fluxo:
        /// - Games locais;
        /// - GameSearchCatalog;
        /// - filtros e ordenação antes da paginação;
        /// - com sessão iniciada, também os resultados do BGG que o catálogo não tem (sem repetições).
        /// </summary>
        [HttpGet("suggestions")]
        [ProducesResponseType(typeof(List<GameSuggestionDto>), 200)]
        public async Task<IActionResult> SearchSuggestions(
            [FromQuery] string query,
            [FromQuery] int offset = 0,
            [FromQuery] int limit = 10,
            [FromQuery] bool? isExpansion = null,
            [FromQuery] int? playerCount = null,
            [FromQuery] double? minBggRating = null,
            [FromQuery] string sort = "relevance",
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return Ok(
                    Array.Empty<GameSuggestionDto>());
            }

            try
            {
                var page = await _gameService.SearchSuggestionPageAsync(query, offset, limit, isExpansion, playerCount, minBggRating, sort, ct);
                WriteSearchMeta(page.Meta);
                var suggestions = page.Items;

                /*
                 * Para autocomplete, uma lista vazia continua a ser um resultado
                 * válido. Mantemos sempre 200 OK para simplificar o frontend.
                 */
                return Ok(suggestions);
            }
            catch (OperationCanceledException)
                when (ct.IsCancellationRequested)
            {
                /*
                 * O autocomplete cancela o pedido anterior quando o utilizador
                 * continua a escrever, apaga texto, muda filtros ou ordenação.
                 *
                 * Isto é comportamento normal e não deve ser tratado como erro
                 * da aplicação nem interromper o debugger como user-unhandled.
                 */
                _logger.LogDebug(
                    "Pesquisa de sugestões cancelada pelo cliente: {Query}",
                    query);

                return new EmptyResult();
            }
        }

        /// <summary>
        /// FILT-TOTAL01: real total of /game/suggestions for the same query, filters and sort (the page does not change it).
        /// </summary>
        [HttpGet("suggestions/count")]
        [ProducesResponseType(typeof(SuggestionTotalDto), 200)]
        public async Task<IActionResult> CountSuggestions(
            [FromQuery] string? query = null,
            [FromQuery] bool? isExpansion = null,
            [FromQuery] int? playerCount = null,
            [FromQuery] double? minBggRating = null,
            [FromQuery] string sort = "relevance",
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(query)) return Ok(SuggestionTotalDto.Of(new SuggestionCount(0, SuggestionSearchMeta.None)));
            try
            {
                var count = await _gameService.CountSuggestionsWithMetaAsync(query!, isExpansion, playerCount, minBggRating, sort, ct);
                WriteSearchMeta(count.Meta);
                return Ok(SuggestionTotalDto.Of(count));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new EmptyResult();
            }
        }

        /// <summary>
        /// The total, and what the search could not do (older apps read only <c>total</c>): <c>external</c> is
        /// <c>ok</c>, <c>unavailable</c> (BGG not reached: there may be more games) or <c>off</c>; <c>excludedByFilters</c>
        /// BGG games left out because BGG's search cannot tell players or rating; <c>withoutSortData</c> BGG games placed
        /// last because it cannot tell popularity or rating; <c>truncated</c> BGG found more than one search keeps.
        /// </summary>
        public sealed record SuggestionTotalDto(int Total, string External, int ExcludedByFilters, int WithoutSortData, bool Truncated)
        {
            public static SuggestionTotalDto Of(SuggestionCount count) =>
                new(count.Total, ExternalName(count.Meta.External), count.Meta.ExcludedByFilters, count.Meta.WithoutSortData, count.Meta.Truncated);
        }

        private static string ExternalName(BggReach reach) => reach switch
        {
            BggReach.Ok => "ok",
            BggReach.Unavailable => "unavailable",
            _ => "off",
        };

        /// <summary>The same meta on the pages, as headers (the body stays the list older apps read).</summary>
        private void WriteSearchMeta(SuggestionSearchMeta meta)
        {
            Response.Headers["X-Search-External"] = ExternalName(meta.External);
            Response.Headers["X-Search-Excluded-By-Filters"] = meta.ExcludedByFilters.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Response.Headers["X-Search-Without-Sort-Data"] = meta.WithoutSortData.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Response.Headers["X-Search-Truncated"] = meta.Truncated ? "true" : "false";
        }

        /// <summary>
        /// Pesquisa apenas expansões.
        ///
        /// Catálogo, jogos locais e (com sessão iniciada) resultados do BGG em tempo real, sem repetições.
        /// </summary>
        [HttpGet("expansion-suggestions")]
        [ProducesResponseType(typeof(List<GameSuggestionDto>), 200)]
        public async Task<IActionResult> SearchExpansions(
            [FromQuery] string query,
            [FromQuery] int offset = 0,
            [FromQuery] int limit = 10,
            [FromQuery] int? playerCount = null,
            [FromQuery] double? minBggRating = null,
            [FromQuery] string sort = "relevance",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return Ok(
                    Array.Empty<GameSuggestionDto>());
            }

            try
            {
                var page = await _gameService.SearchSuggestionPageAsync(query, offset, limit, true, playerCount, minBggRating, sort, cancellationToken);
                WriteSearchMeta(page.Meta);
                return Ok(page.Items);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(
                    "Pesquisa de expansões cancelada pelo cliente: {Query}",
                    query);

                return new EmptyResult();
            }
        }

        /// <summary>
        /// Retorna sugestões de expansões para um jogo base específico.
        /// </summary>
        [HttpGet("{baseGameId:guid}/expansion-suggestions")]
        [ProducesResponseType(typeof(List<GameSuggestionDto>), 200)]
        [ProducesResponseType(404)]
        public async Task<IActionResult> GetExpansionsOfBase(
            Guid baseGameId,
            CancellationToken cancellationToken)
        {
            try
            {
                var suggestions =
                    await _gameService.GetExpansionSuggestionsForBaseAsync(
                        baseGameId,
                        cancellationToken);

                return Ok(suggestions);
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(this.Of(ex));
            }
        }

        /// <summary>The expansions that can be indicated in a match of this game (only compatible ones, in MeepleBoard).</summary>
        [HttpGet("{baseGameId:guid}/expansions")]
        [ProducesResponseType(typeof(List<GameSuggestionDto>), 200)]
        [ProducesResponseType(404)]
        public async Task<IActionResult> GetMatchExpansions(Guid baseGameId, CancellationToken cancellationToken)
        {
            try
            {
                // Body: the list older apps read (they keep only the ones with an id). The header says whether BGG was reached.
                var options = await _gameService.GetMatchExpansionOptionsAsync(baseGameId, cancellationToken);
                Response.Headers["X-Expansions-External"] = ExternalName(options.External);
                return Ok(options.Expansions);
            }
            catch (KeyNotFoundException ex) { return NotFound(this.Of(ex)); }
        }

        /// <summary>
        /// Obtém um jogo pelo ID local.
        /// </summary>
        [HttpGet("{id:guid}")]
        [ProducesResponseType(typeof(GameDto), 200)]
        [ProducesResponseType(400)]
        [ProducesResponseType(404)]
        public async Task<IActionResult> GetById(
            Guid id,
            CancellationToken cancellationToken)
        {
            if (id == Guid.Empty)
            {
                return BadRequest(
                    "O ID fornecido é inválido.");
            }

            var game =
                await _gameService.GetByIdAsync(
                    id,
                    cancellationToken);

            if (game == null)
            {
                return NotFound(
                    "Jogo não encontrado.");
            }

            return Ok(game);
        }

        /// <summary>
        /// Regista manualmente um novo jogo. Fica aprovado de imediato, por isso só administradores.
        /// </summary>
        [Authorize(Roles = "Admin")]
        [HttpPost]
        [ProducesResponseType(typeof(Guid), 201)]
        [ProducesResponseType(400)]
        public async Task<IActionResult> Create(
            [FromBody] GameDto gameDto,
            CancellationToken cancellationToken)
        {
            if (gameDto == null)
            {
                return BadRequest(
                    "Dados do jogo são obrigatórios.");
            }

            if (!ModelState.IsValid)
            {
                return BadRequest(
                    ModelState);
            }

            try
            {
                var gameId =
                    await _gameService.AddAsync(
                        gameDto,
                        cancellationToken);

                return CreatedAtAction(
                    nameof(GetById),
                    new { id = gameId },
                    gameId);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(
                    this.Of(ex));
            }
        }
    }
}
