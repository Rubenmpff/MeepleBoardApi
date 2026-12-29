namespace MeepleBoard.Domain.Entities
{
    /// <summary>
    /// An expansion used in a match (EXP01). Only expansions of the match's game; set when registering and correctable by
    /// whoever created the match. Older matches have none: nothing is assumed about what they used.
    /// </summary>
    public class MatchExpansion
    {
        private MatchExpansion() { }

        public MatchExpansion(Guid matchId, Guid expansionId)
        {
            if (matchId == Guid.Empty || expansionId == Guid.Empty) throw new ArgumentException("Partida ou expansão inválida.");
            MatchId = matchId;
            ExpansionId = expansionId;
        }

        public Guid MatchId { get; private set; }
        public virtual Match? Match { get; private set; }

        public Guid ExpansionId { get; private set; }
        public virtual Game? Expansion { get; private set; }

        /// <summary>The expansions requested for a match of baseGame, validated: each one an expansion of it, no repeats.</summary>
        /// <param name="alsoCompatible">Games BGG lists among the base game's expansions, though imported under another base game.</param>
        public static IReadOnlyList<Guid> Validate(Game baseGame, IReadOnlyCollection<Guid> requested, IReadOnlyCollection<Game> found, Func<Game, bool>? alsoCompatible = null)
        {
            if (requested.Count > MaxPerMatch) throw new ArgumentException($"Uma partida pode indicar até {MaxPerMatch} expansões.");
            var ids = requested.Distinct().ToList();
            if (ids.Count != requested.Count) throw new ArgumentException("A mesma expansão foi indicada mais de uma vez.");
            if (ids.Any(id => id == Guid.Empty)) throw new ArgumentException("Expansão inválida.");
            foreach (var id in ids)
            {
                var game = found.FirstOrDefault(g => g.Id == id) ?? throw new ArgumentException("Expansão não encontrada.");
                if (!game.IsExpansionOf(baseGame) && (alsoCompatible == null || game.Id == baseGame.Id || !alsoCompatible(game))) throw new ArgumentException($"«{game.Name}» não é uma expansão de «{baseGame.Name}».");
            }
            return ids;
        }

        public const int MaxPerMatch = 30;
    }
}
