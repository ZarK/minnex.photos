using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class ImportDiscoveryRepositoryTests
{
  public static void Run()
  {
    ListsTheJobsSourceFoldersAndDiscoveredFiles();
    LoadsWorkItemsByDiscoveredFilePathOrMinnexItem();
    LoadsTheFileCopyARevisionBelongsToNow();
    DeletingAJobDeletesOnlyItsDiscoveryRows();
  }

  private static void ListsTheJobsSourceFoldersAndDiscoveredFiles()
  {
    using var database = CreateDatabase();
    var photos = Path.Combine(database.Root, "Photos");
    var cameraRoll = Path.Combine(database.Root, "Camera Roll");
    var photo = LibraryTestRecords.AddFile(database.Path, "job_import", photos, "IMG_0001.JPG", key: "photo", size: 42_000, fileFormat: "jpg");
    LibraryTestRecords.AddFile(database.Path, "job_import", cameraRoll, "clips/VID_0001.MP4", key: "clip", size: 99_000, fileFormat: "mp4");
    var repository = new ImportDiscoveryRepository(database.Path);

    var folders = repository.ListJobSourceFolders("job_import");
    Require(folders.Count == 2 && folders[0].Position == 0 && folders[1].Position == 1, "The job's source folders should be listed in selection order.");
    Require(folders[0].SourceFolderName == "Photos" && folders[1].SourceFolderName == "Camera Roll", "Each job source folder should name its source folder.");

    var files = repository.ListDiscoveredFiles("job_import");
    Require(files.Count == 2, "Every discovered file of the job should be listed.");
    var clip = files.Single(file => file.FileFormat == "mp4");
    Require(clip.RelativePath == "clips/VID_0001.MP4" && clip.DiscoveredFilePath == Path.Combine(cameraRoll, "clips", "VID_0001.MP4"), "A discovered file should carry its relative path and its path on this host.");
    Require(clip.Outcome == "new" && clip.FileCopyId == "file_copy_clip" && clip.RevisionId == $"{FileCopyRevisions.IdPrefix}clip" && clip.MinnexItemId == $"{MinnexItems.IdPrefix}clip", "A discovered file should name its file copy, revision and minnex item.");
    Require(photo.EvidencePath.Replace('\\', '/').EndsWith("/Photos/IMG_0001.JPG", StringComparison.Ordinal), $"The evidence path should hold the source folder name and the relative path; got {photo.EvidencePath}.");
    RequireThrows<PipelineSchedulerException>(() => repository.ListJobSourceFolders("job_missing"), "An unknown job should be reported as not found.");
  }

  /// <summary>
  /// A work item names its file by its discovered file; an item seeded by path finds the present
  /// file copy at that path, and one seeded by minnex item finds the revision it shows, also
  /// through an alias.
  /// </summary>
  private static void LoadsWorkItemsByDiscoveredFilePathOrMinnexItem()
  {
    using var database = CreateDatabase();
    var root = Path.Combine(database.Root, "Photos");
    var discovered = LibraryTestRecords.AddFile(database.Path, "job_load", root, "a.jpg", key: "a");
    var seeded = LibraryTestRecords.AddFile(database.Path, null, root, "nested/b.jpg", key: "b");
    var merged = LibraryTestRecords.AddFile(database.Path, null, root, "c.jpg", key: "c");
    Execute(database.Path, $"INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ('minnex_item_retired', '{merged.MinnexItemId}', '{LibraryTestRecords.SeededAt}');");
    var items = new[]
    {
      new PipelineWorkItem("item_discovered", 0, discovered.DiscoveredFilePath, discovered.DiscoveredFileId, null),
      new PipelineWorkItem("item_path", 1, Path.Combine(root, "NESTED", "b.jpg"), null, null),
      new PipelineWorkItem("item_minnex", 2, null, null, merged.MinnexItemId),
      new PipelineWorkItem("item_alias", 3, null, null, "minnex_item_retired"),
      new PipelineWorkItem("item_unknown", 4, Path.Combine(root, "unknown.jpg"), null, null),
    };

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var files = new ImportDiscoveryRepository(database.Path).LoadDiscoveredFiles(connection, "job_load", items);

    Require(files["item_discovered"].DiscoveredFileId == discovered.DiscoveredFileId, "An item with a discovered file should load that file.");
    Require(files["item_path"].RevisionId == seeded.RevisionId && files["item_path"].DiscoveredFileId.Length == 0, "An item seeded by path should load the present file copy at that path, with the case rule of its source folder.");
    Require(files["item_minnex"].RevisionId == merged.RevisionId && files["item_alias"].RevisionId == merged.RevisionId, "An item seeded by minnex item or alias should load the revision the minnex item shows.");
    Require(!files.ContainsKey("item_unknown"), "An item whose path no file copy holds should not load a file.");
  }

  /// <summary>
  /// A picture check that finds another photo moves the pending revision to a new file copy; the
  /// job's discovered file then loads that file copy, so later stages work on it.
  /// </summary>
  private static void LoadsTheFileCopyARevisionBelongsToNow()
  {
    using var database = CreateDatabase();
    var root = Path.Combine(database.Root, "Photos");
    var original = LibraryTestRecords.AddFile(database.Path, "job_move", root, "photo.jpg", key: "original");
    var other = LibraryTestRecords.AddFile(database.Path, null, root, "other.jpg", key: "other");
    Execute(database.Path, $"UPDATE file_copy_revisions SET file_copy_id = '{other.FileCopyId}', seq = 2 WHERE id = '{original.RevisionId}';");

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var file = ImportDiscoveryRepository.ReadDiscoveredFile(connection, original.DiscoveredFileId)!;
    Require(file.FileCopyId == other.FileCopyId && file.RelativePath == "other.jpg" && file.MinnexItemId == other.MinnexItemId, "A discovered file should follow its revision to the file copy it belongs to now.");
  }

  /// <summary>Deleting an import job deletes its source folder rows and discovered files, and no identity record.</summary>
  private static void DeletingAJobDeletesOnlyItsDiscoveryRows()
  {
    using var database = CreateDatabase();
    LibraryTestRecords.AddFile(database.Path, "job_delete", Path.Combine(database.Root, "Photos"), "IMG_0001.PNG", key: "delete");

    Execute(database.Path, "DELETE FROM jobs WHERE id = 'job_delete';");

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_source_folders;") == 0 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM discovered_files;") == 0, "Deleting a job should delete its source folder rows and discovered files.");
    Require(
        Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copies;") == 1
            && Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_revisions;") == 1
            && Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items;") == 1
            && Scalar<int>(database.Path, "SELECT COUNT(*) FROM source_folders;") == 1,
        "Deleting a job must keep the file copies, revisions, minnex items and source folders.");
  }

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "import-discovery-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-import-discovery.sqlite");
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                migration_id TEXT PRIMARY KEY,
                applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                description TEXT NOT NULL
            );
            """;
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();
    return new TestDatabase(root, databasePath);
  }

  private static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected scalar value for query: {sql}");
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

  private static SqliteConnection OpenConnection(string databasePath)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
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
