using Tapedeck.Core.Models;
using Tapedeck.Core.MusicBrainz;
using Tapedeck.Core.Recommendations;
using Tapedeck.Core.Spotify;

namespace Tapedeck.Core.Discovery;

/// <summary>
/// Turns the library and what listeners hear along with it into songs worth recommending, sorted into the
/// <see cref="DiscoverZone"/>s. Pure logic; <see cref="DiscoverCollector"/> asks the web services.
/// </summary>
public static class DiscoverRanker
{
    private const double MIN_WEIGHT = 0.1;
    private const double SAME_TITLE = 0.9;
    private const int MAX_REASONS = 3;

    /// <summary>An album is worth completing from this many library songs on.</summary>
    public const int MIN_ALBUM_SONGS = 2;

    // an artist with this many library songs is obviously liked
    private const int FAMILIAR_ARTIST_SONGS = 3;

    // a new artist's song this many library artists lead to is as close as one of a known artist
    private const int MANY_ARTISTS = 4;

    // below this many shared sessions a similarity is more chance than taste
    private const double STEADY_SCORE = 30;

    // interludes and intros of albums
    private const int MIN_LENGTH_MS = 90_000;

    private static readonly string PLAIN_VERSION = SpotifyAnalyzer.VersionKey(string.Empty);

    /// <summary>Being in the library counts 1. Ratings and Spotify plays add to it, a bad rating and early skips take away.</summary>
    public static double Weight(int? rating, ListeningHistory? history)
    {
        var byRating = rating switch { 5 => 1.0, 4 => 0.5, 2 => -0.5, 1 => -1.0, _ => 0.0 };
        var byHistory = history is null ? 0 : 0.3 * Math.Log(1 + history.Plays) - 0.2 * Math.Log(1 + history.EarlySkips);
        return Math.Max(MIN_WEIGHT, 1 + byRating + byHistory);
    }

    public static DiscoverSeed ToSeed(TrackDisplay track, ListeningHistory? history) =>
        new(track.Id, track.Artist, track.Title, track.Album, track.AlbumArtist, Weight(track.Rating, history), track.MbRecordingId, track.MbReleaseId);

    /// <summary>
    /// The library songs to ask about, most telling first: artists with many songs, but one song of each before the
    /// second of any, so the first few dozen already cover the whole taste.
    /// </summary>
    public static IReadOnlyList<DiscoverSeed> AskOrder(IEnumerable<DiscoverSeed> seeds) =>
        seeds.Where(s => s.RecordingId is not null)
            .GroupBy(s => SpotifyAnalyzer.ArtistKey(s.Artist), StringComparer.Ordinal)
            .SelectMany(g =>
            {
                var liking = Math.Log(1 + g.Sum(s => s.Weight));
                return g.OrderByDescending(s => s.Weight).ThenByDescending(s => s.Id)
                    .Select((s, i) => (Seed: s, Rank: liking * s.Weight / (1 + i)));
            })
            .OrderByDescending(s => s.Rank)
            .ThenByDescending(s => s.Seed.Id)
            .Select(s => s.Seed)
            .DistinctBy(s => s.RecordingId)
            .ToList();

