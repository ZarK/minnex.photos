namespace Minnex.Photos.Sidecar;

/// <summary>
/// The tables of the image readings, one row per minnex item for each product, read from the
/// revision the minnex item shows: the image embedding with its raw sharpness, the readings derived
/// from it, the dedicated detector's reading, the sensitivity assessment at every level with the
/// state and veil under the library's settings, and the pick score; and per library the reference
/// statistics snapshots and the sight stamp that moves with every veil. A minnex item that a merge retires takes its rows with it. A missing
/// product is a state: no row means not read yet, and a row can say the read failed.
/// </summary>
public static class AiSchema
{
  public static LibrarySchemaPart Part { get; } = new("ai", new[]
  {
    """
    -- The int8 image embedding of the revision a minnex item shows, with its raw sharpness.
    CREATE TABLE IF NOT EXISTS image_embeddings (
            id INTEGER PRIMARY KEY,
            minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
            state TEXT NOT NULL CHECK (state IN ('read', 'failed')),
            model_id TEXT NOT NULL,
            dimension INTEGER NOT NULL CHECK (dimension > 0),
            embedding BLOB CHECK (embedding IS NULL OR length(embedding) = dimension),
            sharpness_raw REAL CHECK (sharpness_raw IS NULL OR sharpness_raw >= 0),   -- None when it could not be measured
            problem TEXT,                                 -- Why a failed read has no embedding
            source_revision_id TEXT NOT NULL,             -- The revision whose tier was read; not a reference
            source_tier TEXT NOT NULL,
            source_tier_sha256 TEXT CHECK (source_tier_sha256 IS NULL OR length(source_tier_sha256) = 64),
            stage_version INTEGER NOT NULL CHECK (stage_version >= 1),
            read_at TEXT NOT NULL,
            CHECK ((state = 'read') = (embedding IS NOT NULL))
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_image_embeddings_model ON image_embeddings(model_id, state);",
    """
    -- What the fast path read from an embedding. Keywords and tags are read against the library's
    -- snapshot, or the model's prior before the library has one; they are none only when neither
    -- exists, and tags are also none while no tag vocabulary is installed.
    CREATE TABLE IF NOT EXISTS image_readings (
            id INTEGER PRIMARY KEY,
            minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
            model_id TEXT NOT NULL,
            vocabulary_id TEXT NOT NULL,
            policy_id TEXT NOT NULL,
            statistics_id TEXT,                           -- The snapshot the keywords and tags were read against
            tag_vocabulary_id TEXT,
            keywords BLOB,                                -- Per keyword: concept index u16, p × 1000 u16, z × 10 i16, little-endian
            tags BLOB,                                    -- Per tag: label index u16, strongest first
            content_type TEXT NOT NULL,
            content_share REAL NOT NULL CHECK (content_share >= 0 AND content_share <= 1),
            appeal_raw REAL NOT NULL,
            sharpness_raw REAL CHECK (sharpness_raw IS NULL OR sharpness_raw >= 0),
            surface_kind TEXT,
            surface_p REAL,
            sensitive_scores TEXT NOT NULL CHECK (json_valid(sensitive_scores)),   -- Every zero-shot category, however small
            source_revision_id TEXT NOT NULL,             -- The revision of the embedding it read
            stage_version INTEGER NOT NULL CHECK (stage_version >= 1),
            read_at TEXT NOT NULL,
            CHECK ((keywords IS NULL) = (statistics_id IS NULL)),
            CHECK ((surface_kind IS NULL) = (surface_p IS NULL))
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_image_readings_model ON image_readings(model_id, vocabulary_id);",
    "CREATE INDEX IF NOT EXISTS idx_image_readings_model_tag_vocab ON image_readings(model_id, tag_vocabulary_id, minnex_item_id) WHERE statistics_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_image_readings_stage_version ON image_readings(stage_version, minnex_item_id);",
    """
    -- The species of animal the tags of a reading name (dog, cat, horse, ...): one row per species a minnex item has
    -- a tag for, made with the reading and replaced by it. Derived data; a pet's page offers its species' photos.
    CREATE TABLE IF NOT EXISTS item_species (
            minnex_item_id TEXT NOT NULL REFERENCES minnex_items(id) ON DELETE CASCADE,
            species TEXT NOT NULL,
            PRIMARY KEY (minnex_item_id, species)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_species_species ON item_species(species);",
    """
    -- How far the species of the readings made before them are filled from their stored tags (ItemSpeciesFill): the
    -- tag vocabulary they were filled with, the last reading row filled, how many were, and whether all are.
    CREATE TABLE IF NOT EXISTS item_species_fill (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            tag_vocabulary_id TEXT NOT NULL,
            after_reading_id INTEGER NOT NULL,
            readings INTEGER NOT NULL,
            done INTEGER NOT NULL CHECK (done IN (0, 1))
    );
    """,
    """
    -- The sensitivity detector's probability for the revision a minnex item shows.
    CREATE TABLE IF NOT EXISTS sensitivity_detector_readings (
            id INTEGER PRIMARY KEY,
            minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
            state TEXT NOT NULL CHECK (state IN ('read', 'failed')),
            score REAL CHECK (score IS NULL OR (score >= 0 AND score <= 1)),
            problem TEXT,
            model_id TEXT NOT NULL,
            model_revision TEXT,
            source_revision_id TEXT NOT NULL,
            source_tier TEXT NOT NULL,
            source_tier_sha256 TEXT CHECK (source_tier_sha256 IS NULL OR length(source_tier_sha256) = 64),
            stage_version INTEGER NOT NULL CHECK (stage_version >= 1),
            read_at TEXT NOT NULL,
            CHECK ((state = 'read') = (score IS NOT NULL))
    );
    """,
    """
    -- The sensitivity assessment of a minnex item: the classifier at every level, so that a level
    -- change switches columns instead of reading every item again; the user's override; and the
    -- state and the veil (veil rules 1 and 2) under the settings of item_sensitivity_settings.
    CREATE TABLE IF NOT EXISTS item_sensitivity (
            id INTEGER PRIMARY KEY,
            minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
            assessed INTEGER NOT NULL CHECK (assessed IN (0, 1)),
            not_assessed_reason TEXT CHECK (not_assessed_reason IS NULL OR not_assessed_reason IN
                    ('waiting_for_fast_path', 'fast_path_failed', 'waiting_for_detector', 'detector_failed')),
            policy_id TEXT NOT NULL,
            faces TEXT NOT NULL CHECK (faces IN ('not_enabled', 'pending', 'failed', 'no_faces', 'faces')),
            detector TEXT NOT NULL CHECK (detector IN ('not_installed', 'pending', 'failed', 'read')),
            person_present INTEGER CHECK (person_present IS NULL OR person_present IN (0, 1)),
            context_present INTEGER CHECK (context_present IS NULL OR context_present IN (0, 1)),
            standard_state TEXT, standard_categories TEXT, standard_top TEXT, standard_p REAL, standard_confidence TEXT,
            strict_state TEXT, strict_categories TEXT, strict_top TEXT, strict_p REAL, strict_confidence TEXT,
            strictest_state TEXT, strictest_categories TEXT, strictest_top TEXT, strictest_p REAL, strictest_confidence TEXT,
            override_state TEXT CHECK (override_state IS NULL OR override_state IN ('not_sensitive', 'sensitive')),
            state TEXT CHECK (state IS NULL OR state IN ('not_sensitive', 'blurred', 'needs_review')),
            out_of_sight INTEGER NOT NULL CHECK (out_of_sight IN (0, 1)),
            reading_revision_id TEXT,
            statistics_id TEXT,
            detector_model_id TEXT,
            assessed_at TEXT NOT NULL,
            CHECK ((assessed = 1) = (state IS NOT NULL)),
            CHECK ((assessed = 1) = (not_assessed_reason IS NULL))
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_sensitivity_out_of_sight ON item_sensitivity(minnex_item_id) WHERE out_of_sight = 1;",
    "CREATE INDEX IF NOT EXISTS idx_item_sensitivity_unassessed ON item_sensitivity(minnex_item_id) WHERE assessed = 0;",
    // The photos checked while the detector was not installed: what Check them now takes up once it is.
    "CREATE INDEX IF NOT EXISTS idx_item_sensitivity_without_detector ON item_sensitivity(minnex_item_id) WHERE detector = 'not_installed';",
    """
    -- A number that moves whenever which minnex items can be seen may have changed: an assessment
    -- arrives, goes or changes its veil, or a minnex item leaves or rejoins the library. Readers keep
    -- what they worked out from the veils until it moves.
    CREATE TABLE IF NOT EXISTS item_sight_stamp (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            n INTEGER NOT NULL
    );
    """,
    """
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_assessment_added AFTER INSERT ON item_sensitivity
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_assessment_removed AFTER DELETE ON item_sensitivity
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_assessment_changed AFTER UPDATE OF out_of_sight, assessed ON item_sensitivity
    WHEN old.out_of_sight IS NOT new.out_of_sight OR old.assessed IS NOT new.assessed
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_item_state_changed AFTER UPDATE OF state ON minnex_items
    WHEN old.state IS NOT new.state
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    // When the last check for sensitive content was written: what the counted special days are keyed on.
    "CREATE INDEX IF NOT EXISTS idx_item_sensitivity_assessed_at ON item_sensitivity(assessed_at);",
    """
    -- A minnex item that shows another revision is not assessed until the fast path read that revision.
    CREATE TRIGGER IF NOT EXISTS item_sensitivity_shown_revision_changed AFTER UPDATE OF shown_revision_id ON minnex_items
    WHEN old.shown_revision_id IS NOT new.shown_revision_id
    BEGIN
            UPDATE item_sensitivity
            SET assessed = 0, not_assessed_reason = 'waiting_for_fast_path', state = NULL, out_of_sight = 0
            WHERE minnex_item_id = new.id;
    END;
    """,
    """
    -- The library settings the states and veils of item_sensitivity follow.
    CREATE TABLE IF NOT EXISTS item_sensitivity_settings (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            level TEXT NOT NULL CHECK (level IN ('standard', 'strict', 'strictest')),
            flagged_display TEXT NOT NULL CHECK (flagged_display IN ('hide', 'blur', 'show')),
            checking INTEGER NOT NULL DEFAULT 1 CHECK (checking IN (0, 1)),
            applied_at TEXT NOT NULL
    );
    """,
    """
    -- How well a minnex item stands for many: covers, collages and previews.
    CREATE TABLE IF NOT EXISTS pick_scores (
            id INTEGER PRIMARY KEY,
            minnex_item_id TEXT NOT NULL UNIQUE REFERENCES minnex_items(id) ON DELETE CASCADE,
            pick_score REAL NOT NULL,
            sensitive_penalty INTEGER NOT NULL CHECK (sensitive_penalty IN (0, 1)),   -- The score holds the penalty of a blurred, under-review or hidden state
            statistics_id TEXT,
            scored_at TEXT NOT NULL
    );
    """,
    """
    -- The library statistics the readings are measured against, one current snapshot per image
    -- model. rederived_through is the image_readings row id up to which the readings were checked
    -- against a new snapshot; none once every reading was.
    CREATE TABLE IF NOT EXISTS reference_statistics (
            id TEXT PRIMARY KEY,
            model_id TEXT NOT NULL,
            vocabulary_id TEXT NOT NULL,
            tag_vocabulary_id TEXT,
            policy_id TEXT NOT NULL,
            item_count INTEGER NOT NULL CHECK (item_count > 0),
            snapshot BLOB NOT NULL,
            created_at TEXT NOT NULL,
            current INTEGER NOT NULL CHECK (current IN (0, 1)),
            rederived_through INTEGER,
            rederived_at TEXT
    );
    """,
    "CREATE UNIQUE INDEX IF NOT EXISTS idx_reference_statistics_current ON reference_statistics(model_id) WHERE current = 1;",
  }, Seed: command =>
  {
    command.CommandText = "INSERT OR IGNORE INTO item_sight_stamp (id, n) VALUES (1, 0);";
    command.ExecuteNonQuery();
    EnsureItemSensitivitySettingsCheckingColumn(command);
    NormalizeItemSensitivitySchema(command);
  });

  private static void EnsureItemSensitivitySettingsCheckingColumn(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('item_sensitivity_settings') WHERE name = 'checking';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
    {
      command.CommandText = "ALTER TABLE item_sensitivity_settings ADD COLUMN checking INTEGER NOT NULL DEFAULT 1 CHECK (checking IN (0, 1));";
      command.ExecuteNonQuery();
    }
  }

  /// <summary>
  /// Rebuilds <c>item_sensitivity</c> once when opened from a library created with the legacy 4-way override CHECK
  /// constraints, mapping legacy values to the classification-only override states.
  /// </summary>
  private static void NormalizeItemSensitivitySchema(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = 'item_sensitivity';";
    var sql = command.ExecuteScalar() as string;
    if (sql is null || (!sql.Contains("'keep_blurred'", StringComparison.Ordinal) && !sql.Contains("'always_shown'", StringComparison.Ordinal)))
    {
      return;
    }

    var statements = Part.Statements
        .Where(statement => statement.Contains(" item_sensitivity (", StringComparison.Ordinal)
            || statement.Contains(" ON item_sensitivity(", StringComparison.Ordinal)
            || statement.Contains(" ON item_sensitivity\n", StringComparison.Ordinal)
            || statement.Contains(" ON item_sensitivity\r", StringComparison.Ordinal)
            || statement.Contains(" ON item_sensitivity ", StringComparison.Ordinal)
            || statement.Contains("item_sensitivity_shown_revision_changed", StringComparison.Ordinal))
        .ToArray();
    command.CommandText = "DROP TRIGGER IF EXISTS item_sensitivity_shown_revision_changed;";
    command.ExecuteNonQuery();
    command.CommandText = "ALTER TABLE item_sensitivity RENAME TO item_sensitivity_legacy_overrides;";
    command.ExecuteNonQuery();
    foreach (var statement in statements.Where(statement => statement.Contains("CREATE TABLE", StringComparison.Ordinal)))
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO item_sensitivity (
            id, minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
            person_present, context_present,
            standard_state, standard_categories, standard_top, standard_p, standard_confidence,
            strict_state, strict_categories, strict_top, strict_p, strict_confidence,
            strictest_state, strictest_categories, strictest_top, strictest_p, strictest_confidence,
            override_state, state, out_of_sight, reading_revision_id, statistics_id, detector_model_id, assessed_at)
        SELECT
            id, minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
            person_present, context_present,
            standard_state, standard_categories, standard_top, standard_p, standard_confidence,
            strict_state, strict_categories, strict_top, strict_p, strict_confidence,
            strictest_state, strictest_categories, strictest_top, strictest_p, strictest_confidence,
            CASE override_state
                WHEN 'keep_blurred' THEN 'sensitive'
                WHEN 'hidden' THEN 'sensitive'
                WHEN 'always_show' THEN 'not_sensitive'
                ELSE override_state
            END,
            CASE state
                WHEN 'hidden' THEN 'blurred'
                WHEN 'always_shown' THEN 'not_sensitive'
                ELSE state
            END,
            CASE WHEN assessed = 1
                AND (CASE state WHEN 'hidden' THEN 'blurred' WHEN 'always_shown' THEN 'not_sensitive' ELSE state END) IN ('blurred', 'needs_review')
                AND COALESCE((SELECT flagged_display FROM item_sensitivity_settings WHERE id = 1), 'show') = 'hide'
                THEN 1 ELSE 0 END,
            reading_revision_id, statistics_id, detector_model_id, assessed_at
        FROM item_sensitivity_legacy_overrides;
        DROP TABLE item_sensitivity_legacy_overrides;
        """;
    command.ExecuteNonQuery();
    foreach (var statement in statements.Where(statement => statement.Contains("CREATE INDEX", StringComparison.Ordinal) || statement.Contains("CREATE TRIGGER", StringComparison.Ordinal)))
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }
  }

  /// <summary>
  /// Moves the sight stamp when what a minnex item without an assessment shows as changes: the setting of flagged
  /// photos (such an item is shown, blurred or left out as it says) and the user's own choice for an item, which stand
  /// in tables of the user's intent. Made after those tables.
  /// </summary>
  public static LibrarySchemaPart UncheckedSightPart { get; } = new("ai-unchecked-sight", new[]
  {
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_enabled_setting_added AFTER INSERT ON library_settings
    WHEN new.key = '{IntentSettings.SensitiveEnabled}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_enabled_setting_changed AFTER UPDATE ON library_settings
    WHEN new.key = '{IntentSettings.SensitiveEnabled}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_enabled_setting_removed AFTER DELETE ON library_settings
    WHEN old.key = '{IntentSettings.SensitiveEnabled}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_flagged_setting_added AFTER INSERT ON library_settings
    WHEN new.key = '{IntentSettings.SensitiveFlagged}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_flagged_setting_changed AFTER UPDATE ON library_settings
    WHEN new.key = '{IntentSettings.SensitiveFlagged}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_flagged_setting_removed AFTER DELETE ON library_settings
    WHEN old.key = '{IntentSettings.SensitiveFlagged}'
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_override_added AFTER INSERT ON sensitive_content_overrides
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_override_changed AFTER UPDATE OF override_state ON sensitive_content_overrides
    WHEN old.override_state IS NOT new.override_state
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS item_sight_stamp_override_removed AFTER DELETE ON sensitive_content_overrides
    BEGIN
            UPDATE item_sight_stamp SET n = n + 1 WHERE id = 1;
    END;
    """,
  }, Seed: command =>
  {
    // Preserve opt-in blurring/hiding for existing libraries upgraded from releases before sensitive.enabled existed.
    command.Parameters.Clear();
    command.CommandText = $"""
        INSERT OR IGNORE INTO library_settings (key, value, change_id, updated_at)
        SELECT '{IntentSettings.SensitiveEnabled}', 'true', change_id, updated_at
        FROM library_settings
        WHERE key = '{IntentSettings.SensitiveFlagged}'
          AND json_extract(value, '$') IN ('blur', 'hide')
          AND NOT EXISTS (SELECT 1 FROM library_settings WHERE key = '{IntentSettings.SensitiveEnabled}');
        """;
    command.ExecuteNonQuery();
  });

  /// <summary>The sight stamp (<c>item_sight_stamp</c>): it moves whenever which minnex items can be seen may have changed.</summary>
  public static long ReadSightStamp(Microsoft.Data.Sqlite.SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT n FROM item_sight_stamp WHERE id = 1;";
    return command.ExecuteScalar() is long n ? n : 0;
  }
}
