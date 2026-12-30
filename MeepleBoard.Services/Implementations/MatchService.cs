using AutoMapper;
using Hangfire;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Enums;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Job;
using MeepleBoard.Services.Mapping.Dtos;

namespace MeepleBoard.Services.Implementations
{
    public class MatchService : IMatchService
    {
        private readonly IBackgroundJobClient? _backgroundJobs;
        private readonly GameImageRefreshRequests _imageRequests;
        private readonly IMatchRepository _matchRepository;
        private readonly IMatchPlayerRepository _matchPlayerRepository;
        private readonly IGameSessionRepository _gameSessionRepository;
        private readonly IGameSessionPlayerRepository _gameSessionPlayerRepository;
        private readonly IUserRepository _userRepository;
        private readonly IGameRepository _gameRepository;
        private readonly ICampaignRepository _campaignRepository;
        private readonly IBGGService _bggService;
        private readonly IGameService _gameService;
        private readonly INotificationService _notificationService;
        private readonly IMapper _mapper;
        private readonly IFriendshipRepository _friendships;
        private readonly ICommunityRepository _community;

        public MatchService(
            IMatchRepository matchRepository,
            IMatchPlayerRepository matchPlayerRepository,
            IGameSessionRepository gameSessionRepository,
            IGameSessionPlayerRepository gameSessionPlayerRepository,
            IUserRepository userRepository,
            IGameRepository gameRepository,
            ICampaignRepository campaignRepository,
            IBGGService bggService,
            IGameService gameService,
            INotificationService notificationService,
            IMapper mapper,
            IFriendshipRepository friendships,
            ICommunityRepository community,
            IBackgroundJobClient? backgroundJobs = null,
            GameImageRefreshRequests? imageRequests = null)
        {
            _backgroundJobs = backgroundJobs;
            _imageRequests = imageRequests ?? new GameImageRefreshRequests();
            _friendships = friendships;
            _community = community;
            _matchRepository = matchRepository;
            _matchPlayerRepository = matchPlayerRepository;
            _gameSessionRepository = gameSessionRepository;
            _gameSessionPlayerRepository = gameSessionPlayerRepository;
            _userRepository = userRepository;
            _gameRepository = gameRepository;
            _campaignRepository = campaignRepository;
            _bggService = bggService;
            _gameService = gameService;
            _notificationService = notificationService;
            _mapper = mapper;
        }

        /* ── Leitura ─────────────────────────────────────────────────────────── */

        public async Task<IEnumerable<MatchDto>> GetAllAsync(
            Guid viewerId, int pageIndex = 0, int pageSize = 10,
            CancellationToken cancellationToken = default)
        {
            if (viewerId == Guid.Empty) throw new UnauthorizedAccessException();
            var matches = await _matchRepository.GetPageForUserAsync(viewerId, pageIndex, pageSize, cancellationToken);
            return await WithExpansionsAsync(_mapper.Map<List<MatchDto>>(matches), cancellationToken);
        }

        public async Task<IEnumerable<MatchDto>> GetRecentMatchesAsync(
            int count, CancellationToken cancellationToken = default)
        {
            var matches = await _matchRepository.GetRecentMatchesSinceAsync(count, cancellationToken: cancellationToken);
            return await WithExpansionsAsync(_mapper.Map<List<MatchDto>>(matches), cancellationToken);
        }

        // ✅ Usa projecção directa — 1 linha SQL, sem carregar entidades
        // ✅ Sem capa, pede-a ao BGG numa tarefa do Hangfire (GameImageRefreshJob), no máximo uma vez a cada 6 h por jogo
        public async Task<LastMatchDto?> GetLastMatchForUserAsync(Guid userId)
        {
            var result = await _matchRepository.GetLastMatchProjectionForUserAsync(userId, CancellationToken.None);
            if (result == null) return null;

            var imageUrl = result.Value.ImageUrl;

            if (string.IsNullOrWhiteSpace(imageUrl) && result.Value.GameId is { } gameId
                && _backgroundJobs != null && _imageRequests.TryClaim(gameId))
            {
                try
                {
                    _backgroundJobs.Enqueue<GameImageRefreshJob>(job => job.ExecuteAsync(gameId));
                }
                catch (Exception)
                {
                    // A fila indisponível nunca impede a resposta; o pedido volta a ser possível depois do intervalo.
                }
            }

            return new LastMatchDto
            {
                Name = result.Value.Name,
                Date = result.Value.Date,
                Winner = result.Value.Winner, GameMode = result.Value.GameMode, Result = result.Value.Result, WinnerNames = result.Value.WinnerNames,
                ImageUrl = imageUrl,
            };
        }

        public async Task<MatchDto?> GetByIdAsync(
            Guid id, Guid viewerId, CancellationToken cancellationToken = default)
        {
            var match = await _matchRepository.GetByIdAsync(id, cancellationToken);
            if (match == null) return null;
            RequireParticipant(match, viewerId);
            var dto = _mapper.Map<MatchDto>(match);
            ApplyViewerExperience(dto, match.JournalEntries.FirstOrDefault(e => e.UserId == viewerId), match.JournalEntries.Count > 0, viewerId);
            await WithExpansionsAsync(new[] { dto }, cancellationToken);
            dto.CampaignId = await _campaignRepository.GetCampaignIdForMatchAsync(match.Id, cancellationToken);
            return dto;
        }

