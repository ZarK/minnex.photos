using System.Globalization;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using static ThumbnailTestSupport;

internal static class ThumbnailRepositoryTests
{
  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception =>
          ThumbnailTestSupport.RequireThrows<TException>(action, message);

  public static void Run()
  {
    PersistsCompleteArtifactSetAndTheShownAspectRatio();
    RejectsDuplicateRevisionAndTier();
    ReplacesArtifactSetOnRerun();
    KeepsTheAspectRatioUntilEnabledTiersAreComplete();
    RemovesTheTiersOfADiscardedRevisionOnly();
    RejectsThumbnailBytesInsideSqlite();
    UsesIndexesForTierLookups();
  }

  private static void PersistsCompleteArtifactSetAndTheShownAspectRatio()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "one.jpg");
    SeedLibraryItem(database.Path, "media_one", sourcePath, 4000, 3000);
    var repository = new ThumbnailRepository(database.Path, () => TestNow);
    var artifacts = CompleteSet("media_one", database.CacheRoot, 4000, 3000);

    var rows = repository.ReplaceArtifactSet(database, "media_one", artifacts, ThumbnailTiers.DefaultEnabled, 4d / 3d);

    Require(rows.Count == 3, "A complete set should persist one artifact per enabled tier.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_one';") == 3, "thumbnail_artifacts should store one row per generated tier.");
    Require(rows.All(row => row.FilePath.Replace('\\', '/').EndsWith(ThumbnailPaths.Template("media_one", ThumbnailTiers.JpegFormat).Replace("{size}", row.SizeTier)[("thumbnails".Length)..], StringComparison.Ordinal)), "Tier files should follow the revision's path template.");
    Require(Math.Abs(Scalar<double>(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_one';") - (4d / 3d)) < 0.000001, "The minnex item should take the corrected aspect ratio of the revision it shows after a complete set.");
    Require(Scalar<string>(database.Path, "SELECT MIN(generated_at) FROM thumbnail_artifacts WHERE revision_id = 'media_one';") == "2026-04-19T14:32:00.000Z", "The tiers should record the generation timestamp.");
    Require(Scalar<string>(database.Path, "SELECT artifact_class FROM thumbnail_artifacts WHERE size_tier = 'small';") == ThumbnailTiers.DerivedThumbnailClass, "Artifact rows should persist the derived thumbnail class.");
    Require(Scalar<string>(database.Path, "SELECT decode_path FROM thumbnail_artifacts WHERE size_tier = 'medium';") == ThumbnailDecodePaths.LibvipsStill, "Artifact rows should persist decode path.");
    Require(Scalar<string>(database.Path, "SELECT encode_path FROM thumbnail_artifacts WHERE size_tier = 'large';") == ThumbnailTiers.JpegEncodePath, "Artifact rows should persist encode path.");
    Require(Scalar<int>(database.Path, "SELECT quality FROM thumbnail_artifacts WHERE size_tier = 'small';") == 82, "Artifact rows should persist output quality.");
    Require(Scalar<string>(database.Path, "SELECT settings FROM thumbnail_artifacts WHERE size_tier = 'small';").Contains("\"max_dimension\":256", StringComparison.Ordinal), "Artifact rows should persist output settings.");
    Require(Scalar<string>(database.Path, "SELECT source_lineage FROM thumbnail_artifacts WHERE size_tier = 'small';").Contains("\"item_id\":\"media_one\"", StringComparison.Ordinal), "Artifact rows should persist source lineage.");
    Require(repository.ListByRevisionId("media_one").Count == 3, "Artifact lookup by revision should return the generated set.");
    Require(repository.ListBySizeTier(ThumbnailTiers.Large).Count == 1, "Tier-specific lookup should return the matching artifact.");
  }

  private static void RejectsDuplicateRevisionAndTier()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "dup.jpg");
    SeedLibraryItem(database.Path, "media_dup", sourcePath, 800, 600);
    var path = ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_dup", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, "small");
    const string insert = """
                        INSERT INTO thumbnail_artifacts (
                                id, revision_id, size_tier, file_path, width, height, file_size_bytes, format,
                                generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
                        VALUES (
                                $id, 'media_dup', 'small', $path, 256, 192, 5, 'jpeg',
                                '2026-04-19T14:32:00.000Z', 'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 82,
                                '{"max_dimension":256,"quality":82,"format":"jpeg"}', '{"item_id":"media_dup","relative_path":"dup.jpg","byte_size":5,"sha256":null}');
                        """;
    Execute(database.Path, insert, ("$path", path), ("$id", "media_dup_small"));

    RequireThrows<SqliteException>(
            () => Execute(database.Path, insert, ("$path", path), ("$id", "media_dup_small_again")),
            "The unique revision and tier constraint should reject duplicate artifact rows.");
    RequireThrows<SqliteException>(
            () => Execute(database.Path, insert.Replace("'media_dup', 'small'", "'file_copy_revision_unknown', 'small'"), ("$path", path), ("$id", "unknown_small")),
            "Tiers should belong to a revision that exists.");
  }

  private static void ReplacesArtifactSetOnRerun()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "rerun.jpg");
    SeedLibraryItem(database.Path, "media_rerun", sourcePath, 1024, 768);
    var firstNow = TestNow;
    var secondNow = TestNow.AddMinutes(5);
    var clock = firstNow;
    var repository = new ThumbnailRepository(database.Path, () => clock);
    repository.ReplaceArtifactSet(database, "media_rerun", CompleteSet("media_rerun", database.CacheRoot, 1024, 768), ThumbnailTiers.DefaultEnabled, 1024d / 768d);
    var firstGeneratedAt = Scalar<string>(database.Path, "SELECT MIN(generated_at) FROM thumbnail_artifacts WHERE revision_id = 'media_rerun';");
    clock = secondNow;
    repository.ReplaceArtifactSet(database, "media_rerun", CompleteSet("media_rerun", database.CacheRoot, 1024, 768), ThumbnailTiers.DefaultEnabled, 1024d / 768d);

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_rerun';") == 3, "A rerun should replace the same logical artifact set instead of appending rows.");
    Require(Scalar<string>(database.Path, "SELECT MIN(generated_at) FROM thumbnail_artifacts WHERE revision_id = 'media_rerun';") != firstGeneratedAt, "A rerun should advance the generation timestamp.");
    Require(repository.ListByRevisionId("media_rerun").Select(row => row.SizeTier).Order(StringComparer.Ordinal).SequenceEqual(new[] { "large", "medium", "small" }), "A rerun should keep one row per enabled tier.");
  }

  private static void KeepsTheAspectRatioUntilEnabledTiersAreComplete()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "partial.jpg");
    SeedLibraryItem(database.Path, "media_partial", sourcePath, 640, 480);
    Execute(database.Path, "UPDATE minnex_items SET aspect_ratio = 1.25 WHERE id = 'media_partial';");
    var repository = new ThumbnailRepository(database.Path, () => TestNow);
    var smallPath = ThumbnailPaths.AbsoluteFile(database.CacheRoot, "media_partial", ThumbnailTiers.Small, ThumbnailTiers.JpegFormat);
    Directory.CreateDirectory(Path.GetDirectoryName(smallPath)!);
    File.WriteAllText(smallPath, "partial");
    var partial = new[] { Artifact("media_partial", ThumbnailTiers.Small, smallPath, 256, 192, 7) };

    repository.ReplaceArtifactSet(database, "media_partial", partial, ThumbnailTiers.DefaultEnabled, 640d / 480d);

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_partial';") == 1, "Partial generation may persist the tiers that were written.");
    Require(Scalar<double>(database.Path, "SELECT aspect_ratio FROM minnex_items WHERE id = 'media_partial';") == 1.25, "The minnex item's aspect ratio must stay until the enabled tier set is complete.");
    using var connection = OpenConnection(database.Path);
    Require(!ThumbnailRepository.HasCurrentTiers(connection, "media_partial", ThumbnailStageSettings.CreateDefault()), "An incomplete set must not count as current tiers, so the revision is rendered again.");
  }

  /// <summary>A revision discarded after its render takes its tier rows and files with it; other revisions keep theirs.</summary>
  private static void RemovesTheTiersOfADiscardedRevisionOnly()
  {
    using var database = CreateDatabase();
    SeedLibraryItem(database.Path, "media_delete", Path.Combine(database.Root, "photos", "delete.jpg"), 500, 500);
    SeedLibraryItem(database.Path, "media_kept", Path.Combine(database.Root, "photos", "kept.jpg"), 500, 500);
    var repository = new ThumbnailRepository(database.Path, () => TestNow, cacheRoot: database.CacheRoot);
    var artifacts = CompleteSet("media_delete", database.CacheRoot, 500, 500);
    repository.ReplaceArtifactSet(database, "media_delete", artifacts, ThumbnailTiers.DefaultEnabled, 1d);
    repository.ReplaceArtifactSet(database, "media_kept", CompleteSet("media_kept", database.CacheRoot, 500, 500), ThumbnailTiers.DefaultEnabled, 1d);
    Require(artifacts.All(artifact => File.Exists(artifact.FilePath)), "Generated cache files should exist before cleanup.");

    IReadOnlyList<string> files;
    using (var connection = OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      files = RevisionOutputs.DeleteThumbnails(command, "media_delete");
      transaction.Commit();
    }

    repository.DeleteOrphanedFiles(files);
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_delete';") == 0, "The discarded revision's tier rows should be gone.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = 'media_kept';") == 3, "Other revisions should keep their tiers.");
    Require(files.Count == 3 && files.All(path => !File.Exists(path)), "Every tier file of the discarded revision should be named and deleted.");
  }

  private static void RejectsThumbnailBytesInsideSqlite()
  {
    using var database = CreateDatabase();
    var sourcePath = Path.Combine(database.Root, "photos", "bytes.jpg");
    SeedLibraryItem(database.Path, "media_bytes", sourcePath, 320, 240);
    var repository = new ThumbnailRepository(database.Path, () => TestNow);
    repository.ReplaceArtifactSet(database, "media_bytes", CompleteSet("media_bytes", database.CacheRoot, 320, 240), ThumbnailTiers.DefaultEnabled, 320d / 240d);

    using var connection = OpenConnection(database.Path);
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA table_info(thumbnail_artifacts);";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var type = reader.GetString(2);
        Require(!type.Contains("BLOB", StringComparison.OrdinalIgnoreCase) && !type.Contains("BINARY", StringComparison.OrdinalIgnoreCase), $"thumbnail_artifacts must not store image bytes. Column {reader.GetString(1)} has type {type}.");
      }
    }

    command.CommandText = "SELECT typeof(file_path), typeof(settings), typeof(source_lineage) FROM thumbnail_artifacts LIMIT 1;";
    using (var reader = command.ExecuteReader())
    {
      Require(reader.Read(), "Artifact rows should exist for the byte-storage check.");
      Require(reader.GetString(0) == "text" && reader.GetString(1) == "text" && reader.GetString(2) == "text", "Artifact path, settings, and lineage must be text metadata.");
    }

    command.CommandText = "SELECT file_path, settings, source_lineage FROM thumbnail_artifacts;";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        for (var index = 0; index < 3; index++)
        {
          var text = reader.GetString(index);
          Require(!text.Contains('\0') && !text.Contains((char)0xFFD8), "SQLite thumbnail metadata must not contain image payload bytes.");
        }
      }
    }
  }

  private static void UsesIndexesForTierLookups()
  {
    using var database = CreateDatabase();
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'idx_thumbs_tier';") == 1, "Schema should create idx_thumbs_tier.");
    var sourcePath = Path.Combine(database.Root, "photos", "indexed.jpg");
    SeedLibraryItem(database.Path, "media_indexed", sourcePath, 640, 480);
    var repository = new ThumbnailRepository(database.Path, () => TestNow);
    repository.ReplaceArtifactSet(database, "media_indexed", CompleteSet("media_indexed", database.CacheRoot, 640, 480), ThumbnailTiers.DefaultEnabled, 640d / 480d);

    var byRevisionPlan = QueryPlan(database.Path, "EXPLAIN QUERY PLAN SELECT file_path FROM thumbnail_artifacts WHERE revision_id = 'media_indexed';");
    var byTierPlan = QueryPlan(database.Path, "EXPLAIN QUERY PLAN SELECT revision_id FROM thumbnail_artifacts WHERE size_tier = 'large';");
    var shownPlan = QueryPlan(database.Path, "EXPLAIN QUERY PLAN SELECT tier.file_path FROM minnex_items AS m JOIN thumbnail_artifacts AS tier ON tier.revision_id = m.shown_revision_id WHERE m.id = 'media_indexed';");
    Require(byRevisionPlan.Contains("SEARCH thumbnail_artifacts USING", StringComparison.Ordinal) && byRevisionPlan.Contains("(revision_id=?)", StringComparison.Ordinal), $"Artifact lookup by revision should search an index on the revision. Plan: {byRevisionPlan}");
    Require(byTierPlan.Contains("idx_thumbs_tier", StringComparison.Ordinal), $"Tier-specific lookup should use idx_thumbs_tier. Plan: {byTierPlan}");
    Require(!shownPlan.Contains("SCAN", StringComparison.Ordinal), $"The tiers of the revision a minnex item shows should be searched, never scanned. Plan: {shownPlan}");
  }
}
