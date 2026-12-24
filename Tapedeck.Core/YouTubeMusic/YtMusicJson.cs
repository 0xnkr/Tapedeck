using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tapedeck.Core.YouTubeMusic;

/// <summary>
/// Reads the answers of YouTube Music. They describe the page around the songs in deep nesting that changes now and
/// then, so the songs are looked for by the name of their element, wherever it is.
/// </summary>
public static partial class YtMusicJson
{
    private const string SEARCH_ITEM = "musicResponsiveListItemRenderer";
    private const string RADIO_ITEM = "playlistPanelVideoRenderer";
    private const string RELEASE_TYPE = "MUSIC_VIDEO_TYPE_ATV";
    private const string SEPARATOR = " • ";

    // the images are resized on request by the end of their address
    private const string COVER_SIZE = "=w544-h544-";

    [GeneratedRegex(@"=w\d+-h\d+-")]
    private static partial Regex ImageSize();

    /// <summary>The songs of a search, best first.</summary>
    /// <exception cref="InvalidDataException">The answer is no JSON.</exception>
    public static IReadOnlyList<YtMusicSong> ParseSearch(string json) => Parse(json, SEARCH_ITEM, ToSearchSong);

    /// <summary>The songs of a radio; the first is the one it was started from.</summary>
    /// <exception cref="InvalidDataException">The answer is no JSON.</exception>
    public static IReadOnlyList<YtMusicSong> ParseRadio(string json) => Parse(json, RADIO_ITEM, ToRadioSong);

    private static IReadOnlyList<YtMusicSong> Parse(string json, string item, Func<JsonElement, YtMusicSong?> read)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
            return Find(document.RootElement, item).Select(read).OfType<YtMusicSong>().DistinctBy(s => s.VideoId).ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("YouTube Music did not answer with JSON.", ex);
        }
    }

    // columns: title | "Artist • Album • 4:18" | plays
    private static YtMusicSong? ToSearchSong(JsonElement item)
    {
        var id = Text(Property(Property(item, "playlistItemData"), "videoId"));
        var columns = Find(item, "musicResponsiveListItemFlexColumnRenderer").Select(c => Runs(Property(c, "text"))).ToList();
        if (id is null || columns.Count < 2)
            return null;
        var details = columns[1].Split(SEPARATOR);
        var duration = Seconds(details[^1]);
        return NewSong(item, id, columns[0], details[0], details.Length > (duration is null ? 1 : 2) ? details[1] : null, duration);
    }

    // "Artist • Album • 2013"; a music video has its views and likes there instead
    private static YtMusicSong? ToRadioSong(JsonElement item)
    {
        if (Text(Property(item, "videoId")) is not { } id)
            return null;
        var details = Runs(Property(item, "longBylineText")).Split(SEPARATOR);
        return NewSong(item, id, Runs(Property(item, "title")), details[0], details.Length > 2 ? details[1] : null,
            Seconds(Runs(Property(item, "lengthText"))), details.Length > 2 ? Year(details[^1]) : null);
    }

    private static YtMusicSong? NewSong(JsonElement item, string id, string title, string artist, string? album, int? duration, int? year = null)
    {
        if (title.Length == 0 || artist.Length == 0)
            return null;
        var isRelease = Find(item, "musicVideoType").Select(t => Text(t)).FirstOrDefault() == RELEASE_TYPE;
        // smallest to largest
        var image = Find(item, "thumbnails").Where(t => t.ValueKind == JsonValueKind.Array)
            .SelectMany(t => t.EnumerateArray()).Select(t => Text(Property(t, "url"))).LastOrDefault();
        return new YtMusicSong(id, title, artist, isRelease ? album : null, duration, isRelease, image is null ? null : ImageSize().Replace(image, COVER_SIZE),
            isRelease ? year : null);
    }

    private static int? Year(string text) =>
        text.Length == 4 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year) ? year : null;

    private static int? Seconds(string text)
    {
        var total = 0;
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3)
            return null;
        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return null;
            total = total * 60 + value;
        }
        return total;
    }

    private static string Runs(JsonElement? text) =>
        Property(text, "runs") is { ValueKind: JsonValueKind.Array } runs
            ? string.Concat(runs.EnumerateArray().Select(r => Text(Property(r, "text")))).Trim()
            : string.Empty;

    private static string? Text(JsonElement? value) => value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static JsonElement? Property(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var value) ? value : null;

    /// <summary>Every element of that name, in document order.</summary>
    private static IEnumerable<JsonElement> Find(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals(name))
                    yield return property.Value;
                else
                {
                    foreach (var found in Find(property.Value, name))
                        yield return found;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                foreach (var found in Find(child, name))
                    yield return found;
            }
        }
    }
}
