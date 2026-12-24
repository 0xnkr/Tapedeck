using Tapedeck.Core.YouTubeMusic;

namespace Tapedeck.Core.Discovery;

/// <summary>The radios of YouTube Music, kept for some weeks so nothing is asked twice.</summary>
public sealed class DiscoverRadios(YtMusicClient music, IDiscoverRepository repository)
{
    // new songs find their way into the radios
    private static readonly TimeSpan KEEP = TimeSpan.FromDays(30);

    /// <summary>The releases that go with a video, best first; music videos and other uploads are left out.</summary>
    /// <exception cref="Services.YtThrottledException">YouTube asks to slow down.</exception>
    /// <exception cref="HttpRequestException">YouTube Music cannot be reached.</exception>
    /// <exception cref="InvalidDataException">The answer cannot be read.</exception>
    public async Task<IReadOnlyList<DiscoverSong>> GetAsync(string videoId, CancellationToken ct = default)
    {
        if (await repository.GetRadioAsync(videoId, DateTimeOffset.UtcNow - KEEP) is { } known)
            return known;
        var songs = (await music.GetRadioAsync(videoId, ct)).Where(s => s.IsRelease).Select(ToSong).ToList();
        // an empty answer is more likely a hiccup than the truth
        if (songs.Count > 0)
            await repository.SaveRadioAsync(videoId, songs);
        return songs;
    }

    public static DiscoverSong ToSong(YtMusicSong song) =>
        new($"yt:{song.VideoId}", song.Artist, song.Title, song.Album, null, 0, song.DurationS * 1000, song.VideoId, song.CoverUrl, song.Year);
}
