using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Minnex.Photos.Sidecar.Studio;
using Minnex.User.Client;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage.Surfaces;

/// <summary>
/// Hardening of ServiceLauncher and quiet absence behavior for optional companion services:
/// sibling service.json args, AppRecord.Args fallback, rejection of bare runtime interpreters,
/// quiet non-spammy FactsSync when Minnex.User is not installed, and quiet closed Health/Studio links.
/// </summary>
internal static class ServiceLauncherTests
{
  public static async Task RunAsync()
  {
    AppRecordParsesOptionalArgsAndRejectsInvalidArgs();
    RecordCopyReadsSiblingServiceArgsFallsBackToRecordArgsAndRejectsBareInterpreters();
    await FactsSyncKeepsEditsInOutboxAndStaysQuietWhenNotInstalledAsync();
    await AbsentHealthAndStudioDoNotSpamConsoleAsync();
    Console.WriteLine("Service launcher tests passed.");
  }

  private static void AppRecordParsesOptionalArgsAndRejectsInvalidArgs()
  {
    var withArgs = AppRecord.Parse(JsonNode.Parse("""
    {
      "format": "minnex.app/1",
      "app": "user",
      "name": "Minnex.User",
      "kind": "service",
      "version": "0.1.0",
      "executable": "C:\\Program Files\\nodejs\\node.exe",
      "args": ["C:\\Minnex\\user\\dist\\cli.mjs", "--serve"],
      "running": null
    }
    """));
    Require(withArgs.Args is { Count: 2 } && withArgs.Args[0].EndsWith("cli.mjs", StringComparison.Ordinal) && withArgs.Args[1] == "--serve",
        "AppRecord.Parse preserves optional args array.");

    var withoutArgs = AppRecord.Parse(JsonNode.Parse("""
    {
      "format": "minnex.app/1",
      "app": "user",
      "name": "Minnex.User",
      "kind": "service",
      "version": "0.1.0",
      "executable": "/usr/local/bin/minnex-user",
      "running": null
    }
    """));
    Require(withoutArgs.Args is null, "AppRecord.Parse keeps Args null when omitted.");

    var threw = false;
    try
    {
      AppRecord.Parse(JsonNode.Parse("""
      {
        "format": "minnex.app/1",
        "app": "user",
        "name": "Minnex.User",
        "kind": "service",
        "version": "0.1.0",
        "executable": "/usr/local/bin/minnex-user",
        "args": [42],
        "running": null
      }
      """));
    }
    catch (SurfaceException ex) when (ex.Field == "args")
    {
      threw = true;
    }

    Require(threw, "AppRecord.Parse rejects non-string args entries.");
  }

