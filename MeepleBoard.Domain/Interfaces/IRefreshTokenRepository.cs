using MeepleBoard.Domain.Entities;

namespace MeepleBoard.Domain.Interfaces
{
    public interface IRefreshTokenRepository
    {
        Task<RefreshToken?> GetByTokenAsync(string token);

        Task AddAsync(RefreshToken token);

        /// <summary>Revokes the token if it is still valid; false when it was already revoked (or does not exist).</summary>
        Task<bool> InvalidateTokenAsync(string token);

        Task InvalidateAllTokensForUserAsync(Guid userId);
    }
}