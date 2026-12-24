using System.Text.Json;
using System.Text.Json.Nodes;
using Tapedeck.Core.Discovery;

namespace Tapedeck.Core.ListenBrainz;

/// <summary>Reads ListenBrainz's JSON answers.</summary>
public static class ListenBrainzJson
{
    /// <summary>The songs of <c>similar-recordings</c>, highest score first; a song listed twice counts once.</summary>
    /// <exception cref="InvalidDataException">The answer is no JSON list.</exception>
    public static IReadOnlyList<DiscoverSong> ParseSimilarSongs(string json) =>
        Items(json)
            .Select(s => new DiscoverSong(Text(s["recording_mbid"]) ?? string.Empty, Text(s["artist_credit_name"]) ?? string.Empty,
                Text(s["recording_name"]) ?? string.Empty, Text(s["release_name"]),
                // the release whose cover the Cover Art Archive has
                Text(s["caa_release_mbid"]) ?? Text(s["release_mbid"]), Number(s["score"])))
            .Where(s => s.RecordingId.Length > 0 && s.Artist.Length > 0 && s.Title.Length > 0)
            .OrderByDescending(s => s.Score)
            .DistinctBy(s => s.RecordingId)
            .ToList();

    private static IEnumerable<JsonObject> Items(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonArray array
                ? array.OfType<JsonObject>()
                : throw new InvalidDataException("ListenBrainz did not return a list.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("ListenBrainz did not return JSON.", ex);
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    private static double Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var number) ? number : 0;
}
