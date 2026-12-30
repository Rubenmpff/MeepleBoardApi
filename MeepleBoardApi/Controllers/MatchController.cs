using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MeepleBoardApi.Controllers
{
    [Route("MeepleBoard/matches")]
    [ApiController]
    [Authorize]
    public class MatchController : ControllerBase
    {
        private readonly IMatchService _matchService;

        public MatchController(IMatchService matchService)
        {
            _matchService = matchService;
        }

        [HttpGet]
        public async Task<ActionResult<IEnumerable<MatchDto>>> GetAll(
            int pageIndex = 0, int pageSize = 10, CancellationToken cancellationToken = default)
        {
            if (pageIndex < 0 || pageSize <= 0)
                return BadRequest("Os parâmetros de paginação devem ser positivos.");

            var matches = await _matchService.GetAllAsync(User.GetUserId(), pageIndex, pageSize, cancellationToken);
            if (matches == null || !matches.Any()) return NoContent();
            return Ok(matches);
        }

        [HttpGet("{id:guid}")]
        public async Task<ActionResult<MatchDto>> GetById(Guid id, CancellationToken cancellationToken)
        {
            if (id == Guid.Empty) return BadRequest("O ID da partida não pode ser vazio.");
            try
            {
                var match = await _matchService.GetByIdAsync(id, User.GetUserId(), cancellationToken);
                if (match == null) return NotFound("Partida não encontrada.");
                return Ok(match);
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
        }

        // Only the requester's own export fields (participants only); the image is drawn by the app.
        [HttpGet("{id:guid}/share-card")]
        public async Task<ActionResult<MatchShareCardDto>> GetShareCard(Guid id, [FromQuery] bool includeOrdinal, CancellationToken cancellationToken)
        {
            try
            {
                var card = await _matchService.GetShareCardAsync(id, User.GetUserId(), includeOrdinal, cancellationToken);
                return card == null ? NotFound() : Ok(card);
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
            catch (KeyNotFoundException) { return NotFound(); }
        }

        /// <summary>«Quem ganha» (C8): wins per person over your matches of this game (explicit results only).</summary>
        [HttpGet("who-wins/game/{gameId:guid}")]
        [Authorize]
        public async Task<ActionResult<WhoWinsDto>> GetWhoWins(Guid gameId, CancellationToken cancellationToken)
            => Ok(await _matchService.GetWhoWinsAsync(gameId, User.GetUserId(), cancellationToken));

        [HttpGet("last")]
        [Authorize]
        public async Task<IActionResult> GetLastMatchForUser()
        {
            var userId = User.GetUserId();
            var lastMatch = await _matchService.GetLastMatchForUserAsync(userId);
            if (lastMatch == null) return NotFound(new { message = "Nenhuma partida encontrada." });
            return Ok(lastMatch);
        }

        /// <summary>
        /// Historial de partidas do utilizador autenticado para um jogo específico.
        /// </summary>
        [HttpGet("history/game/{gameId:guid}")]
        [Authorize]
        public async Task<ActionResult<IEnumerable<MatchDto>>> GetHistoryByGame(
            Guid gameId, CancellationToken cancellationToken)
        {
            if (gameId == Guid.Empty)
                return BadRequest("O ID do jogo não pode ser vazio.");

            var userId = User.GetUserId();
            try
            {
                var history = await _matchService.GetMatchHistoryByGameAsync(gameId, userId, cancellationToken);
                if (!history.Any()) return NoContent();
                return Ok(history);
            }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// Avaliação pessoal média do utilizador para um jogo (0–10).
        /// Só conta partidas oficiais.
        /// </summary>
        [HttpGet("rating/game/{gameId:guid}")]
        [Authorize]
        public async Task<ActionResult<double?>> GetUserRatingForGame(
            Guid gameId, CancellationToken cancellationToken)
        {
            if (gameId == Guid.Empty)
                return BadRequest("O ID do jogo não pode ser vazio.");

            var userId = User.GetUserId();
            try
            {
                var rating = await _matchService.GetUserRatingForGameAsync(gameId, userId, cancellationToken);
                return Ok(new { rating, hasRating = rating.HasValue });
            }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// Partidas com diário aberto onde o utilizador autenticado ainda não avaliou.
        /// Usado no PendingJournalScreen.
        /// </summary>
        [HttpGet("pending-journal")]
        [Authorize]
        public async Task<ActionResult<IEnumerable<MatchDto>>> GetPendingJournal(
            CancellationToken cancellationToken)
        {
            var userId = User.GetUserId();
            try
            {
                var matches = await _matchService.GetPendingJournalMatchesAsync(userId, cancellationToken);
                if (!matches.Any()) return NoContent();
                return Ok(matches);
            }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// Fecha o diário de uma partida manualmente (só o criador da partida).
        /// Após fechar, jogadores pendentes ainda podem avaliar.
        /// </summary>
        [HttpPost("{id:guid}/close-journal")]
        [Authorize]
        public async Task<ActionResult> CloseJournal(Guid id, CancellationToken cancellationToken)
        {
            if (id == Guid.Empty)
                return BadRequest("O ID da partida não pode ser vazio.");

            var userId = User.GetUserId();
            try
            {
                await _matchService.CloseJournalAsync(id, userId, cancellationToken);
                return NoContent();
            }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
            catch (UnauthorizedAccessException) { return Forbid(); }
        }

        [HttpPost]
        [Authorize]
        public async Task<ActionResult<MatchDto>> Create(
            [FromBody] CreateMatchDto dto, CancellationToken cancellationToken)
        {
            if (dto == null) return BadRequest("Os dados da partida são obrigatórios.");
            if (!ModelState.IsValid) return BadRequest(ModelState);

            var userId = User.GetUserId();
            try
            {
                var created = await _matchService.CreateAsync(dto, userId, cancellationToken);
                // A repeated request (same key and data) gets the match already saved, as it was first answered.
                if (created.Replayed) Response.Headers["Idempotent-Replayed"] = "true";
                return CreatedAtAction(nameof(GetById), new { id = created.Id }, created);
            }
            catch (MeepleBoard.Services.Implementations.MatchRequestConflictException ex) { return Conflict(new { message = this.Of(ex), code = "requestKeyReused", matchId = ex.MatchId }); }
            catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = this.Of(ex) }); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        [HttpPut("{id:guid}")]
        [Authorize]
        public async Task<ActionResult> Update(
            Guid id, [FromBody] MatchDto matchDto, CancellationToken cancellationToken)
        {
            if (matchDto == null) return BadRequest("Os dados da partida são obrigatórios.");
            if (id != matchDto.Id) return BadRequest("O ID na URL não corresponde ao ID do corpo.");
            if (!ModelState.IsValid) return BadRequest(ModelState);

            try
            {
                var existingMatch = await _matchService.GetByIdAsync(id, User.GetUserId(), cancellationToken);
                if (existingMatch == null) return NotFound("Partida não encontrada.");

                var rowsAffected = await _matchService.UpdateAsync(matchDto, User.GetUserId(), cancellationToken);
                if (rowsAffected == 0) return NotFound("Nenhuma partida foi atualizada.");
                return NoContent();
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        /// <summary>Corrects the duration of a match (minutes and how they were obtained). Creator only.</summary>
        [HttpPatch("{id:guid}/duration")]
        [Authorize]
        public async Task<ActionResult> UpdateDuration(Guid id, [FromBody] UpdateMatchDurationDto dto, CancellationToken cancellationToken)
        {
            if (dto == null) return BadRequest(new { message = "Os dados são obrigatórios." });
            try
            {
                await _matchService.UpdateDurationAsync(id, User.GetUserId(), dto.DurationInMinutes, dto.DurationMethod, cancellationToken);
                return NoContent();
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        /// <summary>Corrects the expansions used in a match (EXP01); an empty list removes them. Creator only.</summary>
        [HttpPatch("{id:guid}/expansions")]
        [Authorize]
        public async Task<ActionResult> UpdateExpansions(Guid id, [FromBody] UpdateMatchExpansionsDto dto, CancellationToken cancellationToken)
        {
            if (dto?.ExpansionIds == null) return BadRequest(new { message = "Os dados são obrigatórios." });
            try
            {
                await _matchService.UpdateExpansionsAsync(id, User.GetUserId(), dto.ExpansionIds, cancellationToken, dto.ExpansionBggIds);
                return NoContent();
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// Corrects who played and the result together, in one save. Creator only; whoever registered stays. Returns the
        /// corrected match. 400 for an invalid result or scores; 409 for a player who cannot play with this company.
        /// </summary>
        [HttpPut("{id:guid}/players")]
        [Authorize]
        public async Task<ActionResult<MatchDto>> UpdatePlayers(Guid id, [FromBody] UpdateMatchPlayersDto dto, CancellationToken cancellationToken)
        {
            if (dto == null) return BadRequest(new { message = "Os dados são obrigatórios." });
            try
            {
                return Ok(await _matchService.UpdatePlayersAsync(id, User.GetUserId(), dto, cancellationToken));
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = this.Of(ex) }); }
        }

        [HttpDelete("{id:guid}")]
        [Authorize]
        public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            if (id == Guid.Empty) return BadRequest("O ID da partida não pode ser vazio.");
            try
            {
                var success = await _matchService.DeleteAsync(id, User.GetUserId(), cancellationToken);
                if (!success) return NotFound("Partida não encontrada.");
                return NoContent();
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
        }
    }

    public class UpdateMatchDurationDto
    {
        public int? DurationInMinutes { get; set; }
        /// <summary>"Measured", "Estimated" or "Unknown".</summary>
        public string? DurationMethod { get; set; }
    }
}
