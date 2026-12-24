using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Tapedeck.Core.Discovery;
using Tapedeck.Resources;

namespace Tapedeck.ViewModels;

/// <summary>One card of the stack: a song the library does not have yet, and why it is recommended.</summary>
public sealed partial class DiscoverCardViewModel(DiscoverCandidate candidate) : ViewModelBase
{
    private const int SHOWN_REASONS = 2;

    public DiscoverCandidate Candidate => candidate;

    public string Title => candidate.Song.Title;

    public string Artist => candidate.Song.Artist;

    /// <summary>The artist, with the year where it is known.</summary>
    public string Byline => candidate.Song.Year is { } year ? $"{this.Artist} · {year}" : this.Artist;

    public string? Album => candidate.Song.Album;

    public string Zone => candidate.Zone switch
    {
        DiscoverZone.Safe => Strings.Discover_ZoneSafe,
        DiscoverZone.Near => Strings.Discover_ZoneNear,
        DiscoverZone.New => Strings.Discover_ZoneNew,
        _ => Strings.Discover_ZoneBold,
    };

    public string Reason => candidate switch
    {
        { StartedFrom: { } start, Zone: DiscoverZone.Safe } => string.Format(Strings.Discover_BecauseStartArtist, start),
        { StartedFrom: { } start } => string.Format(Strings.Discover_BecauseStart, start),
        { AlbumOwned: > 0 } => string.Format(Strings.Discover_BecauseAlbum, candidate.AlbumOwned),
        { Via: { } via } => string.Format(Strings.Discover_BecauseVia, via),
        _ => string.Format(Strings.Discover_Because, string.Join(", ", candidate.Because.Take(SHOWN_REASONS))),
    };

    /// <summary>The album cover, once it is loaded.</summary>
    [ObservableProperty]
    public partial string? CoverPath { get; set; }
}
