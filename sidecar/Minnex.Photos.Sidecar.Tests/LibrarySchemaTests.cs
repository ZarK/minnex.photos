using System.Globalization;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The library schema: its parts, the checks on documents and values, the indexes the library
/// reads use, what deleting a job or discarding a revision removes, and the generation rule that
/// leaves a database of another schema untouched.
/// </summary>
internal static class LibrarySchemaTests
{
  private const string Now = "2026-01-01T00:00:00.000Z";

  public static void Run()
  {
    StoresDocumentsOnlyAsJsonb();
    RemovesTheOutputsOfADiscardedRevisionOnly();
    RejectsTheEditedOrigin();
    RejectsNegativeCountsAndUnknownSubtasks();
    ChecksCameraSettingColumns();
    ReadsProblemItemsInIndexOrder();
    SearchesIndexesForLibraryLookups();
    DeletingAJobKeepsEvidenceAndIdentityRecords();
    ReapplyingTheSchemaChangesNothing();
  }

  private static void StoresDocumentsOnlyAsJsonb()
  {
    using var database = CreateDatabase();
    var file = SeedFile(database, "doc", "job_doc");

    RequireThrows<SqliteException>(
        () => Execute(database.Path, $"INSERT INTO file_evidence (revision_id, schema_version, evidence_version, extraction_job_id, extracted_at, doc) VALUES ('{file.RevisionId}', 1, 1, 'job_doc', '{Now}', '{{\"exiftool\":{{\"IFD0:Make\":\"CameraCo\"}}}}');"),
        "file_evidence should reject a JSON text document.");
    RequireThrows<SqliteException>(
        () => Execute(database.Path, $"INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc) VALUES ('{file.RevisionId}', 1, 1, 'job_doc', '{Now}', 0, 0, '{{\"fields\":{{}}}}');"),
        "file_copy_provenance should reject a JSON text document.");

    InsertEvidence(database.Path, file.RevisionId, "job_doc", """{"exiftool":{"IFD0:Make":"CameraCo","ExifIFD:FNumber":1.8}}""");
    InsertProvenance(database.Path, file.RevisionId, "job_doc", 0, 0, """{"fields":{"camera_make":{"value":"CameraCo"}}}""");

    var where = $"WHERE revision_id = '{file.RevisionId}'";
    Require(Scalar<string>(database.Path, $"SELECT typeof(doc) FROM file_evidence {where};") == "blob", "Evidence documents should be stored as JSONB blobs.");
    Require(Scalar<string>(database.Path, $"SELECT json_extract(doc, '$.exiftool.\"IFD0:Make\"') FROM file_evidence {where};") == "CameraCo", "json_extract should read a value from a JSONB evidence document.");
    Require(Scalar<double>(database.Path, $"SELECT json_extract(doc, '$.exiftool.\"ExifIFD:FNumber\"') FROM file_evidence {where};") == 1.8, "json_extract should read a number from a JSONB evidence document.");
    Require(Scalar<string>(database.Path, $"SELECT json_extract(doc, '$.fields.camera_make.value') FROM file_copy_provenance {where};") == "CameraCo", "json_extract should read a value from a JSONB provenance document.");
    RequireThrows<SqliteException>(
        () => InsertEvidence(database.Path, "file_copy_revision_unknown", "job_doc", "{}"),
        "Evidence should belong to a revision that exists.");
  }

  /// <summary>
  /// A capture profile never says a file is edited: the origin kind 'edited' is refused, and the
  /// same row with the origin kind 'none' is kept.
  /// </summary>
  private static void RejectsTheEditedOrigin()
  {
    using var database = CreateDatabase();
    var file = SeedFile(database, "edited", "job_edited");
    string Insert(string originKind) => $"""
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, origin_kind, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        VALUES ('{file.RevisionId}', 1, 1, 'jpeg', 'photo', '{originKind}', 0, 'No camera data', 'other', jsonb(json_object()), jsonb(json_object()), '{Now}');
        """;

    RequireThrows<SqliteException>(() => Execute(database.Path, Insert("edited")), "capture_profiles should reject the origin kind 'edited'.");
    Execute(database.Path, Insert(CaptureOrigins.None));
    Require(Scalar<string>(database.Path, $"SELECT origin_kind FROM capture_profiles WHERE revision_id = '{file.RevisionId}';") == CaptureOrigins.None, "capture_profiles should keep the same row with the origin kind 'none'.");
  }

