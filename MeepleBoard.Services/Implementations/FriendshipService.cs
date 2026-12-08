using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
﻿
using MeepleBoard.Services.Interfaces;
using MeepleBoard.Services.Mapping.Dtos;

public sealed class FriendshipService : IFriendshipService
{
    private readonly IFriendshipRepository _repo;
    private readonly ICommunityRepository _community;
    private readonly IUserRepository? _users;
    private readonly INotificationService? _notifications;

    public FriendshipService(IFriendshipRepository repo, ICommunityRepository community, IUserRepository? users = null, INotificationService? notifications = null)
    {
        _repo = repo;
        _community = community;
        _users = users;
        _notifications = notifications;
    }

    /// <summary>NOT01: a friend request received or accepted, if the person wants these; a failed push changes nothing.</summary>
    private async Task NotifyAsync(Guid toUserId, Guid fromUserId, string type, CancellationToken ct)
    {
        if (_users == null || _notifications == null) return;
        try
        {
            if ((await _users.GetByIdAsync(toUserId, ct))?.PushTokenFor(NotificationKind.FriendRequests) is not string token) return;
            var name = (await _users.GetByIdAsync(fromUserId, ct))?.UserName;
            var who = string.IsNullOrWhiteSpace(name) || User.IsDeletedMarker(name) ? "Alguém" : name;
            var (title, body) = type == "friend_request" ? ("👋 Pedido de amizade", $"{who} quer ser teu amigo no MeepleBoard.") : ("🤝 Pedido aceite", $"{who} aceitou o teu pedido de amizade.");
            await _notifications.SendAsync(token, title, body, new { type, userId = fromUserId.ToString() }, ct);
        }
        catch { /* the request stands */ }
    }

    // Neutral on purpose: the same text whoever blocked whom (docs/proposta-bloqueio-comunidade.md).
    public const string Unavailable = "Não é possível enviar o pedido a esta pessoa.";

    public async Task<IReadOnlyList<FriendLiteDto>> GetMyFriendsAsync(Guid currentUserId, CancellationToken ct = default)
    {
        var list = await _repo.GetFriendsLiteAsync(currentUserId, ct);
        return list.Select(x => new FriendLiteDto(x.FriendId, x.FriendUserName,
            x.ProfilePictureUrl, x.SharedMatchesCount, x.LastPlayedAt, x.MostPlayedGame, x.IsOnline)).ToList();
    }

    public async Task<IReadOnlyList<OutgoingFriendRequestDto>> GetOutgoingAsync(
        Guid currentUserId, CancellationToken ct = default)
    {
        var list = await _repo.GetOutgoingRequestsAsync(currentUserId, ct);
        return list.Select(x => new OutgoingFriendRequestDto(
            x.RequestId, x.ToUserId, x.ToUserName, x.CreatedAt)).ToList();
    }

    public async Task<IReadOnlyList<UserSearchResultDto>> SearchUsersAsync(
        Guid currentUserId, string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
            return Array.Empty<UserSearchResultDto>();

        // A block either way: neither finds the other.
        var blocked = (await _community.BlockedEitherWayAsync(currentUserId, ct)).ToHashSet();
        var list = (await _repo.SearchUsersAsync(currentUserId, query, 30 + blocked.Count, ct)).Where(x => !blocked.Contains(x.Id)).Take(30);
        return list.Select(x => new UserSearchResultDto(
            x.Id, x.UserName, x.ProfilePictureUrl,
            RelationshipStatus(x.Status, x.InitiatorId, currentUserId), x.RequestId, x.IsOnline)).ToList();
    }

    public async Task<UserProfileDto?> GetProfileAsync(
        Guid currentUserId, Guid targetUserId, CancellationToken ct = default)
    {
        // A block either way: the profile answers as not found.
        if (await _community.IsBlockedEitherWayAsync(currentUserId, targetUserId, ct)) return null;
        var p = await _repo.GetProfileAsync(currentUserId, targetUserId, ct);
        if (p is null) return null;

        return new UserProfileDto(
            p.Id, p.UserName, p.ProfilePictureUrl,
            RelationshipStatus(p.Status, p.InitiatorId, currentUserId), p.RequestId,
            p.FriendsSince, p.TotalMatches, p.TotalGamesPlayed, p.TotalGamesOwned,
            p.SharedMatches, p.SharedGames, p.SharedMinutes, p.SharedSessions,
            p.CurrentUserWins, p.OtherUserWins, p.Draws,
            p.TopSharedGames.Select(MapGame).ToList(),
            p.CommonOwnedGames.Select(MapGame).ToList(),
            p.RecentSharedMatches.Select(x => new SharedMatchDto(
                x.MatchId, x.GameId, x.GameName, x.ImageUrl, x.MatchDate, x.Result)).ToList(),
            p.RecentSharedSessions.Select(x => new SharedSessionDto(
                x.SessionId, x.Name, x.Date, x.MatchesCount)).ToList(),
            p.LibraryPrivacy, p.CanViewLibrary, p.IsOnline, p.MatchesWithoutResult, p.KnownResultMatches, p.LegacyResultMatches);
    }

