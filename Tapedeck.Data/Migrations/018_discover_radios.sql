-- What YouTube Music plays along with a video, as a JSON list of DiscoverSong. Asked again after some weeks.
CREATE TABLE discover_radios (
    video_id   TEXT PRIMARY KEY,
    songs_json TEXT NOT NULL,
    fetched_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%SZ', 'now'))
);
