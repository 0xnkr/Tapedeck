using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tapedeck.Core.ListenBrainz;
using Tapedeck.Core.MusicBrainz;

namespace Tapedeck.Core.Discovery;

/// <summary>
/// Asks the web services for what is not cached yet, a part at a time: ListenBrainz for songs heard along with library
/// songs and with the best songs found that way, MusicBrainz for the songs of albums to complete. Only MusicBrainz ids are sent.
/// </summary>
public sealed class DiscoverCollector(
    ITrackRepository tracks,
    IDiscoverRepository repository,
    ListenBrainzClient listenBrainz,
    MbClient musicBrainz,
    ILogger<DiscoverCollector>? logger = null)
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Enough library songs for a first stack, in about half a minute.</summary>
    public const int FIRST_SONGS = 60;

    // one request per second, side by side with ListenBrainz
    private const int ALBUMS_PER_RUN = 15;

    // songs to take the second step from, for the far end of the stack
    private const int STEPS_PER_RUN = 15;

    private const int MAX_PARALLEL = 3;
    private const int MAX_FAILURES_IN_A_ROW = 3;

    private static readonly TimeSpan LATER_PAUSE = TimeSpan.FromDays(14);

    /// <summary>The library and everything cached.</summary>
    public async Task<DiscoverData> LoadAsync()
    {
        var seeds = new List<DiscoverSeed>();
        foreach (var track in await tracks.ListDisplayAsync())
        {
            if (track.Artist.Length > 0 && track.Title.Length > 0)
                seeds.Add(DiscoverRanker.ToSeed(track, await tracks.GetListeningHistoryAsync(track.Id)));
        }
        return new DiscoverData(seeds, await repository.ListSimilarAsync(), await repository.ListAlbumsAsync());
    }

    /// <summary>Everything worth recommending now, without what the user decided about.</summary>
    public async Task<IReadOnlyList<DiscoverCandidate>> RankAsync(DiscoverData data)
    {
        var (excluded, blocked) = await this.ExcludedAsync();
        return await Task.Run(() => DiscoverRanker.Rank(data, excluded, blocked));
    }

    /// <summary>The songs for a stack around what the user typed, without what the user decided about.</summary>
    public async Task<IReadOnlyList<DiscoverCandidate>> RankStartAsync(DiscoverStart start)
    {
        var (excluded, blocked) = await this.ExcludedAsync();
        var library = (await tracks.ListDisplayAsync()).Where(t => t.Artist.Length > 0 && t.Title.Length > 0).Select(t => DiscoverRanker.ToSeed(t, null)).ToList();
        return DiscoverRanker.RankStart(start, library, excluded, blocked);
    }

    /// <summary>Songs the user decided about and artists never to recommend.</summary>
    internal async Task<(IReadOnlySet<string> Songs, IReadOnlySet<string> Artists)> ExcludedAsync()
    {
        var excluded = (await repository.ListDecisionsAsync())
            .Where(d => d.Verdict != DiscoverVerdict.Later || DateTimeOffset.UtcNow - d.DecidedAt < LATER_PAUSE)
            .Select(d => d.Key)
            .ToHashSet(StringComparer.Ordinal);
        var blocked = (await repository.ListBlockedArtistsAsync()).Keys.ToHashSet(StringComparer.Ordinal);
        return (excluded, blocked);
    }

    /// <summary>Asks about up to <paramref name="maxSongs"/> more library songs, some albums and some second steps.</summary>
    /// <param name="waitForAlbums">
    /// <c>false</c> takes only the albums that arrive along with the songs: MusicBrainz is often busy, and a first stack
    /// should not wait for it.
    /// </param>
    /// <param name="progress">Songs asked about so far out of the planned ones.</param>
    /// <returns>Whether anything new about the library was learned; <c>false</c> when all is known or nothing answers.</returns>
    /// <exception cref="HttpRequestException">ListenBrainz cannot be reached; what was answered before is kept.</exception>
    public async Task<bool> CollectAsync(int maxSongs, bool waitForAlbums, IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var data = await this.LoadAsync();
        var songs = DiscoverRanker.AskOrder(data.Seeds).Where(s => !data.Similar.ContainsKey(s.RecordingId!)).Take(maxSongs).Select(s => s.RecordingId!).ToList();
        var albums = DiscoverRanker.AlbumsToComplete(data.Seeds).Select(DiscoverRanker.ReleaseOf).Distinct(StringComparer.Ordinal)
            .Where(id => !data.Albums.ContainsKey(id)).Take(ALBUMS_PER_RUN).ToList();
        var total = songs.Count + STEPS_PER_RUN;
        var done = 0;
        progress?.Report((0, total));

        using var albumsStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var albumsTask = this.AskAlbumsAsync(albums, albumsStop.Token);
        int songsDone, steps;
        try
        {
            songsDone = await this.AskSimilarAsync(songs, () => progress?.Report((Interlocked.Increment(ref done), total)), ct);

            data = await this.LoadAsync();
            var from = (await this.RankAsync(data))
                .Where(c => c.Zone is DiscoverZone.Near or DiscoverZone.New && !data.Similar.ContainsKey(c.Song.RecordingId))
                .OrderByDescending(c => c.Score)
                .DistinctBy(c => c.ArtistKey)
                .Take(STEPS_PER_RUN)
                .Select(c => c.Song.RecordingId)
                .ToList();
            steps = await this.AskSimilarAsync(from, () => progress?.Report((Interlocked.Increment(ref done), total)), ct);
        }
        catch
        {
            await albumsStop.CancelAsync();
            await albumsTask;
            throw;
        }
        if (!waitForAlbums)
            await albumsStop.CancelAsync();
        var albumsDone = await albumsTask;

        this.log.LogInformation("Discover: asked about {Songs} library songs, {Albums} albums and {Steps} found songs", songsDone, albumsDone, steps);
        return songsDone + albumsDone > 0;
    }

    /// <returns>How many were answered.</returns>
    private async Task<int> AskSimilarAsync(IReadOnlyList<string> recordingIds, Action onDone, CancellationToken ct)
    {
        int failures = 0, answered = 0;
        await Throttle.ForEachAsync(recordingIds, MAX_PARALLEL, async id =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await repository.SaveSimilarAsync(id, await listenBrainz.GetSimilarSongsAsync(id, ct));
                Interlocked.Exchange(ref failures, 0);
                Interlocked.Increment(ref answered);
            }
            catch (Exception ex) when (IsServiceError(ex, ct))
            {
                this.log.LogWarning("Discover: ListenBrainz failed: {Error}", ex.Message);
                if (Interlocked.Increment(ref failures) >= MAX_FAILURES_IN_A_ROW)
                    throw new HttpRequestException(ex.Message, ex);
            }
            onDone();
        }, ct);
        return answered;
    }

    /// <summary>Best effort: ends quietly when MusicBrainz is busy or the run is over; the rest follows in a later run.</summary>
    private async Task<int> AskAlbumsAsync(IReadOnlyList<string> releaseIds, CancellationToken ct)
    {
        var done = 0;
        try
        {
            foreach (var id in releaseIds)
            {
                await repository.SaveAlbumAsync(id, await musicBrainz.GetReleaseSongsAsync(id, ct));
                done++;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException || IsServiceError(ex, ct))
        {
            this.log.LogInformation("Discover: {Done} of {Total} albums, the rest later: {Error}", done, releaseIds.Count, ex.Message);
        }
        return done;
    }

    private static bool IsServiceError(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or InvalidDataException || (ex is TaskCanceledException && !ct.IsCancellationRequested);
}
