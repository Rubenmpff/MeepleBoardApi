using System.Text.Json;

namespace MeepleBoard.Domain.Entities
{
    /// <summary>One row of BGG's «suggested_numplayers» poll, as BGG sends it. <c>Players</c> is "1".."N" or "N+".</summary>
    public sealed record BggPlayerVote(string Players, int Best, int Recommended, int NotRecommended)
    {
        public int Total => Best + Recommended + NotRecommended;
    }

    /// <summary>A BGG term linked to a game (category, mechanic, designer or publisher), with BGG's id and original English name.</summary>
    public sealed record BggTerm(int Id, string Name);

    /// <summary>Terms BGG links to a game, kept with their original names (translation is suspended).</summary>
    public sealed record BggLinks(List<BggTerm> Categories, List<BggTerm> Mechanics, List<BggTerm> Designers, List<BggTerm> Publishers)
    {
        public static readonly BggLinks Empty = new(new(), new(), new(), new());
        public bool IsEmpty => Categories.Count + Mechanics.Count + Designers.Count + Publishers.Count == 0;
    }

    /// <summary>Raw answers to BGG's age and language polls: value (age or level) and votes.</summary>
    public sealed record BggPollAnswer(string Value, int Votes);

    public sealed record BggOtherPolls(int AgeVotes, List<BggPollAnswer> Age, int LanguageVotes, List<BggPollAnswer> Language)
    {
        public static readonly BggOtherPolls Empty = new(0, new(), 0, new());
    }

    /// <summary>
    /// Player-count recommendation from the BGG community, with the rules approved in October:
    /// «Melhor com N» when Best has more votes than each other answer; «Recomendado com N» when
    /// Best + Recommended &gt; Not recommended; a tie gives no conclusion; a count needs at least
    /// <see cref="MinVotes"/> votes (a MeepleBoard criterion, not BGG's).
    /// </summary>
    public static class BggPlayerPoll
    {
        public const int MinVotes = 10;

        public static (List<string> Best, List<string> Recommended) Derive(IEnumerable<BggPlayerVote> votes)
        {
            var best = new List<string>();
            var recommended = new List<string>();
            foreach (var row in votes)
            {
                if (row.Total < MinVotes) continue;
                if (row.Best > row.Recommended && row.Best > row.NotRecommended) best.Add(row.Players);
                if (row.Best + row.Recommended > row.NotRecommended) recommended.Add(row.Players);
            }
            return (best, recommended);
        }

        internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        internal static T Read<T>(string? json, T empty) where T : class
        {
            if (string.IsNullOrWhiteSpace(json)) return empty;
            try { return JsonSerializer.Deserialize<T>(json, Json) ?? empty; }
            catch (JsonException) { return empty; }
        }

        internal static string Join(IEnumerable<string> values) => string.Join(",", values);

        internal static List<string> Split(string? value) =>
            string.IsNullOrWhiteSpace(value) ? new() : value.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
    }
}
