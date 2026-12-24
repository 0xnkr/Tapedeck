using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tapedeck.Core.Genres;
using Tapedeck.Core.LastFm;
using Tapedeck.Core.Models;
using Tapedeck.Core.MusicBrainz;
using Tapedeck.Core.Recommendations;
using Tapedeck.Core.Services;
using Tapedeck.Core.Spotify;
using Tapedeck.Core.YouTubeMusic;

namespace Tapedeck.Core.Discovery;

/// <summary>
/// Songs of certain years or a genre. No service filters by them, so this asks for the radios of fitting songs until
/// enough of what they play fits, too. The year is the one of the album. The genre is the artist's: from the library,
/// else from Last.fm with the user's key; a song by an artist of unknown genre stays, but further back.
/// </summary>
public sealed class DiscoverFilterFinder(
    YtMusicClient music,
    DiscoverRadios radios,
    DiscoverCollector collector,
    ITrackRepository tracks,
    ILastFmTags lastFm,
    ILogger<DiscoverFilterFinder>? logger = null)
{
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    // a few more than a stack holds, so there is something to choose from
    private const int ENOUGH_CARDS = 70;
    private const int CARDS_PER_ARTIST = 2;

    private const int MAX_RADIOS = 20;
    private const int PARALLEL_RADIOS = 4;

    // the radios of one artist's songs are much alike, so then it goes on from other artists
    private const int SONGS_OF_START = 8;

    // at 4 per second; the answers are kept
    private const int MAX_GENRE_REQUESTS = 60;

    // with fewer songs of the library to start from, a search adds some
    private const int FEW_SEEDS = 4;
    private const int MAX_SEARCHES = 3;
    private const int SEEDS_PER_SEARCH = 4;

    private const double UNKNOWN_GENRE = 0.3;

    // a genre weaker than half the artist's strongest is a side note, as in GenreMap.MainGenres
    private const double GENRE_SHARE = 0.5;

    /// <summary>Last.fm refused to name genres for the last stack, so only the library knew some.</summary>
    public bool IsLastFmRefused { get; private set; }

    /// <param name="start">An artist or song the stack is around as well; <c>null</c> starts from the library.</param>
    /// <param name="name">What the cards name as their reason.</param>
    /// <param name="lastFmKey">The user's key; without one, only the library knows genres.</param>
    /// <returns>The fitting songs, possibly none.</returns>
    /// <exception cref="YtThrottledException">YouTube asks to slow down before anything was found.</exception>
    /// <exception cref="HttpRequestException">YouTube Music cannot be reached.</exception>
    /// <exception cref="InvalidDataException">The answer cannot be read.</exception>
    public async Task<IReadOnlyList<DiscoverCandidate>> FindAsync(DiscoverFilter filter, DiscoverStart? start, string name, string? lastFmKey,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var library = (await tracks.ListDisplayAsync()).Where(t => t.Artist.Length > 0 && t.Title.Length > 0).ToList();
        var seeds = library.Select(t => DiscoverRanker.ToSeed(t, null)).ToList();
        var (excludedSongs, excludedArtists) = await collector.ExcludedAsync();
        var genres = new ArtistGenres(library, filter.Genre);
        this.IsLastFmRefused = false;

        var found = start?.Radios.ToList() ?? [];
        // a radio begins with the song it was asked for
        var asked = found.Select(r => r.FirstOrDefault()?.VideoId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var waiting = new Queue<string>(start is not null ? start.Songs.Take(SONGS_OF_START).Select(s => s.VideoId!) : LibrarySeeds(library, filter));
        if (waiting.Count < FEW_SEEDS && start is null)
        {
            foreach (var id in await this.SearchSeedsAsync(filter, genres, ct))
                waiting.Enqueue(id);
        }

        var startArtist = start is null ? null : SpotifyAnalyzer.ArtistKey(start.Artist);
        double Fit(DiscoverSong song)
        {
            if (!filter.FitsYear(song.Year))
                return 0;
            var artist = SpotifyAnalyzer.ArtistKey(song.Artist);
            // the artist asked for by name is wanted, whatever the genre
            return filter.Genre is null || artist == startArtist ? 1 : genres.Fits(artist) switch { true => 1, false => 0, null => UNKNOWN_GENRE };
        }

        IReadOnlyList<DiscoverCandidate> Rank()
        {
            var years = found.SelectMany(r => r).Where(s => s.Year is not null).GroupBy(s => s.VideoId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Year, StringComparer.Ordinal);
            // the search does not name years, the radios do
            var songs = (start?.Songs ?? []).Select(s => s with { Year = s.Year ?? years.GetValueOrDefault(s.VideoId!) }).ToList();
            return DiscoverRanker.RankStart(new DiscoverStart(start?.Artist ?? string.Empty, start?.Title, songs, found, name), seeds, excludedSongs, excludedArtists, Fit);
        }

        var cards = Rank();
        while (Count(cards) < ENOUGH_CARDS && asked.Count < MAX_RADIOS)
        {
            var batch = new List<string>();
            while (batch.Count < PARALLEL_RADIOS && waiting.TryDequeue(out var next))
            {
                if (asked.Add(next))
                    batch.Add(next);
            }
            // nothing left to start from: go on from the best of what was found, one song per artist
            foreach (var card in batch.Count > 0 ? [] : cards.OrderByDescending(c => c.Score).DistinctBy(c => c.ArtistKey))
            {
                if (batch.Count < PARALLEL_RADIOS && asked.Add(card.Song.VideoId!))
                    batch.Add(card.Song.VideoId!);
            }
            if (batch.Count == 0)
                break;

            try
            {
                found.AddRange(await Task.WhenAll(batch.Select(id => radios.GetAsync(id, ct))));
            }
            catch (Exception ex) when (found.Count > 0 && ex is (YtThrottledException or HttpRequestException or InvalidDataException))
            {
                this.log.LogWarning("The stack stays smaller, YouTube Music stopped answering: {Error}", ex.Message);
                break;
            }
            cards = Rank();
            if (filter.Genre is not null)
            {
                await this.AskGenresAsync(genres, cards, startArtist, lastFmKey, ct);
                cards = Rank();
            }
            progress?.Report(Math.Clamp(Math.Max((double)Count(cards) / ENOUGH_CARDS, (double)asked.Count / MAX_RADIOS), 0, 1));
        }

        this.log.LogInformation("Filtered stack: {Cards} songs from {Radios} radios, {Artists} artists asked for their genre", cards.Count, found.Count, genres.Asked);
        return cards;
    }

    /// <summary>How many cards the songs are good for.</summary>
    private static int Count(IEnumerable<DiscoverCandidate> cards) =>
        cards.GroupBy(c => c.ArtistKey, StringComparer.Ordinal).Sum(g => Math.Min(CARDS_PER_ARTIST, g.Count()));

    /// <summary>Library songs to start from, one per artist: those that fit entirely, then those of the genre from other years.</summary>
    private static IEnumerable<string> LibrarySeeds(IReadOnlyList<TrackDisplay> library, DiscoverFilter filter) =>
        library
            .Where(t => t.VideoId.Length > 0 && (filter.Genre is null || t.MainGenreList.Contains(filter.Genre, StringComparer.Ordinal)))
            // other songs each time, but rather liked ones
            .Select(t => (Track: t, Fits: filter.FitsYear(t.Year), Rank: DiscoverRanker.Weight(t.Rating, null) * (0.5 + Random.Shared.NextDouble())))
            .OrderByDescending(t => t.Fits).ThenByDescending(t => t.Rank)
            .DistinctBy(t => SpotifyAnalyzer.ArtistKey(t.Track.Artist))
            .Select(t => t.Track.VideoId);

    /// <summary>For a genre or years the library hardly has: what a search in words finds, e.g. "reggae songs 2012".</summary>
    private async Task<IReadOnlyList<string>> SearchSeedsAsync(DiscoverFilter filter, ArtistGenres genres, CancellationToken ct)
    {
        var queries = new List<string>();
        if (filter.HasYears)
        {
            var last = Math.Min(filter.ToYear ?? int.MaxValue, DateTime.UtcNow.Year);
            var first = Math.Min(filter.FromYear ?? last, last);
            for (var i = 0; i < MAX_SEARCHES; i++)
                queries.Add($"{filter.Genre} songs {(first + (last - first) * i / (MAX_SEARCHES - 1)).ToString(CultureInfo.InvariantCulture)}".Trim());
        }
        else
            queries.Add($"{filter.Genre} songs");

        var result = new List<string>();
        foreach (var query in queries.Distinct(StringComparer.Ordinal))
        {
            result.AddRange((await music.SearchSongsAsync(query, ct))
                .Where(s => s.IsRelease && genres.Fits(SpotifyAnalyzer.ArtistKey(s.Artist)) != false)
                .DistinctBy(s => SpotifyAnalyzer.ArtistKey(s.Artist))
                .Take(SEEDS_PER_SEARCH)
                .Select(s => s.VideoId));
        }
        return result;
    }

    /// <summary>Looks up the artists whose genre is not known yet: what is stored first, then Last.fm.</summary>
    private async Task AskGenresAsync(ArtistGenres genres, IReadOnlyList<DiscoverCandidate> cards, string? startArtist, string? apiKey, CancellationToken ct)
    {
        genres.Stored ??= await tracks.ListCheckedArtistKeysAsync();
        foreach (var card in cards.OrderByDescending(c => c.Score).DistinctBy(c => c.ArtistKey).Where(c => c.ArtistKey != startArtist && genres.IsNew(c.ArtistKey)))
        {
            // the keys of a single artist are the same in both places
            if (genres.Stored.Contains(card.ArtistKey))
            {
                genres.Set(card.ArtistKey, await tracks.GetArtistTagsAsync(card.ArtistKey));
                continue;
            }
            if (string.IsNullOrEmpty(apiKey) || genres.IsRefused || genres.Asked >= MAX_GENRE_REQUESTS)
                continue;
            var artist = MbNormalizer.SplitArtists(MbNormalizer.SplitFeaturing(card.Song.Artist).Main).FirstOrDefault() ?? card.Song.Artist;
            try
            {
                genres.Asked++;
                var tags = RecommendationTags.Select(await lastFm.GetArtistTagsAsync(apiKey, artist, ct));
                genres.Set(card.ArtistKey, tags);
                await tracks.SaveArtistTagsAsync(card.ArtistKey, tags, []);
            }
            catch (Exception ex) when (ex is LastFmException or HttpRequestException or InvalidDataException)
            {
                genres.IsRefused = this.IsLastFmRefused = true;
                this.log.LogWarning("Last.fm does not name genres, the stack goes on without: {Error}", ex.Message);
            }
        }
    }

    /// <summary>Whether artists make music of the genre, as far as it is known.</summary>
    private sealed class ArtistGenres
    {
        private readonly string? genre;
        private readonly Dictionary<string, bool?> fits = new(StringComparer.Ordinal);

        public ArtistGenres(IEnumerable<TrackDisplay> library, string? genre)
        {
            this.genre = genre;
            foreach (var artist in library.GroupBy(t => SpotifyAnalyzer.ArtistKey(t.Artist), StringComparer.Ordinal))
                this.Set(artist.Key, artist.SelectMany(t => t.GenreList).Select(g => new ArtistTag(g, 1)).ToList(), onlyIfKnown: true);
        }

        public IReadOnlySet<string>? Stored { get; set; }
        public int Asked { get; set; }
        public bool IsRefused { get; set; }

        /// <returns><c>null</c> when nothing is known about the artist.</returns>
        public bool? Fits(string artistKey) => this.fits.GetValueOrDefault(artistKey);

        public bool IsNew(string artistKey) => !this.fits.ContainsKey(artistKey);

        public void Set(string artistKey, IReadOnlyList<ArtistTag> tags, bool onlyIfKnown = false)
        {
            var result = this.genre is null ? null : IsOfGenre(tags, this.genre);
            if (result is not null || !onlyIfKnown)
                this.fits[artistKey] = result;
        }
    }

    /// <summary>Whether tags speak for a main genre, compared with the strongest one among them.</summary>
    /// <returns><c>null</c> when no tag names a genre.</returns>
    public static bool? IsOfGenre(IEnumerable<ArtistTag> tags, string genre)
    {
        var sums = tags.Select(t => (Genre: GenreMap.Of(t.Tag)?.Name, t.Count)).Where(t => t.Genre is not null)
            .GroupBy(t => t.Genre!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(t => t.Count), StringComparer.Ordinal);
        return sums.Count == 0 ? null : sums.GetValueOrDefault(genre) >= sums.Values.Max() * GENRE_SHARE;
    }
}
