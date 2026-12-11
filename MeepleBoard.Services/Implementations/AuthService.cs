// Serviço responsável pela autenticação de utilizadores (registo, login, recuperação de palavra-passe, etc)
using AutoMapper;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Enums;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using System.Web;

namespace MeepleBoard.Services.Implementations
{
    public class AuthService : IAuthService
    {
        private readonly UserManager<User> _userManager;
        private readonly IEmailService _emailService;
        private readonly ITokenService _tokenService;
        private readonly ILogger<AuthService> _logger;
        private readonly IEmailResendLogRepository _emailResendLogRepository;
        private readonly IMapper _mapper;
        private readonly EmailRequestThrottle _throttle;
        private readonly ILegalService? _legal;
        private readonly LoginAttemptGuard _loginGuard;


        // Limites para envio de emails de confirmação/redefinição
        private const int DailyLimit = 3;

        private static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
        private const string ConfirmationReason = "confirmation";
        private const string ResetReason = "reset";

        // Password recovery and confirmation resends answer the same way whether or not the address has an account
        // (or a confirmed one): the same code and text, or the same «too many requests». Real failures still fail.
        public const string EmailRequestAcceptedCode = "email_request_accepted";
        public const string TooManyRequestsCode = "too_many_requests";
        private const string EmailRequestAcceptedMessage = "If this address can receive the email, it is on its way.";
        private const string TooManyRequestsMessage = "Too many requests for this address. Please try again later.";

        // Too many failed sign-ins for this address (see LoginAttemptGuard); the same for addresses without an account.
        public const string TooManyAttemptsCode = "too_many_attempts";
        private const string TooManyAttemptsMessage = "Demasiadas tentativas de entrada. Aguarda alguns minutos e tenta novamente.";

        public AuthService(
            UserManager<User> userManager,
            IEmailService emailService,
            ITokenService tokenService,
            ILogger<AuthService> logger,
            IEmailResendLogRepository emailResendLogRepository,
            IMapper mapper,
            EmailRequestThrottle throttle,
            LoginAttemptGuard? loginGuard = null,
            ILegalService? legal = null)
        {
            _legal = legal;
            _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
            _emailService = emailService ?? throw new ArgumentNullException(nameof(emailService));
            _tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _emailResendLogRepository = emailResendLogRepository;
            _mapper = mapper ?? throw new ArgumentNullException(nameof(mapper));
            _throttle = throttle ?? throw new ArgumentNullException(nameof(throttle));
            _loginGuard = loginGuard ?? new LoginAttemptGuard();
        }

        // Registo de novo utilizador
        public async Task<AuthenticationResultDto> RegisterAsync(RegisterDto registerDto, bool isMobile)
        {
            if (registerDto == null)
                return AuthenticationFailed("Registration data cannot be null.");

            // The name is seen by others (search, matches, publications).
            if (!Calculators.ContentFilter.IsAllowed(registerDto.UserName))
                return Failed("content_filter", Calculators.ContentFilter.Message);

            var existingUser = await _userManager.FindByEmailAsync(registerDto.Email);
            if (existingUser != null)
                return Failed("email_taken", "Email is already registered.");

            // C12/D8: accepted versions must be the current ones, checked before the account exists.
            var accepted = registerDto.AcceptedLegalDocumentIds?.Distinct().ToList() ?? new List<Guid>();
            if (accepted.Count > 0 && _legal != null)
            {
                var current = (await _legal.GetCurrentAsync()).Where(d => d.RequiresAcceptance).Select(d => d.Id).ToHashSet();
                if (accepted.Any(id => !current.Contains(id)))
                    return new AuthenticationResultDto { IsSuccess = false, Code = "legal_stale", Message = LegalService.StaleVersion, Errors = Array.Empty<string>() };
            }

            var user = new User(registerDto.UserName, registerDto.Email, "Local");

            try
            {
                var result = await _userManager.CreateAsync(user, registerDto.Password);
                if (!result.Succeeded)
                    return Failed(IdentityCode(result.Errors), result.Errors.Select(e => e.Description).ToArray());

                var roleResult = await _userManager.AddToRoleAsync(user, UserRole.User.ToString());
                if (!roleResult.Succeeded)
                {
                    await _userManager.DeleteAsync(user); // Elimina o utilizador se não for possível adicionar o papel
                    return AuthenticationFailed("Failed to assign role to user.");
                }

                if (accepted.Count > 0 && _legal != null)
                    await _legal.AcceptAsync(user.Id, accepted, "registration");

                var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
                var email = user.Email ?? throw new InvalidOperationException("User email cannot be null.");
                var userName = user.UserName ?? "User";

                var confirmationLink = GenerateConfirmationLink(email, token, isMobile);
                await _emailService.SendConfirmationEmailAsync(email, userName, confirmationLink);

                return AuthenticationSuccess("Registration successful. Please confirm your email before logging in.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error registering a user.");
                return AuthenticationFailed("An error occurred during registration. Please try again later.");
            }
        }

