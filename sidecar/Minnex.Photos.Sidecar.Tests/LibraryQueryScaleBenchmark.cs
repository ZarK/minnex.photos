using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Measures the library query routes of a running sidecar on a synthetic library of 1,000,000
/// minnex items written into the library's own tables (MINNEX_QUERY_SCALE_ITEMS changes the size):
/// the first build of the library view, the application open to the first answered query with the
/// saved view, and the 95th percentile of each route of the engine contract's response time table
/// over HTTP. Picture search scans a million synthetic embeddings in the same process as the
/// queries, with the local text model when MINNEX_PACKS_DIR names it.
/// </summary>
internal static class LibraryQueryScaleBenchmark
{
  private const int Runs = 60;
  private const int WarmUpRuns = 5;

  public static async Task RunAsync()
  {
    var items = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_QUERY_SCALE_ITEMS"), out var configured) ? configured : 1_000_000;
    var root = Environment.GetEnvironmentVariable("MINNEX_QUERY_SCALE_ROOT") is { Length: > 0 } given
        ? given
        : Path.Combine(Path.GetTempPath(), "minnex.photos", "query-scale", Guid.NewGuid().ToString("N"));
    var keep = Environment.GetEnvironmentVariable("MINNEX_QUERY_SCALE_KEEP") == "1";
    var configuration = Environment.GetEnvironmentVariable("MINNEX_QUERY_SCALE_CONFIGURATION") ?? "Release";
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, LibraryLocation.DatabaseFileName);
    var sourceRoot = Path.Combine(root, "Photos");
    var results = new JsonObject { ["items"] = items, ["configuration"] = configuration };
    try
    {
      if (!File.Exists(databasePath))
      {
        var clock = Stopwatch.StartNew();
        var library = SyntheticLibrary.Write(databasePath, sourceRoot, items);
        results["generateSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
        results["textsWritten"] = library.Texts;
      }

      // First start: no saved view, so the feed builds it from the library records.
      await using (var first = await BenchmarkSidecar.StartAsync(configuration, databasePath, sourceRoot))
      {
        var clock = Stopwatch.StartNew();
        using var answer = await first.PostAsync("/api/app/query", """{"surface":"first"}""", binary: true);
        results["firstQueryWhileBuildingMs"] = clock.ElapsedMilliseconds;
        var built = await first.WaitForLineAsync("library.view.built", TimeSpan.FromMinutes(20));
        results["viewBuild"] = JsonNode.Parse(built);
        await first.StopAsync();
        results["cleanSave"] = first.Output.Split('\n').Where(line => line.Contains("\"clean\":true", StringComparison.Ordinal)).Select(line => JsonNode.Parse(line)).LastOrDefault();
      }

      // Application open: process start to the first answered grid query, with the saved view.
      var opens = new List<double>();
      for (var attempt = 0; attempt < 3; attempt++)
      {
        var clock = Stopwatch.StartNew();
        await using var sidecar = await BenchmarkSidecar.StartAsync(configuration, databasePath, sourceRoot);
        using var answer = await sidecar.PostAsync("/api/app/query", """{"surface":"open"}""", binary: true);
        answer.EnsureSuccessStatusCode();
        await answer.Content.ReadAsByteArrayAsync();
        opens.Add(clock.Elapsed.TotalMilliseconds);
        Require(!sidecar.Output.Contains("library.view.built", StringComparison.Ordinal), "The second start opens the saved view without a rebuild.");
        if (attempt < 2)
        {
          await sidecar.StopAsync();
          continue;
        }

        results["openToFirstQueryMs"] = new JsonArray(opens.Select(value => (JsonNode?)Math.Round(value)).ToArray());
        results["routes"] = await MeasureRoutesAsync(sidecar, items);
        await sidecar.StopAsync();
      }

      results["pictureSearch"] = await MeasurePictureSearchAsync(databasePath, items);
      Console.WriteLine(results.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
    finally
    {
      if (!keep)
      {
        SqliteConnection.ClearAllPools();
        try
        {
          Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
      }
    }
  }

  private static async Task<JsonObject> MeasureRoutesAsync(BenchmarkSidecar sidecar, int items)
  {
    var random = new Random(20260929);
    var routes = new JsonObject();
    var years = Enumerable.Range(2006, 21).ToArray();
    using var dimensions = await sidecar.GetAsync("/api/app/dimensions");
    var registry = JsonNode.Parse(await dimensions.Content.ReadAsStringAsync())!;
    var folders = registry["dimensions"]!.AsArray().First(dimension => dimension!["key"]!.GetValue<string>() == "folder")!["nodes"]!.AsArray()
        .Select(node => node!["id"]!.GetValue<string>()).ToArray();

    string RandomSelections()
    {
      var parts = new List<string>();
      var choices = random.Next(1, 4);
      for (var choice = 0; choice < choices; choice++)
      {
        switch (random.Next(4))
        {
          case 0:
            parts.Add($$"""
                "date":{"selected":["date:{{years[random.Next(years.Length)]}}"]}
                """.Trim());
            break;
          case 1:
            parts.Add($$"""
                "folder":{"selected":["{{folders[random.Next(folders.Length)]}}"]}
                """.Trim());
            break;
          case 2:
            parts.Add("\"export\":{\"excluded\":[\"export:out\"]}");
            break;
          default:
            parts.Add($$"""
                "date":{"excluded":["date:{{years[random.Next(years.Length)]}}"]}
                """.Trim());
            break;
        }
      }

      return "{" + string.Join(",", parts.GroupBy(part => part[..part.IndexOf(':')]).Select(group => group.First())) + "}";
    }

    routes["library.query whole library, stacks, no counts"] = await Percentiles(() => sidecar.PostAsync("/api/app/query", """{"stacks":true,"surface":"bench"}""", binary: true));
    routes["library.query filtered, no counts"] = await Percentiles(() => sidecar.PostAsync("/api/app/query", $$"""{"selections":{{RandomSelections()}},"surface":"bench"}""", binary: true));
    routes["library.query with counts of every dimension"] = await Percentiles(() => sidecar.PostAsync("/api/app/query", $$"""{"selections":{{RandomSelections()}},"counts":["date","folder","import","export"],"surface":"bench"}""", binary: true));
    routes["library.counts follow (base of date, folder, import, export)"] = await Percentiles(() => sidecar.PostAsync("/api/app/library/counts", """{"query":{},"counts":["date","folder","import","export"],"surface":"follow-base"}"""));
    routes["library.counts follow (current, with choices)"] = await Percentiles(() => sidecar.PostAsync("/api/app/library/counts", $$"""{"query":{"selections":{{RandomSelections()}}},"counts":["date","folder","import","export"],"surface":"follow-current"}"""));
    routes["dimensions list"] = await Percentiles(() => sidecar.GetAsync("/api/app/dimensions?keys=date&nodes=0"));
    routes["dimensions tree (folder)"] = await Percentiles(() => sidecar.GetAsync("/api/app/dimensions?keys=folder"));
    routes["library.query counts of one opened level (folders)"] = await Percentiles(() => sidecar.PostAsync("/api/app/query", $$"""{"selections":{{RandomSelections()}},"counts":[{"dimension":"folder","levels":["{{folders[0]}}"]}],"surface":"bench"}""", binary: true));
    routes["library.query grouped by folder"] = await Percentiles(() => sidecar.PostAsync("/api/app/query", """{"groupBy":"folder","surface":"bench"}""", binary: true));
    routes["library.query fileSize first (load + sort)"] = await SingleCallAsync(() => sidecar.PostAsync("/api/app/query", """{"sort":"fileSize","surface":"bench"}""", binary: true));
    routes["library.query fileSize filtered"] = await Percentiles(() => sidecar.PostAsync("/api/app/query", $$"""{"sort":"fileSize","selections":{{RandomSelections()}},"surface":"bench"}""", binary: true));
    routes["library.query folderPath first (load + sort)"] = await SingleCallAsync(() => sidecar.PostAsync("/api/app/query", """{"sort":"folderPath","surface":"bench"}""", binary: true));
    routes["library.query folderPath filtered"] = await Percentiles(() => sidecar.PostAsync("/api/app/query", $$"""{"sort":"folderPath","selections":{{RandomSelections()}},"surface":"bench"}""", binary: true));
    routes["library.tiles 500 tiles"] = await Percentiles(() =>
    {
      var start = random.Next(1, Math.Max(2, items - 600));
      return sidecar.PostAsync("/api/app/library/tiles", "{\"ordinals\":[" + string.Join(',', Enumerable.Range(start, 500)) + "]}");
    });
    routes["library.dimensions cached trees"] = await Percentiles(() => sidecar.GetAsync("/api/app/dimensions"));
    var words = new[] { "20", "Jul", "fold", "2019", "Imp", "Left", "In the", "May", "Sat", "folder_1" };
    routes["library.suggest"] = await Percentiles(() => sidecar.PostAsync("/api/app/library/suggest", $$"""{"text":"{{words[random.Next(words.Length)]}}","surface":"bench"}"""));
    var texts = SyntheticLibrary.QueryWords;
    routes["search.textInPhotos"] = await Percentiles(() => sidecar.PostAsync("/api/app/search/text-in-photos", $$"""{"text":"{{texts[random.Next(texts.Length)]}}","surface":"bench"}""", binary: true));
    routes["timeline.segments"] = await Percentiles(() => sidecar.PostAsync("/api/app/timeline/segments", "{\"grouping\":\"month\",\"query\":{\"selections\":" + RandomSelections() + "}}"));
    routes["library.representatives n=4"] = await Percentiles(() => sidecar.PostAsync("/api/app/library/representatives", "{\"n\":4,\"query\":{\"selections\":" + RandomSelections() + "}}"));
    routes["minnexItems.get every include"] = await Percentiles(() =>
        sidecar.GetAsync($"/api/app/minnex-items/{SyntheticLibrary.MinnexItemId(random.Next(1, items + 1))}?include=values,fileCopies,provenance,history,intent"));
    return routes;
  }

  /// <summary>
  /// search.photos and search.like at scale: the library queries of this process over the saved
  /// view, with a million synthetic 768-dimension embeddings, and the local text model when it is
  /// installed (else a fixed query vector, which leaves out only the text embedding).
  /// </summary>
  private static async Task<JsonObject> MeasurePictureSearchAsync(string databasePath, int items)
  {
    var events = new LibraryEvents();
    await using var feed = new LibraryFeed(databasePath, events);
    feed.Start(new IFacetSource[] { new DateFacetSource(), new FolderFacetSource(), new ImportFacetSource(), new ExportFacetSource() }, Array.Empty<ILibraryRowSource>());
    await feed.Ready;
    var embeddings = new SyntheticEmbeddings(items, 768);
    ISearchTextEncoder encoder;
    ModelRuntime? runtime = null;
    string encoderKind;
    if (Environment.GetEnvironmentVariable("MINNEX_PACKS_DIR") is { Length: > 0 })
    {
      runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment());
      encoder = new SiglipSearchTextEncoder(runtime);
      encoderKind = $"{runtime.Options.ImageModelId} text model on the CPU lane, interactive priority";
    }
    else
    {
      encoder = new FixedEncoder(embeddings.Query);
      encoderKind = "fixed query vector (no local text model)";
    }

    try
    {
      var searches = new LibrarySearches(databasePath, feed, encoder, embeddings, null);
      var queries = new LibraryQueries(databasePath, feed, searches);
      var load = Stopwatch.StartNew();
      await searches.WarmUpAsync(CancellationToken.None);
      var loadMs = load.ElapsedMilliseconds;
      var words = new[] { "a dog on the beach", "red car", "birthday cake", "mountains in winter", "a child playing", "sunset over the sea", "city at night", "flowers" };
      var random = new Random(7);
      var photos = await Percentiles(async () =>
      {
        var text = words[random.Next(words.Length)] + " " + random.Next(1000).ToString(CultureInfo.InvariantCulture);
        var request = LibraryQueryRequest.Library with { Search = new LibrarySearchRequest(LibrarySearchKinds.Photos, text, null, null), GroupBy = "match" };
        await queries.QueryAsync(request, CancellationToken.None);
      });
      var like = await Percentiles(async () =>
      {
        var request = LibraryQueryRequest.Library with { Search = new LibrarySearchRequest(LibrarySearchKinds.Like, null, SyntheticLibrary.MinnexItemId(random.Next(1, items + 1)), null), GroupBy = "match" };
        await queries.QueryAsync(request, CancellationToken.None);
      });
      return new JsonObject
      {
        ["encoder"] = encoderKind,
        ["embeddingsLoadMs"] = loadMs,
        ["embeddingRows"] = searches.Matrix?.Count,
        ["matrixMegabytes"] = Math.Round((searches.Matrix?.MemoryBytes ?? 0) / 1048576.0),
        ["search.photos (embed, scan, query)"] = photos,
        ["search.like (scan, query)"] = like,
      };
    }
    finally
    {
      runtime?.Dispose();
      await feed.StopAsync();
    }
  }

  private static async Task<JsonObject> SingleCallAsync(Func<Task<HttpResponseMessage>> call)
  {
    var clock = Stopwatch.StartNew();
    using var response = await call();
    var body = await response.Content.ReadAsByteArrayAsync();
    var elapsed = clock.Elapsed.TotalMilliseconds;
    Require(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri} answered {(int)response.StatusCode}: {Encoding.UTF8.GetString(body.AsSpan(0, Math.Min(300, body.Length)))}");
    return new JsonObject { ["ms"] = Math.Round(elapsed, 1) };
  }

  private static async Task<JsonObject> Percentiles(Func<Task<HttpResponseMessage>> call) => await Percentiles(async () =>
  {
    using var response = await call();
    var body = await response.Content.ReadAsByteArrayAsync();
    Require(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri} answered {(int)response.StatusCode}: {Encoding.UTF8.GetString(body.AsSpan(0, Math.Min(300, body.Length)))}");
  });

  private static async Task<JsonObject> Percentiles(Func<Task> call)
  {
    for (var run = 0; run < WarmUpRuns; run++)
    {
      await call();
    }

    var times = new List<double>(Runs);
    for (var run = 0; run < Runs; run++)
    {
      var clock = Stopwatch.StartNew();
      await call();
      times.Add(clock.Elapsed.TotalMilliseconds);
    }

    times.Sort();
    double At(double fraction) => times[Math.Min(times.Count - 1, (int)Math.Ceiling(fraction * times.Count) - 1)];
    return new JsonObject { ["p50"] = Math.Round(At(0.5), 1), ["p95"] = Math.Round(At(0.95), 1), ["max"] = Math.Round(times[^1], 1), ["runs"] = Runs };
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class FixedEncoder : ISearchTextEncoder
  {
    private readonly float[] query;

    public FixedEncoder(float[] query) => this.query = query;

    public string ModelId => ModelCatalog.DefaultImageModelId;

    public double LogitScale => 112.669;

    public double LogitBias => -16.772;

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken) => Task.FromResult(query);
  }

  /// <summary>Deterministic unit embeddings: every item near one of 4,096 cluster centres.</summary>
  private sealed class SyntheticEmbeddings : IImageEmbeddingSource
  {
    private readonly int items;
    private readonly int dimension;
    private readonly float[][] centres;

    public SyntheticEmbeddings(int items, int dimension)
    {
      this.items = items;
      this.dimension = dimension;
      var random = new Random(11);
      centres = Enumerable.Range(0, 4_096).Select(_ => Unit(Enumerable.Range(0, dimension).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray())).ToArray();
      Query = centres[17];
    }

    public float[] Query { get; }

    public void Read(SqliteConnection connection, string modelId, IReadOnlyList<FacetItem>? wanted, Action<int, ReadOnlySpan<sbyte>> sink, CancellationToken cancellationToken)
    {
      var ordinals = wanted?.Select(item => item.Ordinal) ?? Enumerable.Range(1, items);
      var vector = new float[dimension];
      foreach (var ordinal in ordinals)
      {
        var random = new Random(ordinal);
        var centre = centres[ordinal % centres.Length];
        for (var index = 0; index < dimension; index++)
        {
          vector[index] = centre[index] + (float)((random.NextDouble() * 2 - 1) * 0.05);
        }

        sink(ordinal, EmbeddingVectors.Quantize(Unit(vector)));
      }
    }

    private static float[] Unit(float[] vector)
    {
      var copy = (float[])vector.Clone();
      EmbeddingVectors.Normalize(copy);
      return copy;
    }
  }

  /// <summary>A sidecar process of the built configuration on a free localhost port.</summary>
  private sealed class BenchmarkSidecar : IAsyncDisposable
  {
    private readonly Process process;
    private readonly StringBuilder output = new();
    private readonly object gate = new();
    private readonly TaskCompletionSource<string> started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private BenchmarkSidecar(Process process) => this.process = process;

    public HttpClient Http { get; private set; } = null!;

    public string Output
    {
      get
      {
        lock (gate)
        {
          return output.ToString();
        }
      }
    }

    public static async Task<BenchmarkSidecar> StartAsync(string configuration, string databasePath, string sourceRoot)
    {
      var repoRoot = IntentSidecarProcess.RepoRoot();
      var dll = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.TestHost", "bin", configuration, "net10.0", "Minnex.Photos.Sidecar.TestHost.dll");
      Require(File.Exists(dll), $"Build the sidecar test host in {configuration} first: {dll}");
      var startInfo = new ProcessStartInfo("dotnet") { WorkingDirectory = repoRoot, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
      startInfo.ArgumentList.Add(dll);
      startInfo.Environment["MINNEX_SIDECAR_URL"] = "http://127.0.0.1:0";
      IntentSidecarProcess.UseLibrary(startInfo.Environment, databasePath);
      startInfo.Environment["MINNEX_LIBRARY_SOURCE_ROOT"] = sourceRoot;
      startInfo.Environment["MINNEX_TOOL_MODE"] = "fixture";
      startInfo.Environment["MINNEX_TOOL_FIXTURE_ROOT"] = Path.Combine(repoRoot, "testdata", "fixtures");
      startInfo.Environment.Remove("MINNEX_ENABLE_REFERENCE_STAGES");
      var sidecar = new BenchmarkSidecar(new Process { StartInfo = startInfo, EnableRaisingEvents = true });
      sidecar.process.OutputDataReceived += (_, args) => sidecar.Append(args.Data);
      sidecar.process.ErrorDataReceived += (_, args) => sidecar.Append(args.Data);
      sidecar.process.Exited += (_, _) => sidecar.started.TrySetException(new InvalidOperationException($"The sidecar exited: {sidecar.Output}"));
      sidecar.process.Start();
      sidecar.process.BeginOutputReadLine();
      sidecar.process.BeginErrorReadLine();
      var url = await sidecar.started.Task.WaitAsync(TimeSpan.FromMinutes(2));
      sidecar.Http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromMinutes(20) };
      return sidecar;
    }

    public Task<HttpResponseMessage> GetAsync(string path) => Http.GetAsync(path);

    public Task<HttpResponseMessage> PostAsync(string path, string json, bool binary = false)
    {
      var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
      if (binary)
      {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(LibraryGridIndex.ContentType));
      }

      return Http.SendAsync(request);
    }

    public async Task<string> WaitForLineAsync(string marker, TimeSpan timeout)
    {
      var clock = Stopwatch.StartNew();
      while (clock.Elapsed < timeout)
      {
        var line = Output.Split('\n').FirstOrDefault(candidate => candidate.Contains(marker, StringComparison.Ordinal));
        if (line is not null)
        {
          return line.Trim();
        }

        await Task.Delay(100);
      }

      throw new TimeoutException($"The sidecar did not print {marker}.");
    }

    public async Task StopAsync()
    {
      if (process.HasExited)
      {
        return;
      }

      try
      {
        using var response = await Http.PostAsync("/api/app/runtime/shutdown", new StringContent("{}", Encoding.UTF8, "application/json"));
      }
      catch (HttpRequestException)
      {
      }

      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
    }

    public async ValueTask DisposeAsync()
    {
      if (!process.HasExited)
      {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
      }

      Http?.Dispose();
      process.Dispose();
    }

    private void Append(string? line)
    {
      if (line is null)
      {
        return;
      }

      lock (gate)
      {
        output.AppendLine(line);
      }

      if (line.StartsWith('{') && line.Contains("sidecar.started", StringComparison.Ordinal))
      {
        using var document = JsonDocument.Parse(line);
        started.TrySetResult(document.RootElement.GetProperty("url").GetString()!);
      }
    }
  }
}

/// <summary>
/// Writes a synthetic library into a migrated library database: one source folder with 2,000
/// folders, one finished import, and per minnex item a file copy with its active revision and the
/// import's discovered file. Capture times spread over 20 years, weighted to recent ones, with
/// date-only, month and year dates and 3% undated; 70% have a position; 5% are videos; 1% are left
/// out; 18% have text read from the photo.
/// </summary>
internal static class SyntheticLibrary
{
  public const string JobId = "job_query_scale";
  public const string SourceFolderId = "source_folder_query_scale";

