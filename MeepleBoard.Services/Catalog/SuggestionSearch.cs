using MeepleBoard.Services.Mapping.Dtos;

namespace MeepleBoard.Services.Catalog
{
    /// <summary>
    /// What a search could not do, so the app never presents a partial answer as complete:
    /// <list type="bullet">
    /// <item><c>External</c>: whether live BGG results are included (<c>Unavailable</c>: there may be more games).</item>
    /// <item><c>ExcludedByFilters</c>: BGG games left out because BGG's search cannot tell their players or rating.</item>
    /// <item><c>WithoutSortData</c>: BGG games placed last because BGG's search cannot tell their popularity or rating.</item>
    /// <item><c>Truncated</c>: BGG found more games than one search keeps; a more precise name finds the rest.</item>
    /// </list>
    /// </summary>
    public sealed record SuggestionSearchMeta(BggReach External, int ExcludedByFilters, int WithoutSortData, bool Truncated)
    {
        public static readonly SuggestionSearchMeta None = new(BggReach.Off, 0, 0, false);
    }

    public sealed record SuggestionPage(List<GameSuggestionDto> Items, SuggestionSearchMeta Meta)
    {
        public static SuggestionPage Empty => new([], SuggestionSearchMeta.None);
    }

    public sealed record SuggestionCount(int Total, SuggestionSearchMeta Meta);

    /// <summary>
    /// The expansions that can be indicated in a match of a base game: the local ones (with id) and the ones BGG links to
    /// it that are not imported yet (id null, BGG id and name). <c>External</c> separates "BGG has none" from "BGG not reached".
    /// </summary>
    public sealed record MatchExpansionOptions(List<GameSuggestionDto> Expansions, BggReach External);
}
