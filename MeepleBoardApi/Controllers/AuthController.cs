using MeepleBoard.Domain.Entities;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Implementations;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace MeepleBoardApi.Controllers
{
    [ApiController]
    [Route("MeepleBoard/auth")]
    public class AuthController : ControllerBase
    {
        private readonly IAuthService _authService;
        private readonly ITokenService _tokenService;
        private readonly UserManager<User> _userManager;
        private readonly IEmailService _emailService;
        private readonly ILogger<AuthController> _logger;

        public AuthController(
            IAuthService authService,
            ITokenService tokenService,
            UserManager<User> userManager,
            IEmailService emailService,
            ILogger<AuthController> logger)
        {
            _authService =
                authService
                ?? throw new ArgumentNullException(nameof(authService));

            _tokenService =
                tokenService
                ?? throw new ArgumentNullException(nameof(tokenService));

            _userManager =
                userManager
                ?? throw new ArgumentNullException(nameof(userManager));

            _emailService =
                emailService
                ?? throw new ArgumentNullException(nameof(emailService));

            _logger =
                logger
                ?? throw new ArgumentNullException(nameof(logger));
        }

        // ======================================================
        // REGISTER
        // ======================================================

        [HttpPost("register")]
        public async Task<IActionResult> Register(
            [FromBody] RegisterDto registerDto)
        {
            if (registerDto == null)
            {
                return BadRequest(
                    "Os dados de registro não podem ser nulos.");
            }

            var result =
                await _authService.RegisterAsync(
                    registerDto,
                    registerDto.IsMobile);

            if (!result.IsSuccess)
            {
                return BadRequest(result);
            }

            return Ok(new
            {
                Message = result.Message
            });
        }

        // ======================================================
        // LOGIN
        // ======================================================

        [HttpPost("login")]
        public async Task<IActionResult> Login(
            [FromBody] LoginDto loginDto)
        {
            if (loginDto == null)
            {
                return BadRequest(new
                {
                    success = false,
                    message =
                        "Os dados de login são obrigatórios."
                });
            }

            var deviceInfo =
                Request.Headers["User-Agent"]
                    .ToString();

            if (string.IsNullOrWhiteSpace(deviceInfo))
            {
                deviceInfo = "Unknown Device";
            }

            var result =
                await _authService.LoginAsync(
                    loginDto,
                    deviceInfo,
                    HttpContext.Connection.RemoteIpAddress?.ToString());

            if (!result.IsSuccess && result.Code == AuthService.TooManyAttemptsCode)
            {
                return StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    new
                    {
                        success = false,
                        code = result.Code,
                        message = result.Message
                    });
            }

            if (!result.IsSuccess && result.Code == "account_suspended")
            {
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    new
                    {
                        success = false,
                        code = result.Code,
                        message = result.Message,
                        suspendedUntil = result.SuspendedUntil
                    });
            }

            if (!result.IsSuccess)
            {
                _logger.LogWarning(
                    "Falha no login: {Message}",
                    result.Message);

                return BadRequest(new
                {
                    success = false,
                    // ERR01: stable code (missing_credentials, invalid_credentials, email_not_confirmed).
                    code = result.Code,

                    message =
                        result.Message
                        ?? "Login falhou.",

                    errors =
                        result.Errors
                });
            }

            if (string.IsNullOrWhiteSpace(result.Token))
            {
                _logger.LogError(
                    "Login falhou porque o Access Token não foi gerado.");

                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new
                    {
                        success = false,
                        message =
                            "Erro ao gerar token de autenticação."
                    });
            }

            if (string.IsNullOrWhiteSpace(result.RefreshToken))
            {
                _logger.LogError(
                    "Login falhou porque o Refresh Token não foi gerado.");

                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new
                    {
                        success = false,
                        message =
                            "Erro ao gerar token de atualização."
                    });
            }

            _logger.LogInformation(
                "Login bem-sucedido para o utilizador {Email}.",
                loginDto.Email);

            Response.Cookies.Append(
                "refreshToken",
                result.RefreshToken,
                CreateRefreshTokenCookieOptions());

            return Ok(new
            {
                success = true,
                token = result.Token,
                refreshToken = result.RefreshToken,
                user = result.User
            });
        }

        // ======================================================
        // CONFIRM EMAIL
        // ======================================================

        [HttpGet("confirm-email")]
        public async Task<IActionResult> ConfirmEmail(
            [FromQuery] string token,
            [FromQuery] string email)
        {
            if (string.IsNullOrWhiteSpace(token)
                || string.IsNullOrWhiteSpace(email))
            {
                return BadRequest(
                    "Token e email são obrigatórios.");
            }

            var result =
                await _authService.ConfirmEmailAsync(
                    token,
                    email);

            if (!result.IsSuccess)
            {
                return BadRequest(result);
            }

            return Ok(new
            {
                Message = result.Message
            });
        }

        // ======================================================
        // FORGOT PASSWORD
        // ======================================================

        [HttpPost("forgot-password")]
        public async Task<IActionResult> ForgotPassword(
            [FromBody] ForgotPasswordDto forgotPasswordDto)
        {
            if (forgotPasswordDto == null)
            {
                return BadRequest(
                    "Os dados são obrigatórios.");
            }

            var result =
                await _authService.ForgotPasswordAsync(
                    forgotPasswordDto);

            return EmailRequestResult(result);
        }

        // ======================================================
        // RESET PASSWORD
        // ======================================================

        [HttpPost("reset-password")]
        public async Task<IActionResult> ResetPassword(
            [FromBody] ResetPasswordDto resetPasswordDto)
        {
            if (resetPasswordDto == null)
            {
                return BadRequest(
                    "Os dados são obrigatórios.");
            }

            var result =
                await _authService.ResetPasswordAsync(
                    resetPasswordDto);

            if (!result.IsSuccess)
            {
                return BadRequest(result);
            }

            return Ok(new
            {
                Message = result.Message
            });
        }

        // ======================================================
        // RESEND EMAIL CONFIRMATION
        // ======================================================

        [HttpPost("resend-confirmation")]
        public async Task<IActionResult> ResendEmailConfirmation(
            [FromBody] ResendConfirmationDto dto)
        {
            if (dto == null
                || string.IsNullOrWhiteSpace(dto.Email))
            {
                return BadRequest(
                    "O e-mail é obrigatório.");
            }

            var result =
                await _authService
                    .ResendConfirmationEmailAsync(
                        dto.Email,
                        dto.IsMobile);

            return EmailRequestResult(result);
        }

        // Recovery and resend: the same status and body whether or not the address has an account.
        private IActionResult EmailRequestResult(AuthenticationResultDto result)
        {
            if (result.Code == AuthService.TooManyRequestsCode)
            {
                return StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    new { result.Message, result.Code });
            }

            if (!result.IsSuccess)
            {
                return BadRequest(result);
            }

            return Ok(new
            {
                result.Message,
                result.Code
            });
        }

        // ======================================================
        // REFRESH TOKEN
        // ======================================================

        [HttpPost("refresh-token")]
        public async Task<IActionResult> RefreshToken(
            [FromBody] RefreshTokenRequestDto? request)
        {
            var refreshToken =
                request?.RefreshToken;

            // ==================================================
            // WEB FALLBACK
            // ==================================================
            //
            // Se não vier no body, tentamos usar o cookie.
            // Isto deixa o backend preparado para um futuro
            // frontend web.

            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                Request.Cookies.TryGetValue(
                    "refreshToken",
                    out refreshToken);
            }

            if (string.IsNullOrWhiteSpace(refreshToken))
            {
                return BadRequest(new
                {
                    success = false,
                    message =
                        "Nenhum Refresh Token foi fornecido."
                });
            }

            var result =
                await _tokenService.RefreshTokenAsync(
                    refreshToken);

            if (!result.IsSuccess
                || string.IsNullOrWhiteSpace(result.Token)
                || string.IsNullOrWhiteSpace(result.RefreshToken))
            {
                return Unauthorized(new
                {
                    success = false,

                    message =
                        "Refresh Token inválido ou expirado.",

                    errors =
                        result.Errors
                });
            }

            // Atualiza o cookie para clientes web.
            Response.Cookies.Append(
                "refreshToken",
                result.RefreshToken,
                CreateRefreshTokenCookieOptions());

            // Mobile recebe os novos tokens no body.
            return Ok(new
            {
                success = true,
                token = result.Token,
                refreshToken = result.RefreshToken
            });
        }

        // ======================================================
        // REVOKE TOKEN
        // ======================================================

        [Authorize]
        [HttpPost("revoke-token")]
        public async Task<IActionResult> RevokeToken(
            [FromBody] RefreshTokenRequestDto revokeRequest)
        {
            if (revokeRequest == null
                || string.IsNullOrWhiteSpace(
                    revokeRequest.RefreshToken))
            {
                return BadRequest(
                    "O Refresh Token é obrigatório.");
            }

            var revoked =
                await _tokenService.RevokeTokenAsync(
                    revokeRequest.RefreshToken);

            if (!revoked)
            {
                return NotFound(
                    "O Refresh Token não foi encontrado ou já foi revogado.");
            }

            return Ok(new
            {
                Message =
                    "Refresh Token revogado com sucesso."
            });
        }

        // ======================================================
        // LOGOUT
        // ======================================================

        [Authorize]
        [HttpPost("logout")]
        public async Task<IActionResult> Logout(
            [FromBody] LogoutRequestDto? request,
            [FromServices] IUserService userService,
            CancellationToken cancellationToken)
        {
            // Terminar sessão neste dispositivo: revoga o refresh token dele (só se for desta conta)
            // e retira o token de push se ainda for o deste dispositivo. Responde igual em qualquer caso.
            if (Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId))
            {
                if (!string.IsNullOrWhiteSpace(request?.RefreshToken))
                    await _tokenService.RevokeTokenForUserAsync(request.RefreshToken, userId);

                await userService.ClearPushTokenAsync(userId, request?.ExpoPushToken, cancellationToken);
            }

            Response.Cookies.Delete(
                "refreshToken");

            return Ok(new
            {
                Message =
                    "Logout realizado com sucesso."
            });
        }

        // ======================================================
        // LOGOUT FEITO SEM INTERNET
        // ======================================================
        //
        // A app terminou a sessão sem rede e guardou só o hash do
        // refresh token. Sem sessão: o hash não serve para renovar.
        // Responde sempre 204, exista ou não o token.

        [AllowAnonymous]
        [HttpPost("offline-logout")]
        public async Task<IActionResult> OfflineLogout(
            [FromBody] OfflineLogoutDto? request,
            [FromServices] IUserService userService,
            CancellationToken cancellationToken)
        {
            var owner = await _tokenService.RevokeByHashAsync(request?.RefreshTokenHash ?? "");
            if (owner is { } userId)
                await userService.ClearPushTokenAsync(userId, request?.ExpoPushToken, cancellationToken);

            return NoContent();
        }

        // ======================================================
        // LOGOUT ALL DEVICES
        // ======================================================

        [Authorize]
        [HttpPost("logout-all")]
        public async Task<IActionResult> LogoutAll(
            [FromServices] IUserService userService,
            CancellationToken cancellationToken)
        {
            var userIdString =
                User.FindFirst(
                    ClaimTypes.NameIdentifier)
                    ?.Value;

            if (string.IsNullOrWhiteSpace(userIdString)
                || !Guid.TryParse(
                    userIdString,
                    out var userId))
            {
                return Unauthorized(
                    "Usuário não autenticado.");
            }

            // Todos os tokens anteriores deixam de funcionar e o token de push sai (só desta conta).
            await userService.EndAllSessionsAsync(userId, cancellationToken);

            var result =
                await _tokenService
                    .RevokeAllTokensForUserAsync(
                        userId);

            if (!result)
            {
                return BadRequest(new
                {
                    Message =
                        "Não foi possível revogar as sessões do utilizador."
                });
            }

            Response.Cookies.Delete(
                "refreshToken");

            return Ok(new
            {
                Message =
                    "Todos os Refresh Tokens foram revogados."
            });
        }

        // ======================================================
        // ADMIN TEST
        // ======================================================

        [Authorize(Roles = "Admin")]
        [HttpGet("admin")]
        public IActionResult IsAdmin()
        {
            return Ok(new
            {
                Message =
                    "Usuário é administrador"
            });
        }

        // ======================================================
        // COOKIE OPTIONS
        // ======================================================

        private static CookieOptions
            CreateRefreshTokenCookieOptions()
        {
            return new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,

                Expires =
                    DateTimeOffset.UtcNow.AddDays(7),

                Path = "/"
            };
        }
    }
}