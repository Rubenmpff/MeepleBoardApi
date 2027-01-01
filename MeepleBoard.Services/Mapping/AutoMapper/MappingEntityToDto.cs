using AutoMapper;
using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Enums;
using MeepleBoard.Services.DTOs;

namespace MeepleBoard.Services.Mapping.AutoMapper
{
    public class MappingEntityToDto : Profile
    {
        public MappingEntityToDto()
        {
            // --- MatchPlayer ---
            CreateMap<MatchPlayer, MatchPlayerDto>()
                .ForMember(d => d.MatchId, o => o.MapFrom(s => s.MatchId))
                .ForMember(d => d.UserId, o => o.MapFrom(s => s.UserId))
                .ForMember(d => d.UserName, o => o.MapFrom(s => s.User != null ? s.User.UserName : "Jogador Desconhecido"))
                .ForMember(d => d.Score, o => o.MapFrom(s => s.Score))
                .ForMember(d => d.IsWinner, o => o.MapFrom(s => s.IsWinner))
                .ForMember(d => d.RankPosition, o => o.MapFrom(s => s.RankPosition));

            // --- Match ---
            CreateMap<Match, MatchDto>()
                .ForMember(d => d.WinnerIds, o => o.MapFrom(s => s.MatchPlayers.Where(p => p.Outcome == "Win").Select(p => p.UserId)))
                .ForMember(d => d.ResultPlayerIds, o => o.MapFrom(s => s.GameMode == "COMPETITIVE" ? s.MatchPlayers.Where(p => p.Outcome == s.Result && (s.Result == "Win" || s.Result == "Draw")).Select(p => p.UserId).ToList() : new List<Guid>()))
                .ForMember(d => d.GameImageUrl, o => o.MapFrom(s => s.Game != null ? s.Game.ImageUrl : null))
                .ForMember(d => d.GameName, o => o.MapFrom(s => s.Game != null ? s.Game.Name : "Jogo Desconhecido"))
                .ForMember(d => d.WinnerName, o => o.MapFrom(s => s.Winner != null ? s.Winner.UserName : null))
                .ForMember(d => d.Players, o => o.MapFrom(s => s.MatchPlayers))
                // Filled by MatchService (separate read) and, for the viewer, from their diary.
                .ForMember(d => d.Expansions, o => o.Ignore())
                .ForMember(d => d.ExpansionIds, o => o.Ignore())
                .ForMember(d => d.ExpansionBggIds, o => o.Ignore())
                .ForMember(d => d.CampaignId, o => o.Ignore())
                .ForMember(d => d.RatingDeferred, o => o.Ignore())
                // ── Diário de partida ────────────────────────────────────────
                .ForMember(d => d.PersonalRating, o => o.MapFrom(s => s.PersonalRating))
                .ForMember(d => d.Notes, o => o.Ignore())
                .ForMember(d => d.Tags, o => o.MapFrom(s => s.Tags))
                // ── Estado do diário ─────────────────────────────────────────
                .ForMember(d => d.JournalStatus, o => o.MapFrom(s => s.JournalStatus.ToString()))
                .ForMember(d => d.ClosedAt, o => o.MapFrom(s => s.ClosedAt))
                // ── Modo oficial ─────────────────────────────────────────────
                .ForMember(d => d.IsOfficialMode, o => o.MapFrom(s => s.IsOfficialMode))
                .ForMember(d => d.UnofficialModeJustification, o => o.MapFrom(s => s.UnofficialModeJustification));

            // --- User ---
            CreateMap<User, UserDto>();

            // --- UserGameLibrary ---
            CreateMap<UserGameLibrary, UserGameLibraryDto>()
                .ForMember(dest => dest.GameName, opt => opt.MapFrom(src => src.Game != null ? src.Game.Name : "Jogo Desconhecido"))
                .ForMember(dest => dest.GameImageUrl, opt => opt.MapFrom(src => src.Game != null ? src.Game.ImageUrl : null))
                .ForMember(dest => dest.GameId, opt => opt.MapFrom(src => src.GameId))
                .ForMember(dest => dest.BggId, opt => opt.MapFrom(src => src.Game != null ? src.Game.BGGId : null))
                .ForMember(dest => dest.AverageRating, opt => opt.MapFrom(src => src.Game != null ? src.Game.AverageRating : null))
                .ForMember(dest => dest.MinPlayers, opt => opt.MapFrom(src => src.Game != null ? src.Game.MinPlayers : null))
                .ForMember(dest => dest.MaxPlayers, opt => opt.MapFrom(src => src.Game != null ? src.Game.MaxPlayers : null))
                .ForMember(dest => dest.MinPlayTime, opt => opt.MapFrom(src => src.Game != null ? src.Game.MinPlayTime : null))
                .ForMember(dest => dest.MaxPlayTime, opt => opt.MapFrom(src => src.Game != null ? src.Game.MaxPlayTime : null))
                .ForMember(dest => dest.IsExpansion, opt => opt.MapFrom(src => src.Game != null && src.Game.IsExpansion))
                .ForMember(dest => dest.IsCooperative, opt => opt.MapFrom(src => src.Game != null && src.Game.IsCooperative))
                .ForMember(dest => dest.SupportsSoloMode, opt => opt.MapFrom(src => src.Game != null && src.Game.SupportsSoloMode))
                .ForMember(dest => dest.AverageWeight, opt => opt.MapFrom(src => src.Game != null ? src.Game.AverageWeight : null))
                .ForMember(dest => dest.BestPlayers, opt => opt.MapFrom(src => src.Game != null ? src.Game.BggBestPlayerCounts : new List<string>()))
                .ForMember(dest => dest.RecommendedPlayers, opt => opt.MapFrom(src => src.Game != null ? src.Game.BggRecommendedPlayerCounts : new List<string>()))
                .ForMember(dest => dest.PlayerPollVotes, opt => opt.MapFrom(src => src.Game != null ? src.Game.BggPlayerPollVotes : null))
                .ForMember(dest => dest.Categories, opt => opt.MapFrom(src => src.Game != null ? src.Game.BggLinks.Categories.Select(t => t.Name).ToList() : new List<string>()))
                .ForMember(dest => dest.Mechanics, opt => opt.MapFrom(src => src.Game != null ? src.Game.BggLinks.Mechanics.Select(t => t.Name).ToList() : new List<string>()));

            // --- Game ---
            CreateMap<Game, GameDto>()
                .MaxDepth(3) // ⚠️ Game↔Expansions é auto-referencial — limite explícito contra GHSA-rvv3-g6hj-g44x (DoS por recursão descontrolada no AutoMapper)
                .ForMember(dest => dest.IsExpansion, opt => opt.MapFrom(src => src.BaseGameId.HasValue))
                .ForMember(dest => dest.MinPlayers, opt => opt.MapFrom(src => src.MinPlayers))
                .ForMember(dest => dest.MaxPlayers, opt => opt.MapFrom(src => src.MaxPlayers))
                .ForMember(dest => dest.IsCooperative, opt => opt.MapFrom(src => src.IsCooperative))
                .ForMember(dest => dest.SupportsSoloMode, opt => opt.MapFrom(src => src.SupportsSoloMode))
                .ForMember(dest => dest.Categories, opt => opt.MapFrom(src => src.BggLinks.Categories.Select(t => t.Name).ToList()))
                .ForMember(dest => dest.Mechanics, opt => opt.MapFrom(src => src.BggLinks.Mechanics.Select(t => t.Name).ToList()))
                .ForMember(dest => dest.Designers, opt => opt.MapFrom(src => src.BggLinks.Designers.Select(t => t.Name).ToList()))
                .ForMember(dest => dest.Publishers, opt => opt.MapFrom(src => src.BggLinks.Publishers.Select(t => t.Name).ToList()))
                .ForMember(dest => dest.PlayerVotes, opt => opt.MapFrom(src => src.BggPlayerVotes))
                .ForMember(dest => dest.BestPlayers, opt => opt.MapFrom(src => src.BggBestPlayerCounts))
                .ForMember(dest => dest.RecommendedPlayers, opt => opt.MapFrom(src => src.BggRecommendedPlayerCounts))
                .ForMember(dest => dest.PlayerPollVotes, opt => opt.MapFrom(src => src.BggPlayerPollVotes))
                .ForMember(dest => dest.BggLinks, opt => opt.Ignore())
                .ForMember(dest => dest.BggOtherPolls, opt => opt.Ignore());

            // --- GameSessionPlayer ---
            CreateMap<GameSessionPlayer, GameSessionPlayerDto>()
                .ForMember(d => d.UserId, o => o.MapFrom(s => s.UserId))
                .ForMember(d => d.UserName, o => o.MapFrom(s => s.User != null ? s.User.UserName : "Jogador Desconhecido"))
                .ForMember(d => d.IsOrganizer, o => o.MapFrom(s => s.IsOrganizer))
                .ForMember(d => d.Status, o => o.MapFrom(s => s.Status))
                .ForMember(d => d.InvitedAt, o => o.MapFrom(s => SessionUtc(s.InvitedAt)))
                .ForMember(d => d.RespondedAt, o => o.MapFrom(s => SessionUtc(s.RespondedAt)))
                .ForMember(d => d.JoinedAt, o => o.MapFrom(s => SessionUtc(s.JoinedAt)))
                .ForMember(d => d.LeftAt, o => o.MapFrom(s => SessionUtc(s.LeftAt)));

            // --- GameSession ---
            CreateMap<GameSession, GameSessionDto>()
                .ForMember(d => d.OrganizerId, opt => opt.MapFrom(s => s.OrganizerId))
                .ForMember(d => d.OrganizerUserName, opt => opt.MapFrom(s => s.Organizer != null ? s.Organizer.UserName : string.Empty))
                .ForMember(d => d.ScheduledStartDate, opt => opt.MapFrom(s => SessionUtc(s.ScheduledStartDate)))
                .ForMember(d => d.ResponseDeadline, opt => opt.MapFrom(s => SessionUtc(s.ResponseDeadline)))
                .ForMember(d => d.StartDate, opt => opt.MapFrom(s => SessionUtc(s.StartDate)))
                .ForMember(d => d.EndDate, opt => opt.MapFrom(s => SessionUtc(s.EndDate)))
                .ForMember(d => d.AutoCloseAt, opt => opt.MapFrom(s => SessionUtc(s.AutoCloseAt)))
                .ForMember(d => d.LatestCloseAt, opt => opt.MapFrom(s => SessionUtc(s.LatestCloseAt)))
                .ForMember(d => d.CloseTimeChosen, opt => opt.MapFrom(s => s.ClosesAt != null))
                .ForMember(d => d.PlannedGameId, opt => opt.MapFrom(s => s.PlannedGameId))
                .ForMember(d => d.PlannedGameName, opt => opt.MapFrom(s => s.PlannedGame != null ? s.PlannedGame.Name : null))
                .ForMember(d => d.PlannedGameImageUrl, opt => opt.MapFrom(s => s.PlannedGame != null && s.PlannedGame.ImageUrl != "" ? s.PlannedGame.ImageUrl : null))
                .ForMember(d => d.Status, opt => opt.MapFrom(s => s.Status))
                .ForMember(d => d.Players, opt => opt.MapFrom(s => s.Players.Where(p => p.Status != GameSessionInviteStatus.Left && p.Status != GameSessionInviteStatus.Removed)))
                .ForMember(d => d.FormerPlayers, opt => opt.MapFrom(s => s.Players.Where(p => p.Status == GameSessionInviteStatus.Left || p.Status == GameSessionInviteStatus.Removed)))
                .ForMember(d => d.Matches, opt => opt.MapFrom(s => s.Matches))
                .ForMember(d => d.MatchCount, opt => opt.Ignore());
        }
        // SQL datetime2 drops Kind; these session fields are stored in UTC.
        private static DateTime SessionUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
        private static DateTime? SessionUtc(DateTime? value) => value.HasValue ? SessionUtc(value.Value) : null;
    }
}