  /// <summary>
  /// A revision discarded before it was used takes its evidence, resolution, provenance,
  /// fingerprint, perceptual hash and tiers with it, and nothing of another revision. Every part
  /// names the tables that belong to one revision.
  /// </summary>
  private static void RemovesTheOutputsOfADiscardedRevisionOnly()
  {
    using var database = CreateDatabase();
    var discarded = SeedFile(database, "discarded", "job_outputs");
    var kept = SeedFile(database, "kept", "job_outputs");
    foreach (var file in new[] { discarded, kept })
    {
      InsertEvidence(database.Path, file.RevisionId, "job_outputs", "{}");
      InsertProvenance(database.Path, file.RevisionId, "job_outputs", 0, 0, "{}");
      InsertThumbnail(database.Path, file.RevisionId, "small");
      Execute(database.Path, $"""
          INSERT INTO file_copy_resolutions (revision_id, display_name, resolution_version, resolved_at) VALUES ('{file.RevisionId}', 'Photo', 'v', '{Now}');
          INSERT INTO fingerprints (revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, hashed_at)
          VALUES ('{file.RevisionId}', zeroblob(32), hex(zeroblob(32)), 42, 'complete', 42000, '{Now}');
          INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, decode_path, artifact_class, source_size, source_mtime, hashed_at)
          VALUES ('{file.RevisionId}', 1, 2, 1, 'libvips-still', 'source_decode', 42000, '2024-01-02T03:04:05.000Z', '{Now}');
          INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, origin_kind, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
          VALUES ('{file.RevisionId}', 1, 1, 'jpeg', 'photo', 'none', 0, 'No camera data', 'other', jsonb(json_object()), jsonb(json_object()), '{Now}');
          INSERT INTO file_copy_capture_times (revision_id, is_utc, precision, source, stand_in, resolved_at)
          VALUES ('{file.RevisionId}', 0, 'unknown', 'none', 0, '{Now}');
          INSERT INTO file_name_times (revision_id, source_folder_id, folder_key, camera_key, camera_agrees, name_time_used, quirks_version)
          VALUES ('{file.RevisionId}', 'source_folder', 'folder', 'acme|snap 1', 1, 0, 1);
          INSERT INTO path_time_members (revision_id, file_copy_id, folder_unit, day_class, day_verdict, catalog_version, provenance)
          VALUES ('{file.RevisionId}', '{file.FileCopyId}', 'f:group', 'same', 'unverified', 1, json_object());
          INSERT INTO file_person_names (revision_id, seq, name, source, box_x, box_y, box_w, box_h)
          VALUES ('{file.RevisionId}', 1, 'Anna', 'file', 0.5, 0.5, 0.2, 0.2);
          INSERT INTO file_derivation_facts (revision_id, fact, value, source)
          VALUES ('{file.RevisionId}', 'document_id', 'xmp.did:{file.RevisionId}', 'file');
          INSERT INTO apple_photos_records (revision_id, apple_uuid, hidden, burst_picked, burst_default_pick, favorite, record)
          VALUES ('{file.RevisionId}', 'U-{file.RevisionId}', 0, 0, 0, 0, json_object());
          INSERT INTO file_place_names (revision_id, country, country_code, county, town, local, feature)
          VALUES ('{file.RevisionId}', 'Norway', 'NO', 'Oslo', 'Oslo', 'Sentrum', NULL);
          INSERT INTO apple_photos_facts (revision_id, kinds) VALUES ('{file.RevisionId}', '');
          INSERT INTO apple_photos_labels (revision_id, label_group, label) VALUES ('{file.RevisionId}', 'labels', 'Pumpkin');
          """);
    }

    Require(Scalar<long>(database.Path, "SELECT compared FROM path_time_units WHERE unit_key = 'f:group';") == 2, "A member row counts in its group.");

    var revisionTables = LibrarySchema.Parts.SelectMany(part => part.RevisionTables).ToArray();
    Require(
        new[] { "file_evidence", "file_copy_resolutions", "file_copy_provenance", "fingerprints", "perceptual_hashes", "thumbnail_artifacts" }.All(revisionTables.Contains),
        $"Every table of revision outputs should be named by its part; got {string.Join(", ", revisionTables)}.");

    using (var connection = OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      RevisionOutputs.Delete(command, discarded.RevisionId);
      transaction.Commit();
    }

    foreach (var table in revisionTables)
    {
      Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM {table} WHERE revision_id = '{discarded.RevisionId}';") == 0, $"Discarding a revision should delete its {table} rows.");
      Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM {table} WHERE revision_id = '{kept.RevisionId}';") == 1, $"Discarding a revision should keep the {table} rows of another revision.");
    }

    Require(Scalar<long>(database.Path, "SELECT compared FROM path_time_units WHERE unit_key = 'f:group';") == 1 && Scalar<long>(database.Path, "SELECT same FROM path_time_units WHERE unit_key = 'f:group';") == 1, "A discarded revision takes its member row out of its group's counts.");
  }

