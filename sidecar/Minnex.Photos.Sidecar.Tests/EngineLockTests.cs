using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Tjalve.Minnex.Storage;

/// <summary>
/// Real engine startup lock handling through Tjalve.Minnex.Storage: a lock naming a live non-Photos program is
/// taken over and kept aside, while a lock held by a live running engine stops a second start.
/// </summary>
internal static class EngineLockTests
{
  public static async Task RunAsync()
  {
    await RealEngineStartTakesOverLockOfLiveNonPhotosProgramAsync();
    await RealEngineStartDoesNotTakeOverLockOfLiveEngineAsync();
  }

  /// <summary>A live program that is not Minnex Photos, for as long as the test needs it.</summary>
  private static Process OtherProgram() => Process.Start(new ProcessStartInfo
  {
    FileName = OperatingSystem.IsWindows() ? "ping" : "sleep",
    Arguments = OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60",
    UseShellExecute = false,
    CreateNoWindow = true,
    RedirectStandardOutput = true,
  }) ?? throw new InvalidOperationException("The non-Photos process did not start.");

  private static async Task RealEngineStartTakesOverLockOfLiveNonPhotosProgramAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var libraryFolder = IntentSidecarProcess.LibraryFolderOf(library.DatabasePath);
    var systemFolder = IntentSidecarProcess.SystemFolderOf(library.DatabasePath);
    var stateFolder = IntentSidecarProcess.StateFolderOf(library.DatabasePath);
    var lockFile = MinnexStorage.AppLockPath(LibraryLocation.AppId, libraryFolder, stateFolder);
    var locksFolder = Path.GetDirectoryName(lockFile)!;
    using var other = OtherProgram();
    IntentSidecarProcess? sidecar = null;
    try
    {
      Directory.CreateDirectory(locksFolder);
      await File.WriteAllTextAsync(lockFile, new JsonObject
      {
        ["app"] = LibraryLocation.AppId,
        ["data"] = Path.GetFullPath(libraryFolder),
        ["pid"] = other.Id,
        ["hostname"] = Dns.GetHostName(),
        ["startedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
      }.ToJsonString() + "\n");

      sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, setAppsDir: false);
      Require(!other.HasExited, "The non-Photos process must still be alive during lock takeover.");

      using var health = await sidecar.Http.GetAsync("/health");
      Require(health.StatusCode == HttpStatusCode.OK, $"The started engine must answer /health; got {health.StatusCode}.");

      Require(File.Exists(lockFile), "The started engine holds the library lock file.");
      var currentLock = JsonNode.Parse(await File.ReadAllTextAsync(lockFile))!.AsObject();
      var holderPid = currentLock["pid"]!.GetValue<int>();
      Require(holderPid != other.Id, $"The library lock must belong to the engine, not the non-Photos pid {other.Id}.");

      var staleFiles = Directory.EnumerateFiles(locksFolder, "*.stale-*").ToArray();
      Require(staleFiles.Length == 1, $"Expected one stale lock kept aside; found {staleFiles.Length}.");
      var staleLock = JsonNode.Parse(await File.ReadAllTextAsync(staleFiles[0]))!.AsObject();
      Require(staleLock["pid"]!.GetValue<int>() == other.Id, "The kept-aside stale lock preserves the replaced pid.");
    }
    finally
    {
      if (sidecar is not null)
      {
        await sidecar.StopAsync();
        sidecar.Dispose();
      }

      if (!other.HasExited)
      {
        other.Kill();
        other.WaitForExit(10_000);
      }

      DeleteIfPresent(systemFolder);
    }
  }

  private static async Task RealEngineStartDoesNotTakeOverLockOfLiveEngineAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var libraryFolder = IntentSidecarProcess.LibraryFolderOf(library.DatabasePath);
    var systemFolder = IntentSidecarProcess.SystemFolderOf(library.DatabasePath);
    var stateFolder = IntentSidecarProcess.StateFolderOf(library.DatabasePath);
    var lockFile = MinnexStorage.AppLockPath(LibraryLocation.AppId, libraryFolder, stateFolder);
    var locksFolder = Path.GetDirectoryName(lockFile)!;
    IntentSidecarProcess? first = null;
    try
    {
      first = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, setAppsDir: false);
      Require(File.Exists(lockFile), "The running engine holds the library lock file.");
      var originalLockText = await File.ReadAllTextAsync(lockFile);
      var originalPid = JsonNode.Parse(originalLockText)!["pid"]!.GetValue<int>();

      var second = await RunEngineAttemptAsync(library.DatabasePath, library.SourceRoot);
      Require(second.ExitCode == 3, $"A second engine start on a locked library must exit 3; got {second.ExitCode}. Output:\n{second.Output}\nError:\n{second.Error}");
      Require(second.Error.Contains("already running", StringComparison.OrdinalIgnoreCase) && second.Error.Contains($"process {originalPid}", StringComparison.Ordinal), $"Expected running-instance lock message naming process {originalPid} on stderr; got: {second.Error}");

      Require(File.Exists(lockFile) && await File.ReadAllTextAsync(lockFile) == originalLockText, "The live engine's lock file must remain unchanged.");
      var staleFiles = Directory.EnumerateFiles(locksFolder, "*.stale-*").ToArray();
      Require(staleFiles.Length == 0, $"A live engine's lock must not be moved aside; found {staleFiles.Length} stale files.");

      using var health = await first.Http.GetAsync("/health");
      Require(health.StatusCode == HttpStatusCode.OK, $"The first engine must keep running; got {health.StatusCode}.");
    }
    finally
    {
      if (first is not null)
      {
        await first.StopAsync();
        first.Dispose();
      }

      DeleteIfPresent(systemFolder);
    }
  }

  private static async Task<(int ExitCode, string Output, string Error)> RunEngineAttemptAsync(string databasePath, string librarySourceRoot)
  {
    var repoRoot = IntentSidecarProcess.RepoRoot();
    var startInfo = new ProcessStartInfo("dotnet")
    {
      WorkingDirectory = repoRoot,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8,
      UseShellExecute = false,
    };
    foreach (var argument in new[] { "run", "--project", "sidecar/Minnex.Photos.Sidecar.TestHost", "--no-build", "--no-restore", "--" })
    {
      startInfo.ArgumentList.Add(argument);
    }

    startInfo.Environment["MINNEX_SIDECAR_URL"] = "http://127.0.0.1:0";
    startInfo.Environment["MINNEX_LIBRARY_SOURCE_ROOT"] = librarySourceRoot;
    IntentSidecarProcess.UseLibrary(startInfo.Environment, databasePath, setAppsDir: false);
    startInfo.Environment.Remove("MINNEX_ENABLE_REFERENCE_STAGES");
    startInfo.Environment["MINNEX_TOOL_MODE"] = "fixture";
    startInfo.Environment["MINNEX_TOOL_FIXTURE_ROOT"] = Path.Combine(repoRoot, "testdata", "fixtures");

    using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The second engine process did not start.");
    var outputTask = process.StandardOutput.ReadToEndAsync();
    var errorTask = process.StandardError.ReadToEndAsync();
    try
    {
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }
    catch (TimeoutException)
    {
      process.Kill(entireProcessTree: true);
      throw new InvalidOperationException("The second engine start did not exit on the locked library.");
    }

    return (process.ExitCode, await outputTask, await errorTask);
  }

  private static void DeleteIfPresent(string folder)
  {
    try
    {
      if (Directory.Exists(folder))
      {
        Directory.Delete(folder, recursive: true);
      }
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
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
