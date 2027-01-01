using System.ComponentModel.DataAnnotations;

namespace MeepleBoard.Services.DTOs
{
    public class MatchDto
    {
        /// <summary>True when a repeated create request returned the match already saved (idempotency); never serialized.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Replayed { get; set; }

        /// <summary>When the match was registered (e.g. a forgotten match registered after its session ended).</summary>
        public DateTime CreatedAt { get; set; }

        public Guid Id { get; init; } = Guid.NewGuid();
        public Guid? CreatorId { get; init; }

        [Required(ErrorMessage = "A data da partida é obrigatória.")]
        [DataType(DataType.DateTime)]
        [PastDate(ErrorMessage = "A data da partida não pode estar no futuro.")]
        public DateTime MatchDate { get; init; }

        [Required(ErrorMessage = "O ID do jogo é obrigatório.")]
        [NotEqualToEmptyGuid(ErrorMessage = "O ID do jogo deve ser válido.")]
        public Guid GameId { get; init; }

        [Required(ErrorMessage = "O nome do jogo é obrigatório.")]
        [MaxLength(150, ErrorMessage = "O nome do jogo deve ter no máximo 150 caracteres.")]
        public string GameName { get; init; } = string.Empty;

        /// <summary>URL da imagem do jogo — para mostrar na app.</summary>
        public string? GameImageUrl { get; init; }

        [WinnerRequiredIfNotSolo(ErrorMessage = "O vencedor é obrigatório para partidas multiplayer.")]
        [NotEqualToEmptyGuid(ErrorMessage = "O ID do vencedor deve ser válido.")]
        public Guid? WinnerId { get; init; }

        [MaxLength(100, ErrorMessage = "O nome do vencedor deve ter no máximo 100 caracteres.")]
        public string? WinnerName { get; init; }

        public bool IsSoloGame { get; init; } = false;
        public string? GameMode { get; init; }
        public string? Result { get; init; }
        public List<Guid>? ResultPlayerIds { get; init; }
        public bool? SharedVictoryAllowed { get; init; }
        public string ResultSource => Result == null ? "Legacy" : "Explicit";
        public List<Guid> WinnerIds { get; init; } = new();


        [Range(0, int.MaxValue, ErrorMessage = "A duração da partida não pode ser negativa.")]
        public int? DurationInMinutes { get; init; }

        /// <summary>"Measured", "Estimated", "Unknown", or null for matches recorded before the question existed.</summary>
        public string? DurationMethod { get; init; }

        [MaxLength(200, ErrorMessage = "O local da partida deve ter no máximo 200 caracteres.")]
        public string? Location { get; init; }

        [MaxLength(500, ErrorMessage = "O resumo do placar deve ter no máximo 500 caracteres.")]
        public string? ScoreSummary { get; init; }

        [MinLength(1, ErrorMessage = "A partida deve ter pelo menos um jogador.")]
        public List<MatchPlayerDto> Players { get; init; } = new();

        /// <summary>Expansions used in this match (EXP01); empty when none were indicated, as in older matches.</summary>
        public List<MatchExpansionDto> Expansions { get; set; } = new();

        /// <summary>The session the match was registered in, if any (who may be added: its accepted participants).</summary>
        public Guid? GameSessionId { get; set; }

        /// <summary>On the detail only: the campaign the match belongs to, if any (who may be added: its members).</summary>
        public Guid? CampaignId { get; set; }

        /// <summary>On update only: the expansions as they should be; null leaves them as they are.</summary>
        public List<Guid>? ExpansionIds { get; init; }

        /// <summary>On update only: expansions not imported yet, by BGG id, added to <see cref="ExpansionIds"/>.</summary>
        public List<int>? ExpansionBggIds { get; init; }

        /// <summary>The viewer chose «Avaliar depois» and has not rated yet («por avaliar»).</summary>
        public bool RatingDeferred { get; set; }

        // ── Diário de partida ────────────────────────────────────────────────

        [Range(0, 10, ErrorMessage = "O rating deve ser entre 0 e 10.")]
        public double? PersonalRating { get; set; }

        [MaxLength(2000)]
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Notes { get; init; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? PersonalNotes { get; set; }

        [MaxLength(500)]
        public string? Tags { get; set; }

        // ── Estado do diário ─────────────────────────────────────────────────

        public string JournalStatus { get; init; } = "Open";
        public DateTime? ClosedAt { get; init; }

        // ── Modo oficial / não oficial ───────────────────────────────────────

        public bool IsOfficialMode { get; init; } = true;

        [MaxLength(500)]
        public string? UnofficialModeJustification { get; init; }
    }

    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public class NotEqualToEmptyGuidAttribute : ValidationAttribute
    {
        public override bool IsValid(object? value)
        {
            if (value is Guid guidValue) return guidValue != Guid.Empty;
            return true;
        }
    }

    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public class PastDateAttribute : ValidationAttribute
    {
        public override bool IsValid(object? value)
        {
            if (value == null) return true;
            // ✅ Margem de 1 minuto para latência de rede e fusos horários
            if (value is DateTime dateValue) return dateValue <= DateTime.UtcNow.AddMinutes(1);
            return false;
        }
    }

    [AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
    public class WinnerRequiredIfNotSoloAttribute : ValidationAttribute
    {
        protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
        {
            if (validationContext?.ObjectInstance is not MatchDto matchDto)
                return ValidationResult.Success;

            if (matchDto.Result == null && !matchDto.IsSoloGame && (value == null || (value is Guid guidValue && guidValue == Guid.Empty)))
                return new ValidationResult(ErrorMessage);

            return ValidationResult.Success;
        }
    }
}