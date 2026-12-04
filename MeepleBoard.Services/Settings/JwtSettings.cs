namespace MeepleBoard.Services.Settings
{
    public class JwtSettings
    {
        public string Key { get; set; } = string.Empty;
        public string Issuer { get; set; } = string.Empty;
        public string Audience { get; set; } = string.Empty;
        /// <summary>Access token lifetime. Short: the app renews it with the refresh token (7 days, rotated on each use).</summary>
        public int ExpiryMinutes { get; set; } = 30;
    }
}