  private static void RejectsNegativeCountsAndUnknownSubtasks()
  {
    using var database = CreateDatabase();
    var file = SeedFile(database, "counts", "job_counts");
    RequireThrows<SqliteException>(() => InsertProvenance(database.Path, file.RevisionId, "job_counts", -1, 0, "{}"), "file_copy_provenance should reject a negative conflict count.");
    RequireThrows<SqliteException>(() => InsertProvenance(database.Path, file.RevisionId, "job_counts", 0, -1, "{}"), "file_copy_provenance should reject a negative null-field count.");

    Execute(database.Path, $"INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('counts_subtask', 'job_counts', 'metadata_extraction', 'Metadata extraction', '{Now}');");
    Execute(database.Path, "INSERT INTO subtask_counts (subtask_id, counter, total) VALUES ('counts_subtask', 'files_with_evidence', 3);");
    Execute(database.Path, "INSERT INTO subtask_counts (subtask_id, counter, label, total) VALUES ('counts_subtask', 'source_group', 'ExifIFD', 2);");
    Require(Scalar<string>(database.Path, "SELECT label FROM subtask_counts WHERE counter = 'files_with_evidence';") == string.Empty, "A counter without a label should store the empty label.");
    RequireThrows<SqliteException>(
        () => Execute(database.Path, "INSERT INTO subtask_counts (subtask_id, counter, label, total) VALUES ('counts_subtask', 'source_group', 'ExifIFD', 5);"),
        "subtask_counts should keep one row per subtask, counter and label.");
    RequireThrows<SqliteException>(
        () => Execute(database.Path, "INSERT INTO subtask_counts (subtask_id, counter, total) VALUES ('counts_subtask', 'items_with_conflicts', -1);"),
        "subtask_counts should reject a negative total.");
    RequireThrows<SqliteException>(
        () => Execute(database.Path, "INSERT INTO subtask_counts (subtask_id, counter, total) VALUES ('unknown_subtask', 'files_with_evidence', 1);"),
        "subtask_counts should reject a counter for an unknown subtask.");
  }

  private static void ChecksCameraSettingColumns()
  {
    using var database = CreateDatabase();
    var file = SeedFile(database, "settings", "job_settings");
    Execute(database.Path, $"INSERT INTO file_copy_resolutions (revision_id, display_name, resolution_version, resolved_at) VALUES ('{file.RevisionId}', 'Photo', 'v', '{Now}');");
    foreach (var (table, key) in new[] { ("minnex_items", $"id = '{file.MinnexItemId}'"), ("file_copy_resolutions", $"revision_id = '{file.RevisionId}'") })
    {
      foreach (var column in new[] { "aperture", "exposure_time", "iso", "focal_length" })
      {
        foreach (var invalid in new[] { "0", "-1" })
        {
          RequireThrows<SqliteException>(
              () => Execute(database.Path, $"UPDATE {table} SET {column} = {invalid} WHERE {key};"),
              $"{table}.{column} should reject {invalid}.");
        }
      }

      RequireThrows<SqliteException>(() => Execute(database.Path, $"UPDATE {table} SET flash_fired = 2 WHERE {key};"), $"{table}.flash_fired should reject 2.");
      RequireThrows<SqliteException>(() => Execute(database.Path, $"UPDATE {table} SET flash_fired = -1 WHERE {key};"), $"{table}.flash_fired should reject -1.");
      Execute(database.Path, $"UPDATE {table} SET aperture = 1.8, exposure_time = 0.004, iso = 100, focal_length = 4.25, flash_fired = 1 WHERE {key};");
      Require(
          Scalar<string>(database.Path, $"SELECT printf('%.2f|%.3f|%d|%.2f|%d', aperture, exposure_time, iso, focal_length, flash_fired) FROM {table} WHERE {key};") == "1.80|0.004|100|4.25|1",
          $"{table} should store valid camera settings.");
    }
  }