  private static void RecordCopyReadsSiblingServiceArgsFallsBackToRecordArgsAndRejectsBareInterpreters()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex-service-launcher-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      // 1. Bare interpreters without args must return null so an idle REPL is never spawned.
      foreach (var interpreter in new[] { "node", "node.exe", "dotnet", "python", "python3" })
      {
        var dir = Path.Combine(root, "bare-" + interpreter.Replace('.', '_'));
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, interpreter);
        File.WriteAllText(exe, "stub");
        var bareRecord = new AppRecord("user", "Minnex.User", "service", "0.1.0", exe, null, null);
        Require(ServiceLauncher.RecordCopy(bareRecord) is null, $"Bare {interpreter} without args must be rejected.");
      }

      // 2. Bare interpreter WITH AppRecord.Args is accepted and carries record.Args.
      var withArgsDir = Path.Combine(root, "record-args");
      Directory.CreateDirectory(withArgsDir);
      var nodeExe = Path.Combine(withArgsDir, "node.exe");
      File.WriteAllText(nodeExe, "stub");
      var recordWithArgs = new AppRecord("user", "Minnex.User", "service", "0.1.0", nodeExe, null, null, ["dist/server.mjs", "--port", "0"]);
      var copyFromRecord = ServiceLauncher.RecordCopy(recordWithArgs);
      Require(copyFromRecord is not null && copyFromRecord.Args.SequenceEqual(["dist/server.mjs", "--port", "0"]),
          "RecordCopy falls back to AppRecord.Args when sibling service.json is absent.");

      // 3. Sibling service.json args take precedence over AppRecord.Args.
      var siblingDir = Path.Combine(root, "sibling-manifest");
      Directory.CreateDirectory(siblingDir);
      var siblingNode = Path.Combine(siblingDir, "node.exe");
      File.WriteAllText(siblingNode, "stub");
      File.WriteAllText(Path.Combine(siblingDir, "service.json"), """
      {
        "format": "minnex.service/1",
        "app": "user",
        "version": "0.1.0",
        "command": "node.exe",
        "args": ["entry.mjs", "--from-manifest"]
      }
      """);
      var siblingRecord = new AppRecord("user", "Minnex.User", "service", "0.1.0", siblingNode, null, null, ["ignored.mjs"]);
      var copyFromSibling = ServiceLauncher.RecordCopy(siblingRecord);
      Require(copyFromSibling is not null && copyFromSibling.Args.SequenceEqual(["entry.mjs", "--from-manifest"]),
          "RecordCopy reads sibling service.json args first.");

      // 4. Non-interpreter native executable with no args stays launchable.
      var nativeDir = Path.Combine(root, "native");
      Directory.CreateDirectory(nativeDir);
      var nativeExe = Path.Combine(nativeDir, "minnex-user.exe");
      File.WriteAllText(nativeExe, "stub");
      var nativeRecord = new AppRecord("user", "Minnex.User", "service", "0.1.0", nativeExe, null, null);
      var copyFromNative = ServiceLauncher.RecordCopy(nativeRecord);
      Require(copyFromNative is not null && copyFromNative.Args.Count == 0,
          "Dedicated service executable without args remains launchable.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static async Task FactsSyncKeepsEditsInOutboxAndStaysQuietWhenNotInstalledAsync()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex-facts-quiet-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var dbPath = Path.Combine(root, "library.sqlite");
      using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
      {
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode = WAL;";
        cmd.ExecuteNonQuery();
      }

      var logs = new List<string>();
      var pollInterval = TimeSpan.FromMinutes(5);
      await using var sync = new FactsSync(
          () => PipelineSqlite.OpenReadWrite(dbPath),
          UserFacts.CreateSyncOptions(
              appVersion: "0.1.0",
              log: logs.Add,
              poll: pollInterval,
              connect: (_, _) => throw new NodeApiException(503, "unavailable", "user is not installed: no copy in services and no app record with a program.")));

      sync.Save(Hubs.User, new JsonObject { ["op"] = "create", ["kind"] = "place", ["fields"] = new JsonObject { ["name"] = "Cabin" } });
      var first = (await sync.SyncOnceAsync()).Single();
      var second = (await sync.SyncOnceAsync()).Single();
      var status = sync.Status(Hubs.User);

      Require(first.Waiting == 1 && second.Waiting == 1, "Unsent edit stays safely in the local outbox.");
      Require(logs.Count == 0, $"Absent Minnex.User must not spam logs; got: {string.Join(" | ", logs)}");
      Require(status.RetryAt is { } retryAt && retryAt - DateTimeOffset.UtcNow > TimeSpan.FromMinutes(4),
          $"Absent Minnex.User must back off to calm poll interval instead of 1s retry; got retryAt={status.RetryAt}.");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static async Task AbsentHealthAndStudioDoNotSpamConsoleAsync()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex-quiet-peers-" + Guid.NewGuid().ToString("N"));
    var apps = Path.Combine(root, "apps");
    Directory.CreateDirectory(apps);
    try
    {
      // Write stale app records naming a dead PID (closed companion apps).
      var staleRecord = (string app, string name) => $$"""
      {
        "format": "minnex.app/1",
        "app": "{{app}}",
        "name": "{{name}}",
        "kind": "app",
        "version": "0.1.0",
        "executable": "{{Path.Combine(root, app + ".exe").Replace("\\", "\\\\")}}",
        "running": {
          "pid": 999999,
          "startedAt": "2020-01-01T00:00:00.000Z",
          "url": "http://127.0.0.1:45555",
          "tokenFile": "{{Path.Combine(root, "token").Replace("\\", "\\\\")}}"
        }
      }
      """;
      File.WriteAllText(Path.Combine(apps, "health.json"), staleRecord("health", "Minnex.Health"));
      File.WriteAllText(Path.Combine(apps, "studio.json"), staleRecord("studio", "Minnex.Studio"));

      // StudioLink with a closed/stale record returns NotRunning without stderr chatter.
      var stderrCapture = new StringWriter();
      var originalErr = Console.Error;
      try
      {
        Console.SetError(stderrCapture);
        using var studioLink = new StudioLink(apps);
        var threwNotRunning = false;
        try
        {
          await studioLink.CallAsync(api => api.StatusAsync(CancellationToken.None), CancellationToken.None);
        }
        catch (StudioAbsentException ex) when (ex.Absence == StudioAbsence.NotRunning)
        {
          threwNotRunning = true;
        }

        Require(threwNotRunning, "Closed Studio returns StudioAbsence.NotRunning.");
      }
      finally
      {
        Console.SetError(originalErr);
      }

      Require(stderrCapture.ToString().Trim().Length == 0, $"Closed Studio must not spam stderr; got: {stderrCapture}");

      // HealthWorkoutImports with a closed/stale record records Reason silently without stdout chatter.
      var dbPath = Path.Combine(root, "health-quiet.sqlite");
      var boot = DatabaseBootstrap.Run(dbPath, null);
      Require(boot.Ready, "Database bootstrap succeeds for HealthWorkoutImports test.");
      var creation = new PipelineJobCreationService(boot.DatabasePath, PipelineReferenceStages.CreateProductionRegistry());
      var scheduler = new PipelineSchedulerService(boot.DatabasePath, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(Array.Empty<IPipelineStageExecutor>()));
      var stdoutCapture = new StringWriter();
      var originalOut = Console.Out;
      try
      {
        Console.SetOut(stdoutCapture);
        using var healthLink = new HealthLink(apps);
        await using var imports = new HealthWorkoutImports(boot.DatabasePath, healthLink, creation, scheduler);
        var queued = await imports.RunOnceAsync(CancellationToken.None);
        Require(queued == 0 && imports.Reason is { Length: > 0 }, "Closed Health queues nothing and keeps Reason for diagnostics.");
      }
      finally
      {
        Console.SetOut(originalOut);
      }

      Require(stdoutCapture.ToString().Trim().Length == 0, $"Closed Health must not print routine startup chatter; got: {stdoutCapture}");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
