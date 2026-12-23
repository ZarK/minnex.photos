namespace Minnex.Photos.Sidecar;

/// <summary>
/// The user intent tables and the change log. Only the intent service writes them; stages read
/// them. No foreign key points from or into them, so deleting a job, a discovered file, a file
/// copy or a derived row never deletes a decision. Ids are resolved through aliases on read.
/// </summary>
/// <remarks>
/// Every decision of the user is a change set (one row per command in
/// <c>intent_change_sets</c>) with one change per changed key (one row per target field in
/// <c>intent_changes</c>, with the value before and after as JSON). The current value of each key
/// lives in the table of its target, so that stages read it without replaying the log.
/// Entity tables (persons, homes, workplaces, their sites and stints, user places, albums and
/// album folders) keep one row per entity; each field is its own key, and a row whose
/// <c>state</c> is null does not exist (its creation was undone). Rows are never deleted there.
/// </remarks>
internal static class IntentSchema
{
  public static readonly string[] LinkKinds =
  {
    "partner", "parent", "child", "sibling", "grandparent", "grandchild", "auncle", "nibling", "cousin",
    "parentinlaw", "childinlaw", "siblinginlaw", "inlaw", "friend", "colleague", "neighbour", "classmate", "owner", "pet",
  };

  /// <summary>The intent tables, the change log and the keyword and sensitivity override tables with their intent columns.</summary>
  public static LibrarySchemaPart Part { get; } = new("intent", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS intent_change_sets (
            id TEXT PRIMARY KEY,
            command TEXT NOT NULL,
            action TEXT NOT NULL,
            label TEXT NOT NULL,
            surface TEXT NOT NULL,
            origin TEXT NOT NULL CHECK (origin IN ('user', 'engine', 'migration')),
            group_id TEXT NOT NULL,
            session_id TEXT,
            reverts_change_set_id TEXT,
            derivations TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(derivations)),
            trace_id TEXT,
            span_id TEXT,
            created_at TEXT NOT NULL,
            change_count INTEGER NOT NULL CHECK (change_count >= 0)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_intent_change_sets_group ON intent_change_sets(group_id);",
    "CREATE INDEX IF NOT EXISTS idx_intent_change_sets_session ON intent_change_sets(session_id) WHERE session_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_intent_change_sets_reverts ON intent_change_sets(reverts_change_set_id) WHERE reverts_change_set_id IS NOT NULL;",
    """
    -- One row per changed key. The newest row of a key (by rowid) tells which change set its
    -- current value: displaced_change_id is the change whose value a change replaced, and a revert
    -- change names the change it reverts in reverts_change_id.
    CREATE TABLE IF NOT EXISTS intent_changes (
            id TEXT PRIMARY KEY,
            change_set_id TEXT NOT NULL,
            seq INTEGER NOT NULL CHECK (seq >= 1),
            actor TEXT NOT NULL CHECK (actor IN ('user', 'engine', 'migration')),
            target_kind TEXT NOT NULL,
            target_id TEXT NOT NULL,
            target_id2 TEXT,
            field TEXT NOT NULL,
            before TEXT CHECK (before IS NULL OR json_valid(before)),
            after TEXT CHECK (after IS NULL OR json_valid(after)),
            reason TEXT CHECK (reason IS NULL OR json_valid(reason)),
            minnex_item_id TEXT,
            person_id TEXT,
            displaced_change_id TEXT,
            reverts_change_id TEXT,
            reverted_by_change_id TEXT,
            UNIQUE (change_set_id, seq)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_intent_changes_item ON intent_changes(minnex_item_id) WHERE minnex_item_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_intent_changes_person ON intent_changes(person_id) WHERE person_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_intent_changes_target ON intent_changes(target_kind, target_id, field, target_id2);",
    // A person's history also shows the relationship changes where the person is the second of the pair.
    "CREATE INDEX IF NOT EXISTS idx_intent_changes_pair ON intent_changes(target_id2) WHERE target_kind = 'person_pair';",
    """
    CREATE TABLE IF NOT EXISTS item_capture_time_intent (
            minnex_item_id TEXT PRIMARY KEY,
            kind TEXT NOT NULL CHECK (kind IN ('datetime', 'date', 'rough', 'date_kept')),
            local_datetime TEXT CHECK (local_datetime IS NULL OR length(local_datetime) = 19),
            date TEXT CHECK (date IS NULL OR length(date) = 10),
            precision TEXT CHECK (precision IS NULL OR precision IN ('month', 'season', 'year', 'range', 'about')),
            year INTEGER,
            month INTEGER CHECK (month IS NULL OR month BETWEEN 1 AND 12),
            season TEXT CHECK (season IS NULL OR season IN ('winter', 'spring', 'summer', 'autumn')),
            year_from INTEGER,
            year_to INTEGER,
            how TEXT NOT NULL CHECK (how IN ('by_hand', 'look_alike', 'by_age', 'moved_by', 'from_file_copy')),
            hint TEXT CHECK (hint IS NULL OR hint IN ('own_answers', 'face_ages', 'similar_photos', 'folder_name')),
            source_minnex_item_id TEXT,
            source_file_copy_id TEXT,
            age_person_id TEXT,
            age_months INTEGER CHECK (age_months IS NULL OR age_months >= 0),
            age_birth_value TEXT,
            moved_by_minutes INTEGER,
            sort_order INTEGER CHECK (sort_order IS NULL OR sort_order BETWEEN 0 AND 43199999),
            change_id TEXT NOT NULL,
            CHECK (kind <> 'datetime' OR local_datetime IS NOT NULL),
            CHECK (kind <> 'date' OR date IS NOT NULL),
            CHECK (kind <> 'rough' OR precision IS NOT NULL)
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_time_rejections (
            minnex_item_id TEXT PRIMARY KEY,
            rejected_source_minnex_item_id TEXT,
            rejected_value TEXT,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_place_intent (
            minnex_item_id TEXT PRIMARY KEY,
            latitude REAL NOT NULL CHECK (latitude BETWEEN -90 AND 90),
            longitude REAL NOT NULL CHECK (longitude BETWEEN -180 AND 180),
            place_id TEXT,
            user_place_id TEXT,
            address TEXT,
            how TEXT NOT NULL,
            evidence_minnex_item_ids TEXT CHECK (evidence_minnex_item_ids IS NULL OR json_valid(evidence_minnex_item_ids)),
            source_file_copy_id TEXT,
            radius_m REAL CHECK (radius_m IS NULL OR radius_m > 0),
            area_label TEXT,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_place_rejections (
            minnex_item_id TEXT PRIMARY KEY,
            rejected_source TEXT CHECK (rejected_source IS NULL OR rejected_source IN ('route', 'copy', 'timeline', 'visit', 'nearby', 'coarse_timeline')),
            rejected_latitude REAL,
            rejected_longitude REAL,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_text_intent (
            minnex_item_id TEXT NOT NULL,
            field TEXT NOT NULL CHECK (field IN ('title', 'caption')),
            value TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (minnex_item_id, field)
    ) WITHOUT ROWID;
    """,
    """
    -- User keyword rows: the label as typed or shown, its lower-case key (one user row per key)
    -- and, for a taken-away curated keyword, its concept id.
    CREATE TABLE IF NOT EXISTS media_keywords (
            minnex_item_id TEXT NOT NULL,
            keyword TEXT NOT NULL,
            source TEXT NOT NULL,
            removed_by_user INTEGER NOT NULL DEFAULT 0 CHECK (removed_by_user IN (0, 1)),
            keyword_key TEXT,
            concept_id TEXT,
            change_id TEXT,
            PRIMARY KEY (minnex_item_id, keyword, source)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_media_keywords_keyword ON media_keywords(keyword) WHERE removed_by_user = 0;",
    "CREATE UNIQUE INDEX IF NOT EXISTS idx_media_keywords_user_key ON media_keywords(minnex_item_id, keyword_key) WHERE source = 'user';",
    """
    CREATE TABLE IF NOT EXISTS sensitive_content_overrides (
            minnex_item_id TEXT PRIMARY KEY,
            override_state TEXT NOT NULL,
            override_reason TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            classifier_state_at_override TEXT,
            level_at_override TEXT,
            change_id TEXT
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS item_export_intent (
            minnex_item_id TEXT PRIMARY KEY,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_favorite_intent (
            minnex_item_id TEXT PRIMARY KEY,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- Tracks minnex items whose imported Apple Photos favorite flag has already been mapped into
    -- item_favorite_intent so later imports or restarts never re-favorite an item the user unfavorited.
    CREATE TABLE IF NOT EXISTS item_favorite_imports (
            minnex_item_id TEXT PRIMARY KEY
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_collage_intent (
            minnex_item_id TEXT PRIMARY KEY,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_collage_rejections (
            minnex_item_id TEXT PRIMARY KEY,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_scan_intent (
            minnex_item_id TEXT PRIMARY KEY,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_scan_rejections (
            minnex_item_id TEXT PRIMARY KEY,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS item_deferrals (
            minnex_item_id TEXT NOT NULL,
            room TEXT NOT NULL CHECK (room IN ('where', 'when')),
            deferred_at TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (minnex_item_id, room)
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS stack_cover_choices (
            minnex_item_id TEXT PRIMARY KEY,
            stack_id_at_choice TEXT NOT NULL,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS minnex_item_canonical_choices (
            minnex_item_id TEXT PRIMARY KEY,
            file_copy_id TEXT NOT NULL,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS file_copy_intent (
            file_copy_id TEXT PRIMARY KEY,
            set_aside INTEGER NOT NULL DEFAULT 0 CHECK (set_aside IN (0, 1)),
            set_aside_change_id TEXT,
            quarter_turns INTEGER NOT NULL DEFAULT 0 CHECK (quarter_turns BETWEEN 0 AND 3),
            turn_change_id TEXT,
            marked_edit INTEGER NOT NULL DEFAULT 0 CHECK (marked_edit IN (0, 1)),
            marked_edit_change_id TEXT
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS albums (
            id TEXT PRIMARY KEY,
            name TEXT,
            folder_id TEXT,
            position INTEGER,
            kind TEXT CHECK (kind IS NULL OR kind IN ('smart', 'fixed')),
            query TEXT CHECK (query IS NULL OR json_valid(query)),
            distance TEXT CHECK (distance IS NULL OR json_valid(distance)),
            group_by TEXT,
            layout TEXT,
            sort TEXT,
            sort_direction TEXT CHECK (sort_direction IS NULL OR sort_direction IN ('asc', 'desc')),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'deleted')),
            source TEXT CHECK (source IS NULL OR source IN ('apple_photos', 'google_takeout', 'sidecar')),
            apple_uuid TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_albums_folder ON albums(folder_id, position);",
    "CREATE UNIQUE INDEX IF NOT EXISTS idx_albums_apple_uuid ON albums(apple_uuid) WHERE apple_uuid IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS album_folders (
            id TEXT PRIMARY KEY,
            name TEXT,
            parent_id TEXT,
            position INTEGER,
            state TEXT CHECK (state IS NULL OR state IN ('active', 'deleted')),
            source TEXT CHECK (source IS NULL OR source IN ('apple_photos', 'google_takeout', 'sidecar')),
            apple_uuid TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_album_folders_parent ON album_folders(parent_id, position);",
    "CREATE UNIQUE INDEX IF NOT EXISTS idx_album_folders_apple_uuid ON album_folders(apple_uuid) WHERE apple_uuid IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS album_items (
            album_id TEXT NOT NULL,
            minnex_item_id TEXT NOT NULL,
            added_at TEXT NOT NULL,
            added_from TEXT NOT NULL CHECK (added_from IN ('save_form', 'selection_bar', 'apple_photos', 'google_takeout', 'sidecar')),
            change_id TEXT NOT NULL,
            PRIMARY KEY (album_id, minnex_item_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_album_items_item ON album_items(minnex_item_id);",
    """
    -- The photos the user put with a pet: the pet is in them, as a person tagged in a file is.
    CREATE TABLE IF NOT EXISTS pet_photos (
            pet_id TEXT NOT NULL,
            minnex_item_id TEXT NOT NULL,
            added_at TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (pet_id, minnex_item_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_pet_photos_item ON pet_photos(minnex_item_id);",
    """
    CREATE TABLE IF NOT EXISTS library_settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL CHECK (json_valid(value)),
            change_id TEXT NOT NULL,
            updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- Viewer preferences: per host, no history and no undo.
    CREATE TABLE IF NOT EXISTS host_settings (
            host_id TEXT NOT NULL,
            key TEXT NOT NULL,
            value TEXT NOT NULL CHECK (json_valid(value)),
            updated_at TEXT NOT NULL,
            PRIMARY KEY (host_id, key)
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS persons (
            id TEXT PRIMARY KEY,
            name TEXT,
            sex TEXT CHECK (sex IS NULL OR sex IN ('f', 'm')),
            born TEXT CHECK (born IS NULL OR length(born) IN (4, 10)),
            died TEXT CHECK (died IS NULL OR length(died) IN (4, 10)),
            favourite INTEGER CHECK (favourite IS NULL OR favourite IN (0, 1)),
            hidden INTEGER CHECK (hidden IS NULL OR hidden IN (0, 1)),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'removed')),
            merged_into_person_id TEXT,
            portrait_face_id TEXT,
            -- No kind is a person; a pet has a species and a photo of its own as its cover.
            kind TEXT CHECK (kind IS NULL OR kind = 'pet'),
            species TEXT,
            cover_minnex_item_id TEXT,
            created_by TEXT NOT NULL CHECK (created_by IN ('user', 'embedded_name', 'migration')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_persons_merged_into ON persons(merged_into_person_id) WHERE merged_into_person_id IS NOT NULL;",
    """
    -- The record of a person in another app: contact_ref is { app, kind, id }, contact_key the same as app:kind:id.
    -- Answers about a person go by this reference. A key that names no usable reference keeps {}.
    CREATE TABLE IF NOT EXISTS person_contacts (
            person_id TEXT NOT NULL,
            contact_key TEXT NOT NULL,
            contact_ref TEXT NOT NULL DEFAULT '{}',
            change_id TEXT NOT NULL,
            PRIMARY KEY (person_id, contact_key)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_contacts_key ON person_contacts(contact_key);",
    """
    CREATE TABLE IF NOT EXISTS person_aliases (
            person_id TEXT NOT NULL,
            alias_key TEXT NOT NULL,
            alias TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (person_id, alias_key)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_aliases_key ON person_aliases(alias_key, person_id);",
    """
    CREATE TABLE IF NOT EXISTS person_circles (
            person_id TEXT NOT NULL,
            circle_key TEXT NOT NULL,
            circle_name TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (person_id, circle_key)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_circles_circle ON person_circles(circle_key);",
    """
    -- An offer about a circle the user said no to for one person: "Karla is not in Family". offer_key is the offer's
    -- type and value ("circle|Family", "workplace|<id>", "relationship|friend"); the offer is not made for them again.
    CREATE TABLE IF NOT EXISTS person_offer_rejections (
            person_id TEXT NOT NULL,
            offer_key TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (person_id, offer_key)
    ) WITHOUT ROWID;
    """,
    $"""
    -- One link per unordered pair of persons: "person_a is person_b's kind". The pair is keyed
    -- smaller id first; reading from person_b's side uses the inverse kind.
    CREATE TABLE IF NOT EXISTS person_links (
            person_low_id TEXT NOT NULL,
            person_high_id TEXT NOT NULL,
            person_a_id TEXT NOT NULL,
            person_b_id TEXT NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ({SqlList(LinkKinds)})),
            how TEXT NOT NULL CHECK (how IN ('typed', 'family_suggestion', 'relationship_to_me', 'circle_offer')),
            reason TEXT CHECK (reason IS NULL OR json_valid(reason)),
            change_id TEXT NOT NULL,
            PRIMARY KEY (person_low_id, person_high_id),
            CHECK (person_low_id < person_high_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_links_high ON person_links(person_high_id);",
    $"""
    -- A rejected family suggestion "person_a is person_b's kind", stored smaller id first; a row
    -- also matches its inverse (person_b, person_a, inverse kind).
    CREATE TABLE IF NOT EXISTS person_link_rejections (
            person_a_id TEXT NOT NULL,
            person_b_id TEXT NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ({SqlList(LinkKinds)})),
            change_id TEXT NOT NULL,
            PRIMARY KEY (person_a_id, person_b_id, kind),
            CHECK (person_a_id < person_b_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_link_rejections_b ON person_link_rejections(person_b_id);",
    """
    -- Two persons the user said are not the same person, smaller id first: they are not offered as one again.
    CREATE TABLE IF NOT EXISTS person_same_rejections (
            person_low_id TEXT NOT NULL,
            person_high_id TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (person_low_id, person_high_id),
            CHECK (person_low_id < person_high_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_same_rejections_high ON person_same_rejections(person_high_id);",
    """
    CREATE TABLE IF NOT EXISTS person_dates (
            id TEXT PRIMARY KEY,
            person_id TEXT NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ('anniversary', 'memorial', 'met', 'other')),
            date TEXT NOT NULL CHECK (length(date) = 10),
            label TEXT,
            with_person_id TEXT,
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_dates_person ON person_dates(person_id);",
    "CREATE INDEX IF NOT EXISTS idx_person_dates_with ON person_dates(with_person_id) WHERE with_person_id IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS homes (
            id TEXT PRIMARY KEY,
            kind TEXT CHECK (kind IS NULL OR kind IN ('home', 'cabin', 'work', 'school', 'other')),
            label TEXT,
            latitude REAL CHECK (latitude IS NULL OR latitude BETWEEN -90 AND 90),
            longitude REAL CHECK (longitude IS NULL OR longitude BETWEEN -180 AND 180),
            radius_m REAL CHECK (radius_m IS NULL OR radius_m > 0),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'removed')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS home_stays (
            id TEXT PRIMARY KEY,
            home_id TEXT,
            person_id TEXT,
            from_month TEXT CHECK (from_month IS NULL OR length(from_month) = 7),
            to_month TEXT CHECK (to_month IS NULL OR length(to_month) = 7),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'removed')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_home_stays_home ON home_stays(home_id, state);",
    "CREATE INDEX IF NOT EXISTS idx_home_stays_person ON home_stays(person_id, state);",
    """
    CREATE TABLE IF NOT EXISTS person_home_rejections (
            home_id TEXT NOT NULL,
            person_id TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (home_id, person_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_person_home_rejections_person ON person_home_rejections(person_id);",
    """
    CREATE TABLE IF NOT EXISTS workplaces (
            id TEXT PRIMARY KEY,
            name TEXT,
            type TEXT CHECK (type IS NULL OR type IN ('employer', 'client', 'own', 'school')),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'removed')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS workplace_sites (
            id TEXT PRIMARY KEY,
            workplace_id TEXT,
            latitude REAL CHECK (latitude IS NULL OR latitude BETWEEN -90 AND 90),
            longitude REAL CHECK (longitude IS NULL OR longitude BETWEEN -180 AND 180),
            radius_m REAL CHECK (radius_m IS NULL OR radius_m > 0),
            label TEXT,
            kind TEXT CHECK (kind IS NULL OR kind IN ('office', 'cabin', 'other')),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'removed')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_workplace_sites_workplace ON workplace_sites(workplace_id);",
    """
    CREATE TABLE IF NOT EXISTS workplace_stints (
            id TEXT PRIMARY KEY,
            workplace_id TEXT,
            person_id TEXT,
            from_month TEXT CHECK (from_month IS NULL OR length(from_month) = 7),
            to_month TEXT CHECK (to_month IS NULL OR length(to_month) = 7),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'removed')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_workplace_stints_workplace ON workplace_stints(workplace_id);",
    "CREATE INDEX IF NOT EXISTS idx_workplace_stints_person ON workplace_stints(person_id);",
    """
    CREATE TABLE IF NOT EXISTS user_places (
            id TEXT PRIMARY KEY,
            name TEXT,
            kind TEXT CHECK (kind IS NULL OR kind IN ('bar', 'restaurant', 'cafe', 'shop', 'sport', 'culture', 'hotel', 'other', 'area', 'spot')),
            latitude REAL CHECK (latitude IS NULL OR latitude BETWEEN -90 AND 90),
            longitude REAL CHECK (longitude IS NULL OR longitude BETWEEN -180 AND 180),
            radius_m REAL CHECK (radius_m IS NULL OR radius_m > 0),
            address TEXT,
            town TEXT,
            country TEXT,
            created_from TEXT CHECK (created_from IS NULL OR created_from IN ('what_is_this_place', 'tidy_sorter', 'photo_view', 'migration')),
            state TEXT CHECK (state IS NULL OR state IN ('active', 'removed')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
    );
    """,
    """
    -- A recurring place set aside. It covers a later candidate whose centre lies within its radius.
    CREATE TABLE IF NOT EXISTS recurring_place_dismissals (
            id TEXT PRIMARY KEY,
            latitude REAL NOT NULL CHECK (latitude BETWEEN -90 AND 90),
            longitude REAL NOT NULL CHECK (longitude BETWEEN -180 AND 180),
            radius_m REAL NOT NULL CHECK (radius_m > 0),
            change_id TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  }, Seed: command =>
  {
    AddPets(command);
    command.Parameters.Clear();
    command.CommandText = "CREATE INDEX IF NOT EXISTS idx_persons_active_pet ON persons(lower(trim(name)), id) WHERE kind = 'pet' AND state = 'active' AND merged_into_person_id IS NULL;";
    command.ExecuteNonQuery();
    AddContactRefs(command);
    AddRoughSortColumns(command);
    AddAlbumDistance(command);
    AddAlbumSortDirection(command);
    AddImportedAlbumSources(command);
    DropExportReason(command);
    NormalizeSensitivityOverrides(command);
    DropRetiredSortTables(command);
    MigrateHomesToStays(command);
  });

  /// <summary>
  /// Upgrades libraries created before physical homes and per-person stays were decoupled: moves every row from
  /// <c>person_homes</c> and <c>person_home_members</c> into <c>homes</c> and <c>home_stays</c> without data loss,
  /// then drops the retired tables. Safe to run repeatedly; does nothing once <c>person_homes</c> is gone.
  /// </summary>
  private static void MigrateHomesToStays(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'person_homes';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
    {
      return;
    }

    command.CommandText = """
        INSERT OR IGNORE INTO homes (id, kind, label, latitude, longitude, radius_m, state, created_at, updated_at)
        SELECT id, kind, label, latitude, longitude, radius_m, state, created_at, updated_at
        FROM person_homes;
        """;
    command.ExecuteNonQuery();

    command.CommandText = """
        INSERT OR IGNORE INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
        SELECT 'home_stay_owner_' || id, id, person_id, from_month, to_month, state, created_at, updated_at
        FROM person_homes
        WHERE person_id IS NOT NULL;
        """;
    command.ExecuteNonQuery();

    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'person_home_members';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
    {
      command.CommandText = """
          INSERT OR IGNORE INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
          SELECT 'home_stay_member_' || m.home_id || '_' || m.person_id,
                 m.home_id,
                 m.person_id,
                 COALESCE(m.from_month, h.from_month),
                 COALESCE(m.to_month, h.to_month),
                 COALESCE(h.state, 'active'),
                 COALESCE(h.created_at, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                 COALESCE(h.updated_at, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
          FROM person_home_members AS m
          LEFT JOIN person_homes AS h ON h.id = m.home_id
          WHERE h.person_id IS NULL OR m.person_id <> h.person_id;
          """;
      command.ExecuteNonQuery();
      command.CommandText = "DROP TABLE IF EXISTS person_home_members;";
      command.ExecuteNonQuery();
    }

    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'user_facts_sent';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
    {
      // Remove any legacy home-keyed row that collides with an existing stay-keyed row before remapping.
      command.CommandText = """
          DELETE FROM user_facts_sent
          WHERE kind = 'home'
            AND EXISTS (
              SELECT 1 FROM user_facts_sent AS newer
              WHERE newer.kind = 'home' AND newer.id = 'home_stay_owner_' || user_facts_sent.id
            );
          UPDATE user_facts_sent
          SET id = 'home_stay_owner_' || id
          WHERE kind = 'home'
            AND EXISTS (SELECT 1 FROM home_stays WHERE id = 'home_stay_owner_' || user_facts_sent.id);
          """;
      command.ExecuteNonQuery();
    }

    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'intent_changes';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
    {
      command.CommandText = """
          UPDATE intent_changes
          SET target_kind = 'home_stay',
              target_id = 'home_stay_owner_' || target_id
          WHERE target_kind = 'home'
            AND field IN ('person', 'from', 'to')
            AND EXISTS (SELECT 1 FROM home_stays WHERE id = 'home_stay_owner_' || intent_changes.target_id);
          """;
      command.ExecuteNonQuery();

      MirrorLegacyHomeStateChanges(command);
    }

    command.CommandText = "DROP TABLE IF EXISTS person_homes;";
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// Mirrors pre-migration <c>(home, homeId, state)</c> rows in <c>intent_changes</c> onto every migrated stay row
  /// of that home in <c>rowid</c> order so undoing a pre-upgrade <c>homes.remove</c> (or <c>homes.add</c>) restores
  /// both <c>homes.state</c> and each migrated <c>home_stays.state</c> atomically.
  /// </summary>
  private static void MirrorLegacyHomeStateChanges(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT id, home_id, person_id
        FROM home_stays
        WHERE home_id IN (SELECT id FROM person_homes)
        ORDER BY id;
        """;
    var staysByHome = new Dictionary<string, List<(string StayId, string? PersonId)>>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var stayId = reader.GetString(0);
        var homeId = reader.GetString(1);
        var personId = reader.IsDBNull(2) ? null : reader.GetString(2);
        if (!staysByHome.TryGetValue(homeId, out var list))
        {
          list = new List<(string, string?)>();
          staysByHome[homeId] = list;
        }

        list.Add((stayId, personId));
      }
    }

    if (staysByHome.Count == 0)
    {
      return;
    }

    command.CommandText = """
        SELECT id, change_set_id, actor, target_id, before, after, reason, minnex_item_id,
               displaced_change_id, reverts_change_id, reverted_by_change_id
        FROM intent_changes
        WHERE target_kind = 'home' AND field = 'state' AND target_id2 IS NULL
          AND target_id IN (SELECT id FROM person_homes)
        ORDER BY rowid;
        """;
    var legacyChanges = new List<(string Id, string ChangeSetId, string Actor, string HomeId, string? Before, string? After, string? Reason, string? ItemId, string? Displaced, string? Reverts, string? RevertedBy)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        legacyChanges.Add((
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10)));
      }
    }

    if (legacyChanges.Count == 0)
    {
      return;
    }

    var legacyIds = new HashSet<string>(legacyChanges.Select(change => change.Id), StringComparer.Ordinal);
    var maxSeq = new Dictionary<string, long>(StringComparer.Ordinal);
    command.CommandText = "SELECT change_set_id, COALESCE(MAX(seq), 0) FROM intent_changes GROUP BY change_set_id;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        maxSeq[reader.GetString(0)] = reader.GetInt64(1);
      }
    }

    var touchedChangeSets = new HashSet<string>(StringComparer.Ordinal);
    foreach (var change in legacyChanges)
    {
      if (!staysByHome.TryGetValue(change.HomeId, out var stays))
      {
        continue;
      }

      foreach (var (stayId, personId) in stays)
      {
        var seq = (maxSeq.TryGetValue(change.ChangeSetId, out var current) ? current : 0) + 1;
        maxSeq[change.ChangeSetId] = seq;
        var displaced = change.Displaced is not null && legacyIds.Contains(change.Displaced) ? $"{change.Displaced}_stay_{stayId}" : null;
        var reverts = change.Reverts is not null && legacyIds.Contains(change.Reverts) ? $"{change.Reverts}_stay_{stayId}" : null;
        var revertedBy = change.RevertedBy is not null && legacyIds.Contains(change.RevertedBy) ? $"{change.RevertedBy}_stay_{stayId}" : null;
        command.Parameters.Clear();
        command.CommandText = """
            INSERT OR IGNORE INTO intent_changes (
              id, change_set_id, seq, actor, target_kind, target_id, target_id2, field,
              before, after, reason, minnex_item_id, person_id, displaced_change_id, reverts_change_id, reverted_by_change_id
            ) VALUES (
              $id, $changeSetId, $seq, $actor, 'home_stay', $stayId, NULL, 'state',
              $before, $after, $reason, $itemId, $personId, $displaced, $reverts, $revertedBy
            );
            """;
        command.Parameters.AddWithValue("$id", $"{change.Id}_stay_{stayId}");
        command.Parameters.AddWithValue("$changeSetId", change.ChangeSetId);
        command.Parameters.AddWithValue("$seq", seq);
        command.Parameters.AddWithValue("$actor", change.Actor);
        command.Parameters.AddWithValue("$stayId", stayId);
        command.Parameters.AddWithValue("$before", (object?)change.Before ?? DBNull.Value);
        command.Parameters.AddWithValue("$after", (object?)change.After ?? DBNull.Value);
        command.Parameters.AddWithValue("$reason", (object?)change.Reason ?? DBNull.Value);
        command.Parameters.AddWithValue("$itemId", (object?)change.ItemId ?? DBNull.Value);
        command.Parameters.AddWithValue("$personId", (object?)personId ?? DBNull.Value);
        command.Parameters.AddWithValue("$displaced", (object?)displaced ?? DBNull.Value);
        command.Parameters.AddWithValue("$reverts", (object?)reverts ?? DBNull.Value);
        command.Parameters.AddWithValue("$revertedBy", (object?)revertedBy ?? DBNull.Value);
        command.ExecuteNonQuery();
        touchedChangeSets.Add(change.ChangeSetId);
      }
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'intent_change_sets';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
    {
      foreach (var changeSetId in touchedChangeSets)
      {
        command.Parameters.Clear();
        command.CommandText = """
            UPDATE intent_change_sets
            SET change_count = (SELECT COUNT(*) FROM intent_changes WHERE change_set_id = $id)
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", changeSetId);
        command.ExecuteNonQuery();
      }
    }

    command.Parameters.Clear();
  }

  /// <summary>
  /// Brings the person links of a library made before references were kept whole up to them, in the schema's
  /// transaction, once: person_contacts gains contact_ref, filled from each row's key <c>app:kind:id</c> by the rules of
  /// <see cref="ContactRef.FromKey"/>. A row whose key names no usable reference is kept with {}, which no answer reads.
  /// </summary>
  private static void AddContactRefs(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('person_contacts') WHERE name = 'contact_ref';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
    {
      return;
    }

    command.CommandText = "ALTER TABLE person_contacts ADD COLUMN contact_ref TEXT NOT NULL DEFAULT '{}';";
    command.ExecuteNonQuery();
    command.CommandText = "SELECT DISTINCT contact_key FROM person_contacts;";
    var keys = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        keys.Add(reader.GetString(0));
      }
    }

    command.CommandText = "UPDATE person_contacts SET contact_ref = $ref WHERE contact_key = $key;";
    foreach (var key in keys)
    {
      if (ContactRef.FromKey(key) is { } contactRef)
      {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$ref", IntentJson.Text(contactRef.ToJson()));
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
      }
    }

    command.Parameters.Clear();
  }

  /// <summary>
  /// Brings the capture time and place of a library made before rough sorting up to it, once: the capture time gains the
  /// place of a photo in the order of a sort (it breaks the tie between photos with one rough date), the place gains
  /// the radius of the area it is and the words that name the area.
  /// </summary>
  private static void AddRoughSortColumns(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    foreach (var (table, column, definition) in new[]
    {
      ("item_capture_time_intent", "sort_order", "sort_order INTEGER CHECK (sort_order IS NULL OR sort_order BETWEEN 0 AND 43199999)"),
      ("item_place_intent", "radius_m", "radius_m REAL CHECK (radius_m IS NULL OR radius_m > 0)"),
      ("item_place_intent", "area_label", "area_label TEXT"),
    })
    {
      command.Parameters.Clear();
      command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}';";
      if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
      {
        command.CommandText = $"ALTER TABLE {table} ADD COLUMN {definition};";
        command.ExecuteNonQuery();
      }
    }
  }

  /// <summary>The columns persons gained for pets: a library made before them gains them, empty, which is a person.</summary>
  private static readonly (string Name, string Definition)[] PetColumns =
  {
    ("kind", "kind TEXT CHECK (kind IS NULL OR kind = 'pet')"),
    ("species", "species TEXT"),
    ("cover_minnex_item_id", "cover_minnex_item_id TEXT"),
  };

  /// <summary>
  /// Brings the person tables of a library made before pets up to them, in the schema's transaction, once: persons gains
  /// the pet columns (<see cref="PetColumns"/>), and the link tables, whose kinds SQLite keeps in a CHECK it cannot
  /// change, are made again with the owner and pet kinds and every row they held. A library that has them is left as it is.
  /// </summary>
  private static void AddPets(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    foreach (var (name, definition) in PetColumns)
    {
      command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('persons') WHERE name = $name;";
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$name", name);
      if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
      {
        command.Parameters.Clear();
        command.CommandText = $"ALTER TABLE persons ADD COLUMN {definition};";
        command.ExecuteNonQuery();
      }
    }

    command.Parameters.Clear();
    foreach (var table in new[] { "person_links", "person_link_rejections" })
    {
      command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = $table;";
      command.Parameters.AddWithValue("$table", table);
      var sql = command.ExecuteScalar() as string;
      command.Parameters.Clear();
      if (sql is null || sql.Contains("'pet'", StringComparison.Ordinal))
      {
        continue;
      }

      // The table and its index are made again from this schema's own statements; the rows keep their order of columns.
      var statements = Part.Statements.Where(statement => statement.Contains($" {table} (", StringComparison.Ordinal) || statement.Contains($" ON {table}(", StringComparison.Ordinal)).ToArray();
      command.CommandText = $"ALTER TABLE {table} RENAME TO {table}_before_pets;";
      command.ExecuteNonQuery();
      foreach (var statement in statements.Where(statement => statement.Contains("CREATE TABLE", StringComparison.Ordinal)))
      {
        command.CommandText = statement;
        command.ExecuteNonQuery();
      }

      command.CommandText = $"INSERT INTO {table} SELECT * FROM {table}_before_pets; DROP TABLE {table}_before_pets;";
      command.ExecuteNonQuery();
      foreach (var statement in statements.Where(statement => statement.Contains("CREATE INDEX", StringComparison.Ordinal)))
      {
        command.CommandText = statement;
        command.ExecuteNonQuery();
      }
    }
  }

  /// <summary>Brings <c>albums</c> of a library made before smart-album distance up to it, once.</summary>
  private static void AddAlbumDistance(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('albums') WHERE name = 'distance';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
    {
      return;
    }

    command.CommandText = "ALTER TABLE albums ADD COLUMN distance TEXT CHECK (distance IS NULL OR json_valid(distance));";
    command.ExecuteNonQuery();
  }

  /// <summary>Brings <c>albums</c> of a library made before bidirectional sort direction up to it, once.</summary>
  private static void AddAlbumSortDirection(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('albums') WHERE name = 'sort_direction';";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
    {
      return;
    }

    command.CommandText = "ALTER TABLE albums ADD COLUMN sort_direction TEXT CHECK (sort_direction IS NULL OR sort_direction IN ('asc', 'desc'));";
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Brings <c>albums</c>, <c>album_folders</c>, and <c>album_items</c> up to the imported-album source CHECK constraints
  /// (<c>apple_photos</c>, <c>google_takeout</c>, <c>sidecar</c>), once and idempotently.
  /// </summary>
  private static void AddImportedAlbumSources(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    foreach (var table in new[] { "albums", "album_folders", "album_items" })
    {
      command.Parameters.Clear();
      command.CommandText = "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = $table;";
      command.Parameters.AddWithValue("$table", table);
      var sql = command.ExecuteScalar() as string;
      command.Parameters.Clear();
      if (sql is null || (sql.Contains("'google_takeout'", StringComparison.Ordinal) && sql.Contains("'sidecar'", StringComparison.Ordinal)))
      {
        continue;
      }

      var statements = Part.Statements.Where(statement => statement.Contains($" {table} (", StringComparison.Ordinal) || statement.Contains($" ON {table}(", StringComparison.Ordinal)).ToArray();
      command.CommandText = $"ALTER TABLE {table} RENAME TO {table}_before_sources;";
      command.ExecuteNonQuery();
      foreach (var statement in statements.Where(statement => statement.Contains("CREATE TABLE", StringComparison.Ordinal)))
      {
        command.CommandText = statement;
        command.ExecuteNonQuery();
      }

      var targetColumns = TableColumnNames(command, table);
      var sourceColumns = TableColumnNames(command, $"{table}_before_sources");
      var sharedColumns = targetColumns.Where(column => sourceColumns.Contains(column, StringComparer.Ordinal)).ToArray();
      var columnList = string.Join(", ", sharedColumns);
      command.CommandText = $"INSERT INTO {table} ({columnList}) SELECT {columnList} FROM {table}_before_sources; DROP TABLE {table}_before_sources;";
      command.ExecuteNonQuery();
      foreach (var statement in statements.Where(statement => statement.Contains("CREATE INDEX", StringComparison.Ordinal) || statement.Contains("CREATE UNIQUE INDEX", StringComparison.Ordinal)))
      {
        command.CommandText = statement;
        command.ExecuteNonQuery();
      }
    }
  }

  private static List<string> TableColumnNames(Microsoft.Data.Sqlite.SqliteCommand command, string table)
  {
    command.Parameters.Clear();
    command.CommandText = $"SELECT name FROM pragma_table_info('{table}') ORDER BY cid;";
    var names = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        names.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return names;
  }

  /// <summary>
  /// Brings <c>item_export_intent</c> of a library made with exclusion reasons up to boolean presence, once:
  /// drops <c>state</c> and <c>reason</c> while keeping every excluded <c>minnex_item_id</c> and <c>change_id</c>.
  /// </summary>
  private static void DropExportReason(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('item_export_intent') WHERE name IN ('reason', 'state');";
    if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
    {
      return;
    }

    var createStatement = Part.Statements.Single(statement => statement.Contains("CREATE TABLE IF NOT EXISTS item_export_intent (", StringComparison.Ordinal));
    command.CommandText = "ALTER TABLE item_export_intent RENAME TO item_export_intent_with_reason;";
    command.ExecuteNonQuery();
    command.CommandText = createStatement;
    command.ExecuteNonQuery();
    command.CommandText = "INSERT INTO item_export_intent (minnex_item_id, change_id) SELECT minnex_item_id, change_id FROM item_export_intent_with_reason; DROP TABLE item_export_intent_with_reason;";
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Normalizes legacy display-coupled sensitivity overrides in <c>sensitive_content_overrides</c> to the
  /// classification-only overrides (<c>sensitive</c> and <c>not_sensitive</c>), once and idempotently.
  /// </summary>
  private static void NormalizeSensitivityOverrides(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE sensitive_content_overrides
        SET override_state = CASE override_state
            WHEN 'keep_blurred' THEN 'sensitive'
            WHEN 'hidden' THEN 'sensitive'
            WHEN 'always_show' THEN 'not_sensitive'
            ELSE override_state
        END
        WHERE override_state IN ('keep_blurred', 'hidden', 'always_show');
        """;
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Drops retired Tidy Sort tables and removes obsolete sort intent history rows on existing libraries, idempotently.
  /// </summary>
  private static void DropRetiredSortTables(Microsoft.Data.Sqlite.SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
        DROP TABLE IF EXISTS sort_work_items;
        DROP TABLE IF EXISTS sort_work;
        DROP TABLE IF EXISTS sort_rejections;
        DROP TABLE IF EXISTS sort_items;
        DROP TABLE IF EXISTS sort_sections;
        DROP TABLE IF EXISTS sorts;
        DELETE FROM intent_changes WHERE target_kind IN ('sort', 'sort_section');
        """;
    command.ExecuteNonQuery();
  }

  private static string SqlList(IEnumerable<string> values) => string.Join(", ", values.Select(value => $"'{value}'"));
}