    /// <summary>The releases with several library songs, most first; compilations of various artists are no album to complete.</summary>
    public static IReadOnlyList<IReadOnlyList<DiscoverSeed>> AlbumsToComplete(IEnumerable<DiscoverSeed> seeds) =>
        seeds.Where(s => s.ReleaseId is not null && MbNormalizer.Normalize(s.AlbumArtist) != "various artists")
            .GroupBy(s => $"{SpotifyAnalyzer.ArtistKey(s.AlbumArtist)}\n{MbNormalizer.Edition(s.Album)}", StringComparer.Ordinal)
            .Where(g => g.Count() >= MIN_ALBUM_SONGS)
            .Select(g => (IReadOnlyList<DiscoverSeed>)g.OrderByDescending(s => s.Weight).ThenBy(s => s.Id).ToList())
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g[0].Id)
            .ToList();

    /// <summary>The release of an album group whose songs are asked for.</summary>
    public static string ReleaseOf(IReadOnlyList<DiscoverSeed> album) =>
        album.GroupBy(s => s.ReleaseId!, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;

    /// <summary>
    /// Every song worth recommending, best first within its zone. Songs of the library, other versions of songs
    /// (live, remixes) and everything in <paramref name="excludedSongs"/> or by <paramref name="excludedArtists"/> are left out.
    /// </summary>
    public static IReadOnlyList<DiscoverCandidate> Rank(DiscoverData data, IReadOnlySet<string> excludedSongs, IReadOnlySet<string> excludedArtists)
    {
        var artists = data.Seeds.GroupBy(s => SpotifyAnalyzer.ArtistKey(s.Artist), StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => (Songs: g.Count(), Weight: g.Sum(s => s.Weight)), StringComparer.Ordinal);
        var maxLiking = Math.Log(1 + artists.Values.Select(a => a.Weight).DefaultIfEmpty(1).Max());
        var owned = OwnedTitles(data.Seeds);
        var found = new Dictionary<string, Found>(StringComparer.Ordinal);
        // the same recording comes up in many answers; judging its title is the slow part
        var byRecording = new Dictionary<string, Found?>(StringComparer.Ordinal);

        Found? Find(DiscoverSong song)
        {
            if (byRecording.TryGetValue(song.RecordingId, out var known))
                return known;
            Found? result = null;
            if (SpotifyAnalyzer.VersionKey(song.Title) == PLAIN_VERSION
                && !Credits(song.Artist, song.Title).Any(excludedArtists.Contains)
                && !IsOwned(owned, song.Artist, song.Title))
            {
                var key = SpotifyAnalyzer.SongKey(song.Artist, song.Title);
                if (!excludedSongs.Contains(key) && !found.TryGetValue(key, out result))
                    found[key] = result = new Found(song);
            }
            return byRecording[song.RecordingId] = result;
        }

        foreach (var seed in data.Seeds.Where(s => s.RecordingId is not null).DistinctBy(s => s.RecordingId))
        {
            foreach (var (song, strength) in Strengths(data.Similar.GetValueOrDefault(seed.RecordingId!)))
                Find(song)?.Links.Add((seed, strength * seed.Weight));
        }

        foreach (var album in AlbumsToComplete(data.Seeds))
        {
            var artist = SpotifyAnalyzer.ArtistKey(album[0].AlbumArtist);
            foreach (var song in data.Albums.GetValueOrDefault(ReleaseOf(album)) ?? [])
            {
                if (song.LengthMs is < MIN_LENGTH_MS || SpotifyAnalyzer.ArtistKey(song.Artist) != artist)
                    continue;
                if (Find(song) is { } match)
                    (match.Album, match.Song) = (album, song);
            }
        }

        // second step: what is similar to a found song. Only songs the first step did not reach are far away
        var near = found.Values.Where(f => f.Links.Count > 0).ToList();
        foreach (var source in near)
        {
            foreach (var (song, strength) in Strengths(data.Similar.GetValueOrDefault(source.Song.RecordingId)))
            {
                if (Find(song) is { Links.Count: 0, Album: null } far)
                    far.Steps.Add((source, strength));
            }
        }

        var result = new List<DiscoverCandidate>();
        foreach (var f in found.Values)
        {
            var artistKey = SpotifyAnalyzer.ArtistKey(f.Song.Artist);
            var isKnown = artists.TryGetValue(artistKey, out var artist);
            var evidence = f.Evidence;
            var similar = evidence / (evidence + 1);
            var reasons = f.Reasons;
            var seedArtists = reasons.Select(s => SpotifyAnalyzer.ArtistKey(s.Artist)).Distinct(StringComparer.Ordinal).ToList();
            string? via = null;
            DiscoverZone zone;
            double score;

            // an album's artist may be none of the library's: its songs there are listed under other names
            if (isKnown || f.Album is not null)
            {
                var liking = Math.Min(1, Math.Log(1 + (isKnown ? artist.Weight : f.Album!.Sum(s => s.Weight))) / maxLiking);
                var album = f.Album is { } songs ? Math.Min(1, 0.25 + songs.Count / 4.0) : 0;
                zone = f.Album is not null || artist.Songs >= FAMILIAR_ARTIST_SONGS ? DiscoverZone.Safe : DiscoverZone.Near;
                // an album's song nobody hears along with the library is most likely filler
                score = liking * (0.3 + 0.4 * album) + 0.6 * similar;
            }
            else if (f.Links.Count > 0)
            {
                zone = seedArtists.Count >= MANY_ARTISTS ? DiscoverZone.Near : DiscoverZone.New;
                score = similar;
            }
            else
            {
                var best = f.Steps.MaxBy(s => s.Strength * s.Source.Evidence);
                zone = DiscoverZone.Bold;
                score = similar;
                via = $"{best.Source.Song.Artist} – {best.Source.Song.Title}";
            }

            var shown = f.Album ?? reasons;
            result.Add(new DiscoverCandidate(f.Song, zone, score,
                shown.Select(s => $"{s.Artist} – {s.Title}").Distinct(StringComparer.Ordinal).Take(MAX_REASONS).ToList(), via, f.Album?.Count ?? 0, seedArtists));
        }
        return result.OrderBy(c => c.Zone).ThenByDescending(c => c.Score).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The songs for a stack around <paramref name="start"/>: those of the artist are <see cref="DiscoverZone.Safe"/>, what
    /// is played along with them <see cref="DiscoverZone.Near"/>. Without an artist, the library tells how close a song is.
    /// Leaves out the same songs as <see cref="Rank"/>.
    /// </summary>
    /// <param name="fit">How well a song fits a filter, from 0 (left out) to 1.</param>
    public static IReadOnlyList<DiscoverCandidate> RankStart(DiscoverStart start, IReadOnlyList<DiscoverSeed> library, IReadOnlySet<string> excludedSongs,
        IReadOnlySet<string> excludedArtists, Func<DiscoverSong, double>? fit = null)
    {
        var artist = MbNormalizer.Normalize(start.Artist);
        var known = library.GroupBy(s => SpotifyAnalyzer.ArtistKey(s.Artist), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Weight).ToList(), StringComparer.Ordinal);
        var owned = OwnedTitles(library);
        var found = new Dictionary<string, (DiscoverSong Song, double Score, int Lists)>(StringComparer.Ordinal);

        void Add(IReadOnlyList<DiscoverSong> songs, double weight)
        {
            for (var i = 0; i < songs.Count; i++)
            {
                var song = songs[i];
                if (song.LengthMs is < MIN_LENGTH_MS || SpotifyAnalyzer.VersionKey(song.Title) != PLAIN_VERSION)
                    continue;
                var key = SpotifyAnalyzer.SongKey(song.Artist, song.Title);
                // the end of a list still counts half as much as its top
                var score = weight * (1 - 0.5 * i / songs.Count);
                found[key] = found.TryGetValue(key, out var other) ? (other.Song, other.Score + score, other.Lists + 1) : (song, score, 1);
            }
        }

        Add(start.Songs, 1);
        for (var i = 0; i < start.Radios.Count; i++)
            Add(start.Radios[i], start.Title is null ? 1 : 1.0 / (i + 1));

        DiscoverCandidate ToCandidate(DiscoverSong song, double score, int lists)
        {
            if (artist.Length > 0)
                return new DiscoverCandidate(song, Credits(song.Artist, song.Title).Contains(artist) ? DiscoverZone.Safe : DiscoverZone.Near, score, [], null, 0, [], start.Name);
            if (known.TryGetValue(SpotifyAnalyzer.ArtistKey(song.Artist), out var own))
            {
                return new DiscoverCandidate(song, own.Count >= FAMILIAR_ARTIST_SONGS ? DiscoverZone.Safe : DiscoverZone.Near, score,
                    own.Select(s => $"{s.Artist} – {s.Title}").Distinct(StringComparer.Ordinal).Take(MAX_REASONS).ToList(), null, 0, []);
            }
            return new DiscoverCandidate(song, lists > 1 ? DiscoverZone.Near : DiscoverZone.New, score, [], null, 0, [], start.Name);
        }

        return found
            .Select(f => (f.Key, f.Value.Song, Score: f.Value.Score * (fit?.Invoke(f.Value.Song) ?? 1), f.Value.Lists))
            .Where(f => f.Score > 0 && !excludedSongs.Contains(f.Key)
                && !Credits(f.Song.Artist, f.Song.Title).Any(excludedArtists.Contains)
                && !IsOwned(owned, f.Song.Artist, f.Song.Title))
            .Select(f => ToCandidate(f.Song, f.Score, f.Lists))
            .OrderBy(c => c.Zone).ThenByDescending(c => c.Score).ThenBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Each answer's scores relative to its strongest, dampened when even that is weak.</summary>
    private static IEnumerable<(DiscoverSong Song, double Strength)> Strengths(IReadOnlyList<DiscoverSong>? songs)
    {
        if (songs is null || songs.Count == 0)
            return [];
        var max = songs.Max(s => s.Score);
        return songs.Select(s => (s, s.Score / (max + STEADY_SCORE)));
    }

    /// <summary>Every artist of a song, also guests: a song can be listed under any of them.</summary>
    private static IEnumerable<string> Credits(string artist, string title)
    {
        var (main, guests) = MbNormalizer.SplitFeaturing(artist);
        return MbNormalizer.SplitArtists(main).Append(main).Concat(guests).Concat(MbNormalizer.SplitFeaturing(title).Guests)
            .Select(MbNormalizer.Normalize)
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.Ordinal);
    }

    private static Dictionary<string, HashSet<string>> OwnedTitles(IEnumerable<DiscoverSeed> seeds)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var seed in seeds)
        {
            var title = MbNormalizer.Normalize(MbNormalizer.Core(seed.Title));
            foreach (var artist in Credits(seed.Artist, seed.Title))
            {
                if (!result.TryGetValue(artist, out var titles))
                    result[artist] = titles = new HashSet<string>(StringComparer.Ordinal);
                titles.Add(title);
            }
        }
        return result;
    }

    private static bool IsOwned(Dictionary<string, HashSet<string>> owned, string artist, string title)
    {
        var name = MbNormalizer.Normalize(MbNormalizer.Core(title));
        return Credits(artist, title).Any(a => owned.TryGetValue(a, out var titles)
            && (titles.Contains(name) || titles.Any(t => MbNormalizer.SimilarityNormalized(t, name) >= SAME_TITLE)));
    }

    private sealed class Found(DiscoverSong song)
    {
        private double? evidence;

        public DiscoverSong Song { get; set; } = song;
        public List<(DiscoverSeed Seed, double Strength)> Links { get; } = [];
        public List<(Found Source, double Strength)> Steps { get; } = [];
        public IReadOnlyList<DiscoverSeed>? Album { get; set; }

        /// <summary>Many songs of one artist leading here count less than several artists agreeing.</summary>
        public double Evidence => this.evidence ??= this.Links.Count > 0
            ? this.Links.GroupBy(l => SpotifyAnalyzer.ArtistKey(l.Seed.Artist), StringComparer.Ordinal).Sum(g => Math.Sqrt(g.Sum(l => l.Strength * l.Strength)))
            : this.Steps.Sum(s => s.Strength * s.Source.Evidence);

        public IReadOnlyList<DiscoverSeed> Reasons => this.Links.Count > 0
            ? this.Links.OrderByDescending(l => l.Strength).Select(l => l.Seed).ToList()
            : this.Steps.OrderByDescending(s => s.Strength * s.Source.Evidence).SelectMany(s => s.Source.Reasons).Distinct().Take(MAX_REASONS).ToList();
    }
}