        // Login do utilizador
        public async Task<AuthenticationResultDto> LoginAsync(LoginDto loginDto, string deviceInfo, string? clientAddress = null)
        {
            if (string.IsNullOrWhiteSpace(loginDto.Email) || string.IsNullOrWhiteSpace(loginDto.Password))
                return Failed("missing_credentials", "Email and password are required.");

            // Checked before the account is looked up, so an unknown address answers exactly like a known one.
            if (!_loginGuard.IsAllowed(loginDto.Email, clientAddress))
                return new AuthenticationResultDto { IsSuccess = false, Message = TooManyAttemptsMessage, Code = TooManyAttemptsCode };

            var user = await _userManager.FindByEmailAsync(loginDto.Email);
            if (user == null || !await _userManager.CheckPasswordAsync(user, loginDto.Password))
            {
                _loginGuard.RecordFailure(loginDto.Email, clientAddress);
                return Failed("invalid_credentials", "Invalid credentials.");
            }

            _loginGuard.RecordSuccess(loginDto.Email, clientAddress);

            if (!user.EmailConfirmed)
                return Failed("email_not_confirmed", "Please confirm your email before logging in.");

            // Administrative suspension (not Identity's lockout): the person learns it and until when, never by whom.
            if (user.IsSuspended(DateTime.UtcNow))
            {
                _logger.LogInformation("Sign-in refused for suspended user {UserId}.", user.Id);
                return new AuthenticationResultDto
                {
                    IsSuccess = false,
                    Code = "account_suspended",
                    SuspendedUntil = user.SuspendedUntil,
                    Message = user.SuspendedUntil is { } until
                        ? $"A tua conta está suspensa até {until:yyyy-MM-dd HH:mm} (UTC)."
                        : "A tua conta está suspensa até revisão.",
                    Errors = Array.Empty<string>()
                };
            }

            _logger.LogInformation("User {UserId} logging in.", user.Id);

            var tokenResult = await _tokenService.GenerateTokensAsync(user, deviceInfo); 
            var userDto = _mapper.Map<UserDto>(user);

            return AuthenticationSuccess("Login successful.", tokenResult.Token, tokenResult.RefreshToken, userDto);
        }

        // Confirmação de email do utilizador
        public async Task<AuthenticationResultDto> ConfirmEmailAsync(string token, string email)
        {
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(token))
                return Failed("invalid_token", "Invalid token or email.");

            var user = await _userManager.FindByEmailAsync(email);
            if (user == null)
                return Failed("invalid_token", "User not found.");

            if (user.EmailConfirmed)
                return AuthenticationSuccess("Email already confirmed. You can now log in.");

            var decodedToken = HttpUtility.UrlDecode(token).Replace(" ", "+");
            var result = await _userManager.ConfirmEmailAsync(user, decodedToken);

            return result.Succeeded
                ? AuthenticationSuccess("Email confirmed successfully. You can now log in.")
                : Failed("invalid_token", "Invalid or expired token.");
        }

        // Pedido de redefinição de palavra-passe
        public async Task<AuthenticationResultDto> ForgotPasswordAsync(ForgotPasswordDto forgotPasswordDto)
        {
            if (string.IsNullOrWhiteSpace(forgotPasswordDto.Email))
                return AuthenticationFailed("Email is required.");

            if (!_throttle.TryAcquire(ResetReason, forgotPasswordDto.Email))
                return TooManyRequests();

            // No account, or one not confirmed yet: nothing is sent, and the answer is the same as when it is.
            var user = await _userManager.FindByEmailAsync(forgotPasswordDto.Email);
            if (user == null || !user.EmailConfirmed)
                return EmailRequestAccepted();

            var userId = user.Id;

            if (await AccountLimitReachedAsync(userId, ResetReason))
                return TooManyRequests();

            var token = await _userManager.GeneratePasswordResetTokenAsync(user);
            var email = user.Email ?? throw new InvalidOperationException("User email cannot be null.");
            var userName = user.UserName ?? "User";

            var resetLink = GenerateResetPasswordLink(email, token, forgotPasswordDto.IsMobile);
            await _emailService.SendPasswordResetEmailAsync(email, userName, resetLink);

            await _emailResendLogRepository.AddAsync(new EmailResendLog
            {
                UserId = userId,
                Reason = ResetReason,
                SentAt = DateTime.UtcNow
            });

            return EmailRequestAccepted();
        }

