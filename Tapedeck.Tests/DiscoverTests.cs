using Microsoft.Data.Sqlite;
using Tapedeck.Core.Discovery;
using Tapedeck.Core.ListenBrainz;
using Tapedeck.Core.MusicBrainz;
using Tapedeck.Core.Recommendations;
using Tapedeck.Data;

namespace Tapedeck.Tests;

/// <summary>Recommending songs the library does not have yet.</summary>
public sealed class DiscoverTests : IAsyncLifetime
{
    private static readonly IReadOnlySet<string> NOTHING = new HashSet<string>();

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"tapedeck-discover-{Guid.NewGuid():N}");
    private DiscoverRepository repo = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(this.dir);
        var factory = new SqliteConnectionFactory(Path.Combine(this.dir, "tapedeck.db"));
        await new Migrator(factory).MigrateAsync();
        this.repo = new DiscoverRepository(factory);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(this.dir, recursive: true);
        return Task.CompletedTask;
    }

    private static DiscoverSeed Seed(long id, string artist, string title, string? album = null, string? release = null) =>
        new(id, artist, title, album, artist, 1, $"seed-{id}", release);

    private static DiscoverSong Song(string artist, string title, double score = 100, int? length = null) =>
        new($"{artist}/{title}", artist, title, "Album", "release", score, length);

    private static DiscoverData Data(IReadOnlyList<DiscoverSeed> seeds, Dictionary<string, IReadOnlyList<DiscoverSong>>? similar = null,
        Dictionary<string, IReadOnlyList<DiscoverSong>>? albums = null) => new(seeds, similar ?? [], albums ?? []);

    private static IReadOnlyList<DiscoverCandidate> Rank(DiscoverData data) => DiscoverRanker.Rank(data, NOTHING, NOTHING);

    private static DiscoverCandidate Card(string artist, string title, DiscoverZone zone, double score = 1, params string[] from) =>
        new(Song(artist, title), zone, score, [], null, 0, from);

    [Fact]
    public void Songs_are_sorted_by_distance()
    {
        var data = Data(
            [Seed(1, "Band", "One", "Album", "release"), Seed(2, "Band", "Two", "Album", "release"), Seed(3, "Solo", "Three")],
            new() { ["seed-1"] = [Song("Fresh", "New")], ["seed-3"] = [Song("Solo", "Other")], ["Fresh/New"] = [Song("Distant", "Far")] },
            new() { ["release"] = [Song("Band", "One"), Song("Band", "Missing", 0, 200_000), Song("Band", "Interlude", 0, 40_000)] });

        var songs = Rank(data);

        Assert.Equal([("Missing", DiscoverZone.Safe), ("Other", DiscoverZone.Near), ("New", DiscoverZone.New), ("Far", DiscoverZone.Bold)],
            songs.Select(s => (s.Song.Title, s.Zone)));
        Assert.Equal(2, songs[0].AlbumOwned);
        Assert.Equal(["Band – One", "Band – Two"], songs[0].Because);
        Assert.Equal("Fresh – New", songs[3].Via);
        Assert.Equal(["Band – One"], songs[3].Because);
    }

    [Fact]
    public void Album_of_an_artist_the_library_lists_under_other_names_is_completed()
    {
        var data = Data([Seed(1, "Singer", "One", "Album", "release") with { AlbumArtist = "Band" }, Seed(2, "Guest", "Two", "Album", "release") with { AlbumArtist = "Band" }],
            albums: new() { ["release"] = [Song("Band", "Missing", 0, 200_000)] });

        var card = Assert.Single(Rank(data));
        Assert.Equal(("Missing", DiscoverZone.Safe, 2), (card.Song.Title, card.Zone, card.AlbumOwned));
    }

    [Fact]
    public void Library_songs_other_versions_and_decided_ones_are_left_out()
    {
        var data = Data([Seed(1, "Band feat. Guest", "One")], new()
        {
            ["seed-1"] =
            [
                Song("Band", "One - Remastered 2011"), Song("Guest", "One"), Song("Band", "Two (Live)"), Song("Band", "Two - Someone Remix"),
                Song("Band", "Two"), Song("Other", "Decided"), Song("Blocked", "Three"),
            ],
        });
        var decided = new HashSet<string> { Card("Other", "Decided", DiscoverZone.New).Key };

        Assert.Equal("Two", Assert.Single(DiscoverRanker.Rank(data, decided, new HashSet<string> { "blocked" })).Song.Title);
    }

    [Fact]
    public void Several_artists_agreeing_count_more_than_several_songs_of_one()
    {
        var data = Data([Seed(1, "A1", "One"), Seed(2, "A1", "Two"), Seed(3, "B1", "Three"), Seed(4, "C1", "Four")], new()
        {
            ["seed-1"] = [Song("X", "Same"), Song("Y", "Agreed")], ["seed-2"] = [Song("X", "Same")], ["seed-3"] = [Song("Y", "Agreed")],
        });

        Assert.Equal(["Agreed", "Same"], Rank(data).Select(s => s.Song.Title));
    }

    [Fact]
    public void Asks_about_one_song_of_every_artist_first()
    {
        var order = DiscoverRanker.AskOrder([Seed(1, "Big", "1"), Seed(2, "Big", "2"), Seed(4, "Small", "4"), Seed(5, "None", "5") with { RecordingId = null }]);

        Assert.Equal([2, 4, 1], order.Select(s => s.Id));
    }

    [Fact]
    public void Weight_follows_rating_and_history()
    {
        Assert.Equal(1, DiscoverRanker.Weight(null, null));
        Assert.True(DiscoverRanker.Weight(5, null) > DiscoverRanker.Weight(4, null));
        Assert.True(DiscoverRanker.Weight(null, new ListeningHistory(50, 0, null)) > 1);
        Assert.True(DiscoverRanker.Weight(1, new ListeningHistory(0, 9, null)) > 0);
    }

    [Fact]
    public void Deck_is_mostly_safe_and_near_with_the_daring_cards_last()
    {
        var zones = Enumerable.Range(0, 50).Select(i => DiscoverDeck.ZoneAt(i, 50)).ToList();

        Assert.Equal(zones.Order(), zones);
        Assert.Equal([20, 20, 7, 3], zones.CountBy(z => z).Select(z => z.Value));
    }

    [Fact]
    public void Deck_draws_every_song_once_and_spreads_the_artists()
    {
        var cards = Enum.GetValues<DiscoverZone>()
            .SelectMany(z => Enumerable.Range(0, 60).Select(i => Card($"Artist{i % 20}{z}", $"Song{i}{z}", z, 1 - i / 100.0)));
        var deck = new DiscoverDeck(cards, seed: 7);
        var drawn = new List<DiscoverCandidate>();
        while (deck.Peek() is { } card)
        {
            drawn.Add(card);
            deck.Decide(DiscoverVerdict.Later);
        }

        Assert.Equal(50, drawn.Count);
        Assert.Equal(50, drawn.Select(c => c.Key).Distinct().Count());
        Assert.All(drawn.Zip(drawn.Skip(1)), p => Assert.NotEqual(p.First.ArtistKey, p.Second.ArtistKey));
        Assert.True(drawn.GroupBy(c => c.ArtistKey).Max(g => g.Count()) <= 3);
        Assert.True(deck.IsFinished);
    }

    [Fact]
    public void No_makes_the_same_direction_rarer_and_undo_takes_it_back()
    {
        // two directions, equally good
        var cards = Enumerable.Range(0, 200).Select(i => Card($"Artist{i}", $"Song{i}", DiscoverZone.Safe, 1, i % 2 == 0 ? "even" : "odd")).ToList();
        var deck = new DiscoverDeck(cards, seed: 3);
        var even = 0;
        for (var i = 0; i < 50; i++)
        {
            var isEven = deck.Peek()!.SeedArtists[0] == "even";
            even += isEven ? 1 : 0;
            deck.Decide(isEven ? DiscoverVerdict.Never : DiscoverVerdict.Wanted);
        }
        Assert.True(even < 10, $"{even} of 50 from the unwanted direction");

        var last = deck.Undo();
        Assert.Equal(49, deck.Position);
        Assert.Same(last, deck.Peek());
    }

    [Fact]
    public void Start_deals_its_artist_and_what_goes_with_it()
    {
        static DiscoverSong Yt(string artist, string title, int length = 200_000) => new($"yt:{artist}{title}", artist, title, null, null, 0, length, $"{artist}{title}");
        var start = new DiscoverStart("Band", null,
            [Yt("Band", "Hit"), Yt("Band", "Owned"), Yt("Band", "Hit (Live)"), Yt("Band", "Skit", 30_000)],
            [[Yt("Band", "Hit"), Yt("Once", "Late")], [Yt("Twice", "Song"), Yt("Other & Band", "Together"), Yt("Blocked", "Song")], [Yt("Twice", "Song")]]);

        var cards = DiscoverRanker.RankStart(start, [Seed(1, "Band", "Owned")], NOTHING, new HashSet<string> { "blocked" });

        Assert.Equal([("Hit", DiscoverZone.Safe), ("Together", DiscoverZone.Safe), ("Song", DiscoverZone.Near), ("Late", DiscoverZone.Near)],
            cards.Select(c => (c.Song.Title, c.Zone)));
        Assert.All(cards, c => Assert.Equal("Band", c.StartedFrom));
    }

    [Fact]
    public void Deck_around_an_artist_mixes_their_songs_with_similar_ones()
    {
        var cards = Enumerable.Range(0, 30).Select(i => Card("Band", $"Song{i}", DiscoverZone.Safe))
            .Concat(Enumerable.Range(0, 60).Select(i => Card($"Artist{i}", $"Other{i}", DiscoverZone.Near)));
        var deck = new DiscoverDeck(cards, seed: 5, startArtist: "band");
        var drawn = Enumerable.Range(0, 50).Select(i => deck.Peek(i)!).ToList();

        Assert.Equal("band", drawn[0].ArtistKey);
        Assert.Equal(7, drawn.Take(20).Count(c => c.ArtistKey == "band"));
        Assert.All(drawn.Zip(drawn.Skip(1)), p => Assert.NotEqual(p.First.ArtistKey, p.Second.ArtistKey));
    }

    [Fact]
    public void Blocked_artist_leaves_the_deck()
    {
        var deck = new DiscoverDeck([Card("A1", "One", DiscoverZone.Safe), Card("A1", "Two", DiscoverZone.Safe), Card("B1", "Three", DiscoverZone.Safe)], seed: 1);
        deck.Peek(2);
        deck.RemoveArtist("a1");

        Assert.Equal("Three", deck.Peek()?.Song.Title);
        Assert.Equal(1, deck.Count);
    }

    [Fact]
    public async Task Decisions_and_answers_are_kept()
    {
        var card = Card("Band", "One", DiscoverZone.New);
        await this.repo.SaveSimilarAsync("id", [card.Song]);
        await this.repo.SaveAlbumAsync("release", []);
        await this.repo.DecideAsync(card, DiscoverVerdict.Later);
        await this.repo.DecideAsync(card, DiscoverVerdict.Wanted);
        await this.repo.SetStateAsync(card.Key, DiscoverState.NotFound);
        await this.repo.BlockArtistAsync("band", "Band");

        Assert.Equal(card.Song, Assert.Single((await this.repo.ListSimilarAsync())["id"]));
        Assert.Empty((await this.repo.ListAlbumsAsync())["release"]);
        var decision = Assert.Single(await this.repo.ListDecisionsAsync());
        Assert.Equal((card.Key, card.Song, DiscoverVerdict.Wanted, DiscoverState.NotFound), (decision.Key, decision.Song, decision.Verdict, decision.State));
        Assert.Equal("Band", (await this.repo.ListBlockedArtistsAsync())["band"]);

        await this.repo.ForgetAsync(card.Key);
        await this.repo.UnblockArtistAsync("band");
        Assert.Empty(await this.repo.ListDecisionsAsync());
        Assert.Empty(await this.repo.ListBlockedArtistsAsync());
    }

    [Fact]
    public void Answers_are_read_and_a_song_listed_twice_counts_once()
    {
        // shortened real answers
        const string SIMILAR = """
            [{"recording_mbid": "0868857f-740f-47c1-a2c7-b6323c185c63", "recording_name": "Somewhere Only We Know", "artist_credit_name": "Keane",
              "release_name": "Hopes and Fears", "release_mbid": "r1", "caa_release_mbid": "r2", "score": 223},
             {"recording_mbid": "0868857f-740f-47c1-a2c7-b6323c185c63", "recording_name": "Somewhere Only We Know", "artist_credit_name": "Keane", "release_name": null, "score": 88}]
            """;
        const string RELEASE = """
            {"id": "ab5e9dce-dc97-482d-a29f-786fe2211812", "title": "Viva la Vida or Death and All His Friends", "media": [{"tracks": [
              {"length": 151040, "title": "Life in Technicolor", "recording": {"id": "fe33d06e-ffd4-4ad9-9474-023ac977d63e", "title": "Life in Technicolor",
               "video": false, "artist-credit": [{"name": "Coldplay", "joinphrase": ""}]}}]}]}
            """;

        Assert.Equal(new DiscoverSong("0868857f-740f-47c1-a2c7-b6323c185c63", "Keane", "Somewhere Only We Know", "Hopes and Fears", "r2", 223),
            Assert.Single(ListenBrainzJson.ParseSimilarSongs(SIMILAR)));
        Assert.Equal(new DiscoverSong("fe33d06e-ffd4-4ad9-9474-023ac977d63e", "Coldplay", "Life in Technicolor",
            "Viva la Vida or Death and All His Friends", "ab5e9dce-dc97-482d-a29f-786fe2211812", 0, 151040), Assert.Single(MbJson.ParseReleaseSongs(RELEASE)));
        Assert.Throws<InvalidDataException>(() => ListenBrainzJson.ParseSimilarSongs("<!doctype html>"));
    }
}
