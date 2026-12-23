namespace Minnex.Photos.Sidecar;

/// <summary>
/// The library identity records: source folders and their locations per host, file copies with
/// their revisions and path history, minnex items with aliases and history, and one job's source
/// folders and discovered files. No foreign key here cascades into a file copy, a revision, a
/// minnex item or a decision; deleting a job deletes only its source folder rows and discovered files.
/// </summary>
public static class IdentitySchema
{
  public static LibrarySchemaPart Part { get; } = new("identity", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS source_folders (
        id TEXT PRIMARY KEY,                          -- 'source_folder_<guid32>'
        name TEXT NOT NULL,                           -- The root folder's name when added; the user may rename it
        root_name TEXT NOT NULL,                      -- The root folder's name when added; path evidence reads it on every host
        ignores_case INTEGER NOT NULL CHECK (ignores_case IN (0, 1)),
        parent_folder_names TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(parent_folder_names)),  -- Up to 3, nearest first
        retired_into_id TEXT,                         -- Set when absorbed by a parent source folder
        retired_prefix TEXT,                          -- The absorbed folder's relative path inside retired_into_id
        created_at TEXT NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS source_folder_locations (
        source_folder_id TEXT NOT NULL REFERENCES source_folders(id),
        host_id TEXT NOT NULL,
        root_path TEXT NOT NULL,
        volume_id TEXT,
        file_system TEXT NOT NULL CHECK (file_system IN ('ntfs', 'refs', 'apfs', 'hfsplus', 'ext4', 'xfs', 'btrfs', 'zfs', 'smb', 'fat32', 'exfat', 'unknown')),
        id_reliability TEXT NOT NULL CHECK (id_reliability IN ('strong', 'weak', 'unusable')),
        last_connected_at TEXT,
        last_complete_scan_at TEXT,                   -- Also the last-seen time of every current path
        PRIMARY KEY (source_folder_id, host_id)
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS minnex_items (
        ordinal INTEGER PRIMARY KEY AUTOINCREMENT,    -- Dense number for bitmap indexes; never reused
        id TEXT NOT NULL UNIQUE,                      -- 'minnex_item_<guid32>'
        state TEXT NOT NULL DEFAULT 'active' CHECK (state IN ('active', 'deleted')),
        deleted_at TEXT,
        canonical_file_copy_id TEXT NOT NULL,         -- Checked by the writer: the file copy references the minnex item
        shown_revision_id TEXT,                       -- The revision whose pixels the minnex item shows now
        file_copy_count INTEGER NOT NULL DEFAULT 1 CHECK (file_copy_count >= 1),
        all_copies_missing INTEGER NOT NULL DEFAULT 0 CHECK (all_copies_missing IN (0, 1)),
        has_user_intent INTEGER NOT NULL DEFAULT 0 CHECK (has_user_intent IN (0, 1)),
        captured_at TEXT,
        captured_at_precision TEXT CHECK (captured_at_precision IS NULL OR captured_at_precision IN ('datetime', 'date', 'month', 'season', 'year', 'range', 'about', 'unknown')),
        captured_at_timezone TEXT,
        latitude REAL,
        longitude REAL,
        altitude REAL,
        camera_make TEXT,
        camera_model TEXT,
        lens_model TEXT,
        width INTEGER CHECK (width IS NULL OR width > 0),
        height INTEGER CHECK (height IS NULL OR height > 0),
        aspect_ratio REAL CHECK (aspect_ratio IS NULL OR aspect_ratio > 0),
        duration_seconds REAL CHECK (duration_seconds IS NULL OR duration_seconds >= 0),
        orientation INTEGER CHECK (orientation IS NULL OR orientation BETWEEN 1 AND 8),
        mime_type TEXT,
        title TEXT,
        description TEXT,
        keywords TEXT CHECK (keywords IS NULL OR json_valid(keywords)),
        aperture REAL CHECK (aperture IS NULL OR aperture > 0),
        exposure_time REAL CHECK (exposure_time IS NULL OR exposure_time > 0),
        iso INTEGER CHECK (iso IS NULL OR iso > 0),
        focal_length REAL CHECK (focal_length IS NULL OR focal_length > 0),
        flash_fired INTEGER CHECK (flash_fired IS NULL OR flash_fired IN (0, 1)),
        display_name TEXT NOT NULL,
        file_name TEXT,                               -- Resolved by fusion from every file copy, without extension; null until fused
        folder TEXT,                                  -- Resolved by fusion from every file copy, '/' separators, '' at the root; null until fused
        values_from TEXT NOT NULL DEFAULT 'resolution' CHECK (values_from IN ('resolution', 'fusion')),
        created_at TEXT NOT NULL,
        updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_mi_captured_at ON minnex_items(captured_at DESC);",
    "CREATE INDEX IF NOT EXISTS idx_mi_active_id ON minnex_items(id) WHERE state = 'active';",
    "CREATE INDEX IF NOT EXISTS idx_mi_camera ON minnex_items(camera_make, camera_model);",
    "CREATE INDEX IF NOT EXISTS idx_mi_location ON minnex_items(latitude, longitude) WHERE latitude IS NOT NULL AND longitude IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_mi_display_name ON minnex_items(display_name);",
    """
    CREATE TABLE IF NOT EXISTS minnex_item_aliases (
        alias_id TEXT PRIMARY KEY,                    -- A retired minnex item id
        minnex_item_id TEXT NOT NULL,                  -- The minnex item it resolves to; chains are collapsed on write
        merged_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_minnex_item_aliases_target ON minnex_item_aliases(minnex_item_id);",
    // The last merge before a stage commits, and the minnex items merged away since it claimed its items: the engine
    // writer asks around every commit.
    "CREATE INDEX IF NOT EXISTS idx_minnex_item_aliases_merged ON minnex_item_aliases(merged_at);",
    """
    CREATE TABLE IF NOT EXISTS file_copies (
        id TEXT PRIMARY KEY,                          -- 'file_copy_<guid32>'
        source_folder_id TEXT NOT NULL REFERENCES source_folders(id),
        relative_path TEXT NOT NULL,                  -- As observed, '/' separators
        folder_key TEXT NOT NULL,                     -- Path key of the parent folder; '' at the root
        name_key TEXT NOT NULL,                       -- Path key of the file name
        file_format TEXT NOT NULL,
        minnex_item_id TEXT NOT NULL REFERENCES minnex_items(id),
        state TEXT NOT NULL CHECK (state IN ('present', 'missing', 'replaced')),
        availability TEXT NOT NULL DEFAULT 'local' CHECK (availability IN ('local', 'cloud_only')),
        capture_role TEXT CHECK (capture_role IS NULL OR capture_role IN ('still', 'motion_clip', 'raw_source', 'processed_still')),
        size INTEGER NOT NULL CHECK (size >= 0),
        modified_time INTEGER NOT NULL,               -- UTC, 100-nanosecond ticks
        fs_volume_id TEXT,
        fs_file_id TEXT,                              -- Hex; null when unknown
        active_revision_id TEXT,
        first_seen_at TEXT NOT NULL,
        state_changed_at TEXT NOT NULL,
        duplicate_quality_score REAL,
        duplicate_score_breakdown TEXT CHECK (duplicate_score_breakdown IS NULL OR json_valid(duplicate_score_breakdown))
    );
    """,
    "CREATE UNIQUE INDEX IF NOT EXISTS idx_file_copies_present_path ON file_copies(source_folder_id, folder_key, name_key) WHERE state = 'present';",
    "CREATE INDEX IF NOT EXISTS idx_file_copies_present_name ON file_copies(name_key) WHERE state = 'present' AND active_revision_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_file_copies_absent_path ON file_copies(source_folder_id, folder_key, name_key) WHERE state <> 'present';",
    "CREATE INDEX IF NOT EXISTS idx_file_copies_fs_id ON file_copies(fs_volume_id, fs_file_id) WHERE fs_file_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_file_copies_size ON file_copies(size, modified_time);",
    "CREATE INDEX IF NOT EXISTS idx_file_copies_minnex_item ON file_copies(minnex_item_id, state, active_revision_id, id);",
    // Finds the file copy a revision is active in: the photos of a camera model that still have a present file.
    "CREATE INDEX IF NOT EXISTS idx_file_copies_active_revision ON file_copies(active_revision_id, state, minnex_item_id, id) WHERE active_revision_id IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS file_copy_revisions (
        id TEXT PRIMARY KEY,                          -- 'file_copy_revision_<guid32>'
        file_copy_id TEXT NOT NULL REFERENCES file_copies(id),
        seq INTEGER NOT NULL CHECK (seq >= 1),
        state TEXT NOT NULL CHECK (state IN ('pending', 'active', 'superseded', 'damaged')),
        size INTEGER NOT NULL CHECK (size >= 0),
        modified_time INTEGER NOT NULL,               -- UTC, 100-nanosecond ticks
        created_time INTEGER,
        fs_file_id TEXT,
        observed_at TEXT NOT NULL,
        problem TEXT CHECK (problem IS NULL OR problem IN ('empty', 'partial', 'trailing_zeros', 'undecodable')),
        bytes_checked_at TEXT,                        -- A pending revision: when its byte checks passed
        picture_checked_at TEXT,                      -- A pending revision: when its picture checks passed
        UNIQUE (file_copy_id, seq)
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS file_copy_paths (
        file_copy_id TEXT NOT NULL REFERENCES file_copies(id),
        seq INTEGER NOT NULL CHECK (seq >= 1),
        source_folder_id TEXT NOT NULL,
        relative_path TEXT NOT NULL,
        first_seen_at TEXT NOT NULL,
        left_at TEXT,                                 -- Null for the current path
        PRIMARY KEY (file_copy_id, seq)
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS minnex_item_events (
        id INTEGER PRIMARY KEY,
        minnex_item_id TEXT NOT NULL,
        file_copy_id TEXT,
        kind TEXT NOT NULL CHECK (kind IN ('merged', 'split', 'moved', 'changed', 'replaced', 'damaged', 'found_again', 'missing', 'displaced_value')),
        detail TEXT CHECK (detail IS NULL OR json_valid(detail)),
        at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_minnex_item_events_item ON minnex_item_events(minnex_item_id, at);",
    """
    CREATE TABLE IF NOT EXISTS file_copy_pair_decisions (
        file_copy_a_id TEXT NOT NULL,                 -- The lower id of the pair
        file_copy_b_id TEXT NOT NULL,
        decision TEXT NOT NULL CHECK (decision IN ('same_photo', 'not_same_photo')),
        reason TEXT,
        decided_at TEXT NOT NULL,
        change_id TEXT,                               -- The user intent change that recorded the decision; null when the identity service recorded it
        PRIMARY KEY (file_copy_a_id, file_copy_b_id),
        CHECK (file_copy_a_id < file_copy_b_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_pair_decisions_b ON file_copy_pair_decisions(file_copy_b_id);",
    """
    -- The folders the user selected for one job, each resolved to a source folder, with what the scan found there.
    CREATE TABLE IF NOT EXISTS job_source_folders (
        id TEXT PRIMARY KEY,                          -- 'job_source_folder_<guid32>'
        job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
        position INTEGER NOT NULL CHECK (position >= 0),
        source_folder_id TEXT NOT NULL REFERENCES source_folders(id),
        relative_root TEXT NOT NULL DEFAULT '',       -- The selected folder inside the source folder; '' for its root
        selected_path TEXT NOT NULL,
        scan_state TEXT NOT NULL DEFAULT 'pending' CHECK (scan_state IN ('pending', 'scanned', 'not_connected', 'failed')),
        checked INTEGER NOT NULL DEFAULT 0 CHECK (checked >= 0),
        unchanged INTEGER NOT NULL DEFAULT 0 CHECK (unchanged >= 0),
        new_files INTEGER NOT NULL DEFAULT 0 CHECK (new_files >= 0),
        changed INTEGER NOT NULL DEFAULT 0 CHECK (changed >= 0),
        moved INTEGER NOT NULL DEFAULT 0 CHECK (moved >= 0),
        missing INTEGER NOT NULL DEFAULT 0 CHECK (missing >= 0),
        found_again INTEGER NOT NULL DEFAULT 0 CHECK (found_again >= 0),
        created_at TEXT NOT NULL,
        UNIQUE (job_id, position)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_job_source_folders_source_folder ON job_source_folders(source_folder_id);",
    """
    -- One job's record of one file its scan found new, changed or moved, or unchanged with work an earlier import
    -- left undone: the input of that job's per-file work.
    CREATE TABLE IF NOT EXISTS discovered_files (
        id TEXT PRIMARY KEY,                          -- 'discovered_file_<guid32>'
        job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
        job_source_folder_id TEXT NOT NULL REFERENCES job_source_folders(id) ON DELETE CASCADE,
        file_copy_id TEXT NOT NULL REFERENCES file_copies(id),
        revision_id TEXT NOT NULL,                    -- A discarded revision is removed, so this is not a reference
        outcome TEXT NOT NULL CHECK (outcome IN ('new', 'changed', 'moved', 'moved_changed', 'unfinished')),
        rename_candidate_file_copy_id TEXT,           -- Outcome 'new': a file copy with the same name key that became missing in this scan
        relative_path TEXT NOT NULL,                  -- As observed
        file_size INTEGER NOT NULL CHECK (file_size >= 0),
        file_modified_date TEXT NOT NULL,
        file_format TEXT NOT NULL,
        discovered_at TEXT NOT NULL,
        UNIQUE (job_id, file_copy_id)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_discovered_format ON discovered_files(job_id, file_format, file_size);",
    "CREATE INDEX IF NOT EXISTS idx_discovered_file_copy ON discovered_files(file_copy_id);",
    "CREATE INDEX IF NOT EXISTS idx_discovered_revision ON discovered_files(revision_id);",
    """
    -- A file with a media extension whose first bytes hold no photo or video: it has no file copy. The scan reads it again
    -- only when its size or its modification time changes.
    CREATE TABLE IF NOT EXISTS not_media_files (
        source_folder_id TEXT NOT NULL REFERENCES source_folders(id),
        folder_key TEXT NOT NULL,
        name_key TEXT NOT NULL,
        relative_path TEXT NOT NULL,          -- As observed
        size INTEGER NOT NULL,
        modified_time INTEGER NOT NULL,       -- Ticks, as file_copies.modified_time
        checked_at TEXT NOT NULL,
        reason TEXT NOT NULL DEFAULT '',
        PRIMARY KEY (source_folder_id, folder_key, name_key)
    ) WITHOUT ROWID;
    """,
  }, Seed: MigrateIdentitySchema);

  private static void MigrateIdentitySchema(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    AddSamePhotoPairDecision(command);
    AddNotMediaReasonColumn(command);
    LibrarySchema.EnsureIndex(
        command,
        "idx_file_copies_minnex_item",
        "active_revision_id",
        "CREATE INDEX IF NOT EXISTS idx_file_copies_minnex_item ON file_copies(minnex_item_id, state, active_revision_id, id);");
    LibrarySchema.EnsureIndex(
        command,
        "idx_file_copies_active_revision",
        "minnex_item_id",
        "CREATE INDEX IF NOT EXISTS idx_file_copies_active_revision ON file_copies(active_revision_id, state, minnex_item_id, id) WHERE active_revision_id IS NOT NULL;");
    LibrarySchema.EnsureIndex(
        command,
        "idx_discovered_format",
        "file_size",
        "CREATE INDEX IF NOT EXISTS idx_discovered_format ON discovered_files(job_id, file_format, file_size);");
  }

  /// <summary>Adds the <c>reason</c> column to <c>not_media_files</c> on libraries created before non-media reasons were stored.</summary>
  private static void AddNotMediaReasonColumn(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "PRAGMA table_info(not_media_files);";
    var hasReason = false;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        if (string.Equals(reader.GetString(1), "reason", StringComparison.OrdinalIgnoreCase))
        {
          hasReason = true;
          break;
        }
      }
    }

    if (hasReason)
    {
      return;
    }

    command.CommandText = "ALTER TABLE not_media_files ADD COLUMN reason TEXT NOT NULL DEFAULT '';";
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Brings <c>file_copy_pair_decisions</c> of a library made before <c>same_photo</c> up to the wider CHECK
  /// constraint, once, preserving every existing row and its index.
  /// </summary>
  private static void AddSamePhotoPairDecision(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = 'file_copy_pair_decisions';";
    var sql = command.ExecuteScalar() as string;
    if (sql is null || sql.Contains("'same_photo'", StringComparison.Ordinal))
    {
      return;
    }

    var statements = Part.Statements
        .Where(statement => statement.Contains(" file_copy_pair_decisions (", StringComparison.Ordinal) || statement.Contains(" ON file_copy_pair_decisions(", StringComparison.Ordinal))
        .ToArray();
    command.CommandText = "ALTER TABLE file_copy_pair_decisions RENAME TO file_copy_pair_decisions_before_same_photo;";
    command.ExecuteNonQuery();
    foreach (var statement in statements.Where(statement => statement.Contains("CREATE TABLE", StringComparison.Ordinal)))
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, reason, decided_at, change_id)
        SELECT file_copy_a_id, file_copy_b_id, decision, reason, decided_at, change_id
        FROM file_copy_pair_decisions_before_same_photo;
        DROP TABLE file_copy_pair_decisions_before_same_photo;
        """;
    command.ExecuteNonQuery();
    foreach (var statement in statements.Where(statement => statement.Contains("CREATE INDEX", StringComparison.Ordinal)))
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }
  }
}
