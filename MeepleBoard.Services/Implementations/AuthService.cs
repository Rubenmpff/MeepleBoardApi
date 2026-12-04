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
            LoginAttemptGuard? loginGuard = null)
        {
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
                return AuthenticationFailed(Calculators.ContentFilter.Message);

            var existingUser = await _userManager.FindByEmailAsync(registerDto.Email);
            if (existingUser != null)
                return AuthenticationFailed("Email is already registered.");

            var user = new User(registerDto.UserName, registerDto.Email, "Local");

            try
            {
                var result = await _userManager.CreateAsync(user, registerDto.Password);
                if (!result.Succeeded)
                    return AuthenticationFailed(result.Errors.Select(e => e.Description).ToArray());

                var roleResult = await _userManager.AddToRoleAsync(user, UserRole.User.ToString());
                if (!roleResult.Succeeded)
                {
                    await _userManager.DeleteAsync(user); // Elimina o utilizador se não for possível adicionar o papel
                    return AuthenticationFailed("Failed to assign role to user.");
                }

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
                return AuthenticationFailed("Email and password are required.");

            // Checked before the account is looked up, so an unknown address answers exactly like a known one.
            if (!_loginGuard.IsAllowed(loginDto.Email, clientAddress))
                return new AuthenticationResultDto { IsSuccess = false, Message = TooManyAttemptsMessage, Code = TooManyAttemptsCode };

            var user = await _userManager.FindByEmailAsync(loginDto.Email);
            if (user == null || !await _userManager.CheckPasswordAsync(user, loginDto.Password))
            {
                _loginGuard.RecordFailure(loginDto.Email, clientAddress);
                return AuthenticationFailed("Invalid credentials.");
            }

            _loginGuard.RecordSuccess(loginDto.Email, clientAddress);

            if (!user.EmailConfirmed)
                return AuthenticationFailed("Please confirm your email before logging in.");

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
                return AuthenticationFailed("Invalid token or email.");

            var user = await _userManager.FindByEmailAsync(email);
            if (user == null)
                return AuthenticationFailed("User not found.");

            if (user.EmailConfirmed)
                return AuthenticationSuccess("Email already confirmed. You can now log in.");

            var decodedToken = HttpUtility.UrlDecode(token).Replace(" ", "+");
            var result = await _userManager.ConfirmEmailAsync(user, decodedToken);

            return result.Succeeded
                ? AuthenticationSuccess("Email confirmed successfully. You can now log in.")
                : AuthenticationFailed("Invalid or expired token.");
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
                    return AuthenticationFailed("This password reset link is no longer valid. Please request a new one.");
                }

                var errorMessages = result.Errors.Select(e => e.Description).ToArray();
                return AuthenticationFailed(errorMessages);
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