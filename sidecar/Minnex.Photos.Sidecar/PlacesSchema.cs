namespace Minnex.Photos.Sidecar;

/// <summary>
/// The derived place data of a library: the place records (the hierarchy that naming finds, with
/// ids from the source datasets, and the user's places), the place of each minnex item, its
/// inferred place, and the homes and workplace places it was taken at. Stages write them; user
/// intent stays in the intent tables. Everything here is keyed by minnex item or place id and can be
/// derived again.
/// </summary>
internal static class PlacesSchema
{
  public static LibrarySchemaPart Part { get; } = new("places", new[]
  {
    """
    -- One place of the hierarchy (country, county or region, town, local place, unnamed area) or a
    -- user place. Ids come from the source datasets (country:NO, no:municipality:0301, admin1:...)
    -- or, for a user place, from the user place record, so naming again keeps them.
    CREATE TABLE IF NOT EXISTS places (
        id TEXT PRIMARY KEY,
        level TEXT NOT NULL CHECK (level IN ('country', 'county', 'town', 'local', 'unnamed_area', 'user_place')),
        kind TEXT NOT NULL CHECK (kind IN ('named', 'unnamed_area', 'venue', 'area', 'spot')),
        label TEXT NOT NULL,                  -- The place's own name: "Vika", "Oslo", "Norway"
        name TEXT NOT NULL,                   -- The name the library shows: "Vika, Oslo"; "Photo area near 59.9, 10.7"; "Café, Oslo"
        parent_id TEXT,
        local TEXT,
        town TEXT,
        county TEXT,
        country TEXT NOT NULL,                -- The country's name, or "Unnamed areas"
        country_code TEXT,                    -- ISO 3166-1 alpha-2; null for an unnamed area
        latitude REAL,                        -- A point that stands for the place
        longitude REAL,
        updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_places_parent ON places(parent_id) WHERE parent_id IS NOT NULL;",
    """
    -- The place of a minnex item with an effective location: its own position (the user's place, a
    -- route position the user set, its GPS) or its inferred place. No row: no location.
    CREATE TABLE IF NOT EXISTS item_places (
        minnex_item_id TEXT PRIMARY KEY,
        latitude REAL NOT NULL CHECK (latitude BETWEEN -90 AND 90),
        longitude REAL NOT NULL CHECK (longitude BETWEEN -180 AND 180),
        place_source TEXT NOT NULL CHECK (place_source IN ('user', 'gps', 'route', 'copy', 'timeline', 'visit', 'nearby', 'coarse_timeline')),
        own_position INTEGER NOT NULL CHECK (own_position IN (0, 1)),
        context_only INTEGER NOT NULL CHECK (context_only IN (0, 1)),
        place_id TEXT,                        -- The finest place or the user place; null when nothing names it
        address TEXT,
        feature_name TEXT,
        feature_kind TEXT,
        feature_source_id TEXT,
        place_how TEXT,                       -- Which rule named the local place, for diagnostics
        name_sources TEXT CHECK (name_sources IS NULL OR json_valid(name_sources)), -- Where each name came from, by level: 'apple' (the photo's metadata) or 'app'; null: all the app's
        inputs TEXT NOT NULL,                 -- What it was derived from, so an unchanged item is not named again
        data_version TEXT,                    -- The geodata the name came from
        stage_version INTEGER NOT NULL,
        derived_by TEXT NOT NULL CHECK (derived_by IN ('name_places', 'place_in_time')),
        derived_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_places_place ON item_places(place_id) WHERE place_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_item_places_position ON item_places(latitude, longitude);",
    "CREATE INDEX IF NOT EXISTS idx_item_places_named_gps ON item_places(latitude, longitude) WHERE place_source = 'gps' AND place_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_item_places_own_cell ON item_places(CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id) WHERE own_position = 1;",
    """
    -- A location found for a minnex item without a position of its own, from the moment it was taken.
    -- It is never written into GPS.
    CREATE TABLE IF NOT EXISTS item_inferred_places (
        minnex_item_id TEXT PRIMARY KEY,
        latitude REAL NOT NULL CHECK (latitude BETWEEN -90 AND 90),
        longitude REAL NOT NULL CHECK (longitude BETWEEN -180 AND 180),
        how TEXT NOT NULL CHECK (how IN ('route', 'copy', 'timeline', 'visit', 'nearby', 'coarse_timeline')),
        from_minnex_item_id TEXT,
        activity_id TEXT,
        visit_id TEXT,
        visit_name TEXT,
        stay_id TEXT,                         -- The stay of the location history for 'visit'
        minutes_apart INTEGER,
        error_m INTEGER,                      -- For the location history: the position's accuracy plus the speed times the time to it
        utc_offset_minutes INTEGER,           -- The offset the capture time was read at for the location history
        place_id TEXT,
        context_only INTEGER NOT NULL CHECK (context_only IN (0, 1)),
        stage_version INTEGER NOT NULL,
        inferred_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_inferred_places_from ON item_inferred_places(from_minnex_item_id) WHERE from_minnex_item_id IS NOT NULL;",
    """
    -- The homes and workplace places a minnex item was taken at, in check order: home records in
    -- the order they were made, then the places of each workplace. The first gives its label.
    CREATE TABLE IF NOT EXISTS item_at_places (
        minnex_item_id TEXT NOT NULL,
        seq INTEGER NOT NULL,
        target_kind TEXT NOT NULL CHECK (target_kind IN ('home', 'workplace_site')),
        target_id TEXT NOT NULL,
        inferred INTEGER NOT NULL CHECK (inferred IN (0, 1)),
        PRIMARY KEY (minnex_item_id, seq)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_at_places_target ON item_at_places(target_id);",
  });
}