    public async Task<SharedMatchesPageDto> GetSharedMatchesAsync(
        Guid currentUserId, Guid targetUserId, int page, int pageSize, CancellationToken ct = default)
    {
        await EnsureAcceptedFriendsAsync(currentUserId, targetUserId, ct);

        page = Math.Max(0, page);
        pageSize = pageSize <= 0 ? 20 : Math.Min(pageSize, 50);

        var (items, totalCount) = await _repo.GetSharedMatchesAsync(currentUserId, targetUserId, page, pageSize, ct);
        return new SharedMatchesPageDto(items.Select(MapMatchDetail).ToList(), totalCount, page, pageSize);
    }

    public async Task<IReadOnlyList<SharedMatchDetailDto>> GetSharedMatchesForGameAsync(
        Guid currentUserId, Guid targetUserId, Guid gameId, CancellationToken ct = default)
    {
        await EnsureAcceptedFriendsAsync(currentUserId, targetUserId, ct);

        var items = await _repo.GetSharedMatchesForGameAsync(currentUserId, targetUserId, gameId, ct);
        return items.Select(MapMatchDetail).ToList();
    }

    /// <summary>
    /// Garante que os dois utilizadores são amigos aceites — as partidas partilhadas
    /// são informação privada dos dois, não é para se ver sem essa relação.
    /// </summary>
    private async Task EnsureAcceptedFriendsAsync(Guid currentUserId, Guid targetUserId, CancellationToken ct)
    {
        // Blocking ends the friendship; checked as well so the answer is the same as for anyone who is not a friend.
        if (await _community.IsBlockedEitherWayAsync(currentUserId, targetUserId, ct))
            throw new UnauthorizedAccessException("Só podes ver isto para amigos.");
        var friendship = await _repo.GetByPairAsync(currentUserId, targetUserId, ct);
        if (friendship?.Status != FriendshipStatus.Accepted)
            throw new UnauthorizedAccessException("Só podes ver isto para amigos.");
    }

    private static SharedMatchDetailDto MapMatchDetail(SharedMatchDetailProjection x)
        => new(x.MatchId, x.GameId, x.GameName, x.ImageUrl, x.MatchDate, x.Result,
            x.DurationInMinutes, x.Location, x.CurrentUserScore, x.OtherUserScore, x.GameMode, x.CurrentOutcome, x.OtherOutcome, x.ResultSource);

    public async Task<IReadOnlyList<FriendRequestDto>> GetIncomingAsync(Guid currentUserId, CancellationToken ct = default)
    {
        var list = await _repo.GetIncomingRequestsAsync(currentUserId, ct);
        return list.Select(x => new FriendRequestDto(x.RequestId, x.FromUserId, x.FromUserName, x.CreatedAt)).ToList();
    }

    public async Task RequestFriendshipAsync(Guid currentUserId, Guid toUserId, CancellationToken ct = default)
    {
        if (currentUserId == toUserId) throw new InvalidOperationException("You cannot add yourself.");
        if (await _community.IsBlockedEitherWayAsync(currentUserId, toUserId, ct)) throw new InvalidOperationException(Unavailable);

        var existing = await _repo.GetByPairAsync(currentUserId, toUserId, ct);
        if (existing is not null)
        {
            if (existing.Status == FriendshipStatus.Accepted)
                throw new InvalidOperationException("Already friends.");
            if (existing.Status == FriendshipStatus.Pending)
                throw new InvalidOperationException("Friend request already pending.");
            if (existing.Status == FriendshipStatus.Blocked)
                throw new InvalidOperationException("Cannot request friendship.");
        }

        if (existing is not null)
        {
            existing.InitiatorId = currentUserId;
            existing.Status = FriendshipStatus.Pending;
            existing.BlockedById = null;
            existing.CreatedAt = DateTime.UtcNow;
            existing.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(existing, ct);
            await _repo.SaveChangesAsync(ct);
            await NotifyAsync(toUserId, currentUserId, "friend_request", ct);
            return;
        }

        var (a, b) = currentUserId.CompareTo(toUserId) < 0 ? (currentUserId, toUserId) : (toUserId, currentUserId);

        var friendship = new Friendship
        {
            Id = Guid.NewGuid(),
            UserAId = a,
            UserBId = b,
            InitiatorId = currentUserId,
            Status = FriendshipStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };

        await _repo.AddAsync(friendship, ct);
        await _repo.SaveChangesAsync(ct);
        await NotifyAsync(toUserId, currentUserId, "friend_request", ct);
    }

