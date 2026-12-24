-- Recommendations of songs the library does not have ("Discover").

-- Answers of the web services as JSON lists of DiscoverSong, also empty ones, so nothing is asked twice.
-- Similar songs are kept by MusicBrainz recording, album songs by MusicBrainz release.
CREATE TABLE discover_similar (
    recording_id TEXT PRIMARY KEY,
    songs_json   TEXT NOT NULL,
    fetched_at   TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))
);

CREATE TABLE discover_albums (
    release_id TEXT PRIMARY KEY,
    songs_json TEXT NOT NULL,
    fetched_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))
);

-- What the user said about a recommended song, by SpotifyAnalyzer.SongKey. state only means something for 'wanted'.
CREATE TABLE discover_decisions (
    song_key   TEXT PRIMARY KEY,
    song_json  TEXT NOT NULL,
    verdict    TEXT NOT NULL CHECK (verdict IN ('wanted', 'never', 'later')),
    state      TEXT NOT NULL DEFAULT 'queued' CHECK (state IN ('queued', 'unsure', 'not_found', 'failed', 'added')),
    track_id   INTEGER REFERENCES tracks (id) ON DELETE SET NULL,
    decided_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
);

CREATE TABLE discover_blocked_artists (
    artist_key TEXT PRIMARY KEY,
    name       TEXT NOT NULL,
    blocked_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))
);
