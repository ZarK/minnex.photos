namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The tables of the location history: each file a location import read and what it held (positions by UTC
/// day in compact chunks, visits, moves), the merged timeline of each UTC day, the stays the visits and
/// positions make, and the days whose inputs changed since they were merged. Nothing here is user intent;
/// all of it is read or derived again from the files.
/// </summary>
public static class LocationSchema
{
  public static LibrarySchemaPart Part { get; } = new("locations", new[]
  {
    """
    -- One device's history in one file a location import read (LocationFiles.Readers): a Google location
    -- history, a phone's timeline export, a logger's track, a Rond backup and the others. A file with the
    -- positions of several devices (Google's device tags) gives one source per device.
    CREATE TABLE IF NOT EXISTS location_sources (
        id TEXT PRIMARY KEY,                          -- 'location_source_<hash of the file key and device>'
        file_key TEXT NOT NULL,                       -- 'location_file_<hash of the full path>'
        path TEXT NOT NULL,
        format TEXT NOT NULL,                         -- The reader's stored name (LocationFiles.NameOf)
        app TEXT NOT NULL,                            -- The app that wrote it: 'Google Maps Timeline', 'Rond', 'OwnTracks', ...
        device TEXT NOT NULL DEFAULT '',              -- The device the file names ('' for one device): a Google device tag, a Rond store id
        size INTEGER NOT NULL CHECK (size >= 0),
        modified_time INTEGER NOT NULL,               -- UTC, 100-nanosecond ticks; a new size or time reads the file again
        content_hash TEXT,                            -- SHA-256 of the bytes read; null until the file was read to its end
        state TEXT NOT NULL CHECK (state IN ('reading', 'read', 'failed', 'duplicate', 'superseded')),
        replaced_by TEXT,                             -- The file with the same bytes, or the newer backup of the same store
        error TEXT,                                   -- The reason only; no values from the file
        first_utc INTEGER,                            -- Unix seconds of the earliest position, visit or move
        last_utc INTEGER,
        point_count INTEGER NOT NULL DEFAULT 0,
        visit_count INTEGER NOT NULL DEFAULT 0,
        move_count INTEGER NOT NULL DEFAULT 0,
        read_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_location_sources_file ON location_sources(file_key);",
    "CREATE INDEX IF NOT EXISTS idx_location_sources_hash ON location_sources(content_hash) WHERE content_hash IS NOT NULL;",
    """
    -- The positions of one source on one UTC day, in the order read (LocationChunkCodec): a day read in
    -- several commits has several sequence numbers.
    CREATE TABLE IF NOT EXISTS location_chunks (
        source_id TEXT NOT NULL,
        day_utc TEXT NOT NULL,                        -- yyyy-MM-dd
        seq INTEGER NOT NULL,
        start_utc INTEGER NOT NULL,                   -- Unix seconds of the first and last position
        end_utc INTEGER NOT NULL,
        point_count INTEGER NOT NULL CHECK (point_count > 0),
        south INTEGER NOT NULL,                       -- The bounding box in 1e-7 degrees
        west INTEGER NOT NULL,
        north INTEGER NOT NULL,
        east INTEGER NOT NULL,
        codec INTEGER NOT NULL CHECK (codec IN (1, 2)),   -- 1: codec v1; 2: codec v1 compressed with Deflate
        data BLOB NOT NULL,
        PRIMARY KEY (source_id, day_utc, seq)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_location_chunks_day ON location_chunks(day_utc);",
    "CREATE INDEX IF NOT EXISTS idx_location_chunks_span ON location_chunks(start_utc, end_utc);",
    "CREATE INDEX IF NOT EXISTS idx_location_chunks_box ON location_chunks(south, north, west, east);",
    """
    -- One move a source recorded between two places: a Google activity segment, a Rond movement, an Arc trip.
    -- merge_timeline joins it to the stays it leaves and reaches and to the workout it overlaps by half or more.
    CREATE TABLE IF NOT EXISTS moves (
        id TEXT PRIMARY KEY,                          -- '<source id>#<record>'
        source_id TEXT NOT NULL,
        start_utc TEXT NOT NULL,
        end_utc TEXT NOT NULL,
        mode TEXT,                                    -- walking, running, cycling, driving, bus, train, tram, subway, boat, flying, ...; null when not known
        source_mode TEXT,                             -- The source's own word or code for it
        distance_m INTEGER,
        from_visit_id TEXT,                           -- The visits the source joins it to
        to_visit_id TEXT,
        start_latitude REAL,
        start_longitude REAL,
        end_latitude REAL,
        end_longitude REAL,
        from_stay_id TEXT,                            -- merge_timeline
        to_stay_id TEXT,
        activity_id TEXT,
        path BLOB,                                    -- The source's own path of it (LocationChunkCodec.Pack), null when none
        source_app TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_moves_start ON moves(start_utc);",
    "CREATE INDEX IF NOT EXISTS idx_moves_source ON moves(source_id);",
    """
    -- A time and place someone stayed, from the visits of every source that describe it (the most precise
    -- one gives its position, times and name) or found from positions alone: 100 m for 5 minutes or more.
    -- A stay is written by the merge of the UTC day its first visit arrives on (owner_day); a stay found from
    -- positions is cut at the end of each UTC day.
    CREATE TABLE IF NOT EXISTS stays (
        id TEXT PRIMARY KEY,                          -- 'stay_<hash>'
        owner_day TEXT NOT NULL,
        arrival_utc TEXT NOT NULL,
        departure_utc TEXT NOT NULL,
        latitude REAL NOT NULL,
        longitude REAL NOT NULL,
        accuracy_m INTEGER,                           -- Null counts as precise
        radius_m INTEGER,
        name TEXT,
        name_source TEXT,                             -- 'user' for a name the user gave or confirmed in the app, else the app
        visit_id TEXT,                                -- The visit it takes its position and times from; null when found from positions
        kind TEXT,
        semantic_type TEXT,
        place_key TEXT,
        utc_offset_minutes INTEGER,
        zone_name TEXT,
        source_count INTEGER NOT NULL CHECK (source_count >= 1),
        sources TEXT NOT NULL CHECK (json_valid(sources)),  -- The visit ids, or the location sources of the positions
        found_from_positions INTEGER NOT NULL CHECK (found_from_positions IN (0, 1)),
        updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_stays_arrival ON stays(arrival_utc);",
    "CREATE INDEX IF NOT EXISTS idx_stays_owner ON stays(owner_day);",
    """
    -- The timeline of one UTC day merged from every source (merge_timeline): per 5-minute slice the best source,
    -- workout routes within their span, with the offsets from UTC that held that day.
    CREATE TABLE IF NOT EXISTS timeline_days (
        day_utc TEXT PRIMARY KEY,
        version INTEGER NOT NULL,                     -- Raised by each merge that wrote the day
        point_count INTEGER NOT NULL,
        south INTEGER,                                -- The bounding box in 1e-7 degrees; null without positions
        west INTEGER,
        north INTEGER,
        east INTEGER,
        travelled_m INTEGER NOT NULL,
        offsets TEXT NOT NULL CHECK (json_valid(offsets)),  -- [[seconds from 00:00 UTC, minutes from UTC], ...] where the offset changes
        sources TEXT NOT NULL CHECK (json_valid(sources)),  -- {"<source id>": positions kept}
        workouts TEXT NOT NULL,                       -- Signature of the workouts it was merged with
        content TEXT NOT NULL,                        -- Signature of what it holds, so an unchanged merge places nothing again
        codec INTEGER NOT NULL CHECK (codec IN (1, 2)),
        data BLOB,                                    -- The merged positions (LocationChunkCodec); null without positions
        merged_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- The UTC days whose positions, visits or moves changed since they were merged; each change raises the version.
    CREATE TABLE IF NOT EXISTS timeline_dirty_days (
        day_utc TEXT PRIMARY KEY,
        version INTEGER NOT NULL
    ) WITHOUT ROWID;
    """,
  });
}
