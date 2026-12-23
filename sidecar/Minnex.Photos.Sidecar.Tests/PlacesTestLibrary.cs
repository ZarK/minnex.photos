using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// A library for the place stages: a real library database with minnex items made the way a scan
/// makes them, the intent service over the identity records, the fixture geodata of the geodata
/// tests, and the evidence of other features (look-alikes, routes, visits, content types) in memory.
/// </summary>
internal sealed class PlacesTestLibrary : IDisposable
{
  private static Lazy<string> FixtureWorld = new(GeodataTests.WriteFixtureWorld);
  private readonly string root;
  private readonly string sourceRoot;
  private int nextItem;
  private DateTimeOffset now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);

  /// <param name="geodata">The geodata of the library, given the folder for its indexes; the fixture world of the geodata tests when not given.</param>
  public PlacesTestLibrary(Func<string, GeodataOptions>? geodata = null)
  {
    root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex.photos", "places-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    sourceRoot = System.IO.Path.Combine(root, "photos");
    Path = System.IO.Path.Combine(root, "library.sqlite");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
    {
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL;";
      command.ExecuteNonQuery();
      using var transaction = connection.BeginTransaction();
      command.Transaction = transaction;
      command.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
      command.ExecuteNonQuery();
      TestLibrarySchema.Apply(command);
      command.CommandText = """
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
          VALUES ('job_places', 'import', 'Places', 'running', '["name_places","place_in_time"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_name_places', 'job_places', 'name_places', 'Name Places', '2026-01-01T00:00:00.000Z');
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_place_in_time', 'job_places', 'place_in_time', 'Place in Time', '2026-01-01T00:00:00.000Z');
          """;
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    var indexRoot = System.IO.Path.Combine(root, "geodata-index");
    Geodata = new GeodataService(geodata?.Invoke(indexRoot) ?? new GeodataOptions(() => TestGeodata.AllIn(FixtureWorld.Value), indexRoot));
    (Intent, _) = LibraryIdentityIntent.Create(Path, "host_test", () => now = now.AddSeconds(1));
    NamePlaces = new NamePlacesStageExecutor(Path, Geodata, () => Sources, () => Changes);
    PlaceInTime = new PlaceInTimeStageExecutor(Path, () => Sources, () => Changes) { Derivations = Derivations };
  }

  /// <summary>The weather the service gave, kept for this test library alone, as the engine keeps it in the state folder.</summary>
  public WeatherCellDayStore Weather => weather ??= new WeatherCellDayStore(System.IO.Path.Combine(root, "state"));

  private WeatherCellDayStore? weather;

  public string Path { get; }

  /// <summary>Removes the fixture geodata the libraries shared, once every library is disposed.</summary>
  public static void DeleteFixtureWorld()
  {
    if (FixtureWorld.IsValueCreated)
    {
      TestFileSystem.DeleteDirectoryWithRetry(FixtureWorld.Value);

      // A group that runs later makes the fixture geodata again.
      FixtureWorld = new Lazy<string>(GeodataTests.WriteFixtureWorld);
    }
  }

  public GeodataService Geodata { get; }

  public IntentService Intent { get; }

  public TestPlaceSources Sources { get; } = new();

  public RecordingPlaceChangeSink Changes { get; } = new();

  /// <summary>What the place stages asked the engine to derive again.</summary>
  public EngineDerivationRequests Derivations { get; } = new();

  public NamePlacesStageExecutor NamePlaces { get; }

  public PlaceInTimeStageExecutor PlaceInTime { get; }

  /// <summary>
  /// A minnex item with the merged values resolve would give it: a capture time with its precision
  /// and the category of its source, and GPS.
  /// </summary>
  public string AddItem(string? capturedAt = null, double? lat = null, double? lon = null, string? precision = null, string? category = null)
  {
    var key = (++nextItem).ToString("D5", CultureInfo.InvariantCulture);
    var file = LibraryTestRecords.AddFile(Path, null, sourceRoot, $"IMG_{key}.JPG", key);
    Execute(
        "UPDATE minnex_items SET captured_at = $at, captured_at_precision = $precision, latitude = $lat, longitude = $lon WHERE id = $id;",
        ("$at", capturedAt),
        ("$precision", capturedAt is null ? null : precision ?? (capturedAt.Length >= 19 ? "datetime" : "date")),
        ("$lat", lat),
        ("$lon", lon),
        ("$id", file.MinnexItemId));
    if (category is not null)
    {
      Execute(
          """
          INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc)
          VALUES ($revision, 1, 1, 'job_test', '2026-01-01T00:00:00.000Z', 0, 0, jsonb($doc));
          """,
          ("$revision", file.RevisionId),
          ("$doc", JsonSerializer.Serialize(new { fields = new { captured_at = new { value = capturedAt, by = "rule:captured_at_0", category, candidates = 1 } } })));
    }

    return file.MinnexItemId;
  }

  public IReadOnlyList<StageItemResult> Name(params string[] minnexItemIds) =>
      PipelineEngineTestSupport.RunLaneBatch(NamePlaces, Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, WorkItems(minnexItemIds), default);

  public IReadOnlyList<StageItemResult> Infer(params string[] minnexItemIds) =>
      PipelineEngineTestSupport.RunLaneBatch(PlaceInTime, Path, "job_places", "subtask_place_in_time", PipelineReferenceStages.PlaceInTimeStageId, WorkItems(minnexItemIds), default);

  public static IReadOnlyList<PipelineWorkItem> WorkItems(IEnumerable<string> minnexItemIds) =>
      minnexItemIds.Select((id, index) => new PipelineWorkItem($"work_{index}_{id}", index, null, null, id)).ToArray();

  public IntentCommandResult Run(string command, object? payload = null, string[]? targets = null, string surface = "photo_view") =>
      Intent.Execute(new IntentCommandRequest(command, targets ?? [], payload is null ? default : JsonSerializer.SerializeToElement(payload), surface));

  public string Person(string name)
  {
    var result = Run("people.create", new { name }, surface: "people_page");
    return result.Created["personId"]!.GetValue<string>();
  }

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

  public T Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var result = command.ExecuteScalar();
    return result is null or DBNull
        ? default!
        : (T)Convert.ChangeType(result, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
  }

  /// <summary>Every row of a query as text, columns joined by '|'.</summary>
  public IReadOnlyList<string> Rows(string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? "null" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture))));
    }

    return rows;
  }

  public int Ordinal(string minnexItemId) => Scalar<int>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));

  public SqliteConnection Open()
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
    connection.Open();
    return connection;
  }

  public void Dispose()
  {
    Geodata.Dispose();
    TestFileSystem.DeleteDirectoryWithRetry(root);
  }
}

