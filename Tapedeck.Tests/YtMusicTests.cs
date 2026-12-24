using System.Net;
using Microsoft.Data.Sqlite;
using Tapedeck.Core.Discovery;
using Tapedeck.Core.LastFm;
using Tapedeck.Core.ListenBrainz;
using Tapedeck.Core.MusicBrainz;
using Tapedeck.Core.Recommendations;
using Tapedeck.Core.Spotify;
using Tapedeck.Core.YouTubeMusic;
using Tapedeck.Data;

namespace Tapedeck.Tests;

/// <summary>The direct search of YouTube Music, with shortened real answers.</summary>
public sealed class YtMusicTests : IAsyncLifetime
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"tapedeck-ytmusic-{Guid.NewGuid():N}");
    private DiscoverRepository repo = null!;
    private TrackRepository tracks = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(this.dir);
        var factory = new SqliteConnectionFactory(Path.Combine(this.dir, "tapedeck.db"));
        await new Migrator(factory).MigrateAsync();
        this.repo = new DiscoverRepository(factory);
        this.tracks = new TrackRepository(factory);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(this.dir, recursive: true);
        return Task.CompletedTask;
    }

    private static string Hit(string id, string title, string artist, string album, string length) => $$$"""
        {"musicResponsiveListItemRenderer": {
          "thumbnail": {"musicThumbnailRenderer": {"thumbnail": {"thumbnails": [{"url": "https://img/{{{id}}}=w60-h60-l90-rj"}, {"url": "https://img/{{{id}}}=w120-h120-l90-rj"}]}} },
          "overlay": {"watchEndpointMusicConfig": {"musicVideoType": "MUSIC_VIDEO_TYPE_ATV"}},
          "flexColumns": [
            {"musicResponsiveListItemFlexColumnRenderer": {"text": {"runs": [{"text": "{{{title}}}"}]}} },
            {"musicResponsiveListItemFlexColumnRenderer": {"text": {"runs": [{"text": "{{{artist}}}"}, {"text": " • "}, {"text": "{{{album}}}"}, {"text": " • "}, {"text": "{{{length}}}"}]}} },
            {"musicResponsiveListItemFlexColumnRenderer": {"text": {"runs": [{"text": "1.5B plays"}]}} }],
          "playlistItemData": {"videoId": "{{{id}}}"}} }
        """;

    private static string Panel(string id, string title, string byline, string type) => $$$"""
        {"playlistPanelVideoRenderer": {"title": {"runs": [{"text": "{{{title}}}"}]}, "longBylineText": {"runs": [{"text": "{{{byline}}}"}]},
          "thumbnail": {"thumbnails": [{"url": "https://img/{{{id}}}=w544-h544-l90-rj"}]}, "lengthText": {"runs": [{"text": "3:55"}]},
          "navigationEndpoint": {"musicVideoType": "{{{type}}}"}, "videoId": "{{{id}}}"}}
        """;

    private static string Page(params string[] items) => $$$"""{"contents": {"tabs": [{"contents": [{{{string.Join(',', items)}}}]}]}}""";

    private static readonly string ONE_REPUBLIC = Page(Hit("a1", "Counting Stars", "OneRepublic", "Native", "4:18"),
        Hit("a2", "Apologize (feat. OneRepublic)", "Timbaland", "Shock Value", "3:05"), Hit("a3", "Secrets", "OneRepublic", "Waking Up", "3:45"));

    private sealed class Answers(Func<string, string> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            new(HttpStatusCode.OK) { Content = new StringContent(answer(await request.Content!.ReadAsStringAsync(ct))) };
    }

    private sealed class Tags : ILastFmTags
    {
        public List<string> Asked { get; } = [];

        public Task<IReadOnlyList<LastFmTag>> GetArtistTagsAsync(string apiKey, string artist, CancellationToken ct = default)
        {
            this.Asked.Add(artist);
            return Task.FromResult<IReadOnlyList<LastFmTag>>(artist switch
            {
                "Muse" => [new LastFmTag("alternative rock", 100), new LastFmTag("pop", 20)],
                "Kesha" => [new LastFmTag("pop", 100), new LastFmTag("rock", 12)],
                _ => [],
            });
        }
    }

    [Fact]
    public async Task Filter_keeps_the_years_and_the_genre_of_the_artist()
    {
        const string SONG = "MUSIC_VIDEO_TYPE_ATV";
        var requests = 0;
        var music = new YtMusicClient(new HttpClient(new Answers(body =>
        {
            requests++;
            return body.Contains("playlistId", StringComparison.Ordinal)
                ? Page(Panel("b1", "Madness", "Muse • The 2nd Law • 2012", SONG), Panel("b2", "Uprising", "Muse • The Resistance • 2009", SONG),
                    Panel("b3", "Die Young", "Kesha • Warrior • 2012", SONG), Panel("b4", "Nobody Knows", "Unknown • Album • 2013", SONG))
                : Page(Hit("b1", "Madness", "Muse", "The 2nd Law", "4:42"));
        })));
        var http = new HttpClient();
        var tags = new Tags();
        var finder = new DiscoverFilterFinder(music, new DiscoverRadios(music, this.repo),
            new DiscoverCollector(this.tracks, this.repo, new ListenBrainzClient(http), new MbClient(http)), this.tracks, tags);
        var filter = new DiscoverFilter(2010, 2013, "Rock");

        var cards = await finder.FindAsync(filter, null, "Rock · 2010–2013", "key");

        // an artist without tags stays, but further back
        Assert.Equal(["Madness", "Nobody Knows"], cards.OrderByDescending(c => c.Score).Select(c => c.Song.Title));
        Assert.All(cards, c => Assert.Equal("Rock · 2010–2013", c.StartedFrom));
        Assert.Equal(["Kesha", "Muse", "Unknown"], tags.Asked.Order());

        // the second time the radios and genres are known; only the search for a start is asked again
        requests = 0;
        Assert.Equal(2, (await finder.FindAsync(filter, null, "Rock", "key")).Count);
        Assert.Equal(3, requests);
        Assert.Equal(3, tags.Asked.Count);
    }

    [Fact]
    public void Years_and_genres_are_matched()
    {
        Assert.True(new DiscoverFilter(2010, 2013).FitsYear(2010));
        Assert.True(new DiscoverFilter(ToYear: 2013).FitsYear(1980));
        Assert.False(new DiscoverFilter(2010).FitsYear(2009));
        Assert.False(new DiscoverFilter(2010).FitsYear(null));
        Assert.True(new DiscoverFilter(Genre: "Rock").FitsYear(null));

        Assert.True(DiscoverFilterFinder.IsOfGenre([new ArtistTag("indie rock", 50), new ArtistTag("pop", 100)], "Rock"));
        Assert.False(DiscoverFilterFinder.IsOfGenre([new ArtistTag("indie rock", 20), new ArtistTag("pop", 100)], "Rock"));
        Assert.Null(DiscoverFilterFinder.IsOfGenre([new ArtistTag("seen live", 100)], "Rock"));
    }

    [Fact]
    public async Task Radio_is_asked_again_only_after_some_time()
    {
        var song = new DiscoverSong("yt:a", "Band", "Song", null, null, VideoId: "a", Year: 2012);
        await this.repo.SaveRadioAsync("a", [song]);

        Assert.Equal(song, Assert.Single((await this.repo.GetRadioAsync("a", DateTimeOffset.UtcNow.AddDays(-1)))!));
        Assert.Null(await this.repo.GetRadioAsync("a", DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.Null(await this.repo.GetRadioAsync("b", DateTimeOffset.UtcNow.AddDays(-1)));
    }

    [Fact]
    public void Songs_are_read_with_artist_length_and_cover()
    {
        Assert.Equal(new YtMusicSong("a1", "Counting Stars", "OneRepublic", "Native", 258, true, "https://img/a1=w544-h544-l90-rj"),
            YtMusicJson.ParseSearch(ONE_REPUBLIC)[0]);

        var radio = YtMusicJson.ParseRadio(Page(Panel("b1", "I Lived", "OneRepublic • Native • 2013", "MUSIC_VIDEO_TYPE_ATV"),
            Panel("b2", "Sweater Weather", "The Neighbourhood • 19M views • 171K likes", "MUSIC_VIDEO_TYPE_OMV")));
        Assert.Equal(new YtMusicSong("b1", "I Lived", "OneRepublic", "Native", 235, true, "https://img/b1=w544-h544-l90-rj", 2013), radio[0]);
        Assert.Equal((false, null), (radio[1].IsRelease, radio[1].Album));

        Assert.Empty(YtMusicJson.ParseSearch("{}"));
        Assert.Throws<InvalidDataException>(() => YtMusicJson.ParseSearch("<!doctype html>"));
    }

    [Fact]
    public void Original_is_taken_and_never_a_cover()
    {
        var wanted = DiscoverFinder.ToSearchSong(new DiscoverSong("id", "Dua Lipa", "Don't Start Now", null, null));
        var cover = Hit("c1", "Don't Start Now", "Retro POP", "Don't Start Now", "3:03");
        var original = Hit("c2", "Don't Start Now", "Dua Lipa", "Don't Start Now", "3:04");

        SpotifyYtMatch Match(params string[] hits) => SpotifyYtMatcher.Match(wanted, YtMusicJson.ParseSearch(Page(hits)).Select(s => s.ToSearchResult()));

        var match = Match(cover, original);
        Assert.Equal((SpotifyMatchState.Sure, "c2"), (match.State, match.Best?.Video.VideoId));
        Assert.Equal(SpotifyMatchState.NotFound, Match(cover).State);
    }

    [Theory]
    [InlineData("onerepublic", null, 2)]
    [InlineData("counting stars", "Counting Stars", 2)]
    [InlineData("one republic songs", null, 2)]
    public async Task Start_is_understood_as_artist_or_song(string text, string? title, int radios)
    {
        var music = new YtMusicClient(new HttpClient(new Answers(body => body.Contains("playlistId", StringComparison.Ordinal)
            ? Page(Panel("b1", "Believer", "Imagine Dragons • Evolve • 2017", "MUSIC_VIDEO_TYPE_ATV"), Panel("b2", "Video", "Someone • 1 view", "MUSIC_VIDEO_TYPE_OMV"))
            : ONE_REPUBLIC)));

        var start = await new DiscoverStarter(music, new DiscoverRadios(music, this.repo)).FindAsync(text);

        Assert.Equal(("OneRepublic", title), (start?.Artist, start?.Title));
        Assert.Equal(["Counting Stars", "Secrets"], start!.Songs.Select(s => s.Title));
        Assert.Equal(radios, start.Radios.Count);
        Assert.All(start.Radios, r => Assert.Equal("a1".Length, Assert.Single(r).VideoId!.Length));
    }
}
