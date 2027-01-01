using System.ComponentModel.DataAnnotations;

namespace MeepleBoard.Services.Mapping.Dtos
{
    public class CreateMatchDto
    {
        /// <summary>
        /// Idempotency key: one per draft, the same in every attempt to save it. A repeat returns the match already saved;
        /// the same key with other data is refused (409). Absent in older clients.
        /// </summary>
        public Guid? ClientRequestId { get; init; }

        [Required(ErrorMessage = "O ID do jogo é obrigatório.")]
        public Guid GameId { get; init; }

        [Required(ErrorMessage = "O nome do jogo é obrigatório.")]
        [MaxLength(150)]
        public string GameName { get; init; } = string.Empty;

        /// <summary>Se preenchido, este match pertence a uma sessão de jogo.</summary>
        public Guid? GameSessionId { get; init; }

        /// <summary>Se preenchido, este match pertence a uma sessão de campanha.</summary>
        public Guid? CampaignSessionId { get; init; }

        /// <summary>
        /// Campaign encounter registration (outside sessions): the players are accepted members of this campaign, with or
        /// without friendship. It only validates who plays; associating the match with the campaign stays a separate request.
        /// </summary>
        public Guid? CampaignId { get; init; }

        /// <summary>
        /// P2: register a campaign encounter — the match and its place in the campaign (CampaignId) are stored together,
        /// in this one request. Without it, CampaignId only validates who plays (older clients add the match afterwards).
        /// </summary>
        public bool? AddToCampaign { get; init; }

        /// <summary>«Título do encontro» (optional), with AddToCampaign.</summary>
        [MaxLength(200)]
        public string? CampaignSessionTitle { get; init; }

        [Required(ErrorMessage = "A data da partida é obrigatória.")]
        public DateTime MatchDate { get; init; }

        public Guid? WinnerId { get; init; }

        public bool IsSoloGame { get; init; }
        public string? GameMode { get; init; }
        public string? Result { get; init; }
        public List<Guid>? ResultPlayerIds { get; init; }
        public bool? SharedVictoryAllowed { get; init; }


        public int? DurationInMinutes { get; init; }

        /// <summary>"Measured", "Estimated", "Unknown" («Não sei») or "Pending" («por indicar»); absent from older clients.</summary>
        public string? DurationMethod { get; init; }

        public string? Location { get; init; }

        public string? ScoreSummary { get; init; }

        [Required]
        [MinLength(1, ErrorMessage = "A partida deve ter pelo menos um jogador.")]
        public List<Guid> PlayerIds { get; init; } = new();

        /// <summary>Pontuações opcionais dos participantes; pedidos antigos podem omitir.</summary>
        public List<CreateMatchPlayerScoreDto>? PlayerScores { get; init; }

        /// <summary>True exige uma pontuação por jogador; false não aceita valores. Omissão mantém pedidos antigos sem pontuação.</summary>
        public bool? ScoresEnabled { get; init; }

        // ── Diário de partida ────────────────────────────────────────────────

        /// <summary>
        /// Avaliação pessoal desta partida (0–10, escala BGG).
        /// A média de todas as partidas dá a avaliação pessoal do utilizador para o jogo.
        /// Obrigatória, exceto com RatingDeferred (validado no serviço).
        /// </summary>
        [Range(0, 10, ErrorMessage = "O rating deve estar entre 0 e 10.")]
        public double? PersonalRating { get; init; }

        /// <summary>«Avaliar depois» (C5): no rating now; the match waits in the pending ratings. Absent in older clients.</summary>
        public bool? RatingDeferred { get; init; }

        /// <summary>Expansions of this game used in the match (EXP01). Absent or empty: none indicated.</summary>
        public List<Guid>? ExpansionIds { get; init; }

        /// <summary>Expansions not imported yet, by BGG id (listed by BGG for this game); imported when the match is saved.</summary>
        public List<int>? ExpansionBggIds { get; init; }

        /// <summary>Notas livres sobre a partida.</summary>
        [MaxLength(2000)]
        public string? Notes { get; init; }

        /// <summary>Tags separadas por vírgula.</summary>
        [MaxLength(500)]
        public string? Tags { get; init; }

        // ── Modo oficial / não oficial ───────────────────────────────────────

        /// <summary>
        /// Justificação para usar um modo não disponível no BGG.
        /// Se preenchido, a partida é marcada como não oficial
        /// e não conta para rankings nem ratings.
        /// </summary>
        [MaxLength(500)]
        public string? UnofficialModeJustification { get; init; }
    }

    public class CreateMatchPlayerScoreDto
    {
        public Guid UserId { get; init; }
        public int? Score { get; init; }
    }
}
