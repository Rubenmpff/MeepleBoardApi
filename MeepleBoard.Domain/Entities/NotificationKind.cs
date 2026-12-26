namespace MeepleBoard.Domain.Entities
{
    /// <summary>NOT01: the kinds of push notification a person can turn off. Service notices have no kind.</summary>
    public enum NotificationKind
    {
        /// <summary>Invited to a session or a campaign; a campaign invitation accepted.</summary>
        Invitations,
        /// <summary>A friend request received or accepted.</summary>
        FriendRequests,
        /// <summary>A match registered with you, a journal entry, a journal closing.</summary>
        MatchActivity,
    }
}
