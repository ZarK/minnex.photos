using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

/// <summary>A sidecar process on a free localhost port, for tests of the intent REST routes.</summary>
internal sealed class IntentSidecarProcess : IDisposable
{
  private readonly Process process;
  private readonly StringBuilder output = new();
  private readonly object outputLock = new();
  private readonly TaskCompletionSource<string> started = new(TaskCreationOptions.RunContinuationsAsynchronously);

  private IntentSidecarProcess(Process process)
  {
    this.process = process;
  }

  public HttpClient Http { get; private set; } = null!;

  public int ProcessId => process.Id;

  public string Output
  {
    get
    {
      lock (outputLock)
      {
        return output.ToString();
      }
    }
  }

  /// <summary>
  /// Starts the engine through the test host built next to the tests. With <paramref name="productionTools"/> it runs
  /// the production stages with the installed tools; otherwise the test host's fixture tools.
  /// </summary>
  public static async Task<IntentSidecarProcess> StartAsync(string databasePath, string librarySourceRoot, bool productionTools = false, IReadOnlyDictionary<string, string>? environment = null, bool setAppsDir = true)
  {
    var repoRoot = RepoRoot();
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
    UseLibrary(startInfo.Environment, databasePath, setAppsDir: setAppsDir);
    startInfo.Environment.Remove("MINNEX_ENABLE_REFERENCE_STAGES");
    if (productionTools)
    {
      startInfo.Environment.Remove("MINNEX_TOOL_MODE");
      startInfo.Environment.Remove("MINNEX_TOOL_FIXTURE_ROOT");
    }
    else
    {
      startInfo.Environment["MINNEX_TOOL_MODE"] = "fixture";
      startInfo.Environment["MINNEX_TOOL_FIXTURE_ROOT"] = Path.Combine(repoRoot, "testdata", "fixtures");
    }

    foreach (var (name, value) in environment ?? new Dictionary<string, string>())
    {
      startInfo.Environment[name] = value;
    }

    var sidecar = new IntentSidecarProcess(new Process { StartInfo = startInfo, EnableRaisingEvents = true });
    sidecar.process.OutputDataReceived += (_, args) => sidecar.Append(args.Data);
    sidecar.process.ErrorDataReceived += (_, args) => sidecar.Append(args.Data);
    sidecar.process.Exited += (_, _) => sidecar.started.TrySetException(new InvalidOperationException($"The sidecar exited before it started: {sidecar.Output}"));
    if (!sidecar.process.Start())
    {
      throw new InvalidOperationException("The sidecar did not start.");
    }

    sidecar.process.BeginOutputReadLine();
    sidecar.process.BeginErrorReadLine();
    var url = await sidecar.started.Task.WaitAsync(TimeSpan.FromSeconds(60));
    sidecar.Http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(30) };
    return sidecar;
  }

  public async Task StopAsync()
  {
    if (process.HasExited)
    {
      return;
    }

    try
    {
      using var response = await Http.PostAsJsonAsync("/api/app/runtime/shutdown", new { reason = "intent-tests" });
    }
    catch (HttpRequestException)
    {
    }

    if (!process.WaitForExit(30_000))
    {
      process.Kill(entireProcessTree: true);
    }
  }

  public void Dispose()
  {
    if (!process.HasExited)
    {
      process.Kill(entireProcessTree: true);
      process.WaitForExit(10_000);
    }

    Http?.Dispose();
    process.Dispose();
  }

  /// <summary>
  /// Points an engine at the library of <paramref name="databasePath"/> (MINNEX_PHOTOS_HOME) and keeps everything else
  /// it writes out of the user's own folders: the OS cache, state, log and app record folders go to a folder of the test
  /// library in the temp folder (on macOS, which has no variables for them, through a home folder of its own there, with
  /// the models and maps still read from the user's), and its secrets stay in memory. Makes the library folder, as a user would have it, unless
  /// <paramref name="makeFolder"/> is false.
  /// </summary>
  public static void UseLibrary(IDictionary<string, string?> environment, string databasePath, bool makeFolder = true, bool setAppsDir = true)
  {
    var library = LibraryFolderOf(databasePath);
    var system = SystemFolderOf(databasePath);
    // A library folder named by MINNEX_PHOTOS_HOME must be there: the engine never makes one it was pointed at.
    if (makeFolder)
    {
      Directory.CreateDirectory(library);
    }
    environment[Minnex.Photos.Sidecar.LibraryLocation.HomeVariable] = library;

    // These two move the engine's folders over the ones set below (the machine-local root moves the cache, state and logs).
    environment.Remove("MINNEX_HOME");
    environment.Remove("MINNEX_LOCAL_ROOT");
    if (setAppsDir)
    {
      environment["MINNEX_APPS_DIR"] = Path.Combine(system, "apps");
    }
    else
    {
      environment.Remove("MINNEX_APPS_DIR");
    }
    // The models are read from the user's pack store, which an engine only reads.
    environment["MINNEX_PACKS_DIR"] = PackStoreRoot.Resolve();
    environment["MINNEX_ARCHIVE_HOME"] = Path.Combine(system, "archive");
    environment["LOCALAPPDATA"] = Path.Combine(system, "local");
    environment["XDG_CACHE_HOME"] = Path.Combine(system, "cache");
    environment["XDG_STATE_HOME"] = Path.Combine(system, "state");
    environment["XDG_CONFIG_HOME"] = Path.Combine(system, "config");
    environment["XDG_DATA_HOME"] = Path.Combine(system, "data");
    environment["MINNEX_TEST_CREDENTIALS"] = "memory";
    if (OperatingSystem.IsMacOS())
    {
      // macOS takes the cache, state and log folders from the home folder only, so the test engine gets a home of its own.
      var home = Path.Combine(system, "home");
      Directory.CreateDirectory(home);
      environment["HOME"] = home;
    }
  }

  /// <summary>
  /// The folder that stands for this computer's OS folders for the engine of a test library: in the temp folder, by the
  /// library folder, so nothing of it lands beside the library (which may be in a corpus a test watches).
  /// </summary>
  public static string SystemFolderOf(string databasePath) =>
      Path.Combine(Path.GetTempPath(), "minnex.photos", "os", Minnex.Photos.Sidecar.LibraryFolders.LibraryKey(LibraryFolderOf(databasePath)));

  /// <summary>The default apps folder of an engine started with <see cref="UseLibrary"/> and <c>setAppsDir: false</c>.</summary>
  public static string DefaultAppsFolderOf(string databasePath) => PathsOf(databasePath, setAppsDir: false).Apps;

  /// <summary>The state folder of an engine started with <see cref="UseLibrary"/>.</summary>
  public static string StateFolderOf(string databasePath) => PathsOf(databasePath, setAppsDir: false).State;

  /// <summary>The library's part of the cache folder of an engine that <see cref="UseLibrary"/> pointed at it.</summary>
  public static string CacheFolderOf(string databasePath)
  {
    var paths = PathsOf(databasePath, setAppsDir: true);
    var folders = new Minnex.Photos.Sidecar.LibraryFolders(paths, Tjalve.Minnex.Storage.DataSource.Variable);
    return folders with { CacheKey = Minnex.Photos.Sidecar.LibraryHome.CacheKeyOf(databasePath, folders.Data) } is var keyed ? keyed.LibraryCache : folders.LibraryCache;
  }

  private static Tjalve.Minnex.Storage.MinnexPaths PathsOf(string databasePath, bool setAppsDir)
  {
    var environment = new Dictionary<string, string?>(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    UseLibrary(environment, databasePath, setAppsDir: setAppsDir);
    return Tjalve.Minnex.Storage.MinnexStorage.Paths(new Tjalve.Minnex.Storage.MinnexPathsInput
    {
      App = Minnex.Photos.Sidecar.LibraryLocation.AppId,
      Platform = Tjalve.Minnex.Storage.MinnexStorage.CurrentPlatform,
      Env = environment,
      Home = OperatingSystem.IsMacOS() ? environment["HOME"]! : Tjalve.Minnex.Storage.MinnexStorage.CurrentHome(),
    });
  }

  /// <summary>
  /// The photo library folder of a test library database: the engine opens the library database of the folder it is
  /// given, so the database must have the library database's name.
  /// </summary>
  public static string LibraryFolderOf(string databasePath)
  {
    if (!string.Equals(Path.GetFileName(databasePath), Minnex.Photos.Sidecar.LibraryLocation.DatabaseFileName, StringComparison.Ordinal))
    {
      throw new InvalidOperationException($"A library the engine opens is named {Minnex.Photos.Sidecar.LibraryLocation.DatabaseFileName}; got '{databasePath}'.");
    }

    return Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
  }

  public static string RepoRoot()
  {
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
      if (File.Exists(Path.Combine(directory.FullName, "sidecar", "Minnex.Photos.sln")))
      {
        return directory.FullName;
      }
    }

    throw new InvalidOperationException("The repository root holds sidecar/Minnex.Photos.sln.");
  }

  private void Append(string? line)
  {
    if (line is null)
    {
      return;
    }

    lock (outputLock)
    {
      output.AppendLine(line);
    }

    if (line.StartsWith('{') && line.Contains("sidecar.started", StringComparison.Ordinal))
    {
      using var started = JsonDocument.Parse(line);
      this.started.TrySetResult(started.RootElement.GetProperty("url").GetString()!);
    }
  }
}
