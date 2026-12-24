using Tapedeck.Core.Models;

namespace Tapedeck.Core.YouTubeMusic;

/// <summary>A song as YouTube Music lists it.</summary>
/// <param name="IsRelease">The plain release as the label delivered it, not a music video or an upload by someone.</param>
/// <param name="CoverUrl">The square cover; for a music video its thumbnail.</param>
/// <param name="Year">Of the album, which may be a later edition; only a radio names it.</param>
public sealed record YtMusicSong(string VideoId, string Title, string Artist, string? Album, int? DurationS, bool IsRelease, string? CoverUrl,
    int? Year = null)
{
    // how YouTube names the channels of such releases
    private const string TOPIC_CHANNEL = " - Topic";

    /// <summary>In the form the matcher judges, the same yt-dlp would give for the video.</summary>
    public YtSearchResult ToSearchResult() =>
        new(this.VideoId, this.Title, this.IsRelease ? this.Artist + TOPIC_CHANNEL : this.Artist, this.DurationS, null, null);
}
