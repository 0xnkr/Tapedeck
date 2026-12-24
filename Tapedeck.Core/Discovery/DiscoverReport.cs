using System.Globalization;
using System.Text;

namespace Tapedeck.Core.Discovery;

/// <summary>A stack of recommendations as Markdown, for judging the ranking on a real library.</summary>
public static class DiscoverReport
{
    public static string ToMarkdown(DiscoverData data, IReadOnlyList<DiscoverCandidate> candidates, DiscoverDeck deck)
    {
        var text = new StringBuilder();
        text.AppendLine("# Discover report").AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"- Library: {data.Seeds.Count} songs, {data.Seeds.Count(s => s.RecordingId is not null)} with a MusicBrainz id");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Cached answers: {data.Similar.Count} songs ({data.Similar.Values.Count(s => s.Count == 0)} empty), {data.Albums.Count} albums");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Candidates: {string.Join(", ", candidates.GroupBy(c => c.Zone).Select(g => $"{g.Key} {g.Count()}"))}").AppendLine();
        text.AppendLine("| # | Zone | Song | Score | Because |").AppendLine("|---|---|---|---|---|");
        for (var number = 1; deck.Peek() is { } card; number++)
        {
            var because = string.Join("; ", card.Because) + (card.Via is { } via ? $" → {via}" : string.Empty)
                + (card.AlbumOwned > 0 ? $" (album: {card.Song.Album})" : string.Empty);
            text.AppendLine(CultureInfo.InvariantCulture,
                $"| {number} | {card.Zone} | {Cell($"{card.Song.Artist} – {card.Song.Title}")} | {card.Score:0.00} | {Cell(because)} |");
            deck.Decide(DiscoverVerdict.Later);
        }
        return text.ToString();
    }

    private static string Cell(string value) => value.Replace("|", "\\|");
}
