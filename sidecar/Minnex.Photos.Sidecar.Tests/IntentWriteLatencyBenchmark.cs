using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

/// <summary>
/// How long a user intent write takes to be acknowledged, measured as the HTTP round trip to a
/// running sidecar: first with the engine idle, then while it imports a corpus with every
/// production stage. The requirement is 50 ms at the 95th percentile, also during an import.
/// </summary>
/// <remarks>
/// Run with MINNEX_SIDECAR_TEST_FILTER=intent-latency. MINNEX_INTENT_LATENCY_CORPUS names the folder
/// to import (default: the owner corpus); MINNEX_INTENT_LATENCY_IMPORT_SECONDS caps the import
/// (default 900 s), after which the job is cancelled. The installed exiftool, ffprobe, ffmpeg and
/// ImageMagick are used, as in production.
/// </remarks>
internal static class IntentWriteLatencyBenchmark
{
  private const int IdleSamples = 300;
  private const int WarmUpSamples = 30;
  private static readonly TimeSpan Requirement = TimeSpan.FromMilliseconds(50);
  private static readonly string[] RunningStates = { "creating", "pending", "running", "paused", "resuming", "cancelling" };

  public static async Task RunAsync()
  {
    var repoRoot = IntentSidecarProcess.RepoRoot();
    var corpus = Environment.GetEnvironmentVariable("MINNEX_INTENT_LATENCY_CORPUS")
        ?? Path.Combine(repoRoot, "testdata", "corpora", "realworld", "photos");
    var importCap = TimeSpan.FromSeconds(int.Parse(Environment.GetEnvironmentVariable("MINNEX_INTENT_LATENCY_IMPORT_SECONDS") ?? "900", CultureInfo.InvariantCulture));
    var files = Directory.EnumerateFiles(corpus, "*", SearchOption.AllDirectories).Count();
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-latency", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    using var sidecar = await IntentSidecarProcess.StartAsync(Path.Combine(root, "db", Minnex.Photos.Sidecar.LibraryLocation.DatabaseFileName), corpus, productionTools: true);
    try
    {
      var writes = await Writes.CreateAsync(sidecar.Http);
      for (var index = 0; index < WarmUpSamples; index++)
      {
        await writes.NextAsync();
      }

      var idle = new List<double>();
      for (var index = 0; index < IdleSamples; index++)
      {
        idle.Add(await writes.NextAsync());
        await Task.Delay(10);
      }

      var jobId = await StartImportAsync(sidecar.Http, corpus);
      var importClock = Stopwatch.StartNew();
      var during = new List<double>();
      var state = "pending";
      var polled = Stopwatch.StartNew();
      while (RunningStates.Contains(state) && importClock.Elapsed < importCap)
      {
        during.Add(await writes.NextAsync());
        await Task.Delay(40);
        if (polled.Elapsed > TimeSpan.FromSeconds(1))
        {
          state = await JobStateAsync(sidecar.Http, jobId);
          polled.Restart();
        }
      }

      var importTime = importClock.Elapsed;
      var walPath = Path.Combine(root, "db", "minnex.sqlite-wal");
      var walMegabytes = File.Exists(walPath) ? new FileInfo(walPath).Length / 1_048_576.0 : 0;
      if (RunningStates.Contains(state))
      {
        using var cancel = await sidecar.Http.PatchAsync($"/api/app/jobs/{jobId}/cancel", null);
        state = $"cancelled after {importCap.TotalSeconds:F0} s";
      }

      var (completed, total) = await JobCountsAsync(sidecar.Http, jobId);
      Console.WriteLine($"Intent write acknowledgement, HTTP round trip on localhost:");
      Console.WriteLine($"  idle:   {Describe(idle)}");
      Console.WriteLine($"  import: {Describe(during)}");
      Console.WriteLine($"  import of {files} files from {Path.GetFileName(corpus)}: {state} in {importTime.TotalSeconds:F1} s, {completed} of {total} stage items done; WAL file {walMegabytes:F1} MB.");
      Require(during.Count >= 20, $"The import should last long enough to measure; it gave {during.Count} samples.");
      Require(Percentile(idle, 0.95) <= Requirement.TotalMilliseconds, $"An idle write should be acknowledged within 50 ms at the 95th percentile: {Describe(idle)}.");
      Require(Percentile(during, 0.95) <= Requirement.TotalMilliseconds, $"A write during an import should be acknowledged within 50 ms at the 95th percentile: {Describe(during)}.");
    }
    catch (Exception exception) when (exception is not InvalidOperationException)
    {
      throw new InvalidOperationException($"{exception.Message}\nSidecar output:\n{Tail(sidecar.Output)}", exception);
    }
    finally
    {
      await sidecar.StopAsync();
    }

    TestFileSystem.DeleteDirectoryWithRetry(root);
  }