        public async Task<MatchShareCardDto?> GetShareCardAsync(Guid id, Guid viewerId, bool includeOrdinal,
            CancellationToken cancellationToken = default)
        {
            var match = await _matchRepository.GetByIdAsync(id, cancellationToken);
            if (match == null) return null;
            RequireParticipant(match, viewerId);
            int? ordinal = null;
            if (includeOrdinal)
            {
                // This repository query is the complete, uncached personal history, not a page or current count.
                var history = await _matchRepository.GetMatchHistoryByGameForUserAsync(match.GameId, viewerId, cancellationToken);
                var ordered = history.OrderBy(m => m.MatchDate).ThenBy(m => m.CreatedAt)
                    .ThenBy(m => m.Id.ToString("D"), StringComparer.Ordinal).ToList();
                var index = ordered.FindIndex(m => m.Id == id);
                if (index < 0) throw new KeyNotFoundException("Partida indisponível no teu histórico.");
                match = ordered[index]; // same read as the ordinal, including any date correction
                RequireParticipant(match, viewerId);
                ordinal = index + 1;
            }
            var own = match.MatchPlayers.Single(p => p.UserId == viewerId);
            var outcome = match.Result != null && match.GameMode is "SOLO" or "COOPERATIVE" or "COMPETITIVE"
                ? own.Outcome : null;
            var expansions = (await _matchRepository.GetExpansionsAsync(new[] { match.Id }, cancellationToken))
                .Select(r => r.Expansion!.Name).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
            return new(match.Game!.Name, match.MatchDate, match.GameMode,
                outcome is "Win" or "Loss" or "Draw" ? outcome : "Undefined", own.Score,
                match.DurationInMinutes, match.DurationMethod?.ToString(), ordinal, expansions);
        }

        /// <summary>«Quem ganha» (C8) over the viewer's matches of this game; see WhoWinsDto for the rules.</summary>
        public async Task<WhoWinsDto> GetWhoWinsAsync(Guid gameId, Guid viewerId, CancellationToken cancellationToken = default)
        {
            var history = await _matchRepository.GetMatchHistoryByGameForUserAsync(gameId, viewerId, cancellationToken);
            int competitive = 0, decided = 0, draws = 0, shared = 0, cooperative = 0, coopWins = 0, solo = 0, soloWins = 0, undefinedCount = 0, legacy = 0;
            var people = new Dictionary<Guid, (string Name, int Wins, int Matches)>();
            foreach (var m in history)
            {
                if (m.Result == null) { legacy++; continue; }
                if (m.Result == "Undefined") { undefinedCount++; continue; }
                switch (m.GameMode)
                {
                    case "COMPETITIVE":
                        competitive++;
                        if (m.Result == "Draw") draws++; else if (m.Result == "Win") decided++;
                        var winners = m.Result == "Win" ? m.MatchPlayers.Where(p => p.Outcome == "Win").Select(p => p.UserId).ToHashSet() : new HashSet<Guid>();
                        if (winners.Count > 1) shared++;
                        foreach (var p in m.MatchPlayers)
                        {
                            var current = people.TryGetValue(p.UserId, out var v) ? v : (p.User?.UserName ?? "Jogador Desconhecido", 0, 0);
                            people[p.UserId] = (current.Item1, current.Item2 + (winners.Contains(p.UserId) ? 1 : 0), current.Item3 + 1);
                        }
                        break;
                    case "COOPERATIVE":
                        cooperative++; if (m.Result == "Win") coopWins++;
                        break;
                    case "SOLO":
                        solo++; if (m.Result == "Win") soloWins++;
                        break;
                    default:
                        legacy++;
                        break;
                }
            }
            var players = people.Select(kv => new WhoWinsPlayerDto(kv.Key, kv.Value.Name, kv.Value.Wins, kv.Value.Matches))
                .OrderByDescending(p => p.Wins).ThenByDescending(p => p.Matches).ThenBy(p => p.UserName, StringComparer.CurrentCultureIgnoreCase).ToList();
            return new WhoWinsDto(history.Count, competitive, decided, draws, shared, cooperative, coopWins, solo, soloWins, undefinedCount, legacy, players);
        }

        public async Task<IEnumerable<MatchDto>> GetByUserIdAsync(
            Guid userId, CancellationToken cancellationToken = default)
        {
            await ValidateUserExistsAsync(userId, cancellationToken);
            var matches = await _matchRepository.GetByUserIdAsync(userId, cancellationToken);
            return await WithExpansionsAsync(_mapper.Map<List<MatchDto>>(matches), cancellationToken);
        }

        public async Task<IEnumerable<MatchDto>> GetByGameIdAsync(
            Guid gameId, CancellationToken cancellationToken = default)
        {
            await ValidateGameExistsAsync(gameId, cancellationToken);
            var matches = await _matchRepository.GetByGameIdAsync(gameId, cancellationToken);
            return await WithExpansionsAsync(_mapper.Map<List<MatchDto>>(matches), cancellationToken);
        }

        // ✅ Usa projecção directa no repositório
        public async Task<IEnumerable<MatchDto>> GetMatchHistoryByGameAsync(
            Guid gameId, Guid userId, CancellationToken cancellationToken = default)
        {
            if (gameId == Guid.Empty) throw new ArgumentException("ID do jogo inválido.");
            if (userId == Guid.Empty) throw new ArgumentException("ID do utilizador inválido.");
            var matches = await _matchRepository.GetMatchHistoryByGameForUserAsync(gameId, userId, cancellationToken);
            var result = _mapper.Map<List<MatchDto>>(matches);
            foreach (var item in result)
            {
                var ownEntry = await _campaignRepository.GetJournalEntryAsync(item.Id, userId, cancellationToken);
                item.PersonalNotes = ownEntry?.Notes;
                var anyEntry = ownEntry != null || (await _campaignRepository.GetJournalEntriesForMatchAsync(item.Id, cancellationToken)).Count > 0;
                ApplyViewerExperience(item, ownEntry, anyEntry, userId);
            }
            return await WithExpansionsAsync(result, cancellationToken);
        }

