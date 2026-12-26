namespace MeepleBoard.Domain.Entities;

// Separate from journals, personal ratings and existing statistics. Nothing is inferred for old matches.
public sealed class FriendRankingPreference
{
    public Guid UserId { get; set; }
    public string Visibility { get; set; } = "Off";
    public DateTime? PublicConsentAt { get; set; }
    public string? PublicConsentVersion { get; set; }
    public DateTime UpdatedAt { get; set; }
}
public sealed class FriendRankingMatchState
{
    public Guid MatchId { get; set; }
    public long ParticipationRevision { get; set; } = 1;
    public long ResultRevision { get; set; } = 1;
    public byte[] Version { get; set; } = [];
}
public sealed class FriendRankingDeclaration
{
    public Guid MatchId { get; set; }
    public Guid UserId { get; set; }
    public long? ParticipationRevision { get; set; }
    public long? ResultRevision { get; set; }
    public DateTime UpdatedAt { get; set; }
}
public sealed class FriendRankingContest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid MatchId { get; set; }
    public Guid? ActorId { get; set; }
    public string Reason { get; set; } = "Result";
    public string? Detail { get; set; }
    public string Status { get; set; } = "Open";
    public long OpenedRevision { get; set; }
    public long? ClosedRevision { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ClosedAt { get; set; }
}
