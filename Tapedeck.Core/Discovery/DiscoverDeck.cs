namespace Tapedeck.Core.Discovery;

/// <summary>
/// One stack of cards, from obvious to daring. A card is drawn only shortly before it is shown, so the stack follows
/// the user: a "no" makes songs from the same direction rarer, a "yes" more frequent.
/// </summary>
public sealed class DiscoverDeck
{
    public const int SIZE = 50;

    // the zones' shares of the stack, in order: mostly what fits for sure, daring ones only as the last few cards
    private static readonly double[] SHARES = [0.4, 0.4, 0.14, 0.06];

    private const int MAX_PER_FAMILIAR_ARTIST = 3;
    private const int MAX_PER_ARTIST = 2;
    private const int MAX_OF_START_ARTIST = 12;
    private const int ARTIST_GAP = 2;

    // songs reached over the same song in between sound alike
    private const int MAX_PER_STEP = 2;

    // the draw takes one of this many best, the further out the more evenly
    private const int DRAW_FROM = 12;
    private static readonly double[] TEMPERATURES = [0.08, 0.12, 0.2, 0.35];

    private const double LIKED = 1.25;
    private const double DISLIKED = 0.7;
    private const double DISLIKED_ARTIST = 0.4;

    private readonly Dictionary<DiscoverZone, List<DiscoverCandidate>> pools;
    private readonly List<DiscoverCandidate> cards = [];
    private readonly List<DiscoverVerdict> verdicts = [];
    private readonly Random random;
    private readonly string? startArtist;

    /// <param name="startArtist">Key of the artist the user started the stack with: more of their songs are wanted.</param>
    public DiscoverDeck(IEnumerable<DiscoverCandidate> candidates, int seed, int size = SIZE, string? startArtist = null)
    {
        this.startArtist = startArtist;
        this.random = new Random(seed);
        this.pools = Enum.GetValues<DiscoverZone>().ToDictionary(z => z, _ => new List<DiscoverCandidate>());
        foreach (var candidate in candidates)
            this.pools[candidate.Zone].Add(candidate);
        this.Count = Math.Min(size, this.pools.Values.Sum(p => p.Count));
    }

    /// <summary>Cards in the stack; fewer than planned when too little is known yet or the artists repeat too much.</summary>
    public int Count { get; private set; }

    /// <summary>The card on top, from 0; <see cref="Count"/> when the stack is through.</summary>
    public int Position => this.verdicts.Count;

    public bool IsFinished => this.Position >= this.Count;

    /// <summary>The top card (0) or one of those below it.</summary>
    public DiscoverCandidate? Peek(int below = 0)
    {
        var index = this.Position + below;
        while (this.cards.Count <= index && this.cards.Count < this.Count)
        {
            if (this.Draw(this.cards.Count) is not { } card)
            {
                this.Count = this.cards.Count;
                break;
            }
            this.cards.Add(card);
        }
        return index < this.cards.Count ? this.cards[index] : null;
    }

    /// <summary>Takes the top card off with the user's word on it.</summary>
    public void Decide(DiscoverVerdict verdict)
    {
        if (this.Peek() is null)
            throw new InvalidOperationException("The stack is through.");
        this.verdicts.Add(verdict);
    }

    /// <summary>Puts the last card back on top; its verdict no longer counts.</summary>
    /// <returns><c>null</c> when nothing was decided yet.</returns>
    public DiscoverCandidate? Undo()
    {
        if (this.verdicts.Count == 0)
            return null;
        this.verdicts.RemoveAt(this.verdicts.Count - 1);
        return this.cards[this.verdicts.Count];
    }

    /// <summary>Drops the cards of an artist that are drawn but not shown yet, and all in the pools.</summary>
    public void RemoveArtist(string artistKey)
    {
        this.cards.RemoveAll(c => c.ArtistKey == artistKey && this.cards.IndexOf(c) >= this.Position);
        foreach (var pool in this.pools.Values)
            pool.RemoveAll(c => c.ArtistKey == artistKey);
        this.Count = Math.Min(this.Count, this.cards.Count + this.pools.Values.Sum(p => p.Count));
    }