        /// <summary>
        /// The rating and tags of a match DTO are the viewer's own, from the viewer's diary — never those of whoever registered
        /// the match. Old matches stored a rating and tags on the match itself: they are the viewer's only when the viewer
        /// registered it (confirmed authorship) and the match has no diary entry at all — the same rule as the MeepleBoard
        /// average (GameRepository.RecomputeMeepleBoardRating); otherwise there is no rating («Ainda não avaliaste»).
        /// Zero stays a rating. Averages are calculated elsewhere and are not affected.
        /// </summary>
        public static void ApplyViewerExperience(MatchDto dto, MatchJournalEntry? ownEntry, bool anyEntry, Guid viewerId)
        {
            if (ownEntry != null)
            {
                dto.PersonalRating = ownEntry.PersonalRating; dto.Tags = ownEntry.Tags;
                dto.RatingDeferred = ownEntry.RatingDeferred && !ownEntry.PersonalRating.HasValue;
                return;
            }
            if (!anyEntry && dto.CreatorId is { } creator && creator == viewerId) return; // legacy value, written by the viewer
            dto.PersonalRating = null; dto.Tags = null;
        }

        // ✅ Usa projecção directa — só busca ratings na BD, calcula média no serviço
        public async Task<double?> GetUserRatingForGameAsync(
            Guid gameId, Guid userId, CancellationToken cancellationToken = default)
        {
            if (gameId == Guid.Empty) throw new ArgumentException("ID do jogo inválido.");
            if (userId == Guid.Empty) throw new ArgumentException("ID do utilizador inválido.");
            var ratings = await _matchRepository.GetRatingsForGameByUserAsync(gameId, userId, cancellationToken);
            return ratings.Count > 0 ? ratings.Average() : null;
        }

        /* ── Diário ──────────────────────────────────────────────────────────── */

        // ✅ Usa projecção directa — só os campos necessários
        public async Task<IEnumerable<MatchDto>> GetPendingJournalMatchesAsync(
            Guid userId, CancellationToken cancellationToken = default)
        {
            if (userId == Guid.Empty) throw new ArgumentException("ID do utilizador inválido.");
            var matches = await _matchRepository.GetPendingJournalMatchesForUserAsync(userId, cancellationToken);
            var result = _mapper.Map<List<MatchDto>>(matches);
            foreach (var (dto, match) in result.Zip(matches))
                ApplyViewerExperience(dto, match.JournalEntries.FirstOrDefault(e => e.UserId == userId), match.JournalEntries.Count > 0, userId);
            return await WithExpansionsAsync(result, cancellationToken);
        }

        public async Task CloseJournalAsync(
            Guid matchId, Guid userId, CancellationToken cancellationToken = default)
        {
            if (matchId == Guid.Empty) throw new ArgumentException("ID da partida inválido.");
            if (userId == Guid.Empty) throw new ArgumentException("ID do utilizador inválido.");

            var match = await _matchRepository.GetByIdAsync(matchId, cancellationToken);
            if (match == null) throw new KeyNotFoundException("Partida não encontrada.");

            RequireCreator(match, userId);

            match.CloseJournal();
            await _matchRepository.UpdateAsync(match, cancellationToken);
            await _matchRepository.SaveChangesAsync(cancellationToken);

            var pendingPlayerIds = match.MatchPlayers
                .Where(p => !match.JournalEntries.Any(e => e.UserId == p.UserId && e.PersonalRating.HasValue))
                .Select(p => p.UserId)
                .Where(id => id != userId)
                .ToList();

            if (pendingPlayerIds.Count > 0)
            {
                var tokens = new List<string>();
                foreach (var pid in pendingPlayerIds)
                {
                    var player = await _userRepository.GetByIdAsync(pid, cancellationToken);
                    if (player?.PushTokenFor(NotificationKind.MatchActivity) is string token)
                        tokens.Add(token);
                }
                if (tokens.Count > 0)
                    await _notificationService.NotifyMatchJournalClosedAsync(
                        matchId, match.Game?.Name ?? "jogo", tokens, cancellationToken);
            }
        }

        /* ── Criação ─────────────────────────────────────────────────────────── */

