using MeepleBoard.Domain.Entities;
using MeepleBoard.Services.Calculators;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.DTOs.Campaign;
using MeepleBoard.Services.DTOs.MatchJournal;
using MeepleBoard.Services.ExternalServices.Interfaces;
using MeepleBoard.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace MeepleBoard.Services.Implementations
{
    public class CampaignService : ICampaignService
    {
        private const int MaxPhotosPerJournalEntry = 5;

        private readonly ICampaignRepository _campaignRepository;
        private readonly IMatchRepository _matchRepository;
        private readonly IUserRepository _userRepository;
        private readonly IGameRepository _gameRepository;
        private readonly INotificationService _notificationService;
        private readonly IPhotoStorageService _photoStorageService;
        private readonly ILogger<CampaignService> _logger;
        private readonly IFriendshipRepository _friendships;
        private readonly ICommunityRepository _community;

        // Neutral on purpose: never says who blocked whom (docs/proposta-bloqueio-comunidade.md).
        public const string CannotInvite = "Não é possível convidar esta pessoa.";
        public const string CannotAccept = "Não é possível aceitar este convite.";

        public CampaignService(
            ICampaignRepository campaignRepository,
            IMatchRepository matchRepository,
            IUserRepository userRepository,
            IGameRepository gameRepository,
            INotificationService notificationService,
            IPhotoStorageService photoStorageService,
            ILogger<CampaignService> logger,
            IFriendshipRepository friendships,
            ICommunityRepository community)
        {
            _friendships = friendships;
            _community = community;
            _campaignRepository = campaignRepository;
            _matchRepository = matchRepository;
            _userRepository = userRepository;
            _gameRepository = gameRepository;
            _notificationService = notificationService;
            _photoStorageService = photoStorageService;
            _logger = logger;
        }

        /* ── Campanhas ────────────────────────────────────────────────────── */

        public async Task<IEnumerable<CampaignDto>> GetMineAsync(
            Guid userId, CancellationToken ct = default)
        {
            var campaigns = await _campaignRepository.GetListByUserAsync(userId, ct);
            return campaigns.Select(MapToDto);
        }

        public async Task<IEnumerable<CampaignDto>> GetByGameAsync(
            Guid gameId, Guid userId, CancellationToken ct = default)
        {
            var campaigns = await _campaignRepository.GetListByGameAsync(gameId, userId, ct);
            return campaigns.Select(MapToDto);
        }

        public async Task<CampaignDto?> GetByIdAsync(
            Guid id, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdWithDetailsAsync(id, ct);
            if (campaign == null) return null;

            var isMember = campaign.CreatorId == userId ||
                campaign.Members.Any(m =>
                    m.UserId == userId &&
                    m.Status == CampaignMemberStatus.Accepted);

            if (!isMember)
                throw new UnauthorizedAccessException("Não tens acesso a esta campanha.");

            return MapToDtoWithDetails(campaign, userId);
        }

        public async Task<CampaignDto> CreateAsync(
            CreateCampaignDto dto, Guid userId, CancellationToken ct = default)
        {
            var game = await _gameRepository.GetByIdAsync(dto.GameId, ct);
            if (game == null)
                throw new KeyNotFoundException("Jogo não encontrado.");
            ContentFilter.Require(dto.Name, dto.Notes);

            var campaign = new Campaign(dto.Name, dto.GameId, userId);

            if (!string.IsNullOrWhiteSpace(dto.Notes))
                campaign.UpdateNotes(dto.Notes);

            await _campaignRepository.AddAsync(campaign, ct);

            var creatorMember = new CampaignMember(campaign.Id, userId, isCreator: true);
            await _campaignRepository.AddMemberAsync(creatorMember, ct);

            await _campaignRepository.SaveChangesAsync(ct);

            _logger.LogInformation(
                "✅ Campanha criada: {Name} (Id: {Id}) por {UserId}", campaign.Name, campaign.Id, userId);

            var created = await _campaignRepository.GetByIdWithDetailsAsync(campaign.Id, ct);
            return MapToDtoWithDetails(created!, userId);
        }

        public async Task UpdateAsync(
            Guid id, UpdateCampaignDto dto, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(id, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            await AssertIsMemberAsync(campaign, userId);
            ContentFilter.Require(dto.Name, dto.Notes);

            campaign.UpdateName(dto.Name);
            campaign.UpdateNotes(dto.Notes);

            await _campaignRepository.SaveChangesAsync(ct);
        }

        public async Task CompleteAsync(Guid id, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(id, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            AssertIsManager(campaign, userId);
            campaign.Complete();
            await _campaignRepository.SaveChangesAsync(ct);
        }

        public async Task AbandonAsync(Guid id, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(id, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            AssertIsManager(campaign, userId);
            campaign.Abandon();
            await _campaignRepository.SaveChangesAsync(ct);
        }

        public async Task DeleteAsync(Guid id, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(id, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            AssertIsManager(campaign, userId);

            await _campaignRepository.DeleteAsync(id, ct);
            await _campaignRepository.SaveChangesAsync(ct);
        }

        /* ── Membros ─────────────────────────────────────────────────────── */

        public async Task InviteMemberAsync(
            Guid campaignId, Guid targetUserId, Guid requesterId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(campaignId, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            await AssertIsMemberAsync(campaign, requesterId);
            campaign.EnsureOpenForNewEntries();

            var target = await _userRepository.GetByIdAsync(targetUserId, ct);
            if (target == null) throw new KeyNotFoundException("Utilizador não encontrado.");


            var existing = await _campaignRepository.GetMemberAsync(campaignId, targetUserId, ct);
            if (existing != null)
            {
                var activeStatuses = new[] { CampaignMemberStatus.Pending, CampaignMemberStatus.Accepted };
                if (activeStatuses.Contains(existing.Status))
                    throw new InvalidOperationException("Este utilizador já foi convidado ou já é membro.");
            }

            // Only the inviter's accepted friends (a block ends the friendship), and no block with any accepted or invited member.
            if (targetUserId == requesterId || !await _friendships.ExistsAcceptedAsync(requesterId, targetUserId, ct))
                throw new ArgumentException("Só podes convidar amigos com amizade aceite.");
            var present = campaign.Members.Where(m => m.Status is CampaignMemberStatus.Accepted or CampaignMemberStatus.Pending).Select(m => m.UserId).Append(campaign.CreatorId);
            if (await _community.AnyBlockWithAsync(targetUserId, present, ct))
                throw new ArgumentException(CannotInvite);

            var member = new CampaignMember(campaignId, targetUserId, isCreator: false);
            await _campaignRepository.AddMemberAsync(member, ct);
            await _campaignRepository.SaveChangesAsync(ct);

            // ── Notificação push ao utilizador convidado ───────────────────
            if (target.PushTokenFor(NotificationKind.Invitations) is string inviteToken)
            {
                var requester = await _userRepository.GetByIdAsync(requesterId, ct);
                await _notificationService.NotifyCampaignInviteAsync(
                    inviteToken,
                    campaign.Name,
                    requester?.UserName ?? "Alguém",
                    ct);
            }

            _logger.LogInformation(
                "📩 Convite enviado: campanha {CampaignId} → utilizador {TargetId}", campaignId, targetUserId);
        }

        public async Task RespondInviteAsync(
            Guid campaignId, Guid userId, bool accept, CancellationToken ct = default)
        {
            var member = await _campaignRepository.GetMemberAsync(campaignId, userId, ct);
            if (member == null) throw new KeyNotFoundException("Convite não encontrado.");

            if (member.Status != CampaignMemberStatus.Pending)
                throw new InvalidOperationException("Já respondeste a este convite.");

            // Declining is always possible; accepting is refused while a block exists with any accepted member, or once the campaign is closed.
            if (accept)
            {
                var members = await _campaignRepository.GetMembersAsync(campaignId, ct);
                var campaignRow = await _campaignRepository.GetByIdForUpdateAsync(campaignId, ct) ?? throw new KeyNotFoundException("Campanha não encontrada.");
                campaignRow.EnsureOpenForNewEntries();
                var accepted = members.Where(m => m.Status == CampaignMemberStatus.Accepted && m.UserId != userId).Select(m => m.UserId).Append(campaignRow.CreatorId);
                if (await _community.AnyBlockWithAsync(userId, accepted, ct))
                    throw new InvalidOperationException(CannotAccept);
            }

            if (accept) member.Accept();
            else member.Decline();

            await _campaignRepository.SaveChangesAsync(ct);

            // ── Notificação ao criador da campanha ─────────────────────────
            if (accept)
            {
                var campaign = await _campaignRepository.GetByIdForUpdateAsync(campaignId, ct);
                if (campaign != null)
                {
                    var creator = await _userRepository.GetByIdAsync(campaign.CreatorId, ct);
                    var responder = await _userRepository.GetByIdAsync(userId, ct);

                    if (creator?.PushTokenFor(NotificationKind.Invitations) is string creatorToken)
                    {
                        await _notificationService.SendAsync(
                            creatorToken,
                            title: "🎉 Convite aceite!",
                            body: User.IsDeletedMarker(campaign.Name) ? $"{responder?.UserName ?? "Alguém"} aceitou o convite para uma campanha."
                                : $"{responder?.UserName ?? "Alguém"} aceitou o convite para \"{campaign.Name}\".",
                            ct: ct);
                    }
                }
            }
        }

        public async Task RemoveMemberAsync(
            Guid campaignId, Guid targetUserId, Guid requesterId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(campaignId, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            AssertIsManager(campaign, requesterId);

            if (targetUserId == campaign.CreatorId)
                throw new InvalidOperationException("Quem gere a campanha não pode ser removido.");

            var member = await _campaignRepository.GetMemberAsync(campaignId, targetUserId, ct);
            if (member == null) throw new KeyNotFoundException("Membro não encontrado.");

            member.Remove();
            await _campaignRepository.SaveChangesAsync(ct);

            // ── Notificação ao utilizador removido ─────────────────────────
            var target = await _userRepository.GetByIdAsync(targetUserId, ct);
            if (target != null && !string.IsNullOrWhiteSpace(target.ExpoPushToken))
            {
                await _notificationService.SendAsync(
                    target.ExpoPushToken,
                    title: "ℹ️ Removido de campanha",
                    body: User.IsDeletedMarker(campaign.Name) ? "Foste removido de uma campanha." : $"Foste removido da campanha \"{campaign.Name}\".",
                    ct: ct);
            }
        }

        public async Task LeaveCampaignAsync(
            Guid campaignId, Guid userId, CancellationToken ct = default)
        {
            // Atomic with a manager change (CampaignRepository.LeaveAsync locks the campaign row first).
            switch (await _campaignRepository.LeaveAsync(campaignId, userId, ct))
            {
                case CampaignLeaveOutcome.NotFound: throw new KeyNotFoundException("Campanha não encontrada.");
                case CampaignLeaveOutcome.IsManager: throw new InvalidOperationException("Quem gere a campanha não pode sair. Pode concluí-la ou abandoná-la.");
                case CampaignLeaveOutcome.NotMember: throw new KeyNotFoundException("Não és membro desta campanha.");
            }
        }

        /* ── Partidas ─────────────────────────────────────────────────────── */

        public async Task AddMatchAsync(
            Guid campaignId, AddMatchToCampaignDto dto, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(campaignId, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            await AssertIsMemberAsync(campaign, userId);
            campaign.EnsureOpenForNewEntries();

            var match = await _matchRepository.GetByIdAsync(dto.MatchId, ct);
            if (match == null) throw new KeyNotFoundException("Partida não encontrada.");

            var existing = await _campaignRepository.GetCampaignMatchAsync(campaignId, dto.MatchId, ct);
            if (existing != null)
                throw new InvalidOperationException("Esta partida já está associada a esta campanha.");

            MatchService.RequireParticipant(match, userId);
            if (match.GameId != campaign.GameId) throw new ArgumentException("A partida tem de ser do jogo da campanha.");
            ContentFilter.Require(dto.SessionTitle);
            var campaignMatch = new CampaignMatch(campaignId, dto.MatchId, dto.SessionNumber, dto.SessionTitle);
            await _campaignRepository.AddCampaignMatchAsync(campaignMatch, ct);
            await _campaignRepository.SaveChangesAsync(ct);
        }

        public async Task UpdateEncounterAsync(
            Guid campaignId, Guid matchId, UpdateCampaignEncounterDto dto, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(campaignId, ct)
                ?? throw new KeyNotFoundException("Campanha não encontrada.");
            await AssertIsMemberAsync(campaign, userId);
            var encounter = await _campaignRepository.GetCampaignMatchAsync(campaignId, matchId, ct)
                ?? throw new KeyNotFoundException("Encontro não encontrado.");
            // Whoever manages the campaign, or whoever registered the match.
            if (campaign.CreatorId != userId)
            {
                var match = await _matchRepository.GetByIdAsync(matchId, ct) ?? throw new KeyNotFoundException("Partida não encontrada.");
                if (match.CreatorId != userId) throw new UnauthorizedAccessException("Só quem gere a campanha ou registou a partida pode corrigir o encontro.");
            }
            ContentFilter.Require(dto.SessionTitle);
            encounter.UpdateSession(encounter.SessionNumber, string.IsNullOrWhiteSpace(dto.SessionTitle) ? null : dto.SessionTitle);
            await _campaignRepository.SaveChangesAsync(ct);
        }

        public async Task RemoveMatchAsync(
            Guid campaignId, Guid matchId, Guid userId, CancellationToken ct = default)
        {
            var campaign = await _campaignRepository.GetByIdForUpdateAsync(campaignId, ct);
            if (campaign == null) throw new KeyNotFoundException("Campanha não encontrada.");

            await AssertIsMemberAsync(campaign, userId);

            // Whoever manages may take any match out; any other member only one they played.
            if (campaign.CreatorId != userId)
            {
                var match = await _matchRepository.GetByIdAsync(matchId, ct)
                    ?? throw new KeyNotFoundException("Partida não encontrada.");
                MatchService.RequireParticipant(match, userId);
            }

            await _campaignRepository.RemoveCampaignMatchAsync(campaignId, matchId, ct);
            await _campaignRepository.SaveChangesAsync(ct);
        }

        /* ── Diário ──────────────────────────────────────────────────────── */

        public async Task<JournalEntryDto> UpsertJournalEntryAsync(
            Guid matchId, UpsertJournalEntryDto dto, Guid userId, CancellationToken ct = default)
        {
            // ── Só jogadores que participaram na partida podem avaliar ─────
            var match = await _matchRepository.GetByIdAsync(matchId, ct);
            if (match == null)
                throw new KeyNotFoundException("Partida não encontrada.");

            var isPlayer = match.MatchPlayers.Any(p => p.UserId == userId);
            if (!isPlayer)
                throw new UnauthorizedAccessException(
                    "Só jogadores que participaram nesta partida podem avaliá-la.");

            // Tags are shared with the other participants; notes are private and never filtered.
            ContentFilter.Require(dto.Tags);
            var existing = await _campaignRepository.GetJournalEntryAsync(matchId, userId, ct);

            if (existing != null)
            {
                existing.Update(dto.PersonalRating, dto.Notes, dto.Tags);
                await _campaignRepository.UpdateJournalEntryAsync(existing, ct);
            }
            else
            {
                existing = new MatchJournalEntry(matchId, userId);
                existing.Update(dto.PersonalRating, dto.Notes, dto.Tags);
                await _campaignRepository.AddJournalEntryAsync(existing, ct);
            }

            await _campaignRepository.SaveChangesAsync(ct);

            // ── Recalcular o ranking interno (MeepleBoardScore) do jogo ─────
            // Média de todas as avaliações pessoais (1–10) de todas as partidas
            // deste jogo, escalada para 0–100 (mesma escala do campo).
            if (match.Game != null)
            {
                await _gameRepository.RecomputeMeepleBoardRatingAsync(match.GameId, ct);
            }

            // ── Notificar outros jogadores da partida ──────────────────────
            {
                var evaluator = await _userRepository.GetByIdAsync(userId, ct);
                var gameName = match.Game?.Name ?? "jogo";

                // Tokens dos outros jogadores (excluindo quem avaliou)
                var otherPlayerIds = match.MatchPlayers
                    .Where(p => p.UserId != userId)
                    .Select(p => p.UserId)
                    .ToList();

                var otherTokens = new List<string>();
                foreach (var pid in otherPlayerIds)
                {
                    var player = await _userRepository.GetByIdAsync(pid, ct);
                    if (player?.PushTokenFor(NotificationKind.MatchActivity) is string playerToken)
                        otherTokens.Add(playerToken);
                }

                if (otherTokens.Count > 0)
                {
                    await _notificationService.NotifyJournalEntryAddedAsync(
                        matchId,
                        gameName,
                        evaluator?.UserName ?? "Alguém",
                        otherTokens,
                        ct);
                }

                // Verifica se todos avaliaram e fecha o diário se sim
                // The detached match still contains pre-edit diary objects. Replace its
                // entries with the tracked current ones before checking/closing the diary.
                foreach (var old in match.JournalEntries.Where(e => e.UserId == userId).ToList())
                    match.JournalEntries.Remove(old);
                match.JournalEntries.Add(existing);
                match.TryAutoCloseIfAllEvaluated();
                if (match.JournalStatus == MatchJournalStatus.Closed)
                    await _matchRepository.UpdateAsync(match, ct);

                await _matchRepository.SaveChangesAsync(ct);
            }

            return MapJournalEntryToDto(existing, userId);
        }

        public async Task<IEnumerable<JournalEntryDto>> GetJournalEntriesAsync(
            Guid matchId, Guid userId, CancellationToken ct = default)
        {
            var match = await _matchRepository.GetByIdAsync(matchId, ct) ?? throw new KeyNotFoundException("Partida não encontrada.");
            MatchService.RequireParticipant(match, userId);
            var entries = await _campaignRepository.GetJournalEntriesForMatchAsync(matchId, ct);
            return entries.Select(e => MapJournalEntryToDto(e, userId));
        }

        public async Task<JournalEntryDto> AddJournalPhotoAsync(
            Guid matchId, Guid userId, Stream fileStream, string fileName, CancellationToken ct = default)
        {
            // ── Mesma regra do UpsertJournalEntryAsync: só jogadores da partida ──
            var match = await _matchRepository.GetByIdAsync(matchId, ct);
            if (match == null)
                throw new KeyNotFoundException("Partida não encontrada.");

            if (!match.MatchPlayers.Any(p => p.UserId == userId))
                throw new UnauthorizedAccessException(
                    "Só jogadores que participaram nesta partida podem adicionar fotos.");

            var entry = await _campaignRepository.GetJournalEntryAsync(matchId, userId, ct);
            var isNew = entry == null;
            entry ??= new MatchJournalEntry(matchId, userId);

            if (entry.PhotoUrls.Count >= MaxPhotosPerJournalEntry)
                throw new InvalidOperationException(
                    $"Só podes ter até {MaxPhotosPerJournalEntry} fotos por partida.");

            // Identifying metadata (GPS, camera, dates, owner, comments) is removed before anything is stored or served;
            // the pixels and the orientation stay. Only JPEG, PNG and WebP are accepted (what the app sends).
            using var buffer = new MemoryStream();
            await fileStream.CopyToAsync(buffer, ct);
            var clean = PhotoMetadata.Strip(buffer.ToArray());
            using var cleanStream = new MemoryStream(clean.Content);
            var cleanName = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(fileName) ? "photo" : fileName) + "." + (clean.Format == "jpeg" ? "jpg" : clean.Format);

            // Upload primeiro — só grava a entrada se a foto for enviada com sucesso
            var url = await _photoStorageService.UploadAsync(cleanStream, cleanName, ct);
            if (!JournalPhotoReference.IsProtected(url)) throw new InvalidOperationException("O armazenamento não devolveu uma fotografia protegida.");
            entry.AddPhotoUrl(url);

            if (isNew)
                await _campaignRepository.AddJournalEntryAsync(entry, ct);
            else
                await _campaignRepository.UpdateJournalEntryAsync(entry, ct);

            await _campaignRepository.SaveChangesAsync(ct);

            return MapJournalEntryToDto(entry, userId);
        }

        public async Task<JournalEntryDto> RemoveJournalPhotoAsync(
            Guid matchId, Guid userId, string photoUrl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(photoUrl))
                throw new ArgumentException("URL da foto inválido.", nameof(photoUrl));

            var entry = await _campaignRepository.GetJournalEntryAsync(matchId, userId, ct);
            if (entry == null)
                throw new KeyNotFoundException("Ainda não tens uma entrada de diário nesta partida.");

            var match = await _matchRepository.GetByIdAsync(matchId, ct) ?? throw new KeyNotFoundException("Partida não encontrada.");
            MatchService.RequireParticipant(match, userId);
            var storedUrl = entry.PhotoUrls.FirstOrDefault(url => url == photoUrl || JournalPhotoReference.Path(matchId, entry.Id, url) == photoUrl);
            if (storedUrl == null) throw new UnauthorizedAccessException("Esta fotografia não pertence à tua entrada.");
            photoUrl = storedUrl;
            entry.RemovePhotoUrl(photoUrl);
            await _campaignRepository.UpdateJournalEntryAsync(entry, ct);
            await _campaignRepository.SaveChangesAsync(ct);
            await _campaignRepository.RemovePublishedCopiesAsync(entry.Id, photoUrl, ct);

            // Best-effort: se falhar a apagar no Cloudinary, não bloqueia o utilizador
            // (fica só uma imagem órfã no storage — não afeta a app).
            try
            {
                await _photoStorageService.DeleteAsync(photoUrl, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao apagar foto {PhotoUrl} do storage.", photoUrl);
            }

            return MapJournalEntryToDto(entry, userId);
        }

        /* ── Helpers de mapeamento ────────────────────────────────────────── */

        private static CampaignDto MapToDto(Campaign c) => new()
        {
            Id = c.Id,
            Name = c.Name,
            GameId = c.GameId,
            GameName = c.Game?.Name,
            GameImageUrl = c.Game?.ImageUrl,
            CreatorId = c.CreatorId,
            CreatorUserName = c.Creator?.UserName,
            Status = c.Status.ToString(),
            Notes = c.Notes,
            MemberCount = c.Members?.Count(m => m.Status == CampaignMemberStatus.Accepted) ?? 0,
            MatchCount = c.CampaignMatches?.Count ?? 0,
            CreatedAt = c.CreatedAt,
            CompletedAt = c.CompletedAt,
        };

        private static CampaignDto MapToDtoWithDetails(Campaign c, Guid viewerId)
        {
            var dto = MapToDto(c);

            dto.Members = c.Members?.Select(m => new CampaignMemberDto
            {
                UserId = m.UserId,
                UserName = m.User?.UserName ?? "Desconhecido",
                IsCreator = m.IsCreator,
                Status = m.Status.ToString(),
                InvitedAt = m.InvitedAt,
                RespondedAt = m.RespondedAt,
            }).ToList() ?? new();

            dto.Matches = c.CampaignMatches?.Select(cm => new CampaignMatchDto
            {
                Id = cm.Id,
                MatchId = cm.MatchId,
                CanReadJournal = cm.Match?.MatchPlayers.Any(p => p.UserId == viewerId) ?? false,
                CanEdit = c.CreatorId == viewerId || cm.Match?.CreatorId == viewerId,
                CanRemove = c.CreatorId == viewerId || (cm.Match?.MatchPlayers.Any(p => p.UserId == viewerId) ?? false),
                GameName = cm.Match?.Game?.Name,
                MatchDate = cm.Match?.MatchDate ?? DateTime.MinValue,
                SessionNumber = cm.SessionNumber,
                SessionTitle = cm.SessionTitle,
                IsSoloGame = cm.Match?.IsSoloGame ?? false,
                DurationInMinutes = cm.Match?.DurationInMinutes,
                Location = cm.Match?.Location,
                // The entry belongs to the match, not to the campaign, so it counts however the match got here.
                ViewerRated = cm.Match?.JournalEntries?.Any(e => e.UserId == viewerId && e.PersonalRating.HasValue) ?? false,
            })
            .OrderBy(cm => cm.SessionNumber)
            .ThenBy(cm => cm.MatchDate)
            .ToList() ?? new();

            // Média da campanha: todas as avaliações do diário das partidas da campanha (de qualquer participante,
            // oficiais ou não) e, nas partidas sem nenhuma entrada de diário, o valor legado Match.PersonalRating.
            // É própria da campanha e não segue as exclusões da média MeepleBoard.
            var allRatings = c.CampaignMatches?
                .SelectMany(cm =>
                {
                    var match = cm.Match;
                    if (match == null) return Enumerable.Empty<double>();

                    var journalRatings = (match.JournalEntries ?? new List<MatchJournalEntry>())
                        .Where(e => e.PersonalRating.HasValue)
                        .Select(e => (double)e.PersonalRating!.Value);

                    if (journalRatings.Any()) return journalRatings;

                    // Legado: sem entradas de diário, mas com valor antigo em Match
                    return match.PersonalRating.HasValue
                        ? new[] { match.PersonalRating.Value }
                        : Enumerable.Empty<double>();
                })
                .ToList() ?? new List<double>();

            dto.AveragePersonalRating = allRatings.Count > 0 ? allRatings.Average() : null;

            return dto;
        }

        private static JournalEntryDto MapJournalEntryToDto(MatchJournalEntry e, Guid viewerId) => new()
        {
            Id = e.Id,
            UserId = e.UserId,
            UserName = e.User?.UserName ?? "Desconhecido",
            PersonalRating = e.PersonalRating,
            Notes = e.UserId == viewerId ? e.Notes : null,
            Tags = e.Tags,
            UnavailablePhotoCount = e.PhotoUrls.Count(url => !JournalPhotoReference.IsProtected(url)),
            PhotoUrls = e.PhotoUrls.Where(JournalPhotoReference.IsProtected).Select(url => JournalPhotoReference.Path(e.MatchId, e.Id, url)).ToList(),
            CreatedAt = e.CreatedAt,
            UpdatedAt = e.UpdatedAt,
        };

        /* ── Helper de validação ─────────────────────────────────────────── */

        // Management (remove members, complete, abandon, delete) belongs to whoever manages the campaign: Campaign.CreatorId.
        private static void AssertIsManager(Campaign campaign, Guid userId)
        {
            if (campaign.CreatorId != userId)
                throw new UnauthorizedAccessException("Só quem gere a campanha pode fazer isto.");
        }

        private async Task AssertIsMemberAsync(Campaign campaign, Guid userId)
        {
            if (campaign.CreatorId == userId) return;

            var member = await _campaignRepository.GetMemberAsync(campaign.Id, userId);
            if (member == null || member.Status != CampaignMemberStatus.Accepted)
                throw new UnauthorizedAccessException("Não és membro desta campanha.");
        }
    }
}
