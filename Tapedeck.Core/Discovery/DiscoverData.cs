using Tapedeck.Core.Spotify;

namespace Tapedeck.Core.Discovery;

/// <summary>A song of the library as a starting point for recommendations.</summary>
/// <param name="Weight">How much it says about the taste, 1 for a song that is simply in the library.</param>
/// <param name="RecordingId">MusicBrainz ids; <c>null</c> for a song without a match, which cannot be asked about.</param>
public sealed record DiscoverSeed(long Id, string Artist, string Title, string? Album, string AlbumArtist, double Weight,
    string? RecordingId, string? ReleaseId);

/// <summary>A song a web service names, with its MusicBrainz ids or, from YouTube Music, its video.</summary>
/// <param name="RecordingId">Its MusicBrainz id, or <c>yt:</c> and the video id.</param>
/// <param name="Score">How often it was heard along with the asked song; comparable within one answer. 0 for an album's song.</param>
/// <param name="ReleaseId">For the cover.</param>
/// <param name="VideoId">The video of a song from YouTube Music; the others are searched when needed.</param>
/// <param name="CoverUrl">The cover of a song from YouTube Music.</param>
/// <param name="Year">Of its album, where YouTube Music names it.</param>
public sealed record DiscoverSong(string RecordingId, string Artist, string Title, string? Album, string? ReleaseId,
    double Score = 0, int? LengthMs = null, string? VideoId = null, string? CoverUrl = null, int? Year = null);

/// <summary>What is known so far; the answers of the web services come from the cache.</summary>
/// <param name="Similar">Songs similar to a recording, by its id. Not only of library songs: also of some found ones.</param>
/// <param name="Albums">The songs of a release, by its id.</param>
public sealed record DiscoverData(
    IReadOnlyList<DiscoverSeed> Seeds,
    IReadOnlyDictionary<string, IReadOnlyList<DiscoverSong>> Similar,
    IReadOnlyDictionary<string, IReadOnlyList<DiscoverSong>> Albums);

/// <summary>How far a recommendation is from the library, from obvious to daring.</summary>
public enum DiscoverZone
{
    /// <summary>Missing songs of albums and artists the library has several songs of.</summary>
    Safe,
    /// <summary>Other songs of library artists, and songs many library songs lead to.</summary>
    Near,
    /// <summary>Artists the library does not have, similar to a few of its songs.</summary>
    New,
    /// <summary>Similar to something that is similar: two steps away.</summary>
    Bold,
}

/// <param name="Because">The library songs that led here, strongest first.</param>
/// <param name="Via">For <see cref="DiscoverZone.Bold"/>: the song in between.</param>
/// <param name="AlbumOwned">How many songs of its album the library has, when that is the reason; else 0.</param>
/// <param name="SeedArtists">Keys of the library artists that led here; a decision about the song counts for them.</param>
/// <param name="StartedFrom">What the user started the stack with, when that is the reason.</param>
public sealed record DiscoverCandidate(DiscoverSong Song, DiscoverZone Zone, double Score, IReadOnlyList<string> Because,
    string? Via, int AlbumOwned, IReadOnlyList<string> SeedArtists, string? StartedFrom = null)
{
    public string Key { get; } = SpotifyAnalyzer.SongKey(Song.Artist, Song.Title);

    public string ArtistKey { get; } = SpotifyAnalyzer.ArtistKey(Song.Artist);
}

/// <summary>What the user said about a recommendation.</summary>
public enum DiscoverVerdict
{
    /// <summary>Find it on YouTube and download it.</summary>
    Wanted,
    /// <summary>Never recommend it again.</summary>
    Never,
    /// <summary>Not now; it may come back after some time.</summary>
    Later,
}

/// <summary>What became of a wanted song.</summary>
public enum DiscoverState
{
    Queued,
    /// <summary>Only uncertain videos were found; the user decides.</summary>
    Unsure,
    NotFound,
    Failed,
    /// <summary>In the library; the download shows its own status there.</summary>
    Added,
}

/// <summary>A stored decision about a song.</summary>
public sealed record DiscoverDecision(string Key, DiscoverSong Song, DiscoverVerdict Verdict, DiscoverState State, long? TrackId,
    DateTimeOffset DecidedAt);
