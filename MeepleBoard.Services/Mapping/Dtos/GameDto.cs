using System.ComponentModel.DataAnnotations;
namespace MeepleBoard.Services.DTOs
{
    /// <summary>
    /// DTO que representa os dados completos de um jogo na MeepleBoard.
    /// Inclui dados locais e dados importados do BGG.
    /// </summary>
    public class GameDto
    {
        // 📌 Dados Locais
        public Guid Id { get; set; }
        [Required(ErrorMessage = "O nome do jogo é obrigatório.")]
        [MaxLength(150, ErrorMessage = "O nome do jogo deve ter no máximo 150 caracteres.")]
        public string Name { get; set; } = string.Empty;
        [Required(ErrorMessage = "A descrição do jogo é obrigatória.")]
        [MaxLength(1000, ErrorMessage = "A descrição deve ter no máximo 1000 caracteres.")]
        public string Description { get; set; } = string.Empty;
        [Required(ErrorMessage = "A imagem é obrigatória.")]
        [Url(ErrorMessage = "A URL da imagem não é válida.")]
        public string ImageUrl { get; set; } = string.Empty;
        public bool IsApproved { get; set; }
        public bool SupportsSoloMode { get; set; }
        [Range(0, int.MaxValue, ErrorMessage = "O total de partidas não pode ser negativo.")]
        public int TotalMatches { get; set; }
        [Range(0, 100, ErrorMessage = "O score deve estar entre 0 e 100.")]
        public int? MeepleBoardScore { get; set; }
        /// <summary>Ratings and distinct people behind the MeepleBoard rating (official matches, one per experience).</summary>
        public int MeepleBoardRatingsCount { get; set; }
        public int MeepleBoardRaters { get; set; }
        /// <summary>Position in the MeepleBoard ranking; games with the same mean share it. Only in ranking responses.</summary>
        public int? MeepleBoardRank { get; set; }
        /// <summary>
        /// Só preenchido na resposta do ranking PESSOAL (/game/rankings/mine) —
        /// a média das TUAS avaliações deste jogo, não misturada com a dos outros.
        /// </summary>
        public double? PersonalAverageRating { get; set; }
        public List<MatchDto> Matches { get; set; } = new();
        public List<GameDto> Expansions { get; set; } = new();
        public bool IsExpansion { get; set; }
        public Guid? BaseGameId { get; set; }
        // 🌍 Dados importados do BGG
        [Range(1, int.MaxValue, ErrorMessage = "O ID do BGG deve ser um número positivo.")]
        public int? BggId { get; set; }
        [Range(1, int.MaxValue, ErrorMessage = "O ranking deve ser positivo.")]
        public int? BggRanking { get; set; }
        [Range(0, 10, ErrorMessage = "A nota deve estar entre 0 e 10.")]
        public double? AverageRating { get; set; }
        /// <summary>
        /// Número de pessoas que avaliaram o jogo no BGG — usado como medida de
        /// "quão conhecido" o jogo é, melhor do que a nota média sozinha.
        /// </summary>
        [Range(0, int.MaxValue, ErrorMessage = "O número de avaliações não pode ser negativo.")]
        public int? UsersRatedCount { get; set; }
        [Range(1000, 2100, ErrorMessage = "Ano de publicação inválido.")]
        public int? YearPublished { get; set; }
        public int? BaseGameBggId { get; set; }
        // ─── Dados de jogadores ───────────────────────────────────────────────
        /// <summary>
        /// Número mínimo de jogadores.
        /// </summary>
        public int? MinPlayers { get; set; }
        /// <summary>
        /// Número máximo de jogadores.
        /// </summary>
        public int? MaxPlayers { get; set; }
        /// <summary>
        /// Complexidade média do jogo (weight do BGG, 1-5).
        /// </summary>
        public double? AverageWeight { get; set; }
        /// <summary>Duração mínima e máxima em minutos, do BGG. Null quando o BGG não tem o dado.</summary>
        public int? MinPlayTime { get; set; }
        public int? MaxPlayTime { get; set; }
        /// <summary>Idade mínima recomendada, do BGG. Null quando o BGG não tem o dado.</summary>
        public int? MinAge { get; set; }
        /// <summary>Tempo de jogo indicado pelo BGG (só na leitura do BGG; usado quando faltam mínimo e máximo).</summary>
        public int? PlayingTime { get; set; }
        /// <summary>
        /// Indica se o jogo é cooperativo.
        /// Determinado pela mecânica "Cooperative Game" no BGG.
        /// </summary>
        public bool IsCooperative { get; set; }
        /// <summary>Detetado no BGG (mecânica Legacy/Campaign, ou categoria "Campaign Games").</summary>
        public bool SupportsCampaign { get; set; }
        // ─────────────────────────────────────────────────────────────────────
        public List<string> Categories { get; set; } = new();
        /// <summary>BGG mechanics, designers and publishers, original English names (translation is suspended).</summary>
        public List<string> Mechanics { get; set; } = new();
        public List<string> Designers { get; set; } = new();
        public List<string> Publishers { get; set; } = new();
        /// <summary>Raw answers to BGG's «suggested_numplayers» poll (one row per player count, "N+" included).</summary>
        public List<MeepleBoard.Domain.Entities.BggPlayerVote> PlayerVotes { get; set; } = new();
        /// <summary>Conclusions with the October rules (≥10 votes; Best strict majority; Best + Recommended &gt; Not); empty = none.</summary>
        public List<string> BestPlayers { get; set; } = new();
        public List<string> RecommendedPlayers { get; set; } = new();
        /// <summary>Votes in the player-count poll; null when the game has not been read from BGG since these data exist.</summary>
        public int? PlayerPollVotes { get; set; }
        /// <summary>Carried from the BGG reading to the import (ids kept); not sent to the app.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public MeepleBoard.Domain.Entities.BggLinks? BggLinks { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public MeepleBoard.Domain.Entities.BggOtherPolls? BggOtherPolls { get; set; }
    }
}