        // Redefinir palavra-passe através de token
        public async Task<AuthenticationResultDto> ResetPasswordAsync(ResetPasswordDto resetPasswordDto)
        {
            if (string.IsNullOrWhiteSpace(resetPasswordDto.Email) ||
                string.IsNullOrWhiteSpace(resetPasswordDto.Token) ||
                string.IsNullOrWhiteSpace(resetPasswordDto.Password))
            {
                return AuthenticationFailed("All fields are required.");
            }

            var user = await _userManager.FindByEmailAsync(resetPasswordDto.Email);
            if (user == null)
                return AuthenticationFailed("User not found.");

            var decodedToken = HttpUtility.UrlDecode(resetPasswordDto.Token).Replace(" ", "+");

            var result = await _userManager.ResetPasswordAsync(user, decodedToken, resetPasswordDto.Password);

            if (!result.Succeeded)
            {
                var tokenError = result.Errors.FirstOrDefault(e => e.Code == "InvalidToken");
                if (tokenError != null)
                {
                    return Failed("invalid_token", "This password reset link is no longer valid. Please request a new one.");
                }

                var errorMessages = result.Errors.Select(e => e.Description).ToArray();
                return Failed(IdentityCode(result.Errors), errorMessages);
            }

            await _tokenService.RevokeTokenAsync(decodedToken);

            return AuthenticationSuccess("Password reset successfully.");
        }

        // Reenvio de email de confirmação
        public async Task<AuthenticationResultDto> ResendConfirmationEmailAsync(string email, bool isMobile)
        {
            if (string.IsNullOrWhiteSpace(email))
                return AuthenticationFailed("Email is required.");

            if (!_throttle.TryAcquire(ConfirmationReason, email))
                return TooManyRequests();

            // No account, or one already confirmed: nothing is sent, and the answer is the same as when it is.
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null || user.EmailConfirmed)
                return EmailRequestAccepted();

            var userId = user.Id;

            if (await AccountLimitReachedAsync(userId, ConfirmationReason))
                return TooManyRequests();

            var token = await _userManager.GenerateEmailConfirmationTokenAsync(user);
            var link = GenerateConfirmationLink(user.Email!, token, isMobile);
            await _emailService.SendConfirmationEmailAsync(user.Email!, user.UserName ?? "User", link);

            await _emailResendLogRepository.AddAsync(new EmailResendLog
            {
                UserId = userId,
                Reason = ConfirmationReason,
                SentAt = DateTime.UtcNow
            });

