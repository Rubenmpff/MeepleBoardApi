namespace MeepleBoard.Services.DTOs
{
    /// <summary>Terminar sessão neste dispositivo: o refresh token e o token de push dele, ambos opcionais.</summary>
    public class LogoutRequestDto
    {
        public string? RefreshToken { get; set; }
        public string? ExpoPushToken { get; set; }
    }
}
