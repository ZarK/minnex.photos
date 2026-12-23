using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// End-to-end verification of POST /api/app/jobs/pause-all, MINNEX_STARTUP_STEP stdout phases,
/// deterministic pause-and-drain on /api/app/runtime/shutdown, and query plans for fast startup/header paths (#360).
/// </summary>
internal static class PauseAllAndLifecycleTests
{
  public static async Task RunAsync()
  {
    VerifyFastHeaderAndPruningQueryPlans();
    await PauseAllRouteStartupStepsAndShutdownDrainAsync();
    Console.WriteLine("Pause-all and lifecycle tests passed.");
  }

  private static void VerifyFastHeaderAndPruningQueryPlans()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "plans.sqlite");
    Require(DatabaseBootstrap.Run(dbPath, null).Ready, "Database bootstrap should succeed.");

    using var conn = PipelineSqlite.OpenRead(dbPath);
    RequireQueryPlanUsesIndexWithoutScan(
        conn,
        "SELECT id, state FROM jobs WHERE state IN ('completed', 'completed_with_errors', 'failed', 'cancelled') AND items_pruned = 0 ORDER BY completed_at ASC, id ASC;",
        "unpruned terminal jobs lookup");
    RequireQueryPlanUsesIndexWithoutScan(
        conn,
        "SELECT id, stage_id, state, completed_at, total_items, completed_items, failed_items, blocked_items FROM job_subtasks WHERE job_id = 'job_1';",
        "fast-header job_subtasks lookup");
    RequireQueryPlanUsesIndexWithoutScan(
        conn,
        "SELECT id, state FROM jobs WHERE state IN ('pending', 'running') ORDER BY created_at ASC, id ASC;",
        "pause-all active jobs lookup");
    RequireQueryPlanUsesIndexWithoutScan(
        conn,
        "SELECT id FROM jobs WHERE state = 'paused' AND control_requested = 'pause' ORDER BY created_at ASC, id ASC;",
        "resume-all paused jobs lookup");
  }

  private static async Task PauseAllRouteStartupStepsAndShutdownDrainAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    using var sidecar = await IntentSidecarProcess.StartAsync(
        library.DatabasePath,
        library.SourceRoot,
        setAppsDir: false,
        environment: new Dictionary<string, string> { ["MINNEX_DISABLE_NETWORK"] = "1" });

    var startupSteps = sidecar.Output
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(line => line.StartsWith("MINNEX_STARTUP_STEP ", StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line["MINNEX_STARTUP_STEP ".Length..])!.AsObject())
        .ToArray();
    Require(startupSteps.Length >= 3, $"Expected at least 3 MINNEX_STARTUP_STEP lines; got {startupSteps.Length}.");
    var phases = startupSteps.Select(step => step["phase"]?.GetValue<string>()).ToArray();
    Require(phases.Contains("library-folder") && phases.Contains("database") && phases.Contains("engine"),
        $"Expected library-folder, database, and engine startup phases; got [{string.Join(", ", phases)}].");

    // Seed one pending job and one running job directly into jobs table so pause-all pauses both.
    using (var conn = PipelineSqlite.OpenReadWrite(library.DatabasePath))
    using (var turn = PipelineSqlite.TakeWriteTurn(library.DatabasePath))
    using (var cmd = conn.CreateCommand())
    {
      cmd.CommandText = """
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, created_at)
          VALUES ('job_http_p1', 'import', 'Pending 1', 'pending', '["discovery"]', '[]', '{"nodes":[],"edges":[],"tiers":[]}', 'standard', '{}', '2026-12-01T10:00:00Z'),
                 ('job_http_r1', 'import', 'Running 1', 'running', '["discovery"]', '[]', '{"nodes":[],"edges":[],"tiers":[]}', 'standard', '{}', '2026-12-01T10:00:01Z');
          """;
      cmd.ExecuteNonQuery();
    }

    // GET /api/app/jobs/pause-all must return 405 with Allow: POST.
    using (var wrongMethod = await sidecar.Http.GetAsync("/api/app/jobs/pause-all"))
    {
      Require(wrongMethod.StatusCode == HttpStatusCode.MethodNotAllowed,
          $"GET /api/app/jobs/pause-all should return 405; got {(int)wrongMethod.StatusCode}.");
    }

    // POST /api/app/jobs/pause-all pauses both jobs in one fast control transaction.
    using (var pauseResponse = await sidecar.Http.PostAsJsonAsync("/api/app/jobs/pause-all", new { }))
    {
      var pauseBody = await pauseResponse.Content.ReadAsStringAsync();
      Require(pauseResponse.StatusCode == HttpStatusCode.OK, $"POST /api/app/jobs/pause-all failed: {(int)pauseResponse.StatusCode} {pauseBody}");
      var payload = JsonNode.Parse(pauseBody)!.AsObject();
      Require(payload["count"]?.GetValue<int>() == 2, $"Expected count=2, got {pauseBody}");
      var ids = payload["pausedJobIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
      Require(ids.SequenceEqual(new[] { "job_http_p1", "job_http_r1" }, StringComparer.Ordinal), $"Unexpected pausedJobIds: {pauseBody}");
    }

    // GET /api/app/jobs/resume-all must return 405 with Allow: POST.
    using (var wrongResumeMethod = await sidecar.Http.GetAsync("/api/app/jobs/resume-all"))
    {
      Require(wrongResumeMethod.StatusCode == HttpStatusCode.MethodNotAllowed,
          $"GET /api/app/jobs/resume-all should return 405; got {(int)wrongResumeMethod.StatusCode}.");
    }

    // POST /api/app/jobs/resume-all resumes both paused jobs in one fast control transaction.
    using (var resumeResponse = await sidecar.Http.PostAsJsonAsync("/api/app/jobs/resume-all", new { }))
    {
      var resumeBody = await resumeResponse.Content.ReadAsStringAsync();
      Require(resumeResponse.StatusCode == HttpStatusCode.OK, $"POST /api/app/jobs/resume-all failed: {(int)resumeResponse.StatusCode} {resumeBody}");
      var payload = JsonNode.Parse(resumeBody)!.AsObject();
      Require(payload["count"]?.GetValue<int>() == 2, $"Expected count=2, got {resumeBody}");
      var ids = payload["resumedJobIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
      Require(ids.SequenceEqual(new[] { "job_http_p1", "job_http_r1" }, StringComparer.Ordinal), $"Unexpected resumedJobIds: {resumeBody}");
    }

    // OpenAPI JSON and YAML expose POST /jobs/resume-all.
    var openApiJson = JsonNode.Parse(await sidecar.Http.GetStringAsync("/api/app/openapi.json"))!.AsObject();
    Require(openApiJson["paths"]?["/jobs/resume-all"]?["post"] is not null, "OpenAPI JSON should include POST /jobs/resume-all.");
    var openApiYaml = await sidecar.Http.GetStringAsync("/api/app/openapi.yaml");
    Require(openApiYaml.Contains("  /jobs/resume-all:", StringComparison.Ordinal), "OpenAPI YAML should include /jobs/resume-all.");

    // Seed another pending job to verify /api/app/runtime/shutdown pauses active jobs before stopping and checkpoints WAL.
    using (var conn = PipelineSqlite.OpenReadWrite(library.DatabasePath))
    using (var turn = PipelineSqlite.TakeWriteTurn(library.DatabasePath))
    using (var cmd = conn.CreateCommand())
    {
      cmd.CommandText = """
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, created_at)
          VALUES ('job_http_shutdown', 'import', 'Active at quit', 'pending', '["discovery"]', '[]', '{"nodes":[],"edges":[],"tiers":[]}', 'standard', '{}', '2026-12-01T10:00:02Z');
          """;
      cmd.ExecuteNonQuery();
    }

    await sidecar.StopAsync();

    using (var verify = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = library.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
    {
      verify.Open();
      using var cmd = verify.CreateCommand();
      cmd.CommandText = "SELECT state FROM jobs WHERE id = 'job_http_shutdown';";
      var state = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
      Require(state == "paused", $"Job active at shutdown must be paused before exit; got '{state}'.");
    }

    Require(PipelineSqlite.WalBytes(library.DatabasePath) == 0,
        $"Clean shutdown must fold the WAL to 0 bytes; got {PipelineSqlite.WalBytes(library.DatabasePath)}.");
  }

  private static void RequireQueryPlanUsesIndexWithoutScan(SqliteConnection connection, string sql, string label)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    var details = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      details.Add(reader.GetString(3));
    }

    var plan = string.Join(" | ", details);
    Require(details.Count > 0, $"Expected query plan rows for {label}.");
    Require(!details.Any(line => line.StartsWith("SCAN ", StringComparison.Ordinal)),
        $"Query plan for {label} must not perform a full-table SCAN; got: {plan}");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class TempDir : IDisposable
  {
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex-pauseall-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
      SqliteConnection.ClearAllPools();
      try { Directory.Delete(Path, recursive: true); } catch { }
    }
  }
}
