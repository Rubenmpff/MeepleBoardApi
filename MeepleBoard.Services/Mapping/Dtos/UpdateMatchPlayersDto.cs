namespace MeepleBoard.Services.Mapping.Dtos
{
    /// <summary>
    /// Corrects who played a saved match together with its result, in one operation (PUT /matches/{id}/players).
    /// The whole list is sent: whoever registered the match stays in it. The result is always stated again, so winners,
    /// teams and scores can never refer to someone who is no longer a player.
    /// </summary>
    public class UpdateMatchPlayersDto
    {
        public List<Guid> PlayerIds { get; init; } = new();
        /// <summary>"COMPETITIVE", "COOPERATIVE" or "SOLO".</summary>
        public string? GameMode { get; init; }
        /// <summary>"Win", "Loss", "Draw" or "Undefined", with the same rules as registering.</summary>
        public string? Result { get; init; }
        public List<Guid>? ResultPlayerIds { get; init; }
        public bool? SharedVictoryAllowed { get; init; }
        /// <summary>True: one score per player. False or absent with no values: the match has no scores.</summary>
        public bool? ScoresEnabled { get; init; }
        public List<CreateMatchPlayerScoreDto>? PlayerScores { get; init; }
    }
}
