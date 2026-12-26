using MeepleBoard.Domain.Enums;
using System.ComponentModel.DataAnnotations;

namespace MeepleBoard.Services.DTOs
{
    /// <summary>
    /// DTO para representar um usuário no MeepleBoard.
    /// </summary>
    public class UserDto
    {
        public Guid Id { get; set; }

        [Required(ErrorMessage = "O nome de utilizador é obrigatório.")]
        [MaxLength(100, ErrorMessage = "O nome de utilizador deve ter no máximo 100 caracteres.")]
        public string UserName { get; set; } = string.Empty;

        [Required(ErrorMessage = "O email é obrigatório.")]
        [EmailAddress(ErrorMessage = "O email deve ser válido.")]
        [MaxLength(150, ErrorMessage = "O email deve ter no máximo 150 caracteres.")]
        public string Email { get; set; } = string.Empty;

        [Url(ErrorMessage = "A URL da imagem de perfil não é válida.")]
        public string? ProfilePictureUrl { get; set; }

        [Range(0, int.MaxValue, ErrorMessage = "O total de jogos jogados não pode ser negativo.")]
        public int TotalGamesPlayed { get; set; } = 0;

        [Range(0, int.MaxValue, ErrorMessage = "O total de vitórias não pode ser negativo.")]
        public int TotalWins { get; set; } = 0;
        public int TotalLosses { get; set; }
        public int TotalDraws { get; set; }
        public int KnownResultMatches { get; set; }
        public int MatchesWithoutResult { get; set; }
        public int LegacyResultMatches { get; set; }
        public double? WinRate { get; set; }

        /// <summary>
        /// Quem pode ver a coleção de jogos deste utilizador (Private, FriendsOnly, Public).
        /// </summary>
        public LibraryPrivacy LibraryPrivacy { get; set; } = LibraryPrivacy.Public;

        /// <summary>Whether the user's matches may count towards community duration statistics (off by default).</summary>
        public bool ContributesDurationStats { get; set; }

        /// <summary>NOT01: the kinds of push notification this person receives.</summary>
        public bool NotifyInvitations { get; set; } = true;
        public bool NotifyFriendRequests { get; set; } = true;
        public bool NotifyMatchActivity { get; set; } = true;
    }

    /// <summary>NOT01: the kinds to change (null keeps the current choice).</summary>
    public class UpdateNotificationPreferencesDto
    {
        public bool? Invitations { get; set; }
        public bool? FriendRequests { get; set; }
        public bool? MatchActivity { get; set; }
    }

    /// <summary>Turns the authenticated user's contribution to community duration statistics on or off.</summary>
    public class UpdateDurationSharingDto
    {
        public bool Enabled { get; set; }
    }

    /// <summary>DTO usado para o utilizador autenticado alterar a privacidade da sua coleção.</summary>
    public class UpdateLibraryPrivacyDto
    {
        public LibraryPrivacy LibraryPrivacy { get; set; }
    }
}