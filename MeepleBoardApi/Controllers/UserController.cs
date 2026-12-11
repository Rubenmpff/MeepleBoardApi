using MeepleBoard.Services.Mapping.Dtos;
﻿using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MeepleBoardApi.Controllers
{
    // Every route needs a signed-in account; managing other accounts (list, read, create, edit, delete) is for administrators.
    [Route("MeepleBoard/users")]
    [ApiController]
    [Authorize]
    public class UserController : ControllerBase
    {
        private readonly IUserService _userService;

        public UserController(IUserService userService)
        {
            _userService = userService ?? throw new ArgumentNullException(nameof(userService));
        }

        [Authorize(Roles = "Admin")]
        [HttpGet]
        public async Task<ActionResult<IEnumerable<UserDto>>> GetAll(CancellationToken cancellationToken)
        {
            var users = await _userService.GetAllAsync(cancellationToken);
            if (users == null || !users.Any()) return NoContent();
            return Ok(users);
        }

        [Authorize(Roles = "Admin")]
        [HttpGet("{id:guid}")]
        public async Task<ActionResult<UserDto>> GetById(Guid id, CancellationToken cancellationToken)
        {
            if (id == Guid.Empty) return BadRequest("O ID do usuário não pode ser vazio.");
            var user = await _userService.GetByIdAsync(id, cancellationToken);
            if (user == null) return NotFound("Usuário não encontrado.");
            return Ok(user);
        }

        [Authorize]
        [HttpGet("me")]
        public async Task<ActionResult<UserDto>> GetMe(CancellationToken cancellationToken)
        {
            var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
                return Unauthorized("Claim com o ID não encontrada no token.");

            var user = await _userService.GetByIdAsync(userId, cancellationToken);
            return user is null ? NotFound() : Ok(user);
        }

        public sealed record CampaignTransferRequest(Guid CampaignId, Guid NewManagerId);
        public sealed record DeleteOwnAccountRequest(string? Password, List<CampaignTransferRequest>? CampaignTransfers);

        /// <summary>What deleting one's own account would affect: sessions organized and campaigns created with other members.</summary>
        [Authorize]
        [HttpGet("me/deletion-summary")]
        public async Task<ActionResult> GetDeletionSummary(CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
            var summary = await _userService.GetDeletionSummaryAsync(userId, cancellationToken);
            return summary is null ? NotFound() : Ok(summary);
        }

        /// <summary>
        /// Deletes the signed-in account, confirmed with its password (docs/proposta-eliminacao-conta.md in the app).
        /// 204 deleted; 400 wrong password or invalid new manager; 429 locked after repeated failures (Identity lockout).
        /// </summary>
        [Authorize]
        [HttpDelete("me")]
        public async Task<ActionResult> DeleteOwnAccount([FromBody] DeleteOwnAccountRequest request, [FromServices] IAccountDeletionService deletion, CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
            var transfers = request?.CampaignTransfers ?? [];
            if (transfers.GroupBy(t => t.CampaignId).Any(g => g.Count() > 1)) return BadRequest(new { message = "Escolhe um só gestor por campanha." });
            try
            {
                return await deletion.DeleteOwnAsync(userId, request?.Password, transfers.ToDictionary(t => t.CampaignId, t => t.NewManagerId), cancellationToken) switch
                {
                    OwnAccountDeletionOutcome.Deleted => NoContent(),
                    OwnAccountDeletionOutcome.WrongPassword => BadRequest(new { message = "Palavra-passe incorreta." }),
                    OwnAccountDeletionOutcome.LockedOut => StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Demasiadas tentativas. Tenta novamente daqui a alguns minutos." }),
                    _ => NotFound(),
                };
            }
            catch (ArgumentException ex) { return BadRequest(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// Regista ou atualiza o Expo Push Token do utilizador autenticado.
        /// Chamado automaticamente quando a app abre.
        /// </summary>
        [Authorize]
        [HttpPost("push-token")]
        public async Task<ActionResult> UpdatePushToken(
            [FromBody] UpdatePushTokenDto dto,
            CancellationToken cancellationToken)
        {
            if (dto == null || string.IsNullOrWhiteSpace(dto.ExpoPushToken))
                return BadRequest("O token de push é obrigatório.");

            var userId = User.GetUserId();
            try
            {
                await _userService.UpdatePushTokenAsync(userId, dto.ExpoPushToken, cancellationToken);
                return NoContent();
            }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        [Authorize(Roles = "Admin")]
        [HttpPost]
        public async Task<ActionResult> Create([FromBody] UserDto userDto, CancellationToken cancellationToken)
        {
            if (userDto == null) return BadRequest("Os dados do usuário são obrigatórios.");
            if (!ModelState.IsValid) return BadRequest(ModelState);
            await _userService.AddAsync(userDto, cancellationToken);
            return CreatedAtAction(nameof(GetById), new { id = userDto.Id }, userDto);
        }

        [Authorize(Roles = "Admin")]
        [HttpPut("{id:guid}")]
        public async Task<ActionResult> Update(Guid id, [FromBody] UserDto userDto, CancellationToken cancellationToken)
        {
            if (userDto == null) return BadRequest("Os dados do usuário são obrigatórios.");
            if (id != userDto.Id) return BadRequest("O ID do usuário na URL não corresponde ao ID do corpo.");
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var existingUser = await _userService.GetByIdAsync(id, cancellationToken);
            if (existingUser == null) return NotFound("Usuário não encontrado.");
            await _userService.UpdateAsync(userDto, cancellationToken);
            return NoContent();
        }

        [Authorize(Roles = "Admin")]
        [HttpDelete("{id:guid}")]
        public async Task<ActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            if (id == Guid.Empty) return BadRequest("O ID do usuário não pode ser vazio.");
            // Anonymises the account (see UserService.DeleteAsync); an account already deleted is not found.
            try { await _userService.DeleteAsync(id, cancellationToken: cancellationToken); }
            catch (KeyNotFoundException) { return NotFound("Usuário não encontrado."); }
            return NoContent();
        }

        /// <summary>
        /// Atualiza quem pode ver a coleção de jogos do utilizador autenticado.
        /// </summary>
        [Authorize]
        [HttpPatch("me/library-privacy")]
        public async Task<ActionResult> UpdateLibraryPrivacy(
            [FromBody] UpdateLibraryPrivacyDto dto,
            CancellationToken cancellationToken)
        {
            if (dto == null) return BadRequest(new { message = "Os dados são obrigatórios." });

            var userId = User.GetUserId();
            try
            {
                await _userService.UpdateLibraryPrivacyAsync(userId, dto.LibraryPrivacy, cancellationToken);
                return NoContent();
            }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        /// <summary>
        /// Turns the authenticated user's contribution to community duration statistics on or off.
        /// Only for the caller's own account; a match counts only when every participant has it on.
        /// </summary>
        [Authorize]
        [HttpPatch("me/duration-sharing")]
        public async Task<ActionResult> UpdateDurationSharing([FromBody] UpdateDurationSharingDto dto, CancellationToken cancellationToken)
        {
            if (dto == null) return BadRequest(new { message = "Os dados são obrigatórios." });
            try
            {
                await _userService.UpdateDurationSharingAsync(User.GetUserId(), dto.Enabled, cancellationToken);
                return NoContent();
            }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        /// <summary>NOT01: which kinds of push notification the caller receives (invitations, friend requests, match activity).</summary>
        [Authorize]
        [HttpPatch("me/notifications")]
        public async Task<ActionResult> UpdateNotificationPreferences([FromBody] UpdateNotificationPreferencesDto dto, CancellationToken cancellationToken)
        {
            if (dto == null) return BadRequest(new { message = "Os dados são obrigatórios." });
            try
            {
                await _userService.UpdateNotificationPreferencesAsync(User.GetUserId(), dto, cancellationToken);
                return NoContent();
            }
            catch (KeyNotFoundException ex) { return NotFound(new { message = this.Of(ex) }); }
        }

        /// <summary>PERF01: the caller changes their user name (same rules as registration; 409 when taken).</summary>
        [Authorize]
        [HttpPatch("me/profile")]
        public async Task<ActionResult> UpdateProfile([FromBody] UpdateProfileDto dto, [FromServices] IAuthService auth)
        {
            if (dto == null) return BadRequest(new { message = "Os dados são obrigatórios." });
            return AccountResult(await auth.ChangeUserNameAsync(User.GetUserId(), dto.UserName ?? ""));
        }

        /// <summary>PERF01: the caller changes their password (current one required); every session ends.</summary>
        [Authorize]
        [HttpPost("me/password")]
        public async Task<ActionResult> ChangePassword([FromBody] ChangePasswordDto dto, [FromServices] IAuthService auth)
        {
            if (dto == null) return BadRequest(new { message = "Os dados são obrigatórios." });
            return AccountResult(await auth.ChangePasswordAsync(User.GetUserId(), dto.CurrentPassword ?? "", dto.NewPassword ?? ""));
        }

        private ActionResult AccountResult(AuthenticationResultDto result) => result.IsSuccess ? NoContent()
            : result.Code == "username_taken" ? Conflict(new { code = result.Code, message = result.Message })
            : result.Code == "too_many_attempts" ? StatusCode(429, new { code = result.Code, message = result.Message })
            : BadRequest(new { code = result.Code, message = result.Message ?? result.Errors?.FirstOrDefault(), errors = result.Errors });
    }

    public class UpdateProfileDto { public string? UserName { get; set; } }
    public class ChangePasswordDto { public string? CurrentPassword { get; set; } public string? NewPassword { get; set; } }

    public class UpdatePushTokenDto
    {
        public string ExpoPushToken { get; set; } = string.Empty;
    }
}