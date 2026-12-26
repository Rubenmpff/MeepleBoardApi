using MeepleBoard.CrossCutting.Security;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace MeepleBoardApi.Controllers
{
    /// <summary>C12/D8: legal documents by version; acceptance recorded on the server, by the person, per version.</summary>
    [ApiController]
    [Route("MeepleBoard/legal")]
    public class LegalController : ControllerBase
    {
        private readonly ILegalService _legal;
        public LegalController(ILegalService legal) => _legal = legal;

        /// <summary>The current version of each document (also before signing in, for registration).</summary>
        [AllowAnonymous]
        [HttpGet("current")]
        public async Task<IActionResult> Current(CancellationToken ct) => Ok(await _legal.GetCurrentAsync(ct));

        /// <summary>What the caller accepted and whether a current version must be accepted now.</summary>
        [Authorize]
        [HttpGet("me")]
        public async Task<IActionResult> Mine(CancellationToken ct) => Ok(await _legal.GetStatusAsync(User.GetUserId(), ct));

        /// <summary>The caller accepts exact current versions (409 when a version is no longer current).</summary>
        [Authorize]
        [HttpPost("me/accept")]
        public async Task<IActionResult> Accept([FromBody] AcceptLegalDto dto, [FromServices] IMemoryCache? cache, CancellationToken ct)
        {
            try
            {
                await _legal.AcceptAsync(User.GetUserId(), dto?.DocumentIds ?? new List<Guid>(), "prompt", ct);
                cache?.Remove(MeepleBoardApi.LegalAcceptanceGate.CacheKey(User.GetUserId())); // the gate opens at once
                return NoContent();
            }
            catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
            catch (InvalidOperationException ex) { return Conflict(new { code = "legal_stale", message = ex.Message }); }
        }

        /// <summary>Administrators: every published version.</summary>
        [Authorize(Roles = "Admin")]
        [HttpGet("admin")]
        public async Task<IActionResult> All(CancellationToken ct) => Ok(await _legal.GetAllAsync(ct));

        /// <summary>Administrators publish a new version; one that requires acceptance asks everyone again at their next entry.</summary>
        [Authorize(Roles = "Admin")]
        [HttpPost("admin")]
        public async Task<IActionResult> Publish([FromBody] PublishLegalDocumentDto dto, CancellationToken ct)
        {
            try { return Ok(await _legal.PublishAsync(User.GetUserId(), dto, ct)); }
            catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
            catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
        }
    }
}
