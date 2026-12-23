using System.Globalization;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// A migrated library database with minnex items seeded the way the stages leave them: a file copy
/// found by an import job, resolved values on the minnex item and, unless asked otherwise, thumbnail
/// tiers of the shown revision. For tests of the library feed and the library queries.
/// </summary>
internal sealed class LibraryViewTestLibrary : IAsyncDisposable
{
  public const string JobId = "job_library_view";

  private readonly string root;
  private readonly List<LibraryFeed> feeds = new();

  public LibraryViewTestLibrary()
  {
    root = Path.Combine(Path.GetTempPath(), "minnex.photos", "library-view-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    SourceRoot = Path.Combine(root, "Photos");
    Directory.CreateDirectory(SourceRoot);

    // A source folder whose root holds files is connected.
    File.WriteAllText(Path.Combine(SourceRoot, "notes.txt"), "photos");
    DatabasePath = Path.Combine(root, LibraryLocation.DatabaseFileName);
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA journal_mode = WAL;";
    command.ExecuteNonQuery();
    using var transaction = connection.BeginTransaction();
    command.Transaction = transaction;
    command.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();
  }

  public string DatabasePath { get; }

  public string SourceRoot { get; }

  public LibraryEvents Events { get; } = new();

  /// <summary>Feed settings that make a test fast: short windows, small chunks.</summary>
  public static LibraryFeedOptions FastOptions { get; } = new(
      TimeSpan.FromMilliseconds(5),
      TimeSpan.FromMilliseconds(50),
      TimeSpan.FromMinutes(10),
      RefreshChunk: 64,
      BuildChunk: 16,
      FollowIntentChanges: true);

  /// <summary>
  /// A started feed with the library's own facet sources and the given extra sources. It has caught up with the library,
  /// unless <paramref name="current"/> is false: then it is returned as soon as its view answers.
  /// </summary>
  public async Task<LibraryFeed> StartFeedAsync(IEnumerable<IFacetSource>? extraFacets = null, IEnumerable<ILibraryRowSource>? rowSources = null, LibraryFeedOptions? options = null, bool current = true)
  {
    var feed = StartFeed(extraFacets, rowSources, options);
    await feed.Ready.WaitAsync(TimeSpan.FromSeconds(30));
    if (current)
    {
      await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    }

    return feed;
  }

  /// <summary>A started feed, as <see cref="StartFeedAsync"/> starts it, that the caller waits for itself.</summary>
  public LibraryFeed StartFeed(IEnumerable<IFacetSource>? extraFacets = null, IEnumerable<ILibraryRowSource>? rowSources = null, LibraryFeedOptions? options = null)
  {
    var feed = new LibraryFeed(DatabasePath, Events, options ?? FastOptions);
    feeds.Add(feed);
    var facets = new List<IFacetSource> { new DateFacetSource(), new FolderFacetSource(), new ItemFolderFacetSource(), new ImportFacetSource(), new ExportFacetSource() };
    facets.AddRange(extraFacets ?? Array.Empty<IFacetSource>());
    feed.Start(facets, (rowSources ?? Array.Empty<ILibraryRowSource>()).ToArray());
    return feed;
  }

  /// <summary>
  /// Seeds a minnex item: a file copy under <paramref name="relativePath"/> found by the test import,
  /// the resolved capture time with its precision, a position, the upright aspect ratio and, with
  /// <paramref name="tiers"/>, the thumbnail tiers of its shown revision. Returns its id and ordinal.
  /// </summary>
  public (string Id, int Ordinal) AddItem(
      string key,
      string relativePath,
      string? capturedAt = null,
      string? precision = "datetime",
      double? latitude = null,
      double? longitude = null,
      double aspectRatio = 1.5,
      string? mimeType = "image/jpeg",
      bool tiers = true,
      double? durationSeconds = null)
  {
    var file = LibraryTestRecords.AddFile(DatabasePath, JobId, SourceRoot, relativePath, key);
    Execute(
        """
        UPDATE minnex_items
        SET captured_at = $capturedAt, captured_at_precision = $precision, latitude = $latitude, longitude = $longitude,
            aspect_ratio = $aspect, mime_type = $mime, duration_seconds = $duration
        WHERE id = $id;
        """,
        ("$capturedAt", capturedAt),
        ("$precision", capturedAt is null ? null : precision),
        ("$latitude", latitude),
        ("$longitude", longitude),
        ("$aspect", aspectRatio),
        ("$mime", mimeType),
        ("$duration", durationSeconds),
        ("$id", file.MinnexItemId));
    if (tiers)
    {
      AddTiers(file.RevisionId);
    }

    return (file.MinnexItemId, OrdinalOf(file.MinnexItemId));
  }

  /// <summary>Records small, medium and large tiers of a revision.</summary>
  public void AddTiers(string revisionId)
  {
    foreach (var (tier, size) in new[] { ("small", 256), ("medium", 512), ("large", 1024) })
    {
      Execute(
          """
          INSERT OR IGNORE INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
          VALUES ($id, $revision, $tier, $path, $size, $size, 1000, 'jpeg', '2026-01-01T00:00:00.000Z', 'derived_thumbnail', 'libvips-still', 'libvips', 82, '{}', '{}');
          """,
          ("$id", $"thumbnail_{tier}_{revisionId}"),
          ("$revision", revisionId),
          ("$tier", tier),
          ("$path", Path.Combine(root, "cache", $"{revisionId}_{tier}.jpg")),
          ("$size", size));
    }
  }

  /// <summary>Marks every minnex item as checked and not sensitive, as the sensitivity check would: an unchecked photo is shown nowhere.</summary>
  // Checked with the detector: an engine started on this library finds no photo left to check, whatever packs the computer has.
  public void MarkAllChecked() => Execute("""
      INSERT OR REPLACE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
          standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p,
          state, out_of_sight, assessed_at)
      SELECT id, 1, NULL, 'p', 'no_faces', 'read', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0,
          'not_sensitive', 0, '2026-01-01T00:00:00.000Z' FROM minnex_items;
      """);

  public int OrdinalOf(string minnexItemId) =>
      Convert.ToInt32(Scalar("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", minnexItemId)), CultureInfo.InvariantCulture);

  public string RevisionOf(string minnexItemId) =>
      (string)Scalar("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId))!;

  public void Execute(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    command.ExecuteNonQuery();
  }

  public object? Scalar(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var result = command.ExecuteScalar();
    return result is DBNull ? null : result;
  }

  public SqliteConnection Open()
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 30 }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = ON;";
    command.ExecuteNonQuery();
    return connection;
  }

  public async ValueTask DisposeAsync()
  {
    foreach (var feed in feeds)
    {
      await feed.DisposeAsync();
    }

    Events.Dispose();
    SqliteConnection.ClearAllPools();
    try
    {
      Directory.Delete(root, recursive: true);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }
}