/// <summary>The other features' place evidence in memory.</summary>
internal sealed class TestPlaceSources : IPlaceInferenceSources
{
  public Dictionary<string, List<(string MinnexItemId, float Cosine)>> LookAlikeLists { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, (string ActivityId, GeoPoint Position)> Routes { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, GeoPoint> Dragged { get; } = new(StringComparer.Ordinal);

  public List<Stay> StayList { get; } = [];

  public TimelineWindow TimelineDays { get; set; } = TimelineWindow.Empty;

  public Dictionary<string, string> Types { get; } = new(StringComparer.Ordinal);

  public void LookAlike(string first, string second, float cosine)
  {
    Add(first, second);
    Add(second, first);
    void Add(string from, string to)
    {
      if (!LookAlikeLists.TryGetValue(from, out var list))
      {
        LookAlikeLists[from] = list = [];
      }

      list.Add((to, cosine));
      list.Sort((a, b) => b.Cosine.CompareTo(a.Cosine));
    }
  }

  public IReadOnlyDictionary<string, IReadOnlyList<(string MinnexItemId, float Cosine)>> LookAlikes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, float minimumCosine) =>
      minnexItemIds.Where(LookAlikeLists.ContainsKey).ToDictionary(id => id, id => (IReadOnlyList<(string, float)>)LookAlikeLists[id].Where(alike => alike.Cosine >= minimumCosine).ToArray(), StringComparer.Ordinal);

  public IReadOnlyDictionary<string, (string ActivityId, GeoPoint Position)> RouteLinks(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds) =>
      minnexItemIds.Where(Routes.ContainsKey).ToDictionary(id => id, id => Routes[id], StringComparer.Ordinal);

  public IReadOnlyDictionary<string, GeoPoint> RoutePositionsSetByTheUser(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds) =>
      minnexItemIds.Where(Dragged.ContainsKey).ToDictionary(id => id, id => Dragged[id], StringComparer.Ordinal);

  public IReadOnlyList<Stay> Stays(SqliteConnection connection, DateTime fromUtc, DateTime toUtc) =>
      StayList.Where(stay => stay.DepartureUtc >= fromUtc && stay.ArrivalUtc <= toUtc).ToArray();

  public TimelineWindow Timeline(SqliteConnection connection, IReadOnlyCollection<DateOnly> utcDays) => TimelineDays;

  public IReadOnlyDictionary<string, string> ContentTypes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds) =>
      minnexItemIds.Where(Types.ContainsKey).ToDictionary(id => id, id => Types[id], StringComparer.Ordinal);
}

/// <summary>Records every library change the stages publish.</summary>
internal sealed class RecordingPlaceChangeSink : ILibraryChangeSink
{
  public List<LibraryChange> Published { get; } = [];

  public IEnumerable<string> Items => Published.SelectMany(change => change.MinnexItemIds);

  public void Publish(LibraryChange change)
  {
    lock (Published)
    {
      Published.Add(change);
    }
  }

  public void Clear() => Published.Clear();
}