    /// <summary>The zone planned for a place in the stack.</summary>
    public static DiscoverZone ZoneAt(int index, int count)
    {
        var place = (index + 0.5) / count;
        for (var zone = 0; zone < SHARES.Length - 1; zone++)
        {
            if (place < SHARES[zone])
                return (DiscoverZone)zone;
            place -= SHARES[zone];
        }
        return (DiscoverZone)(SHARES.Length - 1);
    }

    private DiscoverCandidate? Draw(int index)
    {
        var planned = (int)ZoneAt(index, this.Count);
        // an empty zone is replaced by the closest one, rather a safer one
        foreach (var zone in this.pools.Keys.OrderBy(z => Math.Abs((int)z - planned)).ThenBy(z => z))
        {
            var pool = this.pools[zone];
            var recent = this.cards.TakeLast(ARTIST_GAP).Select(c => c.ArtistKey).ToHashSet(StringComparer.Ordinal);
            var allowed = pool
                .Where(c => !recent.Contains(c.ArtistKey)
                    && this.cards.Count(o => o.ArtistKey == c.ArtistKey) < this.MaxOf(c, zone)
                    && (c.Via is null || this.cards.Count(o => o.Via == c.Via) < MAX_PER_STEP))
                .ToList();
            if (allowed.Count == 0)
                continue;

            var opinions = this.Opinions();
            var best = allowed.Select(c => (Card: c, Score: c.Score * Opinion(opinions, c)))
                .OrderByDescending(c => c.Score)
                .Take(DRAW_FROM)
                .ToList();
            var card = this.Pick(best, TEMPERATURES[(int)zone]);
            pool.Remove(card);
            return card;
        }
        return null;
    }

    private int MaxOf(DiscoverCandidate card, DiscoverZone zone) =>
        card.ArtistKey == this.startArtist ? MAX_OF_START_ARTIST
        : zone == DiscoverZone.Safe ? MAX_PER_FAMILIAR_ARTIST
        : MAX_PER_ARTIST;

    /// <summary>Softmax over the scores relative to the best one.</summary>
    private DiscoverCandidate Pick(List<(DiscoverCandidate Card, double Score)> from, double temperature)
    {
        var top = Math.Max(from[0].Score, double.Epsilon);
        var weights = from.Select(c => Math.Exp((c.Score / top - 1) / temperature)).ToList();
        var target = this.random.NextDouble() * weights.Sum();
        for (var i = 0; i < from.Count; i++)
        {
            target -= weights[i];
            if (target <= 0)
                return from[i].Card;
        }
        return from[^1].Card;
    }

    /// <summary>What the decisions so far say about artists: the ones that led to a card, and the card's own.</summary>
    private Dictionary<string, double> Opinions()
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var i = 0; i < this.verdicts.Count; i++)
        {
            if (this.verdicts[i] == DiscoverVerdict.Later)
                continue;
            var (card, liked) = (this.cards[i], this.verdicts[i] == DiscoverVerdict.Wanted);
            foreach (var artist in card.SeedArtists.Where(a => a != card.ArtistKey))
                result[artist] = result.GetValueOrDefault(artist, 1) * (liked ? LIKED : DISLIKED);
            result[card.ArtistKey] = result.GetValueOrDefault(card.ArtistKey, 1) * (liked ? LIKED : DISLIKED_ARTIST);
        }
        return result;
    }

    private static double Opinion(Dictionary<string, double> opinions, DiscoverCandidate card)
    {
        var own = opinions.GetValueOrDefault(card.ArtistKey, 1);
        var others = card.SeedArtists.Where(a => a != card.ArtistKey).Select(a => Math.Log(opinions.GetValueOrDefault(a, 1))).DefaultIfEmpty(0).Average();
        return own * Math.Exp(others);
    }
}
