using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// A library database for the story stages: the real schema, minnex items seeded the way a scan and
/// resolve leave them (capture time, precision, written zone, GPS, camera), and the story stages run
/// on it the way the engine writer runs them.
/// </summary>
internal sealed class StoryTestLibrary : IDisposable
{
  private readonly string root;
  private int next;

  public StoryTestLibrary()
  {
    root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "story-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    Path = System.IO.Path.Combine(root, "library.sqlite");
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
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

  public string Path { get; }

  public string Root => root;

  /// <summary>The weather the service gave, kept for this test library alone, as the engine keeps it in the state folder.</summary>
  public WeatherCellDayStore Weather => weather ??= new WeatherCellDayStore(System.IO.Path.Combine(root, "state"));

  private WeatherCellDayStore? weather;

  /// <summary>How many cell days the weather store keeps; none when it has no file yet.</summary>
  public long WeatherDayCount()
  {
    if (!File.Exists(Weather.Path))
    {
      return 0;
    }

    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Weather.Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM weather_cell_days;";
    return (long)command.ExecuteScalar()!;
  }


  public RecordingChanges Changes { get; } = new();

  /// <summary>A folder for track files under the library's temporary root.</summary>
  public string TrackFolder
  {
    get
    {
      var folder = System.IO.Path.Combine(root, "tracks");
      Directory.CreateDirectory(folder);
      return folder;
    }
  }

  /// <summary>
  /// Adds a minnex item with a capture time as resolve stores it (<c>2024-06-01T08:10:00</c>, a
  /// precision, and a written zone such as <c>+02:00</c>), GPS and camera model, found new by the
  /// import <paramref name="importJobId"/> when one is given. Returns its id.
  /// </summary>
  public string AddItem(string? capturedAt, string precision = "datetime", double? lat = null, double? lon = null, string? camera = null, string? zone = null, string? mime = "image/jpeg", string? importJobId = null)
  {
    var key = $"story{Interlocked.Increment(ref next).ToString("D6", CultureInfo.InvariantCulture)}";
    var row = LibraryTestRecords.AddFile(Path, importJobId, System.IO.Path.Combine(root, "photos"), $"{key}.jpg", key);
    Execute(
        "UPDATE minnex_items SET captured_at = $at, captured_at_precision = $precision, captured_at_timezone = $zone, latitude = $lat, longitude = $lon, camera_model = $camera, mime_type = $mime WHERE id = $id;",
        ("$at", capturedAt),
        ("$precision", capturedAt is null ? "unknown" : precision),
        ("$zone", zone),
        ("$lat", lat),
        ("$lon", lon),
        ("$camera", camera),
        ("$mime", mime),
        ("$id", row.MinnexItemId));
    return row.MinnexItemId;
  }

  /// <summary>Marks every minnex item checked and shown, as the sensitivity assessment leaves an ordinary photo.</summary>
  public void ShowAll() => Execute("""
      INSERT OR REPLACE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
          standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p,
          state, out_of_sight, assessed_at)
      SELECT id, 1, NULL, 'p', 'no_faces', 'not_installed', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0,
          'not_sensitive', 0, '2026-01-01T00:00:00.000Z' FROM minnex_items;
      """);

  /// <summary>Hides a minnex item as the user's Hide does: out of sight everywhere.</summary>
  public void Hide(string minnexItemId) => Execute("UPDATE item_sensitivity SET state = 'blurred', override_state = 'sensitive', out_of_sight = 1 WHERE minnex_item_id = $id;", ("$id", minnexItemId));

  public int OrdinalOf(string minnexItemId) => (int)Scalar<long>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));

  /// <summary>The key of the content a track file's path holds, as read_tracks recorded it; null before it was read.</summary>
  public string? ContentKeyOf(string path) =>
      Scalar<string?>("SELECT file_key FROM track_file_paths WHERE path_key = $key;", ("$key", ReadTracksStageExecutor.PathKey(path)));

  /// <summary>How read_tracks recorded the content a track file's path holds; null before it was read.</summary>
  public string? ReadStateOf(string path) =>
      Scalar<string?>("SELECT f.read_state FROM track_file_paths p JOIN track_files f ON f.file_key = p.file_key WHERE p.path_key = $key;", ("$key", ReadTracksStageExecutor.PathKey(path)));

  public T Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenRead(Path);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var result = command.ExecuteScalar();
    return result is null or DBNull ? default! : (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
  }

  public void Execute(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenReadWrite(Path);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    command.ExecuteNonQuery();
  }

  public IReadOnlyList<string> Column(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenRead(Path);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var values = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values.Add(reader.IsDBNull(0) ? string.Empty : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
    }

    return values;
  }

  /// <summary>Runs one pass of a stage over minnex items, committed the way the engine writer commits it.</summary>
  public IReadOnlyList<StageItemResult> RunOnItems(IBatchStageExecutor executor, IEnumerable<string> minnexItemIds, JsonElement? jobParams = null)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"work_{id}", index, null, null, id)).ToArray();
    return Run(executor, items, jobParams);
  }

  /// <summary>Runs one pass of a stage over files (a track import's items), as the job <paramref name="jobId"/>.</summary>
  public IReadOnlyList<StageItemResult> RunOnFiles(IBatchStageExecutor executor, IEnumerable<string> paths, JsonElement? jobParams = null, string jobId = "job_story")
  {
    var items = paths.Select((path, index) => new PipelineWorkItem($"work_file_{index}", index, path, null, null)).ToArray();
    return Run(executor, items, jobParams, jobId);
  }

  private IReadOnlyList<StageItemResult> Run(IBatchStageExecutor executor, IReadOnlyList<PipelineWorkItem> items, JsonElement? jobParams, string jobId = "job_story") =>
      PipelineEngineTestSupport.RunLaneBatch(
          executor,
          Path,
          jobId,
          "subtask_story",
          executor.StageId,
          items,
          jobParams ?? JsonSerializer.SerializeToElement(new { }));

  public IReadOnlyList<string> AllItems() => Column("SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;");

  /// <summary>A person of the registry, as the people commands leave one.</summary>
  public void AddPerson(string personId, string name) => Execute(
      "INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ($id, $name, 'active', 'user', '2026-01-01', '2026-01-01');",
      ("$id", personId),
      ("$name", name));

  /// <summary>Makes a person the user's own, as the "You" setting does.</summary>
  public void SetMe(string personId) => SetSetting(IntentSettings.Me, personId);

  /// <summary>A home record of a person, as the place commands project it, with its months (<c>yyyy-MM</c>) open on a side without one. Returns its id.</summary>
  public string AddHome(string personId, double lat, double lon, string? from = null, string? to = null)
  {
    var number = Interlocked.Increment(ref next).ToString("D6", CultureInfo.InvariantCulture);
    var id = $"home_{number}";
    var stayId = $"home_stay_{number}";
    Execute(
        """
        INSERT INTO homes (id, kind, latitude, longitude, radius_m, state, created_at, updated_at)
        VALUES ($id, 'home', $lat, $lon, 80, 'active', '2026-01-01', '2026-01-01');
        INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
        VALUES ($stayId, $id, $person, $from, $to, 'active', '2026-01-01', '2026-01-01');
        """,
        ("$id", id),
        ("$stayId", stayId),
        ("$person", personId),
        ("$lat", lat),
        ("$lon", lon),
        ("$from", from),
        ("$to", to));
    return id;
  }

  /// <summary>Writes this library's database over another library's: the other starts from the same rows.</summary>
  public void CopyTo(StoryTestLibrary other)
  {
    using var source = PipelineSqlite.OpenRead(Path);
    using var target = PipelineSqlite.OpenReadWrite(other.Path);
    source.BackupDatabase(target);
  }

  /// <summary>A library setting as <c>settings.set</c> stores it.</summary>
  public void SetSetting(string key, object? value) => Execute(
      "INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $value, 'change_test', '2026-01-01T00:00:00Z') ON CONFLICT (key) DO UPDATE SET value = excluded.value;",
      ("$key", key),
      ("$value", JsonSerializer.Serialize(value)));

  public void Dispose()
  {
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

/// <summary>A library change sink that keeps what was published.</summary>
internal sealed class RecordingChanges : ILibraryChangeSink
{
  private readonly List<LibraryChange> changes = new();

  public IReadOnlyList<LibraryChange> All
  {
    get
    {
      lock (changes)
      {
        return changes.ToArray();
      }
    }
  }

  public void Publish(LibraryChange change)
  {
    lock (changes)
    {
      changes.Add(change);
    }
  }

  public IReadOnlySet<string> ItemsOf(string dimension) =>
      All.Where(change => change.Dimensions?.Contains(dimension) == true).SelectMany(change => change.MinnexItemIds).ToHashSet(StringComparer.Ordinal);

  public void Clear()
  {
    lock (changes)
    {
      changes.Clear();
    }
  }
}

/// <summary>Facts of minnex items given by a test, standing in for the places and people features.</summary>
internal sealed class TestStoryFacts : IStoryItemFacts
{
  public Dictionary<string, StoryItemFacts> ByItem { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, TripPlace> Places { get; } = new(StringComparer.Ordinal);

  public void Load(SqliteConnection connection, IReadOnlyList<StoryItem> items, StoryItemFacts?[] facts, CancellationToken cancellationToken)
  {
    for (var index = 0; index < items.Count; index++)
    {
      facts[index] = ByItem.GetValueOrDefault(items[index].Id);
    }
  }

  public TripPlace? Place(SqliteConnection connection, string placeId) => Places.GetValueOrDefault(placeId);
}