    public async Task AcceptAsync(Guid currentUserId, Guid requestId, CancellationToken ct = default)
    {
        var f = await _repo.GetByIdAsync(requestId, ct);
        if (f is null) throw new KeyNotFoundException("Request not found.");

        // garantir que o currentUser faz parte do par e NÃO é o iniciador
        var isInPair = f.UserAId == currentUserId || f.UserBId == currentUserId;
        if (!isInPair) throw new UnauthorizedAccessException("Not allowed.");
        if (f.Status != FriendshipStatus.Pending) throw new InvalidOperationException("Request is not pending.");
        if (f.InitiatorId == currentUserId) throw new InvalidOperationException("You cannot accept your own request.");
        // Blocking removes pending requests; a request that slipped in at the same moment is still refused.
        if (await _community.IsBlockedEitherWayAsync(f.UserAId, f.UserBId, ct)) throw new InvalidOperationException("Não é possível aceitar este pedido.");

        f.Status = FriendshipStatus.Accepted;
        f.UpdatedAt = DateTime.UtcNow;

        await _repo.UpdateAsync(f, ct);
        await _repo.SaveChangesAsync(ct);
        await NotifyAsync(f.InitiatorId, currentUserId, "friend_accepted", ct);
    }

    public async Task RejectAsync(Guid currentUserId, Guid requestId, CancellationToken ct = default)
    {
        var f = await _repo.GetByIdAsync(requestId, ct);
        if (f is null) throw new KeyNotFoundException("Request not found.");

        var isInPair = f.UserAId == currentUserId || f.UserBId == currentUserId;
        if (!isInPair) throw new UnauthorizedAccessException("Not allowed.");
        if (f.Status != FriendshipStatus.Pending) throw new InvalidOperationException("Request is not pending.");
        if (f.InitiatorId == currentUserId) throw new InvalidOperationException("You cannot reject your own request.");

        f.Status = FriendshipStatus.Rejected;
        f.UpdatedAt = DateTime.UtcNow;

        await _repo.UpdateAsync(f, ct);
        await _repo.SaveChangesAsync(ct);
    }

    public async Task CancelAsync(Guid currentUserId, Guid requestId, CancellationToken ct = default)
    {
        var f = await _repo.GetByIdAsync(requestId, ct)
            ?? throw new KeyNotFoundException("Request not found.");
        if (f.Status != FriendshipStatus.Pending || f.InitiatorId != currentUserId)
            throw new UnauthorizedAccessException("Not allowed.");

        f.Status = FriendshipStatus.Rejected;
        f.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(f, ct);
        await _repo.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(Guid currentUserId, Guid friendUserId, CancellationToken ct = default)
    {
        var f = await _repo.GetByPairAsync(currentUserId, friendUserId, ct)
            ?? throw new KeyNotFoundException("Friendship not found.");
        if (f.Status != FriendshipStatus.Accepted)
            throw new InvalidOperationException("Users are not friends.");

        f.Status = FriendshipStatus.Rejected;
        f.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(f, ct);
        await _repo.SaveChangesAsync(ct);
    }

    private static string RelationshipStatus(
        FriendshipStatus? status, Guid? initiatorId, Guid currentUserId)
        => status switch
        {
            FriendshipStatus.Accepted => "friends",
            FriendshipStatus.Pending when initiatorId == currentUserId => "outgoingPending",
            FriendshipStatus.Pending => "incomingPending",
            FriendshipStatus.Blocked => "blocked",
            _ => "none"
        };

    private static SharedGameDto MapGame(SharedGameProjection x)
        => new(x.GameId, x.Name, x.ImageUrl, x.MatchesCount,
            x.CurrentUserWins, x.OtherUserWins, x.TeamWins, x.IsCooperative);
}