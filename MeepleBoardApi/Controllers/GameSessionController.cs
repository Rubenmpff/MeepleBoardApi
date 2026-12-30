using MeepleBoard.Services.DTOs;
using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MeepleBoardApi.Controllers
{
    [ApiController]
    [Route("MeepleBoard/session")]
    [Authorize]
    public class GameSessionController : ControllerBase
    {
        private readonly IGameSessionService _sessionService;
        private readonly ILogger<GameSessionController> _logger;

        public GameSessionController(
            IGameSessionService sessionService,
            ILogger<GameSessionController> logger)
        {
            _sessionService = sessionService;
            _logger = logger;
        }

        private Guid GetAuthUserId()
        {
            var userIdClaim =
                User.FindFirst(ClaimTypes.NameIdentifier)?.Value ??
                User.FindFirst("nameid")?.Value;

            if (string.IsNullOrEmpty(userIdClaim))
                throw new UnauthorizedAccessException("Token JWT inválido ou utilizador não autenticado.");

            return Guid.Parse(userIdClaim);
        }

        /// <summary>
        /// ✅ Lista as minhas sessões:
        /// - onde sou Organizer
        /// - onde fui convidado (Pending/Accepted/Declined)
        /// </summary>
        [HttpGet("mine")]
        [ProducesResponseType(typeof(IEnumerable<GameSessionDto>), 200)]
        public async Task<IActionResult> GetMine()
        {
            try
            {
                var userId = GetAuthUserId();
                var sessions = await _sessionService.GetMineAsync(userId);
                return Ok(sessions);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { message = this.Of(ex) });
            }
        }

        /// <summary>
        /// Lista todas as sessões (admin/debug).
        /// ⚠️ Se não quiseres expor a todos, remove este endpoint ou filtra para "mine".
        /// </summary>
        [HttpGet]
        [ProducesResponseType(typeof(IEnumerable<GameSessionDto>), 200)]
        public async Task<IActionResult> GetAll()
        {
            var sessions = await _sessionService.GetAllAsync(GetAuthUserId());
            return Ok(sessions);
        }

        /// <summary>
        /// Obtém uma sessão de jogo pelo seu identificador.
        /// </summary>
        [HttpGet("{id:guid}")]
        [ProducesResponseType(typeof(GameSessionDto), 200)]
        [ProducesResponseType(404)]
        public async Task<IActionResult> GetById(Guid id)
        {
            try
            {
                var session = await _sessionService.GetByIdAsync(id, GetAuthUserId());
                if (session == null) return NotFound();
                return Ok(session);
            }
            catch (UnauthorizedAccessException) { return Forbid(); }
        }

        /// <summary>
        /// Cria uma nova sessão de jogo (evento agendado).
        /// O utilizador autenticado é automaticamente o organizador.
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateGameSessionDto dto)
        {
            try
            {
                var organizerId = GetAuthUserId();

                if (dto == null)
                    return BadRequest(new { message = "Dados inválidos." });

                if (string.IsNullOrWhiteSpace(dto.Name))
                    return BadRequest(new { message = "O nome da sessão é obrigatório." });

                // dto.ScheduledStartDate pode vir null -> service assume "agora"
                var session = await _sessionService.CreateAsync(dto, organizerId);

                return CreatedAtAction(nameof(GetById), new { id = session.Id }, session);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { message = this.Of(ex) });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = this.Of(ex) });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { message = this.Of(ex) });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro interno ao criar sessão.");
                return StatusCode(500, new { message = "Erro interno ao criar sessão." });
            }
        }

        /// <summary>
        /// ✅ Convida um jogador (entra como Pending).
        /// Apenas o Organizer deve conseguir convidar.
        /// </summary>
        [HttpPost("{sessionId:guid}/players")]
        [ProducesResponseType(200)]
        [ProducesResponseType(400)]
        public async Task<IActionResult> InvitePlayer(Guid sessionId, [FromBody] AddPlayerDto dto)
        {
            try
            {
                var authUserId = GetAuthUserId();

                if (dto == null || dto.UserId == Guid.Empty)
                    return BadRequest(new { message = "UserId inválido." });

                // Segurança: não aceitar IsOrganizer vindo do FE
                dto.IsOrganizer = false;

                await _sessionService.InvitePlayerAsync(sessionId, authUserId, dto.UserId);

                return Ok(new { message = "Convite enviado com sucesso." });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { message = this.Of(ex) });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = this.Of(ex) });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { message = this.Of(ex) });
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { message = this.Of(ex) });
            }
        }

        /// <summary>
        /// ✅ Convidado aceita/recusa convite.
        /// </summary>
        [HttpPost("{sessionId:guid}/invites/respond")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> RespondInvite(Guid sessionId, [FromBody] RespondInviteDto dto)
        {
            try
            {
                var userId = GetAuthUserId();

                if (dto == null)
                    return BadRequest(new { message = "Dados inválidos." });

                await _sessionService.RespondInviteAsync(sessionId, userId, dto.Accept);

                return Ok(new { message = dto.Accept ? "Convite aceite." : "Convite recusado." });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { message = this.Of(ex) });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { message = this.Of(ex) });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { message = this.Of(ex) });
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { message = this.Of(ex) });
            }
        }

        /// <summary>
        /// Quem organiza retira um convite ou um participante enquanto a sessão está aberta (agendada ou a decorrer).
        /// As partidas já registadas não mudam. 403 a quem não organiza; 409 numa sessão terminada ou cancelada, ou ao
        /// retirar o único convidado de uma sessão a decorrer (encerra-se).
        /// </summary>
        [HttpDelete("{sessionId:guid}/players/{userId:guid}")]
        [ProducesResponseType(204)]
        [ProducesResponseType(403)]
        [ProducesResponseType(404)]
        [ProducesResponseType(409)]
        public Task<IActionResult> RemovePlayer(Guid sessionId, Guid userId) =>
            Change(actor => _sessionService.RemovePlayerAsync(sessionId, actor, userId));

        /// <summary>
        /// Um participante sai da sessão aberta. Quem organiza não sai (encerra ou cancela). Se for o último convidado de
        /// uma sessão a decorrer, a sessão termina nesse momento. As partidas já registadas não mudam.
        /// </summary>
        [HttpPost("{sessionId:guid}/leave")]
        [ProducesResponseType(204)]
        [ProducesResponseType(403)]
        [ProducesResponseType(409)]
        public Task<IActionResult> Leave(Guid sessionId) =>
            Change(actor => _sessionService.LeaveAsync(sessionId, actor));

        private async Task<IActionResult> Change(Func<Guid, Task> action)
        {
            Guid authUserId;
            try { authUserId = GetAuthUserId(); }
            catch (UnauthorizedAccessException ex) { return Unauthorized(new { message = this.Of(ex) }); }
            try
            {
                await action(authUserId);
                return NoContent();
            }
            catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// O organizador termina já a sessão a decorrer. Repetir devolve 200 sem mudar a hora guardada.
        /// 403 a quem não organiza; 409 numa sessão agendada (cancela-se) ou cancelada.
        /// </summary>
        [HttpPost("{id:guid}/close")]
        [ProducesResponseType(200)]
        [ProducesResponseType(403)]
        [ProducesResponseType(404)]
        [ProducesResponseType(409)]
        public async Task<IActionResult> Close(Guid id)
        {
            Guid authUserId;
            try { authUserId = GetAuthUserId(); }
            catch (UnauthorizedAccessException ex) { return Unauthorized(new { message = this.Of(ex) }); }
            try
            {
                await _sessionService.CloseSessionAsync(id, authUserId);
                return Ok(new { message = "Sessão terminada." });
            }
            catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = this.Of(ex) }); }
        }

        public sealed record CloseTimeRequest(DateTime ClosesAt);

        /// <summary>
        /// O organizador escolhe outra hora de fim para a sessão a decorrer (até 48 h após o início real).
        /// </summary>
        [HttpPut("{id:guid}/close-time")]
        public async Task<IActionResult> SetCloseTime(Guid id, [FromBody] CloseTimeRequest request)
        {
            Guid authUserId;
            try { authUserId = GetAuthUserId(); }
            catch (UnauthorizedAccessException ex) { return Unauthorized(new { message = this.Of(ex) }); }
            try
            {
                return Ok(await _sessionService.SetCloseTimeAsync(id, authUserId, request.ClosesAt));
            }
            catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = this.Of(ex) }); }
        }

        public sealed record PlannedGameRequest(Guid? GameId);

        /// <summary>Organizer define, altera ou remove (gameId null) o jogo previsto; partidas, prazo e horas não mudam.</summary>
        [HttpPut("{id:guid}/planned-game")]
        public async Task<IActionResult> SetPlannedGame(Guid id, [FromBody] PlannedGameRequest request)
        {
            Guid authUserId;
            try { authUserId = GetAuthUserId(); }
            catch (UnauthorizedAccessException ex) { return Unauthorized(new { message = this.Of(ex) }); }
            try
            {
                return Ok(await _sessionService.SetPlannedGameAsync(id, authUserId, request.GameId));
            }
            catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// O organizador cancela uma sessão agendada, que fica no histórico como «Cancelada». 403 a quem não organiza;
        /// 409 numa sessão a decorrer (termina-se) ou já terminada.
        /// </summary>
        [HttpPost("{id:guid}/cancel")]
        [Authorize]
        public async Task<IActionResult> Cancel(Guid id)
        {
            Guid authUserId;
            try { authUserId = GetAuthUserId(); }
            catch (UnauthorizedAccessException ex) { return Unauthorized(new { message = this.Of(ex) }); }
            try
            {
                await _sessionService.CancelSessionAsync(id, authUserId);
                return NoContent();
            }
            catch (UnauthorizedAccessException ex) { return StatusCode(StatusCodes.Status403Forbidden, new { message = this.Of(ex) }); }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = this.Of(ex) }); }
        }

    }
}