  public static readonly string[] QueryWords = { "kaffe", "bakeri", "og", "tur", "hytta", "bursdag", "skole", "fjell", "sol", "mat", "ferie", "strand" };

  public static string MinnexItemId(int ordinal) => $"minnex_item_{ordinal:x8}{ordinal * 2654435761L & 0xFFFFFFFF:x8}0000000000000000";

  public static (int Items, int Texts) Write(string databasePath, string sourceRoot, int items)
  {
    Directory.CreateDirectory(sourceRoot);
    File.WriteAllText(Path.Combine(sourceRoot, "library.txt"), "synthetic");
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    connection.Open();
    using (var pragma = connection.CreateCommand())
    {
      pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = OFF; PRAGMA cache_size = -1048576;";
      pragma.ExecuteNonQuery();
    }

    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
      command.ExecuteNonQuery();
      TestLibrarySchema.Apply(command);
      command.CommandText = """
          INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, created_at) VALUES ($id, 'Photos', 'Photos', 1, '[]', '2026-01-01T00:00:00Z');
          INSERT INTO source_folder_locations (source_folder_id, host_id, root_path, file_system, id_reliability, last_connected_at) VALUES ($id, $host, $root, 'ntfs', 'strong', '2026-01-01T00:00:00Z');
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at, completed_at)
          VALUES ($job, 'import', 'Photos', 'completed', '["discovery","metadata_extraction","resolve_metadata"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00Z', '2026-01-01T01:00:00Z');
          INSERT INTO job_source_folders (id, job_id, position, source_folder_id, selected_path, scan_state, created_at) VALUES ('job_source_folder_query_scale', $job, 0, $id, $root, 'scanned', '2026-01-01T00:00:00Z');
          """;
      command.Parameters.AddWithValue("$id", SourceFolderId);
      command.Parameters.AddWithValue("$host", LibraryHost.Id);
      command.Parameters.AddWithValue("$root", Path.GetFullPath(sourceRoot));
      command.Parameters.AddWithValue("$job", JobId);
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    var random = new Random(20260929);
    var texts = 0;
    var vocabulary = Vocabulary(random);
    const int Batch = 50_000;
    for (var first = 1; first <= items; first += Batch)
    {
      using var transaction = connection.BeginTransaction();
      using var item = Prepare(connection, transaction, """
          INSERT INTO minnex_items (ordinal, id, canonical_file_copy_id, shown_revision_id, captured_at, captured_at_precision, latitude, longitude, width, height, aspect_ratio, duration_seconds, mime_type, display_name, file_name, folder, created_at, updated_at)
          VALUES ($ordinal, $id, $copy, $revision, $capturedAt, $precision, $latitude, $longitude, $width, $height, $aspect, $duration, $mime, $name, $fileName, $folder, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
          """);
      using var copy = Prepare(connection, transaction, """
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          VALUES ($copy, $source, $path, $folderKey, $nameKey, $format, $id, 'present', $size, 638000000000000000, $revision, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
          INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at) VALUES ($revision, $copy, 1, 'active', $size, 638000000000000000, '2026-01-01T00:00:00Z');
          INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
          VALUES ($discovered, $job, 'job_source_folder_query_scale', $copy, $revision, 'new', $path, $size, '2026-01-01T00:00:00Z', $format, '2026-01-01T00:00:00Z');
          """);
      using var leftOut = Prepare(connection, transaction, "INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($id, 'change_scale');");
      using var text = connection.CreateCommand();
      text.Transaction = transaction;
      for (var ordinal = first; ordinal < Math.Min(items + 1, first + Batch); ordinal++)
      {
        var id = MinnexItemId(ordinal);
        var video = random.NextDouble() < 0.05;
        var folder = random.Next(2_000);
        var (capturedAt, precision, year) = CaptureTime(random);
        var format = video ? "mp4" : "jpg";
        var folderPath = $"{year?.ToString(CultureInfo.InvariantCulture) ?? "undated"}/folder_{folder:D4}";
        var fileName = $"IMG_{ordinal:D7}";
        var path = $"{folderPath}/{fileName}.{format}";
        var size = video ? 5_000_000L + random.Next(95_000_000) : 200_000L + random.Next(15_000_000);
        var (width, height) = random.Next(4) switch { 0 => (4032, 3024), 1 => (3024, 4032), 2 => (1920, 1080), _ => (2048, 2048) };
        Bind(item,
            ("$ordinal", ordinal), ("$id", id), ("$copy", $"file_copy_{ordinal:x8}"), ("$revision", $"file_copy_revision_{ordinal:x8}"),
            ("$capturedAt", capturedAt), ("$precision", precision),
            ("$latitude", random.NextDouble() < 0.7 ? 58 + random.NextDouble() * 12 : null), ("$longitude", 5 + random.NextDouble() * 25),
            ("$width", width), ("$height", height), ("$aspect", (double)width / height),
            ("$duration", video ? 5 + random.NextDouble() * 120 : null), ("$mime", video ? "video/mp4" : "image/jpeg"),
            ("$name", fileName), ("$fileName", fileName), ("$folder", folderPath));
        item.ExecuteNonQuery();
        Bind(copy,
            ("$copy", $"file_copy_{ordinal:x8}"), ("$source", SourceFolderId), ("$path", path),
            ("$folderKey", folderPath.ToLowerInvariant()), ("$nameKey", $"{fileName}.{format}".ToLowerInvariant()),
            ("$format", format), ("$id", id), ("$size", size), ("$revision", $"file_copy_revision_{ordinal:x8}"), ("$discovered", $"discovered_file_{ordinal:x8}"), ("$job", JobId));
        copy.ExecuteNonQuery();
        if (random.NextDouble() < 0.01)
        {
          Bind(leftOut, ("$id", id));
          leftOut.ExecuteNonQuery();
        }

        if (random.NextDouble() < 0.18)
        {
          var words = Enumerable.Range(0, 4 + random.Next(30)).Select(_ => vocabulary[Zipf(random, vocabulary.Length)]);
          TextInPhotoStore.Upsert(text, new TextInPhotoReading(id, string.Join(' ', words), 0, null, "synthetic", "1", "nb-NO", 1, $"file_copy_revision_{ordinal:x8}", "large", null, "2026-01-01T00:00:00Z"));
          texts++;
        }
      }

      transaction.Commit();
    }

    using (var checkpoint = connection.CreateCommand())
    {
      checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); ANALYZE;";
      checkpoint.ExecuteNonQuery();
    }

