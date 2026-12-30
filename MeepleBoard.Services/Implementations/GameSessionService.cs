using AutoMapper;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Enums;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Interfaces;

namespace MeepleBoard.Services.Implementations
{
    public class GameSessionService : IGameSessionService
    {
        private readonly IGameSessionRepository _sessionRepository;
        private readonly IGameSessionPlayerRepository _sessionPlayerRepository;
        private readonly IUserRepository _userRepository;
        private readonly IMapper _mapper;
        private readonly IFriendshipRepository _friendships;
        private readonly IGameRepository _games;
        private readonly ICommunityRepository _community;
        private readonly INotificationService? _notifications;

        // Neutral on purpose: never says who blocked whom (docs/proposta-bloqueio-comunidade.md).
        public const string CannotInvite = "Não é possível convidar esta pessoa.";
        public const string CannotAccept = "Não é possível aceitar este convite.";

        public GameSessionService(
            IGameSessionRepository sessionRepository,
            IGameSessionPlayerRepository sessionPlayerRepository,
            IUserRepository userRepository,
            IMapper mapper, IFriendshipRepository friendships, IGameRepository games, ICommunityRepository community,
            INotificationService? notifications = null)
        {
            _notifications = notifications;
            _community = community;
            _games = games;
            _sessionRepository = sessionRepository;
            _sessionPlayerRepository = sessionPlayerRepository;
            _userRepository = userRepository;
            _mapper = mapper;
            _friendships = friendships;
        }

        /* ── Leitura ─────────────────────────────────────────────────────────── */

        public async Task<IEnumerable<GameSessionDto>> GetAllAsync(Guid userId, bool includeRelations = false)
        {
            return await GetMineAsync(userId);
        }

        public async Task<IEnumerable<GameSessionDto>> GetMineAsync(Guid userId)
        {
            if (userId == Guid.Empty)
                throw new ArgumentException("Utilizador inválido.");

            // Cancelled sessions stay in the history (SESS-CANCEL); the app shows them under «Terminadas».
            IEnumerable<GameSession> mine = await _sessionRepository.GetMineAsync(userId);

            // A pending invitation that a block made impossible to accept leaves the list; the session is unchanged.
            var blocked = (await _community.BlockedEitherWayAsync(userId)).ToHashSet();
            if (blocked.Count > 0) mine = mine.Where(s => InviteAvailable(s, userId, blocked)).ToList();

            var list = mine.ToList();
            var dtos = _mapper.Map<List<GameSessionDto>>(list);
            // S-LIST02: the real count, zero included, of the matches the reader played in each session (as the detail).
            var counts = await _sessionRepository.CountPlayedMatchesAsync(list.Select(x => x.Id).ToList(), userId);
            foreach (var dto in dtos) dto.MatchCount = counts.GetValueOrDefault(dto.Id);
            return dtos;
        }

        public async Task<GameSessionDto?> GetByIdAsync(Guid id, Guid userId, bool includeRelations = true)
        {
            if (id == Guid.Empty)
                throw new ArgumentException("ID da sessão inválido.");

            var session = await _sessionRepository.GetByIdWithDetailsAsync(id);
            if (session == null) return null;
            if (session.OrganizerId != userId && !session.Players.Any(p => p.UserId == userId)) throw new UnauthorizedAccessException("Não pertences a esta sessão.");
            var dto = _mapper.Map<GameSessionDto>(session);
            dto.InviteAvailable = InviteAvailable(session, userId, (await _community.BlockedEitherWayAsync(userId)).ToHashSet());
            dto.Matches = session.Matches.Where(m => m.MatchPlayers.Any(p => p.UserId == userId)).Select(m => _mapper.Map<MeepleBoard.Services.DTOs.MatchDto>(m)).ToList();
            dto.MatchCount = dto.Matches.Count;
            return dto;
        }

        /* ── Criação ─────────────────────────────────────────────────────────── */

