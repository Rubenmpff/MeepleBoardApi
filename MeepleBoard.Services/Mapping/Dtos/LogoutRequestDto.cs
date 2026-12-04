namespace MeepleBoard.Services.DTOs
{
    /// <summary>Terminar sessão neste dispositivo: o refresh token e o token de push dele, ambos opcionais.</summary>
    public class LogoutRequestDto
    {
        public string? RefreshToken { get; set; }
        public string? ExpoPushToken { get; set; }
    }

    /// <summary>Terminar sessão feito sem Internet, enviado mais tarde: só o hash do refresh token, nunca o token.</summary>
    public class OfflineLogoutDto
    {
        public string? RefreshTokenHash { get; set; }
        public string? ExpoPushToken { get; set; }
    }
}
