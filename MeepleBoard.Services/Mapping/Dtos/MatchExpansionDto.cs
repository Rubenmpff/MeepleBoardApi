namespace MeepleBoard.Services.DTOs
{
    /// <summary>An expansion used in a match.</summary>
    public record MatchExpansionDto(Guid Id, string Name, string? ImageUrl);

    /// <summary>Correction of the expansions of a match; an empty list removes them all.</summary>
    public class UpdateMatchExpansionsDto
    {
        public List<Guid> ExpansionIds { get; init; } = new();

        /// <summary>Expansions not imported yet, by BGG id (listed by BGG for this game); imported before saving.</summary>
        public List<int> ExpansionBggIds { get; init; } = new();
    }
}
