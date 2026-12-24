namespace Tapedeck.Core.Discovery;

/// <summary>What a stack is limited to.</summary>
/// <param name="FromYear">First year, inclusive; <c>null</c> for no limit.</param>
/// <param name="ToYear">Last year, inclusive; <c>null</c> for no limit.</param>
/// <param name="Genre">Name of a main genre (<see cref="Genres.GenreMap.ALL"/>); <c>null</c> for all.</param>
public sealed record DiscoverFilter(int? FromYear = null, int? ToYear = null, string? Genre = null)
{
    public bool HasYears => this.FromYear is not null || this.ToYear is not null;

    public bool IsEmpty => !this.HasYears && this.Genre is null;

    /// <summary>A song of an unknown year does not fit once years are asked for.</summary>
    public bool FitsYear(int? year) =>
        !this.HasYears || (year is { } y && y >= (this.FromYear ?? int.MinValue) && y <= (this.ToYear ?? int.MaxValue));
}