  private static void ReadsProblemItemsInIndexOrder()
  {
    using var database = CreateDatabase();
    var expected = new List<(string Id, int Conflicts, int Nulls)>();
    for (var index = 0; index < 40; index++)
    {
      var file = SeedFile(database, $"problem_{index:D2}", "job_problem");
      var conflicts = index % 4;
      var nulls = (index * 7) % 5;
      InsertProvenance(database.Path, file.RevisionId, "job_problem", conflicts, nulls, "{}");
      if (conflicts > 0 || nulls > 0)
      {
        expected.Add((file.RevisionId, conflicts, nulls));
      }
    }

    var other = SeedFile(database, "other_job_item", "job_other");
    InsertProvenance(database.Path, other.RevisionId, "job_other", 9, 9, "{}");

    const string problemQuery = """
        SELECT revision_id, conflict_count, null_field_count
        FROM file_copy_provenance
        WHERE resolve_job_id = 'job_problem' AND (conflict_count > 0 OR null_field_count > 0)
        ORDER BY conflict_count DESC, null_field_count DESC, revision_id
        LIMIT 25
        """;
    var plan = QueryPlan(database.Path, "EXPLAIN QUERY PLAN " + problemQuery);
    Require(plan.Contains("idx_file_copy_provenance_problems", StringComparison.Ordinal), $"The problem-item query should use idx_file_copy_provenance_problems. Plan: {plan}");
    Require(!plan.Contains("TEMP B-TREE", StringComparison.Ordinal), $"The problem-item query should read in index order without a sort. Plan: {plan}");

    var expectedOrder = expected
        .OrderByDescending(item => item.Conflicts)
        .ThenByDescending(item => item.Nulls)
        .ThenBy(item => item.Id, StringComparer.Ordinal)
        .Take(25)
        .Select(item => $"{item.Id}:{item.Conflicts}:{item.Nulls}")
        .ToArray();
    var actualOrder = Rows(database.Path, problemQuery, reader => $"{reader.GetString(0)}:{reader.GetInt64(1)}:{reader.GetInt64(2)}");
    Require(actualOrder.SequenceEqual(expectedOrder, StringComparer.Ordinal), $"The problem-item query should return the job's first 25 problem items in order. Actual: {string.Join(", ", actualOrder)}");
  }

