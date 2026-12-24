using System.Net;
using System.Text;
using System.Text.Json;
using Tapedeck.Core.Services;

namespace Tapedeck.Core.YouTubeMusic;

/// <summary>
/// Asks YouTube Music directly, without account or key, the way its web page does. An answer takes about half a second
/// and names artist and length right away; through yt-dlp the same costs several seconds per song. It is no official
/// interface and may change, so callers need a way to go on without it.
/// </summary>
public sealed class YtMusicClient(HttpClient http)
{
    private const string BASE_URL = "https://music.youtube.com/youtubei/v1/";
    private const string CLIENT_VERSION = "1.20261201.01.00";

    // the "Songs" filter of the search page
    private const string SONGS_FILTER = "EgWKAQIIAWoKEAkQBRAKEAMQBA==";

    // YouTube's name for the radio of a song
    private const string RADIO_PREFIX = "RDAMVM";

    // shared by all instances: the pace applies per app, not per client
    private static readonly RequestPacer PACER = new(TimeSpan.FromMilliseconds(300));

    // English, so the answers read the same everywhere
    private static readonly object CONTEXT = new { client = new { clientName = "WEB_REMIX", clientVersion = CLIENT_VERSION, hl = "en" } };

    /// <summary>About 20 songs, best first.</summary>
    /// <exception cref="YtThrottledException">YouTube asks to slow down.</exception>
    /// <exception cref="HttpRequestException">It cannot be reached or refuses.</exception>
    /// <exception cref="InvalidDataException">The answer cannot be read.</exception>
    public async Task<IReadOnlyList<YtMusicSong>> SearchSongsAsync(string query, CancellationToken ct = default) =>
        YtMusicJson.ParseSearch(await this.PostAsync("search", new { context = CONTEXT, query, @params = SONGS_FILTER }, ct));

    /// <summary>About 50 songs that go with one, itself first.</summary>
    /// <exception cref="YtThrottledException">YouTube asks to slow down.</exception>
    /// <exception cref="HttpRequestException">It cannot be reached or refuses.</exception>
    /// <exception cref="InvalidDataException">The answer cannot be read.</exception>
    public async Task<IReadOnlyList<YtMusicSong>> GetRadioAsync(string videoId, CancellationToken ct = default) =>
        YtMusicJson.ParseRadio(await this.PostAsync("next", new { context = CONTEXT, videoId, playlistId = RADIO_PREFIX + videoId, isAudioOnly = true }, ct));

    private async Task<string> PostAsync(string path, object body, CancellationToken ct)
    {
        await PACER.WaitAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BASE_URL}{path}?prettyPrint=false");
        request.Headers.UserAgent.Add(UserAgent.PRODUCT);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new YtThrottledException("YouTube Music refused (HTTP 429)");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }
}
