using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeepleBoard.Domain.Entities
{
    public class Game
    {
        private Game()
        {
            Name = string.Empty;
            Description = string.Empty;
            ImageUrl = string.Empty;
            Matches = new HashSet<Match>();
            Expansions = new HashSet<Game>();
            UserGameLibraries = new HashSet<UserGameLibrary>();
        }

        // ✅ imageUrl agora opcional — alguns jogos no BGG não têm imagem
        public Game(string name, string description, string? imageUrl, bool supportsSoloMode = false)
        {
            Id = Guid.NewGuid();
            Name = ValidateNotEmpty(name, "O nome do jogo é obrigatório.");
            Description = description ?? string.Empty; // descrição pode ser vazia
            ImageUrl = imageUrl ?? string.Empty;        // imagem pode ser nula
            SupportsSoloMode = supportsSoloMode;
            CreatedAt = DateTime.UtcNow;
            Matches = new HashSet<Match>();
            Expansions = new HashSet<Game>();
            UserGameLibraries = new HashSet<UserGameLibrary>();
        }

        [Key]
        public Guid Id { get; private set; }

        [Required]
        [MaxLength(150)]
        public string Name { get; private set; }

        [MaxLength(150)]
        public string? AlternateName { get; private set; }

        [Required]
        [MaxLength(10000)]
        public string Description { get; private set; }

        // ✅ Não é mais [Required] — pode estar vazio se o BGG não tiver imagem
        public string ImageUrl { get; private set; }

        [Range(1000, 2100)]
        public int? YearPublished { get; private set; }

        public int? BGGId { get; private set; }

        public int? BggRanking { get; private set; }

        public bool IsApproved { get; private set; } = false;

        public bool SupportsSoloMode { get; private set; } = false;

        public double? AverageRating { get; private set; }

        /// <summary>
        /// Número de pessoas que avaliaram o jogo no BGG ("usersrated") — a melhor
        /// medida de "quão conhecido" o jogo é (melhor que a nota média, que pode
        /// favorecer jogos obscuros com poucos votos muito altos).
        /// </summary>
        public int? UsersRatedCount { get; private set; }

        public int? MeepleBoardScore { get; private set; }

        /// <summary>Ratings behind <see cref="MeepleBoardScore"/>: one per experience (participant and official match).</summary>
        public int MeepleBoardRatingsCount { get; private set; }

        /// <summary>Distinct people behind those ratings (old ratings without a known author count as one).</summary>
        public int MeepleBoardRaters { get; private set; }

        /// <summary>The ranking needs at least this many ratings from this many distinct people (official matches).</summary>
        public const int RankingMinRatings = 5, RankingMinRaters = 3;

        public int? MinPlayers { get; private set; }

        public int? MaxPlayers { get; private set; }

        public bool IsCooperative { get; private set; } = false;

        // Ficha do BGG: duração (minutos), idade mínima e complexidade (1–5). Null quando o BGG não tem o dado.
        public int? MinPlayTime { get; private set; }

        public int? MaxPlayTime { get; private set; }

        public int? MinAge { get; private set; }

        public double? AverageWeight { get; private set; }

        // ✅ Detetado a partir do BGG (mecânica "Legacy Game"/"Campaign / Battle Card Driven"
        // ou categoria "Campaign Games"). Usado para avisar o utilizador ao criar uma
        // campanha com um jogo que normalmente não é jogado em campanha.
        public bool SupportsCampaign { get; private set; } = false;

        // ─── Comunidade BGG (pedido /thing já existente) ──────────────────────
        // Votos em bruto de «suggested_numplayers» (JSON), as conclusões pelas regras de outubro
        // (listas "3" ou "6,8" ou "4,5,8+", vazias = sem conclusão) e o total de votos da votação.
        // Null em todos = o jogo ainda não foi lido do BGG desde que estes dados existem.
        public string? BggPlayerVotesJson { get; private set; }

        [MaxLength(200)]
        public string? BggBestPlayers { get; private set; }

        [MaxLength(200)]
        public string? BggRecommendedPlayers { get; private set; }

        public int? BggPlayerPollVotes { get; private set; }

        /// <summary>Votações de idade e de dependência da língua, em bruto (JSON).</summary>
        public string? BggOtherPollsJson { get; private set; }

        /// <summary>Categorias, mecânicas, autores e editoras do BGG, com o id e o nome original (JSON).</summary>
        public string? BggLinksJson { get; private set; }

        [NotMapped]
        public List<BggPlayerVote> BggPlayerVotes => BggPlayerPoll.Read(BggPlayerVotesJson, new List<BggPlayerVote>());

        [NotMapped]
        public List<string> BggBestPlayerCounts => BggPlayerPoll.Split(BggBestPlayers);

        [NotMapped]
        public List<string> BggRecommendedPlayerCounts => BggPlayerPoll.Split(BggRecommendedPlayers);

        [NotMapped]
        public BggLinks BggLinks => BggPlayerPoll.Read(BggLinksJson, BggLinks.Empty);

        [NotMapped]
        public BggOtherPolls BggOtherPolls => BggPlayerPoll.Read(BggOtherPollsJson, BggOtherPolls.Empty);

        public DateTime CreatedAt { get; private set; } = DateTime.UtcNow;

        public DateTime? UpdatedAt { get; private set; }

        public virtual ICollection<Game> Expansions { get; private set; }

        public virtual ICollection<Match> Matches { get; private set; }

        [JsonIgnore]
        public virtual ICollection<UserGameLibrary> UserGameLibraries { get; private set; }

        public Guid? BaseGameId { get; private set; }

        [ForeignKey("BaseGameId")]
        public virtual Game? BaseGame { get; private set; }

        public int? BaseGameBggId { get; private set; }

        [NotMapped]
        public bool IsExpansion => BaseGameId.HasValue || BaseGameBggId.HasValue;

        /// <summary>True when this game is an expansion of the given base game (linked by id or by its BGG id).</summary>
        public bool IsExpansionOf(Game baseGame) =>
            Id != baseGame.Id && (BaseGameId == baseGame.Id || (BaseGameBggId.HasValue && BaseGameBggId == baseGame.BGGId));

        // ─── Métodos de atualização ───────────────────────────────────────────

        // ✅ imageUrl agora opcional
        public void UpdateDetails(string name, string description, string? imageUrl, bool supportsSoloMode)
        {
            bool hasChanges = Name != name || Description != description
                || ImageUrl != (imageUrl ?? string.Empty) || SupportsSoloMode != supportsSoloMode;

            if (hasChanges)
            {
                Name = ValidateNotEmpty(name, "O nome do jogo não pode estar vazio.");
                Description = description ?? string.Empty;
                ImageUrl = imageUrl ?? string.Empty;
                SupportsSoloMode = supportsSoloMode;
                SetUpdatedAt();
            }
        }

        public void SetPlayerCount(int? minPlayers, int? maxPlayers)
        {
            if (minPlayers.HasValue && minPlayers < 0)
                throw new ArgumentException("O número mínimo de jogadores não pode ser negativo.");

            if (maxPlayers.HasValue && maxPlayers < 0)
                throw new ArgumentException("O número máximo de jogadores não pode ser negativo.");

            if (minPlayers.HasValue && maxPlayers.HasValue && minPlayers > maxPlayers)
                throw new ArgumentException("O número mínimo de jogadores não pode ser maior que o máximo.");

            bool changed = MinPlayers != minPlayers || MaxPlayers != maxPlayers;
            if (changed)
            {
                MinPlayers = minPlayers;
                MaxPlayers = maxPlayers;

                if (minPlayers.HasValue && minPlayers == 1)
                    SupportsSoloMode = true;

                SetUpdatedAt();
            }
        }

        public void SetCooperative(bool isCooperative)
        {
            if (IsCooperative != isCooperative)
            {
                IsCooperative = isCooperative;
                SetUpdatedAt();
            }
        }

        public void SetSupportsCampaign(bool supportsCampaign)
        {
            if (SupportsCampaign != supportsCampaign)
            {
                SupportsCampaign = supportsCampaign;
                SetUpdatedAt();
            }
        }

        public void ApproveGame()
        {
            if (!IsApproved)
            {
                IsApproved = true;
                SetUpdatedAt();
            }
        }

        public void SetBggId(int? bggId)
        {
            if (bggId.HasValue && bggId < 0)
                throw new ArgumentException("BGGId não pode ser negativo.");

            if (BGGId != bggId)
            {
                BGGId = bggId;
                SetUpdatedAt();
            }
        }

        public void SetBggRanking(int? ranking)
        {
            if (ranking.HasValue && ranking < 0)
                throw new ArgumentException("Ranking do BGG não pode ser negativo.");

            if (BggRanking != ranking)
            {
                BggRanking = ranking;
                SetUpdatedAt();
            }
        }

        public void SetAverageRating(double? rating)
        {
            if (rating.HasValue && (rating < 0 || rating > 10))
                throw new ArgumentException("A nota deve estar entre 0 e 10.");

            if (AverageRating != rating)
            {
                AverageRating = rating;
                SetUpdatedAt();
            }
        }

        public void SetUsersRatedCount(int? count)
        {
            if (count.HasValue && count < 0)
                throw new ArgumentException("O número de avaliações não pode ser negativo.");

            if (UsersRatedCount != count)
            {
                UsersRatedCount = count;
                SetUpdatedAt();
            }
        }

        public void SetMeepleBoardScore(int? score)
        {
            if (score.HasValue && (score < 0 || score > 100))
                throw new ArgumentException("O score deve estar entre 0 e 100.");

            if (MeepleBoardScore != score)
            {
                MeepleBoardScore = score;
                SetUpdatedAt();
            }
        }

        public void SetBaseGame(Game baseGame)
        {
            if (baseGame == null)
                throw new ArgumentNullException(nameof(baseGame));

            if (baseGame.Id == Id)
                throw new ArgumentException("O jogo base não pode ser o próprio jogo.");

            BaseGame = baseGame;
            BaseGameId = baseGame.Id;
            SetUpdatedAt();
        }

        public void SetBaseGameBggId(int? baseGameBggId)
        {
            if (baseGameBggId.HasValue && baseGameBggId <= 0)
                throw new ArgumentException("O BGG ID do jogo base deve ser positivo.");

            if (BaseGameBggId != baseGameBggId)
            {
                BaseGameBggId = baseGameBggId;
                SetUpdatedAt();
            }
        }

        // A null argument keeps the stored value: the catalogue import and the cover job pass only what they read.
        // Clearing the ranking or the player counts is done by SetBggRanking and SetPlayerCount (the daily sync).
        public void UpdateBggStats(
            string? description,
            string? imageUrl,
            int? bggRanking,
            double? averageRating,
            int? yearPublished = null,
            int? minPlayers = null,
            int? maxPlayers = null,
            bool? isCooperative = null,
            bool? supportsCampaign = null,
            int? usersRatedCount = null)
        {
            bool updated = false;

            if (!string.IsNullOrWhiteSpace(description) && Description != description)
            {
                Description = description;
                updated = true;
            }

            if (!string.IsNullOrWhiteSpace(imageUrl) && ImageUrl != imageUrl)
            {
                ImageUrl = imageUrl;
                updated = true;
            }

            if (bggRanking.HasValue && BggRanking != bggRanking)
            {
                BggRanking = bggRanking;
                updated = true;
            }

            if (averageRating.HasValue && AverageRating != averageRating)
            {
                AverageRating = averageRating;
                updated = true;
            }

            if (usersRatedCount.HasValue && UsersRatedCount != usersRatedCount)
            {
                UsersRatedCount = usersRatedCount;
                updated = true;
            }

            if (yearPublished.HasValue && YearPublished != yearPublished)
            {
                YearPublished = yearPublished;
                updated = true;
            }

            var newMin = minPlayers ?? MinPlayers;
            var newMax = maxPlayers ?? MaxPlayers;
            if ((MinPlayers != newMin || MaxPlayers != newMax) && !(newMin > newMax))
            {
                MinPlayers = newMin;
                MaxPlayers = newMax;
                updated = true;
            }

            if (isCooperative.HasValue && IsCooperative != isCooperative.Value)
            {
                IsCooperative = isCooperative.Value;
                updated = true;
            }

            if (supportsCampaign.HasValue && SupportsCampaign != supportsCampaign.Value)
            {
                SupportsCampaign = supportsCampaign.Value;
                updated = true;
            }

            if (minPlayers.HasValue && minPlayers == 1 && !SupportsSoloMode)
            {
                SupportsSoloMode = true;
                updated = true;
            }

            if (updated)
                SetUpdatedAt();
        }

        /// <summary>
        /// Duração, idade e complexidade como o BGG as indica. O BGG usa 0 para «sem dado»:
        /// nesses casos o campo fica vazio. Sem mínimo nem máximo, usa-se o tempo de jogo indicado.
        /// </summary>
        public void SetBggSheet(int? minPlayTime, int? maxPlayTime, int? playingTime, int? minAge, double? averageWeight)
        {
            static int? Known(int? value) => value is > 0 and < 100000 ? value : null;
            var min = Known(minPlayTime);
            var max = Known(maxPlayTime);
            if (min == null && max == null) min = max = Known(playingTime);
            if (min.HasValue && max.HasValue && min > max) (min, max) = (max, min);
            var age = minAge is > 0 and < 100 ? minAge : null;
            var weight = averageWeight is >= 1 and <= 5 ? Math.Round(averageWeight.Value, 2) : (double?)null;

            if (MinPlayTime == min && MaxPlayTime == max && MinAge == age && AverageWeight == weight) return;
            MinPlayTime = min;
            MaxPlayTime = max;
            MinAge = age;
            AverageWeight = weight;
            SetUpdatedAt();
        }

        /// <summary>
        /// Dados da comunidade BGG lidos no mesmo pedido /thing: guarda os votos em bruto e as conclusões
        /// (<see cref="BggPlayerPoll.Derive"/>). Sem votação no XML, a recomendação fica vazia e nada se inventa.
        /// </summary>
        public void SetBggCommunity(IReadOnlyList<BggPlayerVote>? playerVotes, int? playerPollVotes, BggOtherPolls? otherPolls, BggLinks? links)
        {
            var votes = (playerVotes ?? Array.Empty<BggPlayerVote>())
                .Where(v => !string.IsNullOrWhiteSpace(v.Players) && v.Best >= 0 && v.Recommended >= 0 && v.NotRecommended >= 0)
                .ToList();
            var (best, recommended) = BggPlayerPoll.Derive(votes);
            var votesJson = JsonSerializer.Serialize(votes, BggPlayerPoll.Json);
            var otherJson = JsonSerializer.Serialize(otherPolls ?? BggOtherPolls.Empty, BggPlayerPoll.Json);
            var linksJson = JsonSerializer.Serialize(links ?? BggLinks.Empty, BggPlayerPoll.Json);
            var bestText = BggPlayerPoll.Join(best);
            var recommendedText = BggPlayerPoll.Join(recommended);
            var total = playerPollVotes is >= 0 ? playerPollVotes : votes.Sum(v => v.Total);

            if (BggPlayerVotesJson == votesJson && BggBestPlayers == bestText && BggRecommendedPlayers == recommendedText
                && BggPlayerPollVotes == total && BggOtherPollsJson == otherJson && BggLinksJson == linksJson) return;
            BggPlayerVotesJson = votesJson;
            BggBestPlayers = bestText;
            BggRecommendedPlayers = recommendedText;
            BggPlayerPollVotes = total;
            BggOtherPollsJson = otherJson;
            BggLinksJson = linksJson;
            SetUpdatedAt();
        }

        private void SetUpdatedAt() => UpdatedAt = DateTime.UtcNow;

        // ✅ Só valida que não é nulo/vazio — usado apenas para campos obrigatórios (Name)
        private static string ValidateNotEmpty(string value, string errorMessage)
        {
            return string.IsNullOrWhiteSpace(value)
                ? throw new ArgumentException(errorMessage)
                : value;
        }
    }
}