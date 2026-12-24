using System.Globalization;
using System.Text.Json;
using Dapper;
using Tapedeck.Core;
using Tapedeck.Core.Discovery;

namespace Tapedeck.Data;

public sealed class DiscoverRepository(SqliteConnectionFactory connectionFactory) : IDiscoverRepository
{
    public Task<IReadOnlyDictionary<string, IReadOnlyList<DiscoverSong>>> ListSimilarAsync() =>
        this.ListSongsAsync("SELECT recording_id AS id, songs_json AS json FROM discover_similar;");

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DiscoverSong>>> ListAlbumsAsync() =>
        this.ListSongsAsync("SELECT release_id AS id, songs_json AS json FROM discover_albums;");

    public Task SaveSimilarAsync(string recordingId, IReadOnlyList<DiscoverSong> songs) =>
        this.ExecuteAsync("INSERT OR REPLACE INTO discover_similar (recording_id, songs_json) VALUES (@recordingId, @json);",
            new { recordingId, json = JsonSerializer.Serialize(songs) });

    public Task SaveAlbumAsync(string releaseId, IReadOnlyList<DiscoverSong> songs) =>
        this.ExecuteAsync("INSERT OR REPLACE INTO discover_albums (release_id, songs_json) VALUES (@releaseId, @json);",
            new { releaseId, json = JsonSerializer.Serialize(songs) });

    public async Task<IReadOnlyList<DiscoverSong>?> GetRadioAsync(string videoId, DateTimeOffset since)
    {
        await using var connection = await connectionFactory.OpenAsync();
        var json = await connection.QuerySingleOrDefaultAsync<string?>(
            "SELECT songs_json FROM discover_radios WHERE video_id = @videoId AND fetched_at >= @since;",
            new { videoId, since = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) });
        return json is null ? null : JsonSerializer.Deserialize<List<DiscoverSong>>(json);
    }

    public Task SaveRadioAsync(string videoId, IReadOnlyList<DiscoverSong> songs) =>
        this.ExecuteAsync("INSERT OR REPLACE INTO discover_radios (video_id, songs_json) VALUES (@videoId, @json);",
            new { videoId, json = JsonSerializer.Serialize(songs) });

    public async Task<IReadOnlyList<DiscoverDecision>> ListDecisionsAsync()
    {
        await using var connection = await connectionFactory.OpenAsync();
        var rows = await connection.QueryAsync<Row>(
            "SELECT song_key, song_json, verdict, state, track_id, decided_at FROM discover_decisions ORDER BY decided_at DESC, rowid DESC;");
        return rows.Select(r => new DiscoverDecision(r.SongKey, JsonSerializer.Deserialize<DiscoverSong>(r.SongJson)!,
            ParseVerdict(r.Verdict), ParseState(r.State), r.TrackId,
            DateTimeOffset.Parse(r.DecidedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal))).ToList();
    }

    public Task DecideAsync(DiscoverCandidate card, DiscoverVerdict verdict) =>
        this.ExecuteAsync("INSERT OR REPLACE INTO discover_decisions (song_key, song_json, verdict) VALUES (@Key, @json, @verdict);",
            new { card.Key, json = JsonSerializer.Serialize(card.Song), verdict = ToDb(verdict) });

    public Task SetStateAsync(string songKey, DiscoverState state, long? trackId = null) =>
        this.ExecuteAsync("UPDATE discover_decisions SET state = @state, track_id = COALESCE(@trackId, track_id) WHERE song_key = @songKey;",
            new { songKey, state = ToDb(state), trackId });

    public Task ForgetAsync(string songKey) =>
        this.ExecuteAsync("DELETE FROM discover_decisions WHERE song_key = @songKey;", new { songKey });

    public async Task<IReadOnlyDictionary<string, string>> ListBlockedArtistsAsync()
    {
        await using var connection = await connectionFactory.OpenAsync();
        var rows = await connection.QueryAsync<(string Key, string Name)>("SELECT artist_key, name FROM discover_blocked_artists;");
        return rows.ToDictionary(r => r.Key, r => r.Name, StringComparer.Ordinal);
    }

    public Task BlockArtistAsync(string artistKey, string name) =>
        this.ExecuteAsync("INSERT OR REPLACE INTO discover_blocked_artists (artist_key, name) VALUES (@artistKey, @name);", new { artistKey, name });

    public Task UnblockArtistAsync(string artistKey) =>
        this.ExecuteAsync("DELETE FROM discover_blocked_artists WHERE artist_key = @artistKey;", new { artistKey });

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<DiscoverSong>>> ListSongsAsync(string sql)
    {
        await using var connection = await connectionFactory.OpenAsync();
        var rows = (await connection.QueryAsync<(string Id, string Json)>(sql)).AsList();
        // a full cache is some megabytes of JSON
        return await Task.Run(() => rows.ToDictionary(r => r.Id,
            r => (IReadOnlyList<DiscoverSong>)(JsonSerializer.Deserialize<List<DiscoverSong>>(r.Json) ?? []), StringComparer.Ordinal));
    }

    private async Task ExecuteAsync(string sql, object parameters)
    {
        await using var connection = await connectionFactory.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private static string ToDb(DiscoverVerdict verdict) => verdict switch
    {
        DiscoverVerdict.Wanted => "wanted",
        DiscoverVerdict.Never => "never",
        _ => "later",
    };

    private static DiscoverVerdict ParseVerdict(string value) => value switch
    {
        "wanted" => DiscoverVerdict.Wanted,
        "never" => DiscoverVerdict.Never,
        _ => DiscoverVerdict.Later,
    };

    private static string ToDb(DiscoverState state) => state switch
    {
        DiscoverState.Unsure => "unsure",
        DiscoverState.NotFound => "not_found",
        DiscoverState.Failed => "failed",
        DiscoverState.Added => "added",
        _ => "queued",
    };

    private static DiscoverState ParseState(string value) => value switch
    {
        "unsure" => DiscoverState.Unsure,
        "not_found" => DiscoverState.NotFound,
        "failed" => DiscoverState.Failed,
        "added" => DiscoverState.Added,
        _ => DiscoverState.Queued,
    };

    private sealed class Row
    {
        public string SongKey { get; init; } = string.Empty;
        public string SongJson { get; init; } = string.Empty;
        public string Verdict { get; init; } = string.Empty;
        public string State { get; init; } = string.Empty;
        public long? TrackId { get; init; }
        public string DecidedAt { get; init; } = string.Empty;
    }
}