        public async Task<GameSessionDto> CreateAsync(CreateGameSessionDto dto, Guid organizerId)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));
            if (organizerId == Guid.Empty) throw new ArgumentException("Organizer inválido.");

            // Name and place are seen by everyone invited.
            Calculators.ContentFilter.Require(dto.Name, dto.Location);

            var invitees = (dto.PlayerIds ?? new List<Guid>())
                .Where(id => id != Guid.Empty && id != organizerId).Distinct().ToList();
            if (invitees.Count == 0)
                throw new ArgumentException("Seleciona pelo menos um amigo para criar a sessão");
            // Validate the complete invitation list before tracking any new session or player.
            foreach (var invitee in invitees)
                if (!await _friendships.ExistsAcceptedAsync(organizerId, invitee)
                    || await _userRepository.GetByIdAsync(invitee) == null)
                    throw new ArgumentException("Só podes convidar amigos disponíveis para criar a sessão.");
            // No block between any two of the people invited together (nor with whoever organises).
            if (await _community.AnyBlockAmongAsync(invitees.Append(organizerId)))
                throw new ArgumentException(CannotInvite);

            var organizer = await _userRepository.GetByIdAsync(organizerId);
            if (organizer == null) throw new KeyNotFoundException("Organizer não encontrado.");
            var plannedGameId = await KnownGameAsync(dto.PlannedGameId);

            var scheduledUtc = dto.ScheduledStartDate?.ToUniversalTime() ?? DateTime.UtcNow;
            var deadlineUtc = dto.ResponseDeadline?.ToUniversalTime();

            var session = new GameSession(
                dto.Name,
                organizerId,
                dto.Location,
                scheduledUtc,
                deadlineUtc
            );
            session.SetPlannedGame(plannedGameId);

            await _sessionRepository.AddAsync(session);

            // Organizer → Accepted automaticamente
            var organizerLink = new GameSessionPlayer(session.Id, organizerId, isOrganizer: true);
            await _sessionPlayerRepository.AddAsync(organizerLink);

            // Accepted friendship is required; the session invitation itself starts Pending.
            foreach (var playerId in invitees)
                await _sessionPlayerRepository.AddAsync(new GameSessionPlayer(session.Id, playerId, isOrganizer: false));

            await _sessionRepository.SaveChangesAsync();
            await NotifyInvitedAsync(session, organizer.UserName ?? "", invitees);

            var created = await _sessionRepository.GetByIdWithDetailsAsync(session.Id);
            return _mapper.Map<GameSessionDto>(created!);
        }

        /* ── Convites ────────────────────────────────────────────────────────── */

        public async Task InvitePlayerAsync(Guid sessionId, Guid organizerId, Guid targetUserId)
        {
            if (sessionId == Guid.Empty) throw new ArgumentException("Sessão inválida.");
            if (organizerId == Guid.Empty) throw new ArgumentException("Organizer inválido.");
            if (targetUserId == Guid.Empty) throw new ArgumentException("Utilizador inválido.");

            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId);
            if (session == null) throw new KeyNotFoundException("Sessão não encontrada.");

            if (session.IsCancelled)
                throw new InvalidOperationException("Sessão cancelada não aceita novos convites.");

            if (session.OrganizerId != organizerId)
                throw new InvalidOperationException("Apenas o organizer pode convidar jogadores.");

            var user = await _userRepository.GetByIdAsync(targetUserId);
            if (user == null) throw new KeyNotFoundException("Utilizador não encontrado.");

            var existing = await _sessionPlayerRepository.GetBySessionAndUserAsync(sessionId, targetUserId);
            // Someone who left or was removed may be invited again while the session is open; anyone else only once.
            if (existing != null && (existing.IsCurrent || existing.Status == GameSessionInviteStatus.Declined))
                throw new InvalidOperationException("Este utilizador já foi convidado ou já pertence à sessão.");
            if (existing != null && session.Status is "Closed")
                throw new InvalidOperationException("Esta sessão já terminou.");

            if (!await _friendships.ExistsAcceptedAsync(organizerId, targetUserId))
                throw new ArgumentException("Só podes convidar amigos com amizade aceite.");

            // Refused with a block between the person and whoever organises, any accepted participant or anyone invited.
            var present = session.Players.Where(p => p.Status != GameSessionInviteStatus.Declined && p.LeftAt == null).Select(p => p.UserId).Append(session.OrganizerId);
            if (await _community.AnyBlockWithAsync(targetUserId, present))
                throw new ArgumentException(CannotInvite);

            if (existing != null) existing.Reinvite();
            else await _sessionPlayerRepository.AddAsync(new GameSessionPlayer(sessionId, targetUserId, isOrganizer: false));

            await _sessionRepository.SaveChangesAsync();
            var organizer = await _userRepository.GetByIdAsync(organizerId);
            await NotifyInvitedAsync(session, organizer?.UserName ?? "", new[] { targetUserId });
        }

        /// <summary>NOT01: each person invited is told (if they want invitations); a failed push never undoes the invitation.</summary>
        private async Task NotifyInvitedAsync(GameSession session, string organizerName, IEnumerable<Guid> invitees)
        {
            if (_notifications == null) return;
            try
            {
                var tokens = new List<string>();
                foreach (var id in invitees)
                    if ((await _userRepository.GetByIdAsync(id))?.PushTokenFor(NotificationKind.Invitations) is string token) tokens.Add(token);
                if (tokens.Count == 0) return;
                var who = string.IsNullOrWhiteSpace(organizerName) || User.IsDeletedMarker(organizerName) ? "Alguém" : organizerName;
                await _notifications.SendToManyAsync(tokens, "📅 Convite para uma sessão", $"{who} convidou-te para \"{session.Name}\".",
                    new { type = "session_invite", sessionId = session.Id.ToString() });
            }
            catch { /* the invitation stands */ }
        }

        public async Task RespondInviteAsync(Guid sessionId, Guid userId, bool accept)
        {
            if (sessionId == Guid.Empty) throw new ArgumentException("Sessão inválida.");
            if (userId == Guid.Empty) throw new ArgumentException("Utilizador inválido.");

            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId);
            if (session == null) throw new KeyNotFoundException("Sessão não encontrada.");

            if (session.IsCancelled)
                throw new InvalidOperationException("Esta sessão foi cancelada.");

            var link = await _sessionPlayerRepository.GetBySessionAndUserAsync(sessionId, userId);
            if (link == null) throw new KeyNotFoundException("Convite não encontrado.");

            if (link.IsOrganizer)
                throw new InvalidOperationException("Organizer não precisa de responder a convite.");
            if (link.Status is GameSessionInviteStatus.Left or GameSessionInviteStatus.Removed)
                throw new InvalidOperationException("Já não fazes parte desta sessão.");

            if (accept)
            {
                // Declining is always possible; accepting is refused while a block exists with whoever organises or an accepted participant.
                var accepted = session.Players.Where(p => p.Status == GameSessionInviteStatus.Accepted && p.UserId != userId).Select(p => p.UserId).Append(session.OrganizerId);
                if (await _community.AnyBlockWithAsync(userId, accepted))
                    throw new InvalidOperationException(CannotAccept);
                link.Accept();
            }
            else link.Decline();

            await _sessionRepository.SaveChangesAsync();
        }

        /// <summary>False only for the reader's own pending invitation blocked by whoever organises or an accepted participant.</summary>
        static bool InviteAvailable(GameSession session, Guid userId, IReadOnlySet<Guid> blocked)
        {
            var mine = session.Players.FirstOrDefault(p => p.UserId == userId);
            if (mine == null || mine.IsOrganizer || mine.Status != GameSessionInviteStatus.Pending || blocked.Count == 0) return true;
            return !blocked.Contains(session.OrganizerId)
                && !session.Players.Any(p => p.UserId != userId && p.Status == GameSessionInviteStatus.Accepted && blocked.Contains(p.UserId));
        }

        /* ── Remover / Sair ──────────────────────────────────────────────────── */

        public async Task RemovePlayerAsync(Guid sessionId, Guid organizerId, Guid userId)
        {
            if (sessionId == Guid.Empty || userId == Guid.Empty) throw new ArgumentException("Sessão ou utilizador inválido.");
            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId)
                ?? throw new KeyNotFoundException("Sessão não encontrada.");
            if (session.OrganizerId != organizerId)
                throw new UnauthorizedAccessException("Só quem organiza pode remover pessoas da sessão.");
            RequireOpen(session);
            var link = session.Players.FirstOrDefault(p => p.UserId == userId)
                ?? throw new KeyNotFoundException("Esta pessoa não está na sessão.");
            // A running session keeps at least one guest: without them, it is ended instead.
            if (session.Status == "Active" && link.Status == GameSessionInviteStatus.Accepted && session.AcceptedGuestCount == 1)
                throw new InvalidOperationException("É o único convidado que aceitou. Para terminar a sessão, encerra-a.");
            link.RemoveByOrganizer();
            await _sessionRepository.SaveChangesAsync();
            await NotifyAsync(new[] { userId }, "📅 Sessão atualizada", $"Já não estás na sessão \"{session.Name}\".", session.Id);
        }

        public async Task LeaveAsync(Guid sessionId, Guid userId)
        {
            if (sessionId == Guid.Empty || userId == Guid.Empty) throw new ArgumentException("Sessão ou utilizador inválido.");
            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId)
                ?? throw new KeyNotFoundException("Sessão não encontrada.");
            var link = session.Players.FirstOrDefault(p => p.UserId == userId)
                ?? throw new UnauthorizedAccessException("Não pertences a esta sessão.");
            if (link.IsOrganizer || session.OrganizerId == userId)
                throw new InvalidOperationException("Quem organiza não sai da sessão: encerra-a ou cancela-a.");
            RequireOpen(session);
            // The last guest of a running session leaving ends it at this moment; its matches stay as they are.
            var ends = session.Status == "Active" && link.Status == GameSessionInviteStatus.Accepted && session.AcceptedGuestCount == 1;
            if (ends) session.CloseSession();
            link.Leave();
            await _sessionRepository.SaveChangesAsync();
            if (_notifications == null) return;
            try
            {
                var who = (await _userRepository.GetByIdAsync(userId))?.UserName;
                who = string.IsNullOrWhiteSpace(who) || User.IsDeletedMarker(who) ? "Alguém" : who;
                await NotifyAsync(new[] { session.OrganizerId }, "📅 Sessão atualizada",
                    ends ? $"{who} saiu de \"{session.Name}\" e a sessão terminou." : $"{who} saiu de \"{session.Name}\".", session.Id);
            }
            catch { /* the change stands */ }
        }

        /// <summary>Open: not ended and not cancelled (waiting for its start, or running).</summary>
        private static void RequireOpen(GameSession session)
        {
            if (session.IsCancelled) throw new InvalidOperationException("Esta sessão foi cancelada.");
            if (session.Status == "Closed") throw new InvalidOperationException("Esta sessão já terminou.");
        }

        /// <summary>Best effort, for people who want session notifications; a failed push never undoes the change.</summary>
        private async Task NotifyAsync(IEnumerable<Guid> people, string title, string body, Guid sessionId)
        {
            if (_notifications == null) return;
            try
            {
                var tokens = new List<string>();
                foreach (var id in people)
                    if ((await _userRepository.GetByIdAsync(id))?.PushTokenFor(NotificationKind.Invitations) is string token) tokens.Add(token);
                if (tokens.Count > 0)
                    await _notifications.SendToManyAsync(tokens, title, body, new { type = "session_update", sessionId = sessionId.ToString() });
            }
            catch { /* the change stands */ }
        }

        /* ── Encerrar / Cancelar ─────────────────────────────────────────────── */

        public async Task CloseSessionAsync(Guid sessionId, Guid organizerId)
        {
            if (sessionId == Guid.Empty) throw new ArgumentException("Sessão inválida.");
            if (organizerId == Guid.Empty) throw new ArgumentException("Organizer inválido.");

            // With players: whether it is running depends on who accepted.
            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId);
            if (session == null) throw new KeyNotFoundException("Sessão não encontrada.");

            if (session.OrganizerId != organizerId)
                throw new UnauthorizedAccessException("Apenas o organizador pode terminar a sessão.");

            // Already ended (by hand or automatically): repeating keeps the stored time.
            if (session.EndDate != null && !session.IsCancelled) return;

            session.CloseSession();
            // Lost the race to the automatic close (or a cancellation): what was stored first stays.
            if (!await _sessionRepository.SaveCloseAsync(session) && session.IsCancelled)
                throw new InvalidOperationException("Sessão já foi cancelada.");
        }

        public async Task<GameSessionDto> SetCloseTimeAsync(Guid sessionId, Guid organizerId, DateTime closesAtUtc)
        {
            if (sessionId == Guid.Empty) throw new ArgumentException("Sessão inválida.");
            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId)
                ?? throw new KeyNotFoundException("Sessão não encontrada.");
            if (session.OrganizerId != organizerId)
                throw new UnauthorizedAccessException("Apenas o organizador pode alterar o fim da sessão.");

            session.SetClosesAt(closesAtUtc, DateTime.UtcNow);
            await _sessionRepository.SaveChangesAsync();
            return (await GetByIdAsync(sessionId, organizerId))!;
        }

        public async Task<GameSessionDto> SetPlannedGameAsync(Guid sessionId, Guid organizerId, Guid? gameId)
        {
            if (sessionId == Guid.Empty) throw new ArgumentException("Sessão inválida.");
            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId)
                ?? throw new KeyNotFoundException("Sessão não encontrada.");
            if (session.OrganizerId != organizerId)
                throw new UnauthorizedAccessException("Apenas o organizador pode alterar o jogo previsto.");

            session.SetPlannedGame(await KnownGameAsync(gameId));
            await _sessionRepository.SaveChangesAsync();
            return (await GetByIdAsync(sessionId, organizerId))!;
        }

        // Null or empty: no planned game. Otherwise it must exist in the catalogue.
        private async Task<Guid?> KnownGameAsync(Guid? gameId)
        {
            if (gameId is null || gameId == Guid.Empty) return null;
            return await _games.GetByIdAsync(gameId.Value) != null ? gameId : throw new ArgumentException("Jogo previsto não encontrado.");
        }

        /// <summary>
        /// Cancelamento manual pelo organizer.
        /// Só possível enquanto Upcoming. Fica no histórico como «Cancelada» (SESS-CANCEL).
        /// </summary>
        public async Task CancelSessionAsync(Guid sessionId, Guid organizerId)
        {
            if (sessionId == Guid.Empty) throw new ArgumentException("Sessão inválida.");
            if (organizerId == Guid.Empty) throw new ArgumentException("Organizer inválido.");

            // With players: a session with an accepted guest past its start is running and is not cancelled.
            var session = await _sessionRepository.GetByIdWithPlayersForUpdateAsync(sessionId);
            if (session == null) throw new KeyNotFoundException("Sessão não encontrada.");

            if (session.OrganizerId != organizerId)
                throw new UnauthorizedAccessException("Apenas o organizador pode cancelar a sessão.");

            if (session.Status == "Active")
                throw new InvalidOperationException("Não podes cancelar uma sessão que já está a decorrer. Usa encerrar.");

            if (session.Status == "Closed")
                throw new InvalidOperationException("Sessão já foi encerrada.");

            session.CancelSession();
            await _sessionRepository.SaveChangesAsync();
        }
    }
}