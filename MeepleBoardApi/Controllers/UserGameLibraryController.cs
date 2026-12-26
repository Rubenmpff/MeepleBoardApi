using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MeepleBoardApi.Controllers
{
    [Route("MeepleBoard/users")]
    [ApiController]
    [Authorize]
    public class UserGameLibraryController : ControllerBase
    {
        private readonly IUserGameLibraryService _libraryService;

        public UserGameLibraryController(IUserGameLibraryService libraryService)
        {
            _libraryService = libraryService;
        }

        [HttpGet("{userId:guid}/games")]
        public async Task<ActionResult<IEnumerable<UserGameLibraryDto>>> GetUserLibrary(Guid userId, CancellationToken cancellationToken)
        {
            if (userId == Guid.Empty)
                return BadRequest(new { Message = "O ID do usuário não pode ser vazio." });

            try
            {
                var requesterId = User.GetUserId();
                var library = await _libraryService.GetUserLibraryAsync(requesterId, userId, cancellationToken);

                if (library == null || !library.Any())
                    return NoContent();

                return Ok(library);
            }
            catch (UnauthorizedAccessException ex)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { Message = this.Of(ex) });
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { Message = this.Of(ex) });
            }
        }

        /// <summary>
        /// Accepted friends who have this game («Tenho») and whose library the current user may see.
        /// </summary>
        [HttpGet("~/MeepleBoard/game/{gameId:guid}/friend-owners")]
        public async Task<ActionResult<GameFriendOwnersDto>> GetFriendOwners(Guid gameId, CancellationToken cancellationToken)
        {
            try
            {
                return Ok(await _libraryService.GetFriendOwnersAsync(User.GetUserId(), gameId, cancellationToken));
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { Message = this.Of(ex) });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { Message = this.Of(ex) });
            }
        }

        [HttpGet("{userId:guid}/played-games")]
        public async Task<ActionResult<IEnumerable<PlayedGameDto>>> GetPlayedGames(Guid userId, CancellationToken cancellationToken)
        {
            if (userId == Guid.Empty)
                return BadRequest(new { Message = "O ID do usuário não pode ser vazio." });

            try
            {
                var played = await _libraryService.GetPlayedGamesAsync(User.GetUserId(), userId, cancellationToken);

                if (played == null || !played.Any())
                    return NoContent();

                return Ok(played);
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { Message = this.Of(ex) });
            }
        }

        [HttpPost("{userId:guid}/games")]
        public async Task<ActionResult> AddGameToLibrary(Guid userId, [FromBody] UserGameLibraryDto gameDto, CancellationToken cancellationToken)
        {
            if (gameDto == null)
                return BadRequest(new { Message = "Os dados do jogo são obrigatórios." });

            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            if (userId != User.GetUserId())
                return Forbid();

            try
            {
                await _libraryService.AddGameToLibraryAsync(userId, gameDto.GameId, gameDto.GameName, gameDto.Status, gameDto.PricePaid, cancellationToken);
                return CreatedAtAction(nameof(GetUserLibrary), new { userId }, new { Message = "Jogo adicionado à biblioteca." });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { Message = this.Of(ex) });
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new { Message = this.Of(ex) });
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { Message = this.Of(ex) });
            }
        }

        [HttpPatch("{userId:guid}/games/{gameId:guid}")]
        public async Task<ActionResult> UpdateGameInLibrary(
            Guid userId, Guid gameId, [FromBody] UpdateUserGameLibraryDto dto, CancellationToken cancellationToken)
        {
            if (dto == null)
                return BadRequest(new { Message = "Os dados são obrigatórios." });

            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            if (userId != User.GetUserId())
                return Forbid();

            try
            {
                await _libraryService.UpdateGameInLibraryAsync(userId, gameId, dto.Status, dto.PricePaid, cancellationToken);
                return NoContent();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { Message = this.Of(ex) });
            }
            catch (InvalidOperationException ex)
            {
                return NotFound(new { Message = this.Of(ex) });
            }
        }

        [HttpDelete("{userId:guid}/games/{gameId:guid}")]
        public async Task<ActionResult> RemoveGameFromLibrary(Guid userId, Guid gameId, CancellationToken cancellationToken)
        {
            if (userId == Guid.Empty || gameId == Guid.Empty)
                return BadRequest(new { Message = "Os IDs do usuário e do jogo não podem ser vazios." });

            if (userId != User.GetUserId())
                return Forbid();

            try
            {
                await _libraryService.RemoveGameFromLibraryAsync(userId, gameId, cancellationToken);
                return NoContent();
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(new { Message = this.Of(ex) });
            }
        }
    }
}