            return EmailRequestAccepted();
        }

        // Login externo (ex: Google, Facebook)
        public async Task<AuthenticationResultDto> ExternalLoginAsync(ExternalLoginDto externalLoginDto)
        {
            var user = await _userManager.FindByEmailAsync(externalLoginDto.Email);
            if (user == null)
            {
                user = new User(externalLoginDto.Name, externalLoginDto.Email, externalLoginDto.Provider);
                var createResult = await _userManager.CreateAsync(user);
                if (!createResult.Succeeded)
                    return AuthenticationFailed(createResult.Errors.Select(e => e.Description).ToArray());
            }

            string deviceInfo = externalLoginDto.Provider; // Usa o nome do provedor como identificador do dispositivo

            var tokenResult = await _tokenService.GenerateTokensAsync(user, deviceInfo);
            return AuthenticationSuccess("External login successful.", tokenResult.Token, tokenResult.RefreshToken);
        }

        #region Private Methods

        // Geração de link para confirmação de email
        private static string GenerateConfirmationLink(string email, string token, bool isMobile)
        {
            string baseUrl = isMobile
                ? "meepleboard://confirm-email"
                : "https://meepleboard.com/auth/confirmemail";

            return $"{baseUrl}?email={Uri.EscapeDataString(email)}&token={Uri.EscapeDataString(token)}";
        }

        // Geração de link para redefinição de palavra-passe
        private static string GenerateResetPasswordLink(string email, string token, bool isMobile)
        {
            string baseUrl = isMobile
                ? "meepleboard://reset-password"
                : "https://meepleboard.com/auth/reset-password";

            return $"{baseUrl}?email={Uri.EscapeDataString(email)}&token={Uri.EscapeDataString(token)}";
        }

        // The per-account limits kept in EmailResendLogs (they survive restarts, unlike the per-address throttle).
        private async Task<bool> AccountLimitReachedAsync(Guid userId, string reason)
        {
            if (await _emailResendLogRepository.CountResendsTodayAsync(userId, reason) >= DailyLimit)
                return true;
            var lastSent = await _emailResendLogRepository.GetLastResendTimeAsync(userId, reason);
            return lastSent.HasValue && DateTime.UtcNow - lastSent.Value < ResendCooldown;
        }

        private static AuthenticationResultDto EmailRequestAccepted() =>
            new() { IsSuccess = true, Message = EmailRequestAcceptedMessage, Code = EmailRequestAcceptedCode };

        /// <summary>PERF01: the current password is required; the new one follows the same rules as registration.
        /// Every session ends (other devices, and this one signs in again with the new password).</summary>
        public async Task<AuthenticationResultDto> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword)
        {
            if (string.IsNullOrEmpty(currentPassword) || string.IsNullOrEmpty(newPassword)) return AuthenticationFailed("Indica a palavra-passe atual e a nova.");
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null || user.DeletedAt.HasValue) return AuthenticationFailed("Utilizador não encontrado.");
            // Wrong current passwords count like failed sign-ins of this account (the same guard and limits).
            var key = user.Email ?? user.Id.ToString();
            if (!_loginGuard.IsAllowed(key, "change-password"))
                return new AuthenticationResultDto { IsSuccess = false, Message = TooManyAttemptsMessage, Code = TooManyAttemptsCode };
            var result = await _userManager.ChangePasswordAsync(user, currentPassword, newPassword);
            if (!result.Succeeded)
            {
                if (result.Errors.Any(e => e.Code == "PasswordMismatch"))
                {
                    _loginGuard.RecordFailure(key, "change-password");
                    return new AuthenticationResultDto { IsSuccess = false, Code = "current_password", Message = "A palavra-passe atual não está correta.", Errors = Array.Empty<string>() };
                }
                return AuthenticationFailed(result.Errors.Select(e => e.Description).ToArray());
            }
            _loginGuard.RecordSuccess(key, "change-password");
            user.EndAllSessions(DateTime.UtcNow);
            await _userManager.UpdateAsync(user);
            await _tokenService.RevokeAllTokensForUserAsync(user.Id);
            return AuthenticationSuccess("Palavra-passe alterada.");
        }

        /// <summary>PERF01: the same rules as registration (characters, unique, content filter); never a technical marker.</summary>
        public async Task<AuthenticationResultDto> ChangeUserNameAsync(Guid userId, string userName)
        {
            var name = userName?.Trim() ?? "";
            if (name.Length < 3 || name.Length > 30) return AuthenticationFailed("O nome de utilizador tem de ter entre 3 e 30 caracteres.");
            if (!Calculators.ContentFilter.IsAllowed(name) || User.IsDeletedMarker(name)) return AuthenticationFailed(Calculators.ContentFilter.Message);
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null || user.DeletedAt.HasValue) return AuthenticationFailed("Utilizador não encontrado.");
            if (string.Equals(user.UserName, name, StringComparison.Ordinal)) return AuthenticationSuccess("Sem alterações.");
            var result = await _userManager.SetUserNameAsync(user, name);
            if (!result.Succeeded)
                return result.Errors.Any(e => e.Code == "DuplicateUserName")
                    ? new AuthenticationResultDto { IsSuccess = false, Code = "username_taken", Message = "Esse nome de utilizador já está a ser usado.", Errors = Array.Empty<string>() }
                    : AuthenticationFailed(result.Errors.Select(e => e.Description).ToArray());
            return AuthenticationSuccess("Nome de utilizador alterado.");
        }

        /// <summary>ERR01: every refusal carries a stable code; clients decide by it, never by the wording.</summary>
        private static AuthenticationResultDto Failed(string code, params string[] errors)
        {
            var result = AuthenticationFailed(errors);
            result.Code = code;
            return result;
        }

        /// <summary>ERR01: Identity's error codes as the API's stable codes (registration).</summary>
        public static string IdentityCode(IEnumerable<IdentityError> errors)
        {
            var codes = errors.Select(e => e.Code).ToList();
            if (codes.Contains("DuplicateEmail")) return "email_taken";
            if (codes.Contains("DuplicateUserName")) return "username_taken";
            if (codes.Contains("InvalidUserName")) return "invalid_username";
            if (codes.Contains("InvalidEmail")) return "invalid_email";
            if (codes.Any(c => c.StartsWith("Password"))) return "password_rules";
            return "registration_failed";
        }

        private static AuthenticationResultDto TooManyRequests() =>
            new() { IsSuccess = false, Message = TooManyRequestsMessage, Code = TooManyRequestsCode };

        // Construção de objeto de sucesso na autenticação
        private static AuthenticationResultDto AuthenticationSuccess(string message, string? token = null, string? refreshToken = null, UserDto? user = null) =>
            new() { IsSuccess = true, Message = message, Token = token, RefreshToken = refreshToken, User = user };

        // Construção de objeto de falha na autenticação
        private static AuthenticationResultDto AuthenticationFailed(params string[] errors) =>
            new() { IsSuccess = false, Errors = errors };

        #endregion Private Methods
    }
}