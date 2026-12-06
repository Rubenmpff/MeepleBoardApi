namespace MeepleBoard.Services.DTOs;

// Deliberately contains no identity, catalogue image, location, diary or other participants' data.
// Expansions: names only (no images), in name order; empty when none were indicated.
public sealed record MatchShareCardDto(string GameName, DateTime MatchDate, string? GameMode,
    string Outcome, int? OwnScore, int? DurationInMinutes, string? DurationMethod, int? Ordinal, IReadOnlyList<string> Expansions);