        public async Task<MatchDto> CreateAsync(
            CreateMatchDto dto, Guid authenticatedUserId,
            CancellationToken cancellationToken = default)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));
            if (authenticatedUserId == Guid.Empty)
                throw new ArgumentException("Utilizador autenticado inválido.");

            // The rating is given now, or deliberately left for later («Avaliar depois», C5) — never both, never neither.
            var ratingDeferred = dto.RatingDeferred == true;
            if (ratingDeferred && dto.PersonalRating.HasValue)
                throw new ArgumentException("Avalia agora ou deixa para depois, não as duas coisas.");
            MatchJournalEntry.ValidateRating(dto.PersonalRating, required: !ratingDeferred);

            // Idempotency: the same draft saved again (lost response, retry, double tap) returns the match already stored.
            string? fingerprint = null;
            if (dto.ClientRequestId is Guid requestKey)
            {
                if (requestKey == Guid.Empty) throw new ArgumentException("Chave do pedido inválida.");
                fingerprint = MatchRequestFingerprint.Of(dto);
                var replay = await ReplayAsync(requestKey, fingerprint, authenticatedUserId, cancellationToken);
                if (replay != null) return replay;
            }
            if (dto.GameSessionId.HasValue && dto.IsSoloGame)
                throw new ArgumentException("Não são permitidas partidas Solo dentro de sessões.");

            // Validate before game lookup/import or any repository write.
            // Keep legacy PlayerIds normalization; score entries must be unambiguous.
            var scores = new Dictionary<Guid, int?>();
            foreach (var entry in dto.PlayerScores ?? new List<CreateMatchPlayerScoreDto>())
            {
                if (entry == null || entry.UserId == Guid.Empty ||
                    dto.PlayerIds == null || !dto.PlayerIds.Contains(entry.UserId))
                    throw new ArgumentException("A pontuação deve pertencer a um participante indicado em PlayerIds.");
                if (!scores.TryAdd(entry.UserId, entry.Score))
                    throw new ArgumentException("Não pode existir mais de uma pontuação para o mesmo participante.");
            }

            var playerIds = (dto.PlayerIds ?? new List<Guid>())
                .Where(x => x != Guid.Empty)
                .Distinct()
                .ToList();

            if (playerIds.Count == 0)
                throw new ArgumentException("A partida deve ter pelo menos um jogador.");

            // Quick registration includes the authenticated actor; session registration must select them.
            if (dto.GameSessionId is null && !playerIds.Contains(authenticatedUserId))
                playerIds.Add(authenticatedUserId);

            if (!dto.IsSoloGame && playerIds.Count < 2)
                throw new ArgumentException("Uma partida competitiva exige pelo menos dois participantes distintos.");

            var outcomes = dto.Result == null ? null : MatchOutcomeRules.Resolve(dto.GameMode, dto.Result, playerIds,
                dto.ResultPlayerIds, dto.SharedVictoryAllowed == true, dto.GameSessionId.HasValue);
            if (outcomes != null && dto.IsSoloGame != (dto.GameMode == "SOLO")) throw new ArgumentException("O modo e a indicação Solo devem ser coerentes.");
            if (outcomes != null && dto.WinnerId.HasValue) {
                var wins = outcomes.Where(p => p.Value == "Win").Select(p => p.Key).ToList();
                if (dto.GameMode == "COOPERATIVE" || wins.Count != 1 || wins[0] != dto.WinnerId) throw new ArgumentException("O vencedor individual é incompatível com o resultado indicado.");
            }

            var scoresEnabled = dto.ScoresEnabled ?? scores.Values.Any(score => score.HasValue);
            if (dto.ScoresEnabled == false && scores.Count > 0)
                throw new ArgumentException("Uma partida sem pontuação não pode enviar valores.");
            if (scoresEnabled && playerIds.Any(id => !scores.TryGetValue(id, out var score) || !score.HasValue))
                throw new ArgumentException("Indica uma pontuação válida para todos os jogadores.");

            // Text other people see; who may play together (blocks; friends or campaign members outside sessions).
            Calculators.ContentFilter.Require(dto.ScoreSummary, dto.Location);
            await MatchCompany.RequireNoBlockAsync(_community, playerIds, cancellationToken);
            if (dto.GameSessionId is null)
                await MatchCompany.RequireOutsideSessionAsync(authenticatedUserId, playerIds, dto.CampaignId, _friendships, _campaignRepository, cancellationToken);

            var game = await ValidateOrFetchGameAsync(dto.GameId, dto.GameName, cancellationToken);
            // Expansions given by BGG id are imported here, before anything of the match is written.
            var expansionIds = await ValidateExpansionsAsync(game, dto.ExpansionBggIds is { Count: > 0 }
                ? await _gameService.ResolveMatchExpansionsAsync(game, dto.ExpansionIds, dto.ExpansionBggIds, cancellationToken)
                : dto.ExpansionIds, cancellationToken);
            var encounter = await ValidateEncounterAsync(dto, game, authenticatedUserId, cancellationToken);

            if (dto.GameSessionId is not null)
            {
                var sessionId = dto.GameSessionId.Value;
                var session = await _gameSessionRepository.GetByIdWithDetailsAsync(sessionId, cancellationToken);
                if (session == null) throw new KeyNotFoundException("Sessão não encontrada.");

                // A forgotten match in an ended session (SESS-ESQ01): dated within the session.
                if (session.Status == "Closed" && session.CanRegisterMatches()
                    && (dto.MatchDate.ToUniversalTime() < session.ScheduledStartDate.AddHours(-1) || dto.MatchDate.ToUniversalTime() > session.EndDate!.Value))
                    throw new ArgumentException("A partida esquecida tem de ter a data e a hora da sessão.");
                if (!session.CanRegisterMatches())
                {
                    var reason = session.Status switch
                    {
                        "Upcoming" => "A sessão ainda não está ativa: precisa de pelo menos 1 convidado confirmado, além de ti.",
                        "Closed" => "Esta sessão terminou há mais de 48 horas e já não aceita partidas.",
                        "Cancelled" => "Esta sessão foi cancelada.",
                        _ => "Esta sessão não aceita novas partidas neste momento.",
                    };
                    throw new InvalidOperationException(reason);
                }

                var authLink = await _gameSessionPlayerRepository
                    .GetBySessionAndUserAsync(sessionId, authenticatedUserId);
                if (authLink == null)
                    throw new UnauthorizedAccessException("Não és membro desta sessão.");

                if (authLink.Status != MeepleBoard.Domain.Enums.GameSessionInviteStatus.Accepted)
                    throw new UnauthorizedAccessException("Ainda não aceitaste o convite desta sessão.");

                var sessionPlayers = await _gameSessionPlayerRepository.GetBySessionIdAsync(sessionId);
                var acceptedSet = sessionPlayers
                    .Where(p => p.Status == MeepleBoard.Domain.Enums.GameSessionInviteStatus.Accepted)
                    .Select(p => p.UserId)
                    .ToHashSet();

                if (playerIds.Any(pid => !acceptedSet.Contains(pid)))
                    throw new InvalidOperationException(
                        "Todos os jogadores têm de pertencer à sessão e ter aceite o convite.");

                if (!playerIds.Contains(authenticatedUserId))
                    throw new InvalidOperationException(
                        "O utilizador autenticado tem de participar no match da sessão.");
            }

            if (outcomes == null && !dto.IsSoloGame)
            {
                if (!dto.WinnerId.HasValue || dto.WinnerId.Value == Guid.Empty)
                    throw new ArgumentException("O vencedor é obrigatório em partidas multiplayer.");
                if (!playerIds.Contains(dto.WinnerId.Value))
                    throw new ArgumentException("O vencedor tem de estar incluído nos jogadores da partida.");
            }

            var match = new Match(game.Id, dto.MatchDate, dto.GameSessionId);
            match.SetCreator(authenticatedUserId);
            if (dto.ClientRequestId is Guid key) match.SetClientRequest(key, fingerprint!);
            match.UpdateMatchDetails(dto.Location, dto.ScoreSummary, dto.DurationInMinutes);
            if (dto.DurationMethod != null) match.SetDuration(dto.DurationInMinutes, ParseDurationMethod(dto.DurationMethod));
            match.SetSoloGame(dto.IsSoloGame);

            if (outcomes != null) match.SetExplicitResult(dto.GameMode!, dto.Result!, dto.SharedVictoryAllowed == true, outcomes);
            else if (dto.WinnerId.HasValue && dto.WinnerId.Value != Guid.Empty) match.SetWinner(dto.WinnerId);

            if (dto.PersonalRating.HasValue ||
                !string.IsNullOrWhiteSpace(dto.Notes) ||
                !string.IsNullOrWhiteSpace(dto.Tags))
                match.SetJournalData(dto.PersonalRating, null, dto.Tags);

            if (!string.IsNullOrWhiteSpace(dto.UnofficialModeJustification))
                match.SetOfficialMode(false, dto.UnofficialModeJustification);

            await _matchRepository.AddAsync(match, cancellationToken);

            foreach (var userId in playerIds)
            {
                var mp = new MatchPlayer(match.Id, userId);
                if (scores.TryGetValue(userId, out var playerScore))
                    mp.UpdateScore(playerScore);
                if (outcomes != null) mp.SetOutcome(outcomes[userId]);
                else if (dto.WinnerId.HasValue && dto.WinnerId.Value == userId) mp.SetWinner(true);
                await _matchPlayerRepository.AddAsync(mp, cancellationToken);
            }

            // The creator's diary entry is the source of truth for their rating (Match.PersonalRating/Tags remain legacy
            // convenience copies; personal notes are never copied). «Avaliar depois» keeps an entry without a rating.
            if (dto.PersonalRating.HasValue || ratingDeferred ||
                !string.IsNullOrWhiteSpace(dto.Notes) ||
                !string.IsNullOrWhiteSpace(dto.Tags))
            {
                var entry = new MatchJournalEntry(match.Id, authenticatedUserId);
                entry.Update(dto.PersonalRating, dto.Notes, dto.Tags);
                if (ratingDeferred) entry.DeferRating();
                await _campaignRepository.AddJournalEntryAsync(entry, cancellationToken);
            }
            await _matchRepository.SetExpansionsAsync(match.Id, expansionIds, cancellationToken);
            if (encounter != null)
                await _campaignRepository.AddCampaignMatchAsync(new CampaignMatch(encounter.Id, match.Id, null, dto.CampaignSessionTitle?.Trim() is { Length: > 0 } title ? title : null), cancellationToken);

            // One save: the match, its players, the diary entry, the expansions and the campaign encounter are stored
            // together or not at all.
            try { await _matchRepository.SaveChangesAsync(cancellationToken); }
            catch (Exception) when (dto.ClientRequestId.HasValue)
            {
                // A simultaneous request with the same key was stored first (unique index): answer from it.
                _matchRepository.DiscardPendingChanges();
                var replay = await ReplayAsync(dto.ClientRequestId.Value, fingerprint!, authenticatedUserId, cancellationToken);
                if (replay != null) return replay;
                throw;
            }
            if (dto.PersonalRating.HasValue)
                await _gameRepository.RecomputeMeepleBoardRatingAsync(game.Id, cancellationToken);

            // ✅ Recarrega com GetByIdAsync — tem todos os includes necessários
            var created = await _matchRepository.GetByIdAsync(match.Id, cancellationToken)
                ?? throw new InvalidOperationException("Erro ao carregar partida criada.");

            var otherPlayerIds = playerIds.Where(id => id != authenticatedUserId).ToList();
            if (otherPlayerIds.Count > 0)
            {
                var tokens = new List<string>();
                foreach (var pid in otherPlayerIds)
                {
                    var player = await _userRepository.GetByIdAsync(pid, cancellationToken);
                    if (player?.PushTokenFor(NotificationKind.MatchActivity) is string token)
                        tokens.Add(token);
                }
                if (tokens.Count > 0)
                    await _notificationService.NotifyMatchCreatedAsync(
                        match.Id, game.Name, tokens, cancellationToken);
            }

            var result = _mapper.Map<MatchDto>(created);
            ApplyViewerExperience(result, created.JournalEntries.FirstOrDefault(e => e.UserId == authenticatedUserId), created.JournalEntries.Count > 0, authenticatedUserId);
            await WithExpansionsAsync(new[] { result }, cancellationToken);
            return result;
        }

        /// <summary>
        /// A campaign encounter (P2): an accepted member (or whoever manages it) registers a match of the campaign's own
        /// game, outside game sessions; the players were already checked as members. Null when the request is not one.
        /// </summary>
        private async Task<Campaign?> ValidateEncounterAsync(CreateMatchDto dto, Game game, Guid actorId, CancellationToken cancellationToken)
        {
            if (dto.AddToCampaign != true)
            {
                if (!string.IsNullOrWhiteSpace(dto.CampaignSessionTitle)) throw new ArgumentException("O título do encontro só existe num encontro de campanha.");
                return null;
            }
            if (dto.CampaignId is not Guid campaignId) throw new ArgumentException("Indica a campanha do encontro.");
            if (dto.GameSessionId.HasValue) throw new ArgumentException("Um encontro de campanha não é registado dentro de uma sessão de jogo.");
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(campaignId, cancellationToken)
                ?? throw new KeyNotFoundException("Campanha não encontrada.");
            if (campaign.CreatorId != actorId && !campaign.Members.Any(m => m.UserId == actorId && m.Status == CampaignMemberStatus.Accepted))
                throw new UnauthorizedAccessException("Não és membro desta campanha.");
            if (campaign.GameId != game.Id) throw new ArgumentException("O jogo do encontro tem de ser o da campanha.");
            campaign.EnsureOpenForNewEntries();
            Calculators.ContentFilter.Require(dto.CampaignSessionTitle);
            return campaign;
        }

        /// <summary>
        /// The match this creator already saved with this key, as the create response; null when there is none. The same
        /// key with other data is refused: a key belongs to one draft.
        /// </summary>
        private async Task<MatchDto?> ReplayAsync(Guid requestKey, string fingerprint, Guid creatorId, CancellationToken cancellationToken)
        {
            var existing = await _matchRepository.FindByClientRequestAsync(creatorId, requestKey, cancellationToken);
            if (existing == null) return null;
            if (existing.Value.Fingerprint != fingerprint) throw new MatchRequestConflictException(existing.Value.Id);
            var match = await _matchRepository.GetByIdAsync(existing.Value.Id, cancellationToken)
                ?? throw new KeyNotFoundException("Partida não encontrada.");
            var result = _mapper.Map<MatchDto>(match);
            ApplyViewerExperience(result, match.JournalEntries.FirstOrDefault(e => e.UserId == creatorId), match.JournalEntries.Count > 0, creatorId);
            await WithExpansionsAsync(new[] { result }, cancellationToken);
            result.Replayed = true;
            return result;
        }

        /* ── Expansões (EXP01) ──────────────────────────────────────────────── */

        /// <summary>The requested expansions, checked against the match's game: each one of its expansions, no repeats.</summary>
        private async Task<IReadOnlyList<Guid>> ValidateExpansionsAsync(Game game, IReadOnlyCollection<Guid>? requested, CancellationToken cancellationToken)
        {
            if (requested == null || requested.Count == 0) return Array.Empty<Guid>();
            var found = await _gameRepository.GetByIdsAsync(requested.Distinct().ToList(), cancellationToken);
            // An expansion of several base games is imported under one of them: BGG's list of this game's expansions counts too.
            var listed = new HashSet<Guid>();
            foreach (var candidate in found.Where(g => g.Id != game.Id && !g.IsExpansionOf(game)))
                if (await _gameService.IsListedExpansionAsync(game, candidate, cancellationToken)) listed.Add(candidate.Id);
            return MatchExpansion.Validate(game, requested, found, g => listed.Contains(g.Id));
        }

        private async Task<IEnumerable<MatchDto>> WithExpansionsAsync(IReadOnlyCollection<MatchDto> dtos, CancellationToken cancellationToken)
        {
            var rows = await _matchRepository.GetExpansionsAsync(dtos.Select(d => d.Id).ToList(), cancellationToken);
            foreach (var dto in dtos)
                dto.Expansions = rows.Where(r => r.MatchId == dto.Id && r.Expansion != null)
                    .Select(r => new MatchExpansionDto(r.ExpansionId, r.Expansion!.Name, r.Expansion.ImageUrl))
                    .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            return dtos;
        }

        /// <summary>Corrects the expansions of a match later. Same permission as editing the match: its creator.</summary>
        public async Task UpdateExpansionsAsync(Guid matchId, Guid userId, IReadOnlyCollection<Guid> expansionIds, CancellationToken cancellationToken = default, IReadOnlyCollection<int>? expansionBggIds = null)
        {
            var match = await _matchRepository.GetByIdAsync(matchId, cancellationToken) ?? throw new KeyNotFoundException("Partida não encontrada.");
            RequireCreator(match, userId);
            var game = await _gameRepository.GetByIdAsync(match.GameId, cancellationToken) ?? throw new KeyNotFoundException("Jogo não encontrado.");
            var ids = await ValidateExpansionsAsync(game, expansionBggIds is { Count: > 0 }
                ? await _gameService.ResolveMatchExpansionsAsync(game, expansionIds, expansionBggIds, cancellationToken)
                : expansionIds, cancellationToken);
            await _matchRepository.SetExpansionsAsync(matchId, ids, cancellationToken);
            await _matchRepository.SaveChangesAsync(cancellationToken);
        }

        /* ── Legacy ─────────────────────────────────────────────────────────── */

        public async Task<MatchDto> AddAsync(
            MatchDto matchDto, CancellationToken cancellationToken = default)
        {
            if (matchDto == null) throw new ArgumentNullException(nameof(matchDto));
            var game = await ValidateOrFetchGameAsync(matchDto.GameId, matchDto.GameName, cancellationToken);
            var match = new Match(game.Id, matchDto.MatchDate);
            match.UpdateMatchDetails(matchDto.Location, matchDto.ScoreSummary, matchDto.DurationInMinutes);
            match.SetSoloGame(matchDto.IsSoloGame);
            match.SetWinner(matchDto.WinnerId);
            await _matchRepository.AddAsync(match, cancellationToken);
            await _matchRepository.SaveChangesAsync(cancellationToken);
            var created = await _matchRepository.GetByIdAsync(match.Id, cancellationToken)
                ?? throw new InvalidOperationException("Erro ao carregar partida criada.");
            return _mapper.Map<MatchDto>(created);
        }

        public async Task<int> UpdateAsync(
            MatchDto matchDto, Guid userId, CancellationToken cancellationToken = default)
        {
            var match = await _matchRepository.GetByIdAsync(matchDto.Id, cancellationToken);
            if (match == null) throw new KeyNotFoundException("Partida não encontrada.");
            RequireCreator(match, userId);
            // Expansions given by BGG id are imported first: an import saves, and nothing of the match has changed yet.
            List<Guid>? resolvedExpansions = null;
            if (matchDto.ExpansionBggIds is { Count: > 0 })
            {
                var target = await _gameRepository.GetByIdAsync(matchDto.GameId, cancellationToken) ?? throw new KeyNotFoundException("Jogo não encontrado.");
                resolvedExpansions = await _gameService.ResolveMatchExpansionsAsync(target, matchDto.ExpansionIds, matchDto.ExpansionBggIds, cancellationToken);
            }
            if (matchDto.Result != null) {
                var outcomes = MatchOutcomeRules.Resolve(matchDto.GameMode, matchDto.Result, match.MatchPlayers.Select(p => p.UserId), matchDto.ResultPlayerIds, matchDto.SharedVictoryAllowed == true, match.GameSessionId.HasValue);
                if (matchDto.IsSoloGame != (matchDto.GameMode == "SOLO")) throw new ArgumentException("O modo e a indicação Solo devem ser coerentes.");
                var individualWinners = outcomes.Where(p => p.Value == "Win").Select(p => p.Key).ToList();
                var expectedWinner = matchDto.GameMode != "COOPERATIVE" && individualWinners.Count == 1 ? (Guid?)individualWinners[0] : null;
                if (matchDto.WinnerId.HasValue && matchDto.WinnerId != expectedWinner) throw new ArgumentException("O vencedor indicado não corresponde ao resultado escolhido.");
                match.SetExplicitResult(matchDto.GameMode!, matchDto.Result, matchDto.SharedVictoryAllowed == true, outcomes);
                foreach (var player in match.MatchPlayers) player.SetOutcome(outcomes[player.UserId]);
            } else if (match.Result == null) {
                match.SetSoloGame(matchDto.IsSoloGame); match.SetWinner(matchDto.WinnerId);
            }
            Calculators.ContentFilter.Require(matchDto.ScoreSummary, matchDto.Location);
            var previousGameId = match.GameId;
            match.SetGameId(matchDto.GameId);
            match.SetMatchDate(matchDto.MatchDate);
            match.UpdateMatchDetails(matchDto.Location, matchDto.ScoreSummary, matchDto.DurationInMinutes);
            if (matchDto.DurationMethod != null) match.SetDuration(matchDto.DurationInMinutes, ParseDurationMethod(matchDto.DurationMethod));
            // Expansions: as sent; when not sent they stay, unless the game changed and they belong to the old one.
            if (matchDto.ExpansionIds != null || resolvedExpansions != null || previousGameId != match.GameId)
            {
                var game = await _gameRepository.GetByIdAsync(match.GameId, cancellationToken) ?? throw new KeyNotFoundException("Jogo não encontrado.");
                var ids = resolvedExpansions ?? matchDto.ExpansionIds ?? (await _matchRepository.GetExpansionsAsync(new[] { match.Id }, cancellationToken)).Select(e => e.ExpansionId).ToList();
                if (matchDto.ExpansionIds == null && resolvedExpansions == null && ids.Count > 0)
                    throw new ArgumentException("As expansões indicadas são de outro jogo: indica as expansões do novo jogo.");
                await _matchRepository.SetExpansionsAsync(match.Id, await ValidateExpansionsAsync(game, ids, cancellationToken), cancellationToken);
            }
            await _matchRepository.UpdateAsync(match, cancellationToken);
            var saved = await _matchRepository.SaveChangesAsync(cancellationToken);
            // Moving the match to another game moves its ratings with it.
            if (previousGameId != match.GameId)
            {
                await _gameRepository.RecomputeMeepleBoardRatingAsync(previousGameId, cancellationToken);
                await _gameRepository.RecomputeMeepleBoardRatingAsync(match.GameId, cancellationToken);
            }
            return saved;
        }

        /// <summary>
        /// Corrects who played and the result in one save. Whoever registered stays; a player added follows the same company
        /// rules as registering (no block; in a session an accepted participant; in a campaign a member; otherwise a friend
        /// of whoever registered). Players who stay need no new check. A removed player's diary entry is kept but stops
        /// counting and is no longer readable by them (participants only); it comes back if they are added again.
        /// Friend-ranking confirmations are invalidated by RankingRevisionInterceptor in the same save.
        /// </summary>
        public async Task<MatchDto> UpdatePlayersAsync(Guid matchId, Guid actorId, UpdateMatchPlayersDto dto, CancellationToken cancellationToken = default)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));
            var match = await _matchRepository.GetByIdAsync(matchId, cancellationToken) ?? throw new KeyNotFoundException("Partida não encontrada.");
            RequireCreator(match, actorId);
            var playerIds = (dto.PlayerIds ?? new List<Guid>()).Where(id => id != Guid.Empty).Distinct().ToList();
            if (!playerIds.Contains(actorId)) throw new ArgumentException("Quem registou a partida continua a ser um dos jogadores.");
            if (dto.Result == null) throw new ArgumentException("Indica o resultado da partida com os jogadores corrigidos.");
            var outcomes = MatchOutcomeRules.Resolve(dto.GameMode, dto.Result, playerIds, dto.ResultPlayerIds,
                dto.SharedVictoryAllowed == true, match.GameSessionId.HasValue);

            var scores = new Dictionary<Guid, int?>();
            foreach (var entry in dto.PlayerScores ?? new List<CreateMatchPlayerScoreDto>())
            {
                if (entry == null || !playerIds.Contains(entry.UserId))
                    throw new ArgumentException("A pontuação deve pertencer a um dos jogadores da partida.");
                if (!scores.TryAdd(entry.UserId, entry.Score))
                    throw new ArgumentException("Não pode existir mais de uma pontuação para o mesmo participante.");
            }
            var scoresEnabled = dto.ScoresEnabled ?? scores.Values.Any(score => score.HasValue);
            if (!scoresEnabled && scores.Values.Any(score => score.HasValue))
                throw new ArgumentException("Uma partida sem pontuação não pode enviar valores.");
            if (scoresEnabled && playerIds.Any(id => !scores.TryGetValue(id, out var score) || !score.HasValue))
                throw new ArgumentException("Indica uma pontuação válida para todos os jogadores.");

            var current = match.MatchPlayers.Select(p => p.UserId).ToHashSet();
            var added = playerIds.Where(id => !current.Contains(id)).ToList();
            var removed = match.MatchPlayers.Where(p => !playerIds.Contains(p.UserId)).ToList();
            await MatchCompany.RequireNoBlockAsync(_community, playerIds, cancellationToken);
            if (added.Count > 0)
            {
                if (match.GameSessionId is Guid sessionId)
                {
                    var accepted = (await _gameSessionPlayerRepository.GetBySessionIdAsync(sessionId))
                        .Where(p => p.Status == GameSessionInviteStatus.Accepted).Select(p => p.UserId).ToHashSet();
                    if (added.Any(id => !accepted.Contains(id)))
                        throw new InvalidOperationException("Todos os jogadores têm de pertencer à sessão e ter aceite o convite.");
                }
                else
                {
                    var campaignId = await _campaignRepository.GetCampaignIdForMatchAsync(match.Id, cancellationToken);
                    await MatchCompany.RequireOutsideSessionAsync(actorId, added.Append(actorId), campaignId, _friendships, _campaignRepository, cancellationToken);
                }
            }

            foreach (var player in removed) _matchPlayerRepository.Remove(player);
            var players = match.MatchPlayers.Where(p => playerIds.Contains(p.UserId)).ToList();
            foreach (var id in added)
            {
                var player = new MatchPlayer(match.Id, id);
                await _matchPlayerRepository.AddAsync(player, cancellationToken);
                players.Add(player);
            }
            foreach (var player in players)
            {
                player.SetOutcome(outcomes[player.UserId]);
                player.UpdateScore(scoresEnabled ? scores[player.UserId] : null);
            }
            match.SetExplicitResult(dto.GameMode!, dto.Result, dto.SharedVictoryAllowed == true, outcomes);
            await _matchRepository.UpdateAsync(match, cancellationToken);
            await _matchRepository.SaveChangesAsync(cancellationToken);
            // Who counts for the game's MeepleBoard rating may have changed (a removed player's rating stops counting).
            if (added.Count > 0 || removed.Count > 0)
                await _gameRepository.RecomputeMeepleBoardRatingAsync(match.GameId, cancellationToken);

            var saved = await _matchRepository.GetByIdAsync(match.Id, cancellationToken) ?? throw new KeyNotFoundException("Partida não encontrada.");
            if (added.Count > 0)
            {
                try
                {
                    var tokens = new List<string>();
                    foreach (var id in added)
                        if ((await _userRepository.GetByIdAsync(id, cancellationToken))?.PushTokenFor(NotificationKind.MatchActivity) is string token) tokens.Add(token);
                    if (tokens.Count > 0) await _notificationService.NotifyMatchCreatedAsync(saved.Id, saved.Game?.Name ?? "", tokens, cancellationToken);
                }
                catch { /* the correction stands */ }
            }
            return _mapper.Map<MatchDto>(saved);
        }

        /// <summary>
        /// Corrects only the duration and how it was obtained. Same permission as editing the match: its creator.
        /// Community statistics read the current value, so the correction applies on the next read.
        /// </summary>
        public async Task UpdateDurationAsync(Guid matchId, Guid userId, int? minutes, string? method, CancellationToken cancellationToken = default)
        {
            var match = await _matchRepository.GetByIdAsync(matchId, cancellationToken) ?? throw new KeyNotFoundException("Partida não encontrada.");
            RequireCreator(match, userId);
            match.SetDuration(minutes, method == null ? null : ParseDurationMethod(method));
            await _matchRepository.UpdateAsync(match, cancellationToken);
            await _matchRepository.SaveChangesAsync(cancellationToken);
        }

        private static DurationMethod ParseDurationMethod(string value) =>
            Enum.TryParse<DurationMethod>(value, true, out var method) && Enum.IsDefined(method) ? method
                : throw new ArgumentException("Método de duração inválido.");

        public async Task<bool> DeleteAsync(
            Guid id, Guid userId, CancellationToken cancellationToken = default)
        {
            var match = await _matchRepository.GetByIdAsync(id, cancellationToken);
            if (match == null) return false;
            RequireCreator(match, userId);
            var gameId = match.GameId;
            await _matchRepository.DeleteAsync(id, cancellationToken: cancellationToken);
            await _matchRepository.SaveChangesAsync(cancellationToken);
            // Its ratings leave the game's MeepleBoard rating at once.
            await _gameRepository.RecomputeMeepleBoardRatingAsync(gameId, cancellationToken);
            return true;
        }

        public static void RequireParticipant(Match match, Guid viewerId)
        {
            if (viewerId == Guid.Empty || !match.MatchPlayers.Any(p => p.UserId == viewerId))
                throw new UnauthorizedAccessException("Não participaste nesta partida.");
        }

        public static void RequireCreator(Match match, Guid userId)
        {
            if (userId == Guid.Empty || match.CreatorId != userId)
                throw new UnauthorizedAccessException("Só o criador pode alterar ou eliminar a partida; autoria desconhecida nas partidas antigas.");
        }

        /* ── Helpers privados ───────────────────────────────────────────────── */

        private async Task ValidateGameExistsAsync(Guid gameId, CancellationToken cancellationToken)
        {
            if (gameId == Guid.Empty) throw new ArgumentException("ID do jogo inválido.");
            var game = await _gameRepository.GetByIdAsync(gameId, cancellationToken);
            if (game == null) throw new KeyNotFoundException("Jogo não encontrado.");
        }

        private async Task ValidateUserExistsAsync(Guid userId, CancellationToken cancellationToken)
        {
            if (userId == Guid.Empty) throw new ArgumentException("ID do utilizador inválido.");
            var user = await _userRepository.GetByIdAsync(userId, cancellationToken);
            if (user == null) throw new KeyNotFoundException("Utilizador não encontrado.");
        }

        private async Task<Game> ValidateOrFetchGameAsync(
            Guid gameId, string gameName, CancellationToken cancellationToken)
        {
            if (gameId != Guid.Empty)
            {
                var existingGame = await _gameRepository.GetByIdAsync(gameId, cancellationToken);
                if (existingGame != null) return existingGame;
            }
            if (!string.IsNullOrWhiteSpace(gameName))
            {
                var existingGame = await _gameRepository.GetByNameAsync(gameName, cancellationToken);
                if (existingGame != null) return existingGame;
            }
            if (!string.IsNullOrWhiteSpace(gameName))
            {
                var gameFromBGG = await _bggService.GetGameByNameAsync(gameName, cancellationToken);
                if (gameFromBGG?.BggId != null)
                    return await _gameService.GetOrCreateMinimalGameAsync(
                        gameFromBGG.BggId.Value, cancellationToken);
            }
            throw new KeyNotFoundException("Jogo não encontrado.");
        }
    }
}
