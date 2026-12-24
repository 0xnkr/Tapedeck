using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tapedeck.Core.Models;
using Tapedeck.Core.Services;
using Tapedeck.Core.Spotify;
using Tapedeck.Core.YouTubeMusic;

namespace Tapedeck.Core.Discovery;

/// <summary>A recommended song to listen to.</summary>
/// <param name="Start">Where to begin: past the intro, near the first chorus of most songs.</param>
public sealed record DiscoverPreview(string FilePath, TimeSpan Start, TimeSpan? Duration);

/// <summary>
/// Finds recommended songs on YouTube and fetches them to listen to. YouTube Music is asked directly, which takes half a
/// second; only without a sure match there, the slow search of the Spotify page follows. Both share the stored searches.
/// </summary>
public sealed class DiscoverFinder(
    YtMusicClient music,
    SpotifySearchService search,
    ISpotifyMatchRepository matches,
    IToolHost tools,
    AppPaths paths,
    ILogger<DiscoverFinder>? logger = null)
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    private const double START = 0.25;

    // YouTube refuses downloads at random and often gives the same song a moment later; the second try takes AAC, good enough to listen in
    private const string REFUSED = "HTTP Error 403";
    private const string OTHER_AUDIO = "bestaudio[ext=m4a]/" + YtDlpDownload.ANY_AUDIO;

    // searched again in this run already
    private readonly HashSet<string> searchedAgain = new(StringComparer.Ordinal);

    private static readonly TimeSpan KEEP_FILES = TimeSpan.FromDays(2);

    /// <summary>Songs and covers of cards; most cards are never kept, so these files go after some days.</summary>
    public string Folder => Path.Combine(paths.TempDir, "discover");

    /// <summary>The song in the form the YouTube search takes: no plays, the length only where it is known.</summary>
    public static SpotifySong ToSearchSong(DiscoverSong song) => new(
        SpotifyAnalyzer.SongKey(song.Artist, song.Title), song.Artist, song.Title, song.Album, [], 0, 0, 0,
        DateTimeOffset.MinValue, DateTimeOffset.MinValue, new Dictionary<int, int>(), song.LengthMs, [$"{song.Artist} – {song.Title}"]);

    /// <summary>The match on YouTube. A stored search is enough when it is sure; else it is tried once more per run, uploads come and go.</summary>
    /// <exception cref="YtThrottledException">YouTube asks to slow down.</exception>
    /// <exception cref="InvalidOperationException">The search failed.</exception>
    public async Task<SpotifyYtMatch> FindAsync(DiscoverSong song, CancellationToken ct = default)
    {
        // picked from YouTube Music in the first place
        if (song.VideoId is { } id)
        {
            var video = new YtMusicSong(id, song.Title, song.Artist, song.Album, song.LengthMs / 1000, true, song.CoverUrl).ToSearchResult();
            var picked = new SpotifyCandidate(video, 1, 1, null, null);
            return new SpotifyYtMatch(SpotifyMatchState.Sure, picked, [picked]);
        }

        var wanted = ToSearchSong(song);
        if ((await matches.ListAsync()).TryGetValue(wanted.Key, out var known))
        {
            var match = SpotifyYtMatcher.Match(wanted, known.Results);
            bool isDone;
            lock (this.searchedAgain)
                isDone = match.State == SpotifyMatchState.Sure || known.Decision is not null || this.searchedAgain.Contains(wanted.Key);
            if (isDone)
                return match;
        }
        if (await this.FindOnMusicAsync(wanted, ct) is { } fast)
            return fast;
        var summary = await search.SearchAsync([wanted], again: true, ct: ct);
        if (summary.Throttled)
            throw new YtThrottledException("the search was refused");
        if (summary.Searched > 0)
        {
            lock (this.searchedAgain)
                this.searchedAgain.Add(wanted.Key);
        }
        if (!(await matches.ListAsync()).TryGetValue(wanted.Key, out var record))
            throw new InvalidOperationException("The YouTube search failed.");
        return SpotifyYtMatcher.Match(wanted, record.Results);
    }

    /// <returns><c>null</c> without a sure match, also when YouTube Music does not answer as expected.</returns>
    private async Task<SpotifyYtMatch?> FindOnMusicAsync(SpotifySong wanted, CancellationToken ct)
    {
        try
        {
            var query = SpotifyYtMatcher.MusicQuery(wanted);
            var results = (await music.SearchSongsAsync(query, ct)).Where(s => s.IsRelease).Select(s => s.ToSearchResult()).ToList();
            var match = SpotifyYtMatcher.Match(wanted, results);
            if (match is not { State: SpotifyMatchState.Sure, Best: { } best })
                return null;
            await matches.SaveSearchAsync(wanted.Key, query, [best.Video]);
            return match;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            this.log.LogWarning("YouTube Music did not answer, searching with yt-dlp: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>The title of the best video in the stored search, without asking YouTube.</summary>
    public async Task<string?> StoredSuggestionAsync(DiscoverSong song)
    {
        var wanted = ToSearchSong(song);
        return (await matches.ListAsync()).TryGetValue(wanted.Key, out var known)
            ? SpotifyYtMatcher.Match(wanted, known.Results).Best?.Video.Title
            : null;
    }

    /// <summary>
    /// The song as an Opus file. The whole of it: cutting out a part leaves the download to ffmpeg, which YouTube
    /// often refuses (403), and is no faster.
    /// </summary>
    /// <returns><c>null</c> when the song is not on YouTube.</returns>
    /// <exception cref="YtThrottledException">YouTube asks to slow down.</exception>
    /// <exception cref="InvalidOperationException">yt-dlp failed.</exception>
    public async Task<DiscoverPreview?> GetPreviewAsync(DiscoverSong song, CancellationToken ct = default)
    {
        if ((await this.FindAsync(song, ct)).Best is not { Video: { } video })
            return null;
        Directory.CreateDirectory(this.Folder);
        var target = Path.Combine(this.Folder, $"{video.VideoId}.opus");
        TimeSpan? duration = video.DurationS is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        var preview = new DiscoverPreview(target, (duration ?? TimeSpan.Zero) * START, duration);
        if (File.Exists(target))
            return preview;

        // its own name while it is written, so a cancelled one is never taken for a finished one
        var part = $"part-{Guid.NewGuid():N}";
        try
        {
            string file;
            try
            {
                file = await DownloadAsync(null);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains(REFUSED, StringComparison.Ordinal))
            {
                this.log.LogInformation("YouTube refused {VideoId}, trying another format", video.VideoId);
                file = await DownloadAsync(OTHER_AUDIO);
            }
            File.Move(file, target, overwrite: true);
            return preview;
        }
        catch (InvalidOperationException ex) when (MetadataService.IsThrottled(ex.Message))
        {
            throw new YtThrottledException(ex.Message);
        }
        finally
        {
            foreach (var left in Directory.EnumerateFiles(this.Folder, $"{part}*"))
                TryDelete(left);
        }

        Task<string> DownloadAsync(string? format) => YtDlpDownload.RunAsync(tools, VideoId.WatchUrl(video.VideoId),
            Path.Combine(this.Folder, $"{part}.%(ext)s"), "opus", null, ct, this.log, format);
    }

    /// <summary>Removes songs and covers of earlier days.</summary>
    public void CleanUp()
    {
        if (!Directory.Exists(this.Folder))
            return;
        foreach (var file in Directory.EnumerateFiles(this.Folder))
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > KEEP_FILES)
                TryDelete(file);
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // still open somewhere; the next clean-up gets it
        }
    }
}
