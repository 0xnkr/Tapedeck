-- Until 1.6.0-beta.1 the tag writer stamped tags_written_at when it was done, not when it had read the values.
-- Lyrics that LRCLIB delivered in between (on the phone right after a download) counted as written, though the file
-- never got them, and "Write tags (N)" did not offer the track. Marking such tracks outdated brings them back there.
-- Their lyrics were saved shortly before the stamp; writing a file takes seconds, five minutes leave room. A track
-- caught that already has its lyrics is only written once more.

UPDATE tracks
SET edited_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
WHERE file_path IS NOT NULL
  AND tags_written_at IS NOT NULL
  AND user_lyrics IS NULL
  AND COALESCE(lrclib_synced, lrclib_plain) IS NOT NULL
  AND lyrics_checked_at IS NOT NULL
  AND lyrics_checked_at <= tags_written_at
  AND julianday(tags_written_at) - julianday(lyrics_checked_at) < 5.0 / 1440;
