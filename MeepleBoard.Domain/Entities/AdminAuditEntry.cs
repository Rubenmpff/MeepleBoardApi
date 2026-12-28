namespace MeepleBoard.Domain.Entities
{
    /// <summary>
    /// Append-only record of an administrative operation: who, when, what, on which target and with what outcome.
    /// Never holds file contents, tokens or passwords. The table refuses UPDATE and DELETE (database trigger) and
    /// no endpoint changes it; it is written in the same transaction as the operation it records.
    /// </summary>
    public class AdminAuditEntry
    {
        private AdminAuditEntry()
        {
            Action = string.Empty;
            TargetType = string.Empty;
            Outcome = string.Empty;
        }

        public AdminAuditEntry(Guid actorUserId, string action, string targetType, Guid? targetId, string outcome, string? details = null)
        {
            Id = Guid.NewGuid();
            OccurredAt = DateTime.UtcNow;
            ActorUserId = actorUserId;
            Action = action;
            TargetType = targetType;
            TargetId = targetId;
            Outcome = outcome;
            Details = details is { Length: > MaxDetails } ? details[..MaxDetails] : details;
        }

        public const int MaxDetails = 1000;

        public Guid Id { get; private set; }
        public DateTime OccurredAt { get; private set; }
        public Guid ActorUserId { get; private set; }
        public string Action { get; private set; }
        public string TargetType { get; private set; }
        public Guid? TargetId { get; private set; }
        public string Outcome { get; private set; }
        public string? Details { get; private set; }
    }
}
