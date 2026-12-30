using MeepleBoard.Services.DTOs;

namespace MeepleBoard.Services.Interfaces
{
    public interface IGameSessionService
    {
        Task<IEnumerable<GameSessionDto>> GetAllAsync(Guid userId, bool includeRelations = false);
        Task<GameSessionDto?> GetByIdAsync(Guid id, Guid userId, bool includeRelations = true);
        Task<IEnumerable<GameSessionDto>> GetMineAsync(Guid userId);
        Task<GameSessionDto> CreateAsync(CreateGameSessionDto dto, Guid organizerId);

        /// <summary>Organizer convida um jogador (entra Pending).</summary>
        Task InvitePlayerAsync(Guid sessionId, Guid organizerId, Guid targetUserId);

        /// <summary>Convidado aceita ou recusa o convite.</summary>
        Task RespondInviteAsync(Guid sessionId, Guid userId, bool accept);
        /// <summary>Whoever organises removes an invitation or a participant while the session is open.</summary>
        Task RemovePlayerAsync(Guid sessionId, Guid organizerId, Guid userId);
        /// <summary>A participant leaves an open session; the last guest leaving a running session ends it.</summary>
        Task LeaveAsync(Guid sessionId, Guid userId);

        /// <summary>Encerra a sessão com sucesso (Closed). Só organizer.</summary>
        Task CloseSessionAsync(Guid sessionId, Guid organizerId);

        /// <summary>Organizer escolhe outra hora de fim (até 48 h após o início real).</summary>
        Task<GameSessionDto> SetCloseTimeAsync(Guid sessionId, Guid organizerId, DateTime closesAtUtc);

        /// <summary>Organizer define, altera ou remove o jogo previsto enquanto a sessão está aberta.</summary>
        Task<GameSessionDto> SetPlannedGameAsync(Guid sessionId, Guid organizerId, Guid? gameId);

        /// <summary>
        /// Cancela a sessão manualmente (Cancelled). Só organizer.
        /// Só possível enquanto Upcoming.
        /// A sessão é apagada da BD após cancelamento.
        /// </summary>
        Task CancelSessionAsync(Guid sessionId, Guid organizerId);
    }
}