using Tapedeck.Core.Discovery;

namespace Tapedeck.Core;

/// <summary>The cached answers behind the recommendations and the user's decisions about them.</summary>
public interface IDiscoverRepository
{
    /// <summary>Cached similar songs by recording id.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<DiscoverSong>>> ListSimilarAsync();

    /// <summary>Cached album songs by release id.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<DiscoverSong>>> ListAlbumsAsync();

    /// <summary>Stores an answer, also an empty one, so it is not asked for again.</summary>
    Task SaveSimilarAsync(string recordingId, IReadOnlyList<DiscoverSong> songs);

    Task SaveAlbumAsync(string releaseId, IReadOnlyList<DiscoverSong> songs);

    /// <summary>What YouTube Music plays along with a video; <c>null</c> when it was not asked since <paramref name="since"/>.</summary>
    Task<IReadOnlyList<DiscoverSong>?> GetRadioAsync(string videoId, DateTimeOffset since);

    Task SaveRadioAsync(string videoId, IReadOnlyList<DiscoverSong> songs);

    /// <summary>All decisions, newest first.</summary>
    Task<IReadOnlyList<DiscoverDecision>> ListDecisionsAsync();

    /// <summary>Stores a decision; a new one about the same song replaces the old.</summary>
    Task DecideAsync(DiscoverCandidate card, DiscoverVerdict verdict);

    /// <summary>What became of a wanted song.</summary>
    Task SetStateAsync(string songKey, DiscoverState state, long? trackId = null);

    /// <summary>Takes a decision back; the song may be recommended again.</summary>
    Task ForgetAsync(string songKey);

    /// <summary>Artists never to recommend, name by key.</summary>
    Task<IReadOnlyDictionary<string, string>> ListBlockedArtistsAsync();

    Task BlockArtistAsync(string artistKey, string name);

    Task UnblockArtistAsync(string artistKey);
}
