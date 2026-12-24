using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tapedeck.Core.Discovery;

namespace Tapedeck.Core.ListenBrainz;

/// <summary>
/// What is heard together, from the labs server of ListenBrainz: without account or key, but it may change without
/// notice. Only MusicBrainz ids are sent. A busy server is asked again a few times.
/// </summary>
public sealed class ListenBrainzClient(HttpClient http, ILogger<ListenBrainzClient>? logger = null)
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    private const string LABS_URL = "https://labs.api.listenbrainz.org/";
    private const string SONG_ALGORITHM = "session_based_days_7500_session_300_contribution_sqrt_threshold_15_limit_50_skip_30_top_n_listeners_1000";

    private static readonly TimeSpan[] RETRY_DELAYS = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)];

    // shared by all instances: the pace applies per app, not per client
    private static readonly RequestPacer PACER = new(TimeSpan.FromMilliseconds(350));

    /// <summary>Songs often heard in the same session.</summary>
    public async Task<IReadOnlyList<DiscoverSong>> GetSimilarSongsAsync(string recordingId, CancellationToken ct = default) =>
        await this.GetAsync($"{LABS_URL}similar-recordings/json?algorithm={SONG_ALGORITHM}&recording_mbids={Uri.EscapeDataString(recordingId)}", ct) is { } json
            ? ListenBrainzJson.ParseSimilarSongs(json) : [];

    /// <returns>The body; <c>null</c> for an unknown id.</returns>
    private async Task<string?> GetAsync(string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await PACER.WaitAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.Add(UserAgent.PRODUCT);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            var busy = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (busy && attempt < RETRY_DELAYS.Length)
            {
                this.log.LogWarning("ListenBrainz is busy (HTTP {Status}), asking again in {Seconds} s", (int)response.StatusCode, RETRY_DELAYS[attempt].TotalSeconds);
                await Task.Delay(RETRY_DELAYS[attempt], ct);
                continue;
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(ct);
        }
    }
}