  private static async Task<string> StartImportAsync(HttpClient http, string corpus)
  {
    using var response = await http.PostAsJsonAsync("/api/app/jobs", new
    {
      type = "import",
      name = "Intent write latency",
      stages = new[] { "discovery", "metadata_extraction", "resolve_metadata", "fingerprint", "generate_thumbnails" },
      profile = "standard",
      jobParams = new
      {
        sourceFolders = new[] { corpus },
        scanOptions = new { followSymlinks = true, includeHidden = false },
      },
    });
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The import job should start: {body}");
    using var created = JsonDocument.Parse(body);
    return created.RootElement.GetProperty("jobId").GetString()!;
  }

  private static async Task<string> JobStateAsync(HttpClient http, string jobId)
  {
    using var document = JsonDocument.Parse(await http.GetStringAsync($"/api/app/jobs/{jobId}"));
    return document.RootElement.GetProperty("job").GetProperty("state").GetString()!;
  }

  private static async Task<(long Completed, long Total)> JobCountsAsync(HttpClient http, string jobId)
  {
    using var document = JsonDocument.Parse(await http.GetStringAsync($"/api/app/jobs/{jobId}"));
    var counts = document.RootElement.GetProperty("job").GetProperty("counts");
    return (counts.GetProperty("completedItems").GetInt64(), counts.GetProperty("totalItems").GetInt64());
  }

  private static string Describe(IReadOnlyList<double> samples) => samples.Count == 0
      ? "no samples"
      : $"n={samples.Count}, p50={Percentile(samples, 0.5):F1} ms, p95={Percentile(samples, 0.95):F1} ms, p99={Percentile(samples, 0.99):F1} ms, max={samples.Max():F1} ms";

  private static double Percentile(IReadOnlyList<double> samples, double quantile)
  {
    var sorted = samples.Order().ToArray();
    var index = (int)Math.Ceiling(quantile * sorted.Length) - 1;
    return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
  }

  private static string Tail(string output) => output.Length <= 8_000 ? output : output[^8_000..];

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);

  /// <summary>A cycle of small user decisions: renaming a person and an album, a relationship and a library setting.</summary>
  private sealed class Writes
  {
    private readonly HttpClient http;
    private readonly string anna;
    private readonly string ben;
    private readonly string album;
    private int next;

    private Writes(HttpClient http, string anna, string ben, string album)
    {
      this.http = http;
      this.anna = anna;
      this.ben = ben;
      this.album = album;
    }

    public static async Task<Writes> CreateAsync(HttpClient http)
    {
      var anna = await CreatedAsync(http, "people.create", new { surface = "people_page", payload = new { name = "Anna" } }, "personId");
      var ben = await CreatedAsync(http, "people.create", new { surface = "people_page", payload = new { name = "Ben" } }, "personId");
      var album = await CreatedAsync(http, "albums.create", new { surface = "albums", payload = new { name = "Latency", kind = "smart" } }, "albumId");
      return new Writes(http, anna, ben, album);
    }

    /// <summary>Sends the next decision and returns its round trip in milliseconds.</summary>
    public async Task<double> NextAsync()
    {
      var index = next++;
      var (command, body) = (index % 4) switch
      {
        0 => ("people.update", (object)new { targets = new[] { anna }, surface = "person_page", payload = new { name = $"Anna {index}" } }),
        1 => ("links.add", new { targets = new[] { anna, ben }, surface = "person_page", payload = new { kind = index % 8 == 1 ? "friend" : "colleague" } }),
        2 => ("albums.update", new { targets = new[] { album }, surface = "albums", payload = new { name = $"Latency {index}" } }),
        _ => ("settings.set", new { surface = "sensitive_filter", payload = new { key = "sensitive.flagged", value = index % 8 == 3 ? "blur" : "hide" } }),
      };
      var clock = Stopwatch.StartNew();
      using var response = await http.PostAsJsonAsync($"/api/app/intent/{command}", body);
      var text = await response.Content.ReadAsStringAsync();
      var elapsed = clock.Elapsed.TotalMilliseconds;
      Require(response.IsSuccessStatusCode, $"{command} should succeed: {text}");
      return elapsed;
    }

    private static async Task<string> CreatedAsync(HttpClient http, string command, object body, string name)
    {
      using var response = await http.PostAsJsonAsync($"/api/app/intent/{command}", body);
      var text = await response.Content.ReadAsStringAsync();
      Require(response.IsSuccessStatusCode, $"{command} should succeed: {text}");
      using var document = JsonDocument.Parse(text);
      return document.RootElement.GetProperty("created").GetProperty(name).GetString()!;
    }
  }
}