    return (items, texts);
  }

  private static (string? Value, string? Precision, int? Year) CaptureTime(Random random)
  {
    var roll = random.NextDouble();
    if (roll < 0.03)
    {
      return (null, null, null);
    }

    // Recent years hold more photos.
    var year = 2026 - (int)Math.Floor(Math.Pow(random.NextDouble(), 1.6) * 20);
    var day = new DateTime(year, 1, 1).AddDays(random.Next(year == 2026 ? 270 : 365));
    if (roll < 0.08)
    {
      return (day.ToString("yyyy-MM-dd'T'00:00:00", CultureInfo.InvariantCulture), "date", year);
    }

    if (roll < 0.09)
    {
      return (day.ToString("yyyy-MM-01'T'00:00:00", CultureInfo.InvariantCulture), "month", year);
    }

    if (roll < 0.095)
    {
      return ($"{year:D4}-01-01T00:00:00", "year", year);
    }

    return (day.AddSeconds(random.Next(86_400)).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), "datetime", year);
  }

  private static string[] Vocabulary(Random random)
  {
    const string letters = "abcdefghijklmnoprstuvyæøå";
    var words = new HashSet<string>(QueryWords, StringComparer.Ordinal);
    while (words.Count < 20_000)
    {
      var length = 2 + random.Next(9);
      words.Add(new string(Enumerable.Range(0, length).Select(_ => letters[random.Next(letters.Length)]).ToArray()));
    }

    return QueryWords.Concat(words.Except(QueryWords)).ToArray();
  }

  private static int Zipf(Random random, int count) => Math.Min(count - 1, (int)(Math.Pow(count, random.NextDouble()) - 1));

  private static SqliteCommand Prepare(SqliteConnection connection, SqliteTransaction transaction, string sql)
  {
    var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    return command;
  }

  private static void Bind(SqliteCommand command, params (string Name, object? Value)[] values)
  {
    command.Parameters.Clear();
    foreach (var (name, value) in values)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }
  }
}