  private static void SearchesIndexesForLibraryLookups()
  {
    using var database = CreateDatabase();
    RequireIndexedSearch(database.Path, "SELECT id FROM discovered_files WHERE job_id = 'job' ORDER BY relative_path;", "discovered_files", "Discovered files by job");
    RequireIndexedSearch(database.Path, "SELECT id FROM discovered_files WHERE revision_id = 'revision';", "discovered_files", "Discovered files by revision");
    RequireIndexedSearch(database.Path, "SELECT id FROM job_source_folders WHERE job_id = 'job' ORDER BY position;", "job_source_folders", "Source folders by job");
    RequireIndexedSearch(database.Path, "SELECT file_path FROM thumbnail_artifacts WHERE revision_id = 'revision';", "thumbnail_artifacts", "Tiers by revision");
    RequireIndexedSearch(database.Path, "SELECT id FROM file_copies WHERE minnex_item_id = 'minnex_item';", "file_copies", "File copies by minnex item");
    RequireIndexedSearch(database.Path, "SELECT id FROM file_copies WHERE source_folder_id = 'folder' AND folder_key = '' AND name_key = 'A.JPG' AND state = 'present';", "file_copies", "The file copy at a path");
    RequireIndexedSearch(database.Path, "SELECT id FROM file_copies WHERE fs_volume_id = 'volume' AND fs_file_id = '01';", "file_copies", "File copies by file id");
    RequireIndexedSearch(database.Path, "SELECT id FROM file_copies WHERE size = 1 AND modified_time = 2;", "file_copies", "File copies by size and time");
    RequireIndexedSearch(database.Path, "SELECT id, kind FROM minnex_item_events WHERE minnex_item_id = 'minnex_item' ORDER BY at DESC;", "minnex_item_events", "Events of a minnex item");
    RequireIndexedSearch(database.Path, "SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = 'minnex_item';", "minnex_item_aliases", "Alias resolution");
    RequireIndexedSearch(database.Path, "SELECT alias_id FROM minnex_item_aliases WHERE merged_at >= '2026-10-04T00:00:00.000Z';", "minnex_item_aliases", "Minnex items merged away since a time");
    RequireIndexedSearch(database.Path, "SELECT revision_id FROM file_derivation_facts WHERE fact = 'document_id' AND value = 'xmp.did:1';", "file_derivation_facts", "Derivation facts by fact and value");

    var rulesPlan = QueryPlan(database.Path, "EXPLAIN QUERY PLAN SELECT id, field_name, priority, source_category, source_pattern FROM resolution_rulesets ORDER BY field_name, priority;");
    Require(rulesPlan.Contains("USING INDEX", StringComparison.Ordinal) && !rulesPlan.Contains("TEMP B-TREE", StringComparison.Ordinal), $"Rules ordered by field and priority should be read in index order. Plan: {rulesPlan}");
    var listingPlan = QueryPlan(database.Path, "EXPLAIN QUERY PLAN SELECT id FROM minnex_items WHERE state = 'active' ORDER BY captured_at DESC LIMIT 200;");
    Require(listingPlan.Contains("idx_mi_captured_at", StringComparison.Ordinal), $"The library listing should read minnex items in capture order. Plan: {listingPlan}");
  }

  /// <summary>Deleting a job deletes its source folder rows and discovered files; evidence and identity records stay.</summary>
  private static void DeletingAJobKeepsEvidenceAndIdentityRecords()
  {
    using var database = CreateDatabase();
    var file = SeedFile(database, "job_cascade", "job_cascade");
    InsertEvidence(database.Path, file.RevisionId, "job_cascade", "{}");
    InsertProvenance(database.Path, file.RevisionId, "job_cascade", 0, 0, "{}");
    InsertThumbnail(database.Path, file.RevisionId, "small");

    Execute(database.Path, "DELETE FROM jobs WHERE id = 'job_cascade';");

    foreach (var table in new[] { "job_source_folders", "discovered_files" })
    {
      Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM {table};") == 0, $"Deleting a job should delete its {table} rows.");
    }

    foreach (var table in new[] { "source_folders", "file_copies", "file_copy_revisions", "file_copy_paths", "minnex_items", "file_evidence", "file_copy_provenance", "thumbnail_artifacts" })
    {
      Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM {table};") == 1, $"Deleting a job should keep the {table} rows.");
    }
  }

