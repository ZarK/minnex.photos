using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class ResolutionSchemaTests
{
  public static void Run()
  {
    KeepsByteIdenticalFilesAsSeparateFileCopies();
    GivesEveryFileCopyOneMinnexItem();
    SeedsStructuredPriorityRules();
    DefaultRulesAreUniqueAndEveryRuleCanMatch();
    ReplacesDefaultRulesAndKeepsUserRules();
    UsesIndexesForHighVolumeLibraryQueries();
  }

  /// <summary>
  /// Two files with the same bytes at two paths are two file copies, each in its own minnex item
  /// with its own resolution and provenance; a revision has one provenance document.
  /// </summary>
  private static void KeepsByteIdenticalFilesAsSeparateFileCopies()
  {
    using var database = CreateDatabase();
    var one = SeedLibraryItem(database, "one", "job_one");
    var two = SeedLibraryItem(database, "two", "job_two");

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copies;") == 2, "Each file should be its own file copy.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items;") == 2, "Duplicate-looking files should remain separate minnex items.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_provenance;") == 2, "Each resolved revision should keep its provenance document.");
    Require(Scalar<string>(database.Path, $"SELECT relative_path FROM file_copies WHERE id = '{one.FileCopyId}';") == "one.jpg", "A file copy should keep its path within its source folder.");
    Require(Scalar<long>(database.Path, $"SELECT size FROM file_copy_revisions WHERE id = '{one.RevisionId}';") == 42_000, "A revision should keep the file size it was observed with.");
    Require(Scalar<string>(database.Path, $"SELECT json_extract(doc, '$.fields.captured_at.value') FROM file_copy_provenance WHERE revision_id = '{one.RevisionId}';") == "2024-01-02T03:04:05.000Z", "Provenance should retain the selected value.");
    RequireThrows<SqliteException>(
        () => Execute(database.Path, $"INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc) VALUES ('{two.RevisionId}', 1, 1, 'job_two', '2026-01-01T00:00:00.000Z', 0, 0, jsonb('{{}}'));"),
        "Each revision should have one provenance document.");
  }

  /// <summary>Every file copy belongs to exactly one minnex item that exists, and a path holds one present file copy.</summary>
  private static void GivesEveryFileCopyOneMinnexItem()
  {
    using var database = CreateDatabase();
    var file = SeedLibraryItem(database, "member", "job_member");
    var sourceFolderId = Scalar<string>(database.Path, $"SELECT source_folder_id FROM file_copies WHERE id = '{file.FileCopyId}';");
    RequireThrows<SqliteException>(
        () => Execute(database.Path, $"INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, first_seen_at, state_changed_at) VALUES ('file_copy_orphan', '{sourceFolderId}', 'orphan.jpg', '', 'ORPHAN.JPG', 'jpg', 'minnex_item_unknown', 'present', 1, 1, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');"),
        "A file copy should belong to a minnex item that exists.");
    var nameKey = Scalar<string>(database.Path, $"SELECT name_key FROM file_copies WHERE id = '{file.FileCopyId}';");
    RequireThrows<SqliteException>(
        () => Execute(database.Path, $"INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, first_seen_at, state_changed_at) VALUES ('file_copy_second', '{sourceFolderId}', 'member.jpg', '', '{nameKey}', 'jpg', '{file.MinnexItemId}', 'present', 1, 1, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');"),
        "A path should hold one present file copy.");
    Execute(database.Path, $"INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, first_seen_at, state_changed_at) VALUES ('file_copy_earlier', '{sourceFolderId}', 'member.jpg', '', '{nameKey}', 'jpg', '{file.MinnexItemId}', 'missing', 1, 1, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM file_copies WHERE name_key = '{nameKey}';") == 2, "A missing file copy may keep the path of a present one.");
  }

  private static void SeedsStructuredPriorityRules()
  {
    using var database = CreateDatabase();
    foreach (var indexName in new[]
    {
                "idx_mi_captured_at", "idx_mi_location", "idx_mi_camera", "idx_mi_display_name", "idx_thumbs_tier", "idx_file_copy_provenance_problems",
        })
    {
      Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = '{indexName}';") == 1, $"Schema should create {indexName}.");
    }

    Require(
            StoredRules(database.Path).SequenceEqual(DefaultResolutionRules.All.Select(rule => (rule.Id, rule.FieldName, rule.Priority, rule.SourceCategory, rule.SourcePattern, true))),
            "The stored rules should be exactly the default rule table.");
    Require(Scalar<string>(database.Path, "SELECT source_category || ':' || source_pattern FROM resolution_rulesets WHERE id = 'captured_at_2';") == "exif:ExifIFD:DateTimeOriginal", "Rules should store source categories and exact source patterns separately.");
    foreach (var fieldName in MetadataResolutionEngine.LibraryFields.Where(field => field is not ("dimensions" or "display_name")))
    {
      Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM resolution_rulesets WHERE field_name = '{fieldName}' AND is_default = 1;") > 0, $"Resolution rules should seed a default rule for {fieldName}.");
    }
  }

  /// <summary>
  /// Every default rule names a field, category and source that the mapping can produce, and every
  /// source the mapping produces for a library field has a rule, so a confidence fallback can only
  /// come from a user rule. The check is structural and does not depend on any media.
  /// </summary>
  private static void DefaultRulesAreUniqueAndEveryRuleCanMatch()
  {
    var rules = DefaultResolutionRules.All;
    Require(rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() == rules.Count, "Default rule ids should be unique.");
    Require(rules.Select(rule => (rule.FieldName, rule.Priority)).Distinct().Count() == rules.Count, "Default rule fields and priorities should be unique.");
    Require(rules.GroupBy(rule => rule.FieldName).All(field => field.Select(rule => rule.Priority).Order().SequenceEqual(Enumerable.Range(0, field.Count()))), "Each field's priorities should count from 0 without gaps.");

    var libraryFields = MetadataResolutionEngine.LibraryFields.ToHashSet(StringComparer.Ordinal);
    Require(
            new[] { "aperture", "exposure_time", "iso", "focal_length", "flash_fired" }.All(libraryFields.Contains),
            "The camera settings should be library fields that resolve decides.");
    var catalog = MetadataEvidenceMapper.SourceCatalog
            .Select(entry => (Field: MetadataResolutionEngine.LibraryFieldOf(entry.Field) ?? entry.Field, entry.Category, entry.Source))
            .ToArray();
    foreach (var rule in rules)
    {
      Require(libraryFields.Contains(rule.FieldName), $"Rule {rule.Id} should name a library field.");
      Require(
              catalog.Any(entry => entry.Field == rule.FieldName && entry.Category == rule.SourceCategory && (rule.SourcePattern == "*" || entry.Source == rule.SourcePattern)),
              $"Rule {rule.Id} ({rule.SourceCategory} {rule.SourcePattern}) should match a source the mapping can produce.");
    }

    foreach (var entry in catalog.Where(entry => libraryFields.Contains(entry.Field)))
    {
      Require(
              rules.Any(rule => rule.FieldName == entry.Field && rule.SourceCategory == entry.Category && (rule.SourcePattern == "*" || rule.SourcePattern == entry.Source)),
              $"The mapped source {entry.Category} {entry.Source} of {entry.Field} should have a default rule.");
    }
  }

  /// <summary>Applying the migration again replaces the default rules and never touches a user rule.</summary>
  private static void ReplacesDefaultRulesAndKeepsUserRules()
  {
    using var database = CreateDatabase();
    Execute(database.Path, """
            INSERT INTO resolution_rulesets (id, field_name, priority, source_category, source_pattern, is_default)
            VALUES ('user_captured_at', 'captured_at', 100, 'folder', '*', 0);
            UPDATE resolution_rulesets SET source_pattern = 'Stale:Tag' WHERE id = 'title_0';
            INSERT INTO resolution_rulesets (id, field_name, priority, source_category, source_pattern, is_default)
            VALUES ('stale_default', 'title', 99, 'xmp', 'XMP:Title', 1);
            """);

    using (var connection = OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      TestLibrarySchema.Apply(command);
      transaction.Commit();
    }

    var stored = StoredRules(database.Path);
    Require(
            stored.Where(rule => rule.IsDefault).SequenceEqual(DefaultResolutionRules.All.Select(rule => (rule.Id, rule.FieldName, rule.Priority, rule.SourceCategory, rule.SourcePattern, true))),
            "A second apply should restore the default rule table and remove default rules it no longer has.");
    Require(stored.Contains(("user_captured_at", "captured_at", 100, "folder", "*", false)), "A user rule should survive a second apply unchanged.");
  }

  private static void UsesIndexesForHighVolumeLibraryQueries()
  {
    using var database = CreateDatabase();
    SeedHighVolumeLibraryItems(database.Path, 10_000);

    RequirePlanUses(database.Path, "EXPLAIN QUERY PLAN SELECT id FROM minnex_items WHERE captured_at IS NOT NULL ORDER BY captured_at DESC LIMIT 50;", "idx_mi_captured_at", "Temporal library queries should use the captured-at index.");
    RequirePlanUses(database.Path, "EXPLAIN QUERY PLAN SELECT id FROM minnex_items WHERE latitude = 59.91 AND longitude = 10.75;", "idx_mi_location", "Location library queries should use the location index.");
    RequirePlanUses(database.Path, "EXPLAIN QUERY PLAN SELECT id FROM minnex_items WHERE camera_make = 'CameraCo' AND camera_model = 'Model 1';", "idx_mi_camera", "Camera library queries should use the camera index.");
    RequirePlanUses(database.Path, "EXPLAIN QUERY PLAN SELECT id FROM minnex_items WHERE display_name = 'Photo 05000';", "idx_mi_display_name", "Display-name library queries should use the display-name index.");
  }

  private const string SeedEvidenceJson = """{"mapping":1,"tools":{},"media":{"exiftool":{"ExifIFD:DateTimeOriginal":"2024:01:02 03:04:05"}},"sidecars":[],"filesystem":{},"notes":[]}""";
  private const string SeedProvenanceJson = """{"fields":{"captured_at":{"value":"2024-01-02T03:04:05.000Z","by":"rule:captured_at:exif:ExifIFD:DateTimeOriginal","source":"ExifIFD:DateTimeOriginal","category":"exif","candidates":1}}}""";

  private static DiscoveredFileRow SeedLibraryItem(TestDatabase database, string key, string jobId)
  {
    var file = LibraryTestRecords.AddFile(database.Path, jobId, Path.Combine(database.Root, "Photos"), $"{key}.jpg", key: key);
    Execute(database.Path, $"""
                        INSERT INTO file_evidence (revision_id, schema_version, evidence_version, extraction_job_id, extracted_at, doc)
                        VALUES ('{file.RevisionId}', 1, 1, '{jobId}', '2026-01-01T00:00:00.000Z', jsonb('{SeedEvidenceJson}'));
                        INSERT INTO file_copy_resolutions (revision_id, captured_at, camera_make, camera_model, width, height, aspect_ratio, display_name, resolution_version, resolved_at)
                        VALUES ('{file.RevisionId}', '2024-01-02T03:04:05.000Z', 'CameraCo', 'Model 1', 4000, 3000, 1.333333, 'Photo {key}', 'v1', '2026-01-01T00:00:00.000Z');
                        INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc)
                        VALUES ('{file.RevisionId}', 1, 1, '{jobId}', '2026-01-01T00:00:00.000Z', 0, 0, jsonb('{SeedProvenanceJson}'));
                        """);
    return file;
  }

  private static void SeedHighVolumeLibraryItems(string databasePath, int count)
  {
    using var connection = OpenConnection(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "INSERT INTO minnex_items (id, canonical_file_copy_id, captured_at, latitude, longitude, camera_make, camera_model, display_name, created_at, updated_at) VALUES ($id, $fileCopyId, $capturedAt, 59.91, 10.75, 'CameraCo', 'Model 1', $displayName, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');";
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var fileCopyId = command.Parameters.Add("$fileCopyId", SqliteType.Text);
    var capturedAt = command.Parameters.Add("$capturedAt", SqliteType.Text);
    var displayName = command.Parameters.Add("$displayName", SqliteType.Text);
    for (var index = 0; index < count; index++)
    {
      var suffix = index.ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
      id.Value = $"minnex_item_{suffix}";
      fileCopyId.Value = $"file_copy_{suffix}";
      capturedAt.Value = $"2024-01-{(index % 28) + 1:D2}T03:04:05.000Z";
      displayName.Value = $"Photo {suffix}";
      command.ExecuteNonQuery();
    }

    transaction.Commit();
  }

  private static void RequirePlanUses(string databasePath, string sql, string indexName, string message)
  {
    var plan = QueryPlan(databasePath, sql);
    Require(plan.Contains(indexName, StringComparison.Ordinal), $"{message} Plan: {plan}");
  }

  private static string QueryPlan(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var details = new List<string>();
    while (reader.Read())
    {
      details.Add(reader.GetString(3));
    }

    return string.Join(" | ", details);
  }

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "resolution-schema-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var path = Path.Combine(root, "library.sqlite");
    using var connection = OpenConnection(path, SqliteOpenMode.ReadWriteCreate);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "CREATE TABLE schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();
    return new TestDatabase(root, path);
  }

  private static IReadOnlyList<(string Id, string FieldName, int Priority, string SourceCategory, string SourcePattern, bool IsDefault)> StoredRules(string databasePath)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, field_name, priority, source_category, source_pattern, is_default FROM resolution_rulesets ORDER BY is_default DESC, rowid;";
    using var reader = command.ExecuteReader();
    var rules = new List<(string, string, int, string, string, bool)>();
    while (reader.Read())
    {
      rules.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5) == 1));
    }

    return rules;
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

    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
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
