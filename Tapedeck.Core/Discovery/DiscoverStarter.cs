using Tapedeck.Core.MusicBrainz;
using Tapedeck.Core.Spotify;
using Tapedeck.Core.YouTubeMusic;

namespace Tapedeck.Core.Discovery;

/// <summary>What the user wants a stack around, and what YouTube Music plays along with it.</summary>
/// <param name="Artist">Empty for a stack that is only limited to years or a genre.</param>
/// <param name="Title">The song it starts from; <c>null</c> for a whole artist.</param>
/// <param name="Songs">Songs of the artist, most popular first.</param>
/// <param name="Radios">Songs that go with the start, one list per song asked about, the most telling list first.</param>
/// <param name="Label">What the cards name as their reason, when it is more than the artist or song.</param>
public sealed record DiscoverStart(string Artist, string? Title, IReadOnlyList<DiscoverSong> Songs, IReadOnlyList<IReadOnlyList<DiscoverSong>> Radios,
    string? Label = null)
{
    public string Name => this.Label ?? (this.Title is null ? this.Artist : $"{this.Artist} – {this.Title}");
}

/// <summary>Turns "OneRepublic" or "Counting Stars" into songs for a stack. Sends what the user typed to YouTube Music.</summary>
public sealed class DiscoverStarter(YtMusicClient music, DiscoverRadios radios)
{
    private const double SAME_NAME = 0.9;

    // an artist of that name further down is a coincidence
    private const int TOP_HITS = 5;

    // one radio holds about 50 songs, too few once those of the library are out
    private const int RADIOS = 3;

    /// <returns><c>null</c> when nothing is found.</returns>
    /// <exception cref="Services.YtThrottledException">YouTube asks to slow down.</exception>
    /// <exception cref="HttpRequestException">YouTube Music cannot be reached.</exception>
    /// <exception cref="InvalidDataException">The answer cannot be read.</exception>
    public async Task<DiscoverStart?> FindAsync(string text, CancellationToken ct = default)
    {
        var hits = Releases(await music.SearchSongsAsync(text, ct));
        if (hits.Count == 0)
            return null;

        var named = hits.Take(TOP_HITS).FirstOrDefault(s => MbNormalizer.Similarity(s.Artist, text) >= SAME_NAME);
        var first = named ?? hits[0];
        // no artist of that name, and the title is in the text: "counting stars", "onerepublic counting stars"
        var isSong = named is null && MbNormalizer.ContainsWords(MbNormalizer.Normalize(text), MbNormalizer.Normalize(MbNormalizer.Core(first.Title)));
        var artist = named?.Artist ?? MainArtist(first.Artist);
        var artistKey = SpotifyAnalyzer.ArtistKey(artist);

        var songs = (named is not null ? hits : Releases(await music.SearchSongsAsync(artist, ct)))
            .Where(s => SpotifyAnalyzer.ArtistKey(s.Artist) == artistKey)
            .ToList();
        var from = (isSong ? songs.Prepend(first) : songs.DefaultIfEmpty(first)).DistinctBy(s => s.VideoId).Take(RADIOS);
        var found = await Task.WhenAll(from.Select(s => radios.GetAsync(s.VideoId, ct)));

        return new DiscoverStart(artist, isSong ? first.Title : null, (isSong ? songs.Prepend(first) : songs).DistinctBy(s => s.VideoId).Select(DiscoverRadios.ToSong).ToList(), found);
    }

    private static List<YtMusicSong> Releases(IEnumerable<YtMusicSong> songs) => songs.Where(s => s.IsRelease).ToList();

    private static string MainArtist(string artist) => MbNormalizer.SplitArtists(MbNormalizer.SplitFeaturing(artist).Main).FirstOrDefault() ?? artist;
}
