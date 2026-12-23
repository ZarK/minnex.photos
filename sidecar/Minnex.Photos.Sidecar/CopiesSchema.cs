namespace Minnex.Photos.Sidecar;

/// <summary>
/// The tables of one photo, one tile: the look-alikes of each minnex item, what copy detection read
/// of each file copy and decided about each pair of file copies, the values each minnex item takes
/// from its file copies and its user intent, and camera bursts with their covers. Every row is
/// derived; user intent stays in the intent tables. No foreign key points into or out of them, so
/// a merge, a split or a deleted job never deletes a user decision through them.
/// </summary>
internal static class CopiesSchema
{
  private static readonly string[] Statements =
  {
    """
    -- The nearest minnex items of each minnex item by image embedding, nearest first, and its group
    -- of near-identical items. neighbors holds up to 12 entries of 8 bytes: the neighbour's minnex
    -- item ordinal (int32) and the cosine (float32), little-endian.
    CREATE TABLE IF NOT EXISTS similar_items (
        minnex_item_id TEXT PRIMARY KEY,
        model_id TEXT NOT NULL,
        revision_id TEXT NOT NULL,                    -- The revision whose embedding the neighbours were found for
        neighbors BLOB NOT NULL,
        near_duplicate_group INTEGER,                 -- The lowest ordinal of its group at cosine 0.95 or more; null in none
        found_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_similar_items_group ON similar_items(near_duplicate_group) WHERE near_duplicate_group IS NOT NULL;",
    """
    -- What copy detection read of the active revision of each file copy it swept: the capture time
    -- the file states, the moment, counters and content identifier its camera recorded, its
    -- exposure, where it came from and its upright pixel size. Read once per revision; the
    -- indexes find the file copies a new file can pair with.
    CREATE TABLE IF NOT EXISTS copy_file_facts (
        file_copy_id TEXT PRIMARY KEY,
        revision_id TEXT NOT NULL,
        media_kind TEXT NOT NULL CHECK (media_kind IN ('photo', 'raw', 'video')),
        format TEXT NOT NULL,
        width INTEGER CHECK (width IS NULL OR width > 0),
        height INTEGER CHECK (height IS NULL OR height > 0),
        origin TEXT NOT NULL,                         -- camera, screenshot, social, scan or none
        origin_app TEXT,                              -- The app, scanner or screen the origin names
        source_key TEXT NOT NULL,                     -- The device label of the capture profile
        source_kind TEXT NOT NULL,                    -- phone, camera, action, scan, tablet or other
        captured_local TEXT,                          -- The file's own capture time, precision and source
        captured_offset INTEGER,
        captured_utc INTEGER NOT NULL DEFAULT 0 CHECK (captured_utc IN (0, 1)),
        captured_precision TEXT NOT NULL,
        captured_source TEXT NOT NULL,
        captured_source_key TEXT,
        captured_stand_in INTEGER NOT NULL DEFAULT 0 CHECK (captured_stand_in IN (0, 1)),
        captured_subsecond TEXT,
        folder_month TEXT,
        capture_second TEXT,                          -- The own capture time to the second as text, whatever its source
        moment_second TEXT,                           -- The moment the camera recorded; null for none or a stand-in
        moment_fraction TEXT,
        counter_model TEXT,
        image_number TEXT,
        file_number TEXT,
        shutter_count TEXT,
        content_id TEXT,
        burst_id TEXT,
        f_number REAL,
        exposure_seconds REAL,
        iso INTEGER,
        read_at TEXT NOT NULL,
        swept_revision_id TEXT,                       -- The revision copy detection last swept the file copy at
        dhash INTEGER,                                -- These six are neither written nor read: dhash_segments indexes the dHash of every revision
        dhash_s0 INTEGER,
        dhash_s1 INTEGER,
        dhash_s2 INTEGER,
        dhash_s3 INTEGER,
        dhash_s4 INTEGER
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_copy_file_facts_second ON copy_file_facts(capture_second) WHERE capture_second IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_copy_file_facts_content_id ON copy_file_facts(content_id) WHERE content_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_copy_file_facts_burst_id ON copy_file_facts(burst_id) WHERE burst_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_copy_file_facts_moment ON copy_file_facts(moment_second, counter_model) WHERE moment_second IS NOT NULL;",
    """
    -- The decision about each pair of file copies copy detection compared: joined or refused, and
    -- the signal that decided it. compared marks a pair that was scored or refused by a metadata
    -- veto; a later sweep never joins two groups across a compared refusal.
    CREATE TABLE IF NOT EXISTS copy_pair_decisions (
        file_copy_a_id TEXT NOT NULL,                 -- The lower id of the pair
        file_copy_b_id TEXT NOT NULL,
        revision_a_id TEXT NOT NULL,
        revision_b_id TEXT NOT NULL,
        source TEXT CHECK (source IS NULL OR source IN ('import_moment', 'smaller_copy', 'look_alike', 'dhash_index', 'content_id', 'capture_pair', 'explicit_metadata')),
        score REAL,                                   -- The same-shot score; null when not scored or no score could be made
        method TEXT CHECK (method IS NULL OR method IN ('direct')),
        score_version INTEGER,
        outcome TEXT NOT NULL CHECK (outcome IN ('joined', 'refused')),
        signal TEXT NOT NULL CHECK (signal IN ('same_bytes', 'pixels', 'live_photo', 'raw_pair', 'edited_version', 'vetoed_by_pixels', 'vetoed_by_time', 'vetoed_by_counter', 'vetoed_by_content_id', 'vetoed_by_exposure', 'vetoed_by_faces', 'vetoed_by_group', 'user_split')),
        compared INTEGER NOT NULL CHECK (compared IN (0, 1)),
        decided_at TEXT NOT NULL,
        PRIMARY KEY (file_copy_a_id, file_copy_b_id),
        CHECK (file_copy_a_id < file_copy_b_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_copy_pair_decisions_b ON copy_pair_decisions(file_copy_b_id);",
    """
    -- What explicit metadata states about a file copy: it is an original, or it is an edited version.
    -- One row per file copy and source. original_file_copy_id is set on an edited version whose original the library holds.
    CREATE TABLE IF NOT EXISTS file_copy_version_statements (
        file_copy_id TEXT NOT NULL,
        source TEXT NOT NULL CHECK (source IN ('picasa_originals', 'osxphotos', 'apple_edited', 'google_takeout', 'xmp')),
        revision_id TEXT NOT NULL,                    -- The active revision of the file copy when the statement was read
        statement TEXT NOT NULL CHECK (statement IN ('original', 'edited_version')),
        original_file_copy_id TEXT,
        recorded_at TEXT NOT NULL,
        PRIMARY KEY (file_copy_id, source)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_file_copy_version_statements_original ON file_copy_version_statements(original_file_copy_id) WHERE original_file_copy_id IS NOT NULL;",
    """
    -- The values the engine reads for each minnex item: the effective capture time and location
    -- (the user's value, else a value lent by a look-alike, else the merged value), what the
    -- stacks read, the counts of its file copies, and where each merged value came from.
    CREATE TABLE IF NOT EXISTS effective_values (
        minnex_item_id TEXT PRIMARY KEY,
        captured_at_local TEXT,                       -- Wall-clock time, a day, or the representative moment of a rough date
        captured_at_offset INTEGER,                   -- Minutes from UTC, when known
        captured_at_precision TEXT NOT NULL CHECK (captured_at_precision IN ('datetime', 'date', 'month', 'season', 'year', 'range', 'about', 'unknown')),
        captured_at_source TEXT NOT NULL CHECK (captured_at_source IN ('user', 'camera', 'sidecar', 'copy', 'file_name', 'folder', 'file_date', 'none')),
        captured_at_from TEXT,                        -- The file copy or minnex item the time came from
        captured_at_sort_key INTEGER,                 -- The capture order key; null without a date
        rough_date TEXT CHECK (rough_date IS NULL OR json_valid(rough_date)),
        folder_month_disagrees TEXT,                  -- The yyyy-MM of a month folder that disagrees with the time
        subsecond TEXT,
        keep_date_only INTEGER NOT NULL DEFAULT 0 CHECK (keep_date_only IN (0, 1)),
        camera_moment TEXT,                           -- The merged time when its camera recorded it in a camera file: what bursts and lending read
        camera_moment_offset INTEGER,
        latitude REAL,
        longitude REAL,
        location_source TEXT CHECK (location_source IS NULL OR location_source IN ('user', 'gps')),
        location_from TEXT,                           -- The file copy whose GPS it is, or the user place
        location_stand_in INTEGER NOT NULL DEFAULT 0 CHECK (location_stand_in IN (0, 1)),
        device_label TEXT,
        is_video INTEGER NOT NULL DEFAULT 0 CHECK (is_video IN (0, 1)),
        is_scan INTEGER NOT NULL DEFAULT 0 CHECK (is_scan IN (0, 1)),
        canonical_chosen_by TEXT NOT NULL CHECK (canonical_chosen_by IN ('user', 'score')),
        preservation_file_copy_id TEXT,               -- The file copy that holds the most original data (the RAW of a pair)
        shown_file_count INTEGER NOT NULL,            -- The count of the tile's xN: file copies without a clip or RAW role
        byte_identical_copies INTEGER NOT NULL DEFAULT 0 CHECK (byte_identical_copies IN (0, 1)),
        set_aside_count INTEGER NOT NULL DEFAULT 0,
        format_count INTEGER NOT NULL DEFAULT 1,
        has_gps INTEGER NOT NULL DEFAULT 0 CHECK (has_gps IN (0, 1)),
        provenance BLOB NOT NULL CHECK (json_valid(provenance, 4)),  -- Where each merged value came from: file copy, revision and rule
        signature TEXT NOT NULL,                      -- Changes when a value the engine reads changes
        fused_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_effective_values_sort_key ON effective_values(captured_at_sort_key) WHERE captured_at_sort_key IS NOT NULL;",
    // Which minnex items have merged values, apart from their wide rows: a read that asks only that, for many items,
    // reads the keys and never the values.
    "CREATE INDEX IF NOT EXISTS idx_effective_values_item ON effective_values(minnex_item_id);",
    """
    -- The time zone at each minnex item's effective location (offline zone outlines), in which fusion read
    -- its moment. A small table of its own, so the stages that read many items' times read it cheaply.
    CREATE TABLE IF NOT EXISTS item_time_zones (
        minnex_item_id TEXT PRIMARY KEY,
        zone TEXT NOT NULL                            -- An IANA id, Etc/GMT±N at sea
    ) WITHOUT ROWID;
    """,
    """
    -- Camera bursts: one level of stacks of minnex items, the photos a camera or phone (or Apple Photos) marked as one
    -- burst. A stack's id is the ordinal of its first member when it was found. cover_by says who
    -- chose the cover: the user, Apple Photos' pick, the faces or the look. The device label and the first and last
    -- capture times are empty when no member has one.
    CREATE TABLE IF NOT EXISTS stacks (
        id INTEGER PRIMARY KEY,
        cover_minnex_item_id TEXT NOT NULL,
        cover_by TEXT NOT NULL CHECK (cover_by IN ('user', 'apple', 'faces', 'look')),
        member_count INTEGER NOT NULL CHECK (member_count >= 2),
        device_label TEXT NOT NULL,
        first_captured_at TEXT NOT NULL,
        last_captured_at TEXT NOT NULL,
        found_at TEXT NOT NULL
    );
    """,
    """
    -- The members of each stack in capture order. cover_score orders the members as covers: of the
    -- members a view shows, the one with the highest score shows the stack. The face tally of each
    -- frame counts its main faces and how they read.
    CREATE TABLE IF NOT EXISTS stack_members (
        minnex_item_id TEXT PRIMARY KEY,
        stack_id INTEGER NOT NULL,
        position INTEGER NOT NULL CHECK (position >= 0),
        cover_score REAL NOT NULL,
        main_faces INTEGER NOT NULL DEFAULT 0,
        read_faces INTEGER NOT NULL DEFAULT 0,
        closed_eyes INTEGER NOT NULL DEFAULT 0,
        smiling INTEGER NOT NULL DEFAULT 0,
        at_camera INTEGER NOT NULL DEFAULT 0
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_stack_members_stack ON stack_members(stack_id, position);",
    """
    -- The stack of each minnex item at the levels above bursts that the stack slider folds by: taken in the same
    -- moment, look-alikes and scenes. A stack's id is the ordinal of its first member, 0 for none; each level holds
    -- whole stacks of the level below. The cover score orders a stack's members as covers at that level, as in
    -- stack_members. Only items in a stack at some level have a row.
    CREATE TABLE IF NOT EXISTS stack_levels (
        minnex_item_id TEXT PRIMARY KEY,
        moment_stack INTEGER NOT NULL,
        moment_cover REAL NOT NULL,
        look_alike_stack INTEGER NOT NULL,
        look_alike_cover REAL NOT NULL,
        scene_stack INTEGER NOT NULL,
        scene_cover REAL NOT NULL,
        found_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_stack_levels_moment ON stack_levels(moment_stack) WHERE moment_stack <> 0;",
    "CREATE INDEX IF NOT EXISTS idx_stack_levels_look_alike ON stack_levels(look_alike_stack) WHERE look_alike_stack <> 0;",
    "CREATE INDEX IF NOT EXISTS idx_stack_levels_scene ON stack_levels(scene_stack) WHERE scene_stack <> 0;",
  };

  public static LibrarySchemaPart Part { get; } = new("copies", Statements, Seed: command => LibrarySchema.EnsureTableCheck(command, "effective_values", "'sidecar'", Statements));
}
