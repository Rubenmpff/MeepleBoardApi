namespace MeepleBoard.Services.DTOs;

/// <summary>
/// «Quem ganha» (C8) for one game, over the viewer's own matches of it only (people who played with them; the same
/// names their match history shows). Only explicit results count: older records without one (Legacy) and «não
/// definido» are counted apart, never turned into wins. In competitive matches every winner of a shared victory gets
/// a win (Shared says how many were shared); a tie for first gives nobody a win. Cooperative and solo are separate.
/// </summary>
public sealed record WhoWinsDto(
    int Matches,
    int Competitive, int Decided, int Draws, int Shared,
    int Cooperative, int CooperativeWins,
    int Solo, int SoloWins,
    int Undefined, int Legacy,
    IReadOnlyList<WhoWinsPlayerDto> Players);

/// <summary>A person of the viewer's competitive matches: wins, and the matches with a result they played.</summary>
public sealed record WhoWinsPlayerDto(Guid UserId, string UserName, int Wins, int Matches);