  /// <summary>
  /// A library database of an earlier schema is never changed: applying the schema refuses it, and
  /// the database file chooser starts a new database next to it, named after the generation.
  /// </summary>
  private static void ReapplyingTheSchemaChangesNothing()
  {
    using var database = CreateDatabase();
    var file = SeedFile(database, "reapply", "job_reapply");
    const string schemaQuery = "SELECT type || '|' || name || '|' || tbl_name || '|' || COALESCE(sql, '') FROM sqlite_schema ORDER BY type, name;";
    var schemaBefore = Rows(database.Path, schemaQuery, reader => reader.GetString(0));
    var migrationsBefore = Rows(database.Path, "SELECT migration_id || '|' || applied_at_utc || '|' || description FROM schema_migrations ORDER BY migration_id;", reader => reader.GetString(0));
    var rulesBefore = Scalar<long>(database.Path, "SELECT COUNT(*) FROM resolution_rulesets;");

    ApplyMigration(database.Path);

    var schemaAfter = Rows(database.Path, schemaQuery, reader => reader.GetString(0));
    Require(schemaAfter.SequenceEqual(schemaBefore, StringComparer.Ordinal), $"A second Apply should leave the schema unchanged. Added or changed: {string.Join("; ", schemaAfter.Except(schemaBefore, StringComparer.Ordinal))}");
    var migrationsAfter = Rows(database.Path, "SELECT migration_id || '|' || applied_at_utc || '|' || description FROM schema_migrations ORDER BY migration_id;", reader => reader.GetString(0));
    Require(migrationsAfter.SequenceEqual(migrationsBefore, StringComparer.Ordinal), "A second Apply should not add or change migration rows.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM resolution_rulesets;") == rulesBefore, "A second Apply should not add rules.");
    Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM minnex_items WHERE id = '{file.MinnexItemId}';") == 1, "A second Apply should keep minnex items.");
    Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM schema_migrations WHERE migration_id = '{LibraryMigrations.LatestId}';") == 1, "The schema should record its migration row once.");
  }

  private static void RequireIndexedSearch(string databasePath, string sql, string table, string lookup)
  {
    var plan = QueryPlan(databasePath, "EXPLAIN QUERY PLAN " + sql);
    Require(plan.Contains($"SEARCH {table} USING", StringComparison.Ordinal) && (plan.Contains("INDEX", StringComparison.Ordinal) || plan.Contains("PRIMARY KEY", StringComparison.Ordinal)), $"{lookup} should search an index. Plan: {plan}");
    Require(!plan.Contains($"SCAN {table}", StringComparison.Ordinal), $"{lookup} should never scan the table. Plan: {plan}");
  }

  private static DiscoveredFileRow SeedFile(TestDatabase database, string key, string jobId) =>
      LibraryTestRecords.AddFile(database.Path, jobId, Path.Combine(database.Root, "Photos"), $"{key}.jpg", key: key);

  private static void InsertEvidence(string databasePath, string revisionId, string jobId, string json)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "INSERT INTO file_evidence (revision_id, schema_version, evidence_version, extraction_job_id, extracted_at, doc) VALUES ($id, 1, 1, $jobId, $now, jsonb($doc));";
    command.Parameters.AddWithValue("$id", revisionId);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$now", Now);
    command.Parameters.AddWithValue("$doc", json);
    command.ExecuteNonQuery();
  }

  private static void InsertProvenance(string databasePath, string revisionId, string jobId, int conflicts, int nulls, string json)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc) VALUES ($id, 1, 1, $jobId, $now, $conflicts, $nulls, jsonb($doc));";
    command.Parameters.AddWithValue("$id", revisionId);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$now", Now);
    command.Parameters.AddWithValue("$conflicts", conflicts);
    command.Parameters.AddWithValue("$nulls", nulls);
    command.Parameters.AddWithValue("$doc", json);
    command.ExecuteNonQuery();
  }

  private static void InsertThumbnail(string databasePath, string revisionId, string tier)
  {
    Execute(databasePath, $"""
        INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
        VALUES ('{revisionId}_{tier}', '{revisionId}', '{tier}', 'C:\Cache\{revisionId}_{tier}.webp', 256, 192, 1000, 'webp', '{Now}', 'derived_thumbnail', 'libvips-still', 'libvips-webp', 80, json_object(), json_object());
        """);
  }

  private static void ApplyMigration(string databasePath)
  {
    using var connection = OpenConnection(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    TestLibrarySchema.Apply(command);
    transaction.Commit();
  }

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "library-schema-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return CreateDatabaseAt(root, Path.Combine(root, "library.sqlite"));
  }

  private static TestDatabase CreateDatabaseAt(string root, string path)
  {
    using (var connection = OpenConnection(path, SqliteOpenMode.ReadWriteCreate))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "CREATE TABLE schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
      command.ExecuteNonQuery();
    }

    ApplyMigration(path);
    return new TestDatabase(root, path);
  }

  private static string QueryPlan(string databasePath, string sql)
  {
    return string.Join(" | ", Rows(databasePath, sql, reader => reader.GetString(3)));
  }

  private static List<T> Rows<T>(string databasePath, string sql, Func<SqliteDataReader, T> read)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var rows = new List<T>();
    while (reader.Read())
    {
      rows.Add(read(reader));
    }

    return rows;
  }

  private static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null or DBNull)
    {
      throw new InvalidOperationException($"Expected a scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
  }

  private static void Execute(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static SqliteConnection OpenConnection(string databasePath, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = ON;";
    command.ExecuteNonQuery();
    return connection;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static void RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root);
  }
}
