using System.Globalization;
using System.Text.Json;
using Tapedeck.Core.Discovery;

namespace Tapedeck.Core.MusicBrainz;

/// <summary>Reads the JSON of the MusicBrainz web service into <see cref="MbRecording"/>s.</summary>
public static class MbJson
{
    /// <summary>Recordings of a <c>/ws/2/recording?query=…</c> response.</summary>
    public static IReadOnlyList<MbRecording> ParseRecordingSearch(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("recordings", out var recordings))
            return [];
        return recordings.EnumerateArray().Select(ParseRecording).ToList();
    }

    /// <summary>The songs of a <c>/ws/2/release/{id}?inc=recordings+artist-credits</c> response; videos are left out.</summary>
    public static IReadOnlyList<DiscoverSong> ParseReleaseSongs(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("media", out var media))
            return [];
        var (release, album) = (Text(root, "id"), Text(root, "title"));
        var songs = new List<DiscoverSong>();
        foreach (var medium in media.EnumerateArray())
        {
            if (!medium.TryGetProperty("tracks", out var tracks))
                continue;
            foreach (var track in tracks.EnumerateArray())
            {
                if (!track.TryGetProperty("recording", out var recording)
                    || (recording.TryGetProperty("video", out var video) && video.ValueKind == JsonValueKind.True)
                    || Text(recording, "id") is not { Length: > 0 } id || Text(recording, "title") is not { Length: > 0 } title)
                    continue;
                var artist = recording.TryGetProperty("artist-credit", out var credits)
                    ? string.Concat(credits.EnumerateArray().Select(c => Text(c, "name") + Text(c, "joinphrase")))
                    : string.Empty;
                if (artist.Length > 0)
                    songs.Add(new DiscoverSong(id, artist, title, album, release, LengthMs: Int(track, "length") ?? Int(recording, "length")));
            }
        }
        return songs;
    }

    /// <summary>
    /// Genres of a <c>/ws/2/release-group/{id}?inc=genres</c> response, most votes first.
    /// </summary>
    public static IReadOnlyList<string> ParseGenres(string json, int max)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("genres", out var genres))
            return [];
        return genres.EnumerateArray()
            .Select(g => (Name: Text(g, "name"), Count: Int(g, "count") ?? 0))
            .Where(g => !string.IsNullOrWhiteSpace(g.Name) && g.Count > 0)
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .Take(max)
            .Select(g => g.Name!)
            .ToList();
    }

    private static MbRecording ParseRecording(JsonElement element) => new(
        Text(element, "id") ?? string.Empty,
        Text(element, "title") ?? string.Empty,
        NullIfEmpty(Text(element, "disambiguation")),
        Int(element, "length"),
        ParseCredits(element),
        element.TryGetProperty("releases", out var releases)
            ? releases.EnumerateArray().Select(ParseRelease).ToList()
            : []);

    private static MbRelease ParseRelease(JsonElement element)
    {
        var group = element.TryGetProperty("release-group", out var g)
            ? new MbReleaseGroup(
                Text(g, "id") ?? string.Empty,
                Text(g, "title"),
                Text(g, "primary-type"),
                g.TryGetProperty("secondary-types", out var secondary)
                    ? secondary.EnumerateArray().Select(s => s.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList()
                    : [])
            : new MbReleaseGroup(string.Empty, null, null, []);

        int? track = null;
        int? disc = null;
        if (element.TryGetProperty("media", out var media) && media.GetArrayLength() > 0)
        {
            var medium = media[0];
            disc = Int(medium, "position");
            track = Int(medium, "track-offset") is { } offset
                ? offset + 1
                : medium.TryGetProperty("track", out var tracks) && tracks.GetArrayLength() > 0
                  && int.TryParse(Text(tracks[0], "number"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    ? number
                    : null;
        }

        return new MbRelease(
            Text(element, "id") ?? string.Empty,
            Text(element, "title") ?? string.Empty,
            Text(element, "status"),
            NullIfEmpty(Text(element, "date")),
            NullIfEmpty(Text(element, "country")),
            group,
            ParseCredits(element),
            track,
            disc);
    }

    private static IReadOnlyList<MbArtistCredit> ParseCredits(JsonElement element)
    {
        if (!element.TryGetProperty("artist-credit", out var credits))
            return [];
        return credits.EnumerateArray().Select(c =>
        {
            var artist = c.TryGetProperty("artist", out var a) ? a : default;
            var artistName = artist.ValueKind == JsonValueKind.Object ? Text(artist, "name") : null;
            var name = Text(c, "name") ?? artistName ?? string.Empty;
            return new MbArtistCredit(
                artist.ValueKind == JsonValueKind.Object ? Text(artist, "id") ?? string.Empty : string.Empty,
                name,
                artistName ?? name,
                Text(c, "joinphrase") ?? string.Empty);
        }).ToList();
    }

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
