using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Tjalve.Minnex.Storage;

/// <summary>
/// Where the library is, by the storage contract of minnex.core: ~/Minnex/Photos unless --data, MINNEX_PHOTOS_HOME,
/// MINNEX_HOME or locations.json names another folder; the previews, the facets view, the text vectors and the map
/// indexes in the OS cache folder; and nothing of the library ever in the system temp folder.
/// </summary>
internal static class LibraryLocationTests
{
  public static async Task RunAsync(string repoRoot)
  {
    TheDefaultLibraryIsInMinnexPhotos();
    TheOptionAndTheVariablesNameTheLibraryFolder();
    ANewLibraryFolderSaysWhatItIs();
    AChosenLibraryFolderThatIsMissingStopsTheEngine();
    TheCacheIsTheOsCacheAndEachLibraryHasItsOwn();
    CopiesOfALibraryEachHaveTheirOwnCachePart();
    AMoveThatStoppedIsTakenUpAgain();
    ATestEngineKeepsToItsScratchFolders();
    TheScansLeaveMinnexFoldersOut();
    ALibraryFolderIsNeverTheTempFolder();
    TheEngineSaysWhereTheLibraryIsBeforeItStarts(repoRoot);
    await DeletingDefaultLibraryFolderStartsFreshAndSweepsOrphanCacheAsync(repoRoot);
    AMissingCustomDataFolderExitsWithCode2AndWritesStructuredLine(repoRoot);
    OrphanCacheSweepPreservesActiveLockedSymlinkedAndSharedFolders();
    await TheEngineKeepsTheLibraryWhereItIsToldAndNothingInTempAsync();
    await OneEngineRunsPerLibraryFolderAsync();
    await PreviewsMoveToTheCacheAndBackAsync();
    Console.WriteLine("Library location tests passed.");
  }

  private static MinnexPathsInput Input(string home, Dictionary<string, string?>? env = null, string? flag = null) => new()
  {
    App = LibraryLocation.AppId,
    Platform = MinnexStorage.CurrentPlatform,
    Env = env ?? new Dictionary<string, string?>(),
    Home = home,
    Flag = flag,
  };

  private static void TheDefaultLibraryIsInMinnexPhotos()
  {
    var home = Path.Combine(Path.GetTempPath(), "minnex-home-" + Guid.NewGuid().ToString("N"));
    var result = LibraryLocation.Resolve(Input(home));
    var library = result.Folders!;
    Require(library.Source == DataSource.Default, "Without a setting the library is the default one.");
    Require(library.Data == Path.Combine(home, "Minnex", "Photos"), $"The default library is ~/Minnex/Photos; got {library.Data}.");
    Require(library.DatabasePath == Path.Combine(home, "Minnex", "Photos", "minnex.photos.sqlite"), $"The library database is minnex.photos.sqlite in the library folder; got {library.DatabasePath}.");
    Require(result.Notices.Count == 0, "No notices on default resolution.");
  }

  private static void TheOptionAndTheVariablesNameTheLibraryFolder()
  {
    var home = Path.Combine(Path.GetTempPath(), "minnex-home-" + Guid.NewGuid().ToString("N"));
    var chosen = Path.Combine(Path.GetTempPath(), "My Library");
    var byVariable = LibraryLocation.Resolve(Input(home, new() { [LibraryLocation.HomeVariable] = chosen + Path.DirectorySeparatorChar })).Folders!;
    Require(byVariable.Source == DataSource.Variable && byVariable.Data == chosen, $"MINNEX_PHOTOS_HOME names the library folder; got {byVariable.Data}.");
    var minnexHome = Path.Combine(Path.GetTempPath(), "minnex-dev");
    var byMinnexHome = LibraryLocation.Resolve(Input(home, new() { ["MINNEX_HOME"] = minnexHome })).Folders!;
    Require(byMinnexHome.Source == DataSource.MinnexHome && byMinnexHome.Data == Path.Combine(minnexHome, "Photos"), $"MINNEX_HOME holds the library in Photos; got {byMinnexHome.Data}.");
    var flag = Path.Combine(Path.GetTempPath(), "Flag Library");
    var byOption = LibraryLocation.Resolve(Input(home, new() { [LibraryLocation.HomeVariable] = chosen }, flag)).Folders!;
    Require(byOption.Source == DataSource.Flag && byOption.Data == flag, $"--data comes before the variables; got {byOption.Data}.");
    var relative = LibraryLocation.Resolve(Input(home, new() { [LibraryLocation.HomeVariable] = "Library" }));
    Require(relative.Folders is null && relative.Problem!.Contains(LibraryLocation.HomeVariable, StringComparison.Ordinal), $"A library folder that is not a full path is refused and named; got {relative.Problem}.");
  }

  private static void ANewLibraryFolderSaysWhatItIs()
  {
    var home = NewFolder("minnex-home-");
    try
    {
      var env = new Dictionary<string, string?> { ["LOCALAPPDATA"] = Path.Combine(home, "local"), ["XDG_STATE_HOME"] = Path.Combine(home, "state"), ["XDG_CACHE_HOME"] = Path.Combine(home, "cache") };
      var library = LibraryLocation.Resolve(Input(home, env)).Folders!;
      LibraryLocation.Prepare(library);
      var readme = Path.Combine(library.Data, "README.txt");
      Require(File.ReadAllText(readme) == LibraryLocation.Readme.ReplaceLineEndings(), "A new library folder says what it is in README.txt.");
      Require(LibraryLocation.Readme.Contains("Back up this folder", StringComparison.Ordinal) && LibraryLocation.Readme.Contains("Your photos are not in here", StringComparison.Ordinal), "The README says what to back up and that the photos are elsewhere.");
      Require(File.Exists(Path.Combine(home, "Minnex", "README.txt")), "The Minnex folder says what it is too.");

      File.WriteAllText(readme, "my own notes");
      LibraryLocation.Prepare(library);
      Require(File.ReadAllText(readme) == "my own notes", "A README the folder has is kept.");
    }
    finally
    {
      Directory.Delete(home, recursive: true);
    }
  }

  private static void AChosenLibraryFolderThatIsMissingStopsTheEngine()
  {
    var home = NewFolder("minnex-home-");
    try
    {
      var env = new Dictionary<string, string?> { [LibraryLocation.HomeVariable] = Path.Combine(home, "Unplugged", "Photos"), ["LOCALAPPDATA"] = Path.Combine(home, "local"), ["XDG_STATE_HOME"] = Path.Combine(home, "state") };
      var library = LibraryLocation.Resolve(Input(home, env)).Folders!;
      try
      {
        LibraryLocation.Prepare(library);
        throw new InvalidOperationException("A chosen library folder that is missing must not be made.");
      }
      catch (DataFolderException ex)
      {
        Require(ex.Code == "missing" && !Directory.Exists(library.Data), $"The engine stops, and makes no empty folder in its place; got {ex.Code}.");
      }
    }
    finally
    {
      Directory.Delete(home, recursive: true);
    }
  }

  private static void TheCacheIsTheOsCacheAndEachLibraryHasItsOwn()
  {
    var home = Path.Combine(Path.GetTempPath(), "minnex-home-" + Guid.NewGuid().ToString("N"));
    var first = LibraryLocation.Resolve(Input(home)).Folders!;
    var second = LibraryLocation.Resolve(Input(home, new() { [LibraryLocation.HomeVariable] = Path.Combine(home, "Other") })).Folders!;
    Require(first.Paths.Cache == second.Paths.Cache && !first.Paths.Cache.StartsWith(first.Data, StringComparison.Ordinal), $"The cache folder is the OS cache folder of Minnex Photos, outside the library; got {first.Paths.Cache}.");
    if (OperatingSystem.IsWindows())
    {
      Require(first.Paths.Cache == Path.Combine(home, "AppData", "Local", "Minnex", "Photos", "Cache"), $"On Windows the cache is %LOCALAPPDATA%\\Minnex\\Photos\\Cache; got {first.Paths.Cache}.");
    }

    Require(first.LibraryCache != second.LibraryCache && Path.GetDirectoryName(first.LibraryCache) == first.Paths.Cache, "Each library has its own part of the cache folder.");
    Require((first with { CacheKey = LibraryFolders.LibraryKey(Path.Combine(home, "Before")) }).LibraryCache == Path.Combine(first.Paths.Cache, "library-" + LibraryFolders.LibraryKey(Path.Combine(home, "Before"))), "A library that keeps its cache key keeps its part of the cache wherever its folder is.");
    Require(first.TextVectors == Path.Combine(first.Paths.Cache, "text-vectors") && first.GeodataIndex == Path.Combine(first.Paths.Cache, "geodata-index"), "The text vectors and map indexes serve every library from the cache folder.");
  }

  private static void TheScansLeaveMinnexFoldersOut()
  {
    var root = NewFolder("minnex-scan-");
    try
    {
      var minnex = Path.Combine(root, "Minnex");
      Directory.CreateDirectory(Path.Combine(minnex, "Studio"));
      Directory.CreateDirectory(Path.Combine(root, "Holiday"));
      File.Copy(Path.Combine(IntentSidecarProcess.RepoRoot(), "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000540502.jpg"), Path.Combine(minnex, "Studio", "made.jpg"));
      File.Copy(Path.Combine(IntentSidecarProcess.RepoRoot(), "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000350148.jpg"), Path.Combine(root, "Holiday", "beach.jpg"));
      var options = new DiscoveryWalkOptions(SkippedFolders: new[] { minnex });
      var found = new DiscoveryFileWalker().Walk(root, options).Where(e => e.File is not null).Select(e => e.File!.RelativePath.Replace('\\', '/')).ToArray();
      Require(found.SequenceEqual(new[] { "Holiday/beach.jpg" }), $"A scan of a folder that holds the Minnex folder leaves it out; got {string.Join(", ", found)}.");
      var inside = new DiscoveryFileWalker().Walk(Path.Combine(minnex, "Studio"), options).ToArray();
      Require(inside.Length == 1 && inside[0].Warning?.WarningType == "minnex_folder", "A scan of a Minnex folder itself finds nothing and says why.");
      Require(MinnexFolders.Holding(Path.Combine(root, "MinnexOther"), new[] { minnex }) is null, "A folder whose name only starts like a Minnex folder is scanned.");
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ALibraryFolderIsNeverTheTempFolder()
  {
    var root = Path.GetPathRoot(Environment.CurrentDirectory)!;
    try
    {
      var folder = LibraryFiles.Folder(root);
      throw new InvalidOperationException($"A library database without a folder must not get one; got '{folder}'.");
    }
    catch (ArgumentException)
    {
    }

    var geodata = GeodataOptions.Of(() => new GeodataFolders());
    Require(geodata.IndexRoot == Path.Combine(LibraryLocation.CacheFolder, "geodata-index"), $"The map indexes are in the cache folder of Minnex Photos; got '{geodata.IndexRoot}'.");
  }

  /// <summary>The engine's runtime contract names the library folder it would open, without making it.</summary>
  private static void TheEngineSaysWhereTheLibraryIsBeforeItStarts(string repoRoot)
  {
    var chosen = Path.Combine(NewFolder("minnex-contract-"), "Library");
    try
    {
      var startInfo = SidecarStartInfo(repoRoot, "--runtime-contract");
      startInfo.Environment["MINNEX_SIDECAR_URL"] = "http://127.0.0.1:44741";
      startInfo.Environment[LibraryLocation.HomeVariable] = chosen;
      var (exitCode, stdout, stderr) = Run(startInfo);
      Require(exitCode == 0, $"The runtime contract is printed; got {exitCode}.\n{stdout}\n{stderr}");
      using var contract = JsonDocument.Parse(stdout);
      Require(contract.RootElement.GetProperty("libraryFolder").GetString() == chosen, $"The runtime contract names the library folder; got {stdout}.");
      Require(!Directory.Exists(chosen), "Printing the runtime contract makes no library.");
    }
    finally
    {
      Directory.Delete(Path.GetDirectoryName(chosen)!, recursive: true);
    }
  }

  /// <summary>
  /// NFR-42: deleting the default or MINNEX_HOME Photos folder starts a fresh empty library without data-folders.json,
  /// assigns a fresh random 16-hex cache key, sweeps the deleted library's orphaned cache folder in the background,
  /// and keeps State (weather and detailed-maps), Packs, text-vectors, and geodata-index intact.
  /// </summary>
  private static async Task DeletingDefaultLibraryFolderStartsFreshAndSweepsOrphanCacheAsync(string repoRoot)
  {
    var root = NewFolder("minnex-default-reset-");
    try
    {
      var minnexHome = Path.Combine(root, "minnex-home");
      var localRoot = Path.Combine(root, "local-root");
      var archiveHome = Path.Combine(root, "archive-home");
      var appsDir = Path.Combine(root, "apps");
      var packsDir = Path.Combine(root, "packs");
      var localAppData = Path.Combine(root, "local");
      var xdgState = Path.Combine(root, "state");
      var xdgCache = Path.Combine(root, "cache");
      var env = new Dictionary<string, string?>
      {
        ["MINNEX_HOME"] = minnexHome,
        ["MINNEX_LOCAL_ROOT"] = localRoot,
        ["MINNEX_ARCHIVE_HOME"] = archiveHome,
        ["MINNEX_APPS_DIR"] = appsDir,
        ["MINNEX_PACKS_DIR"] = packsDir,
        ["LOCALAPPDATA"] = localAppData,
        ["XDG_STATE_HOME"] = xdgState,
        ["XDG_CACHE_HOME"] = xdgCache,
      };
      var resolved = LibraryLocation.Resolve(Input(root, env)).Folders!;
      LibraryLocation.Prepare(resolved);
      Require(Directory.Exists(resolved.Data), "Initial prepare creates the MINNEX_HOME Photos folder.");
      Require(!File.Exists(Path.Combine(resolved.Paths.State, "data-folders.json")), "data-folders.json is retired and never written.");

      // Seed State (weather + detailed-maps), Packs, and shared cache folders that must survive a reset.
      Directory.CreateDirectory(resolved.Paths.State);
      Directory.CreateDirectory(resolved.DetailedMaps);
      Directory.CreateDirectory(resolved.Paths.Packs);
      Directory.CreateDirectory(resolved.TextVectors);
      Directory.CreateDirectory(resolved.GeodataIndex);
      var weatherFile = Path.Combine(resolved.Paths.State, "weather-days.sqlite");
      var detailedMapFile = Path.Combine(resolved.DetailedMaps, "cell.pmtiles");
      var packFile = Path.Combine(resolved.Paths.Packs, "pack.bin");
      var vectorFile = Path.Combine(resolved.TextVectors, "vec.bin");
      var geodataFile = Path.Combine(resolved.GeodataIndex, "idx.bin");
      File.WriteAllText(weatherFile, "weather");
      File.WriteAllText(detailedMapFile, "map");
      File.WriteAllText(packFile, "pack");
      File.WriteAllText(vectorFile, "vec");
      File.WriteAllText(geodataFile, "idx");

      // Create the first real database and start LibraryHome to assign a random 16-hex cache key.
      var dbPath = resolved.DatabasePath;
      var bootstrap1 = DatabaseBootstrap.Run(dbPath, null);
      Require(bootstrap1.Ready, $"First DB bootstrap must succeed: {bootstrap1.ErrorMessage}");
      var firstHome = LibraryHome.Start(resolved, bootstrap1.DatabasePath);
      var firstCache = firstHome.Folders.LibraryCache;
      var firstKey = firstHome.Folders.CacheKey!;
      Require(LibraryHome.IsValidCacheKey(firstKey), $"First cache key must be 16 lowercase hex chars; got '{firstKey}'.");
      var firstOwner = LibraryHome.ReadOwnerRecord(firstCache);
      Require(firstOwner is not null && string.Equals(firstOwner.Folder, resolved.Data, HostPaths.Comparison) && firstOwner.CacheKey == firstKey,
          "library-folder.txt records both the owning library folder and the 16-hex cache key.");
      Directory.CreateDirectory(Path.Combine(firstCache, "thumbnails", "aa"));
      File.WriteAllText(Path.Combine(firstCache, "thumbnails", "aa", "old_small.jpg"), "old-thumb");

      // Delete the library folder on purpose (simulating deleting ~/Minnex/Photos).
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(resolved.Data);
      Require(!Directory.Exists(resolved.Data), "Deleted default library folder must be absent before restart.");

      // Recreate via Prepare + DatabaseBootstrap + LibraryHome.Start (no error, no data-folders.json, new random cache key).
      LibraryLocation.Prepare(resolved);
      Require(Directory.Exists(resolved.Data), "Deleting a default/MINNEX_HOME library folder recreates it cleanly on restart.");
      Require(!File.Exists(Path.Combine(resolved.Paths.State, "data-folders.json")), "Restarting after reset still writes zero data-folders.json.");
      var bootstrap2 = DatabaseBootstrap.Run(dbPath, null);
      Require(bootstrap2.Ready, $"Second DB bootstrap must succeed: {bootstrap2.ErrorMessage}");
      var secondHome = LibraryHome.Start(resolved, bootstrap2.DatabasePath);
      var secondKey = secondHome.Folders.CacheKey!;
      var secondCache = secondHome.Folders.LibraryCache;
      Require(LibraryHome.IsValidCacheKey(secondKey) && secondKey != firstKey,
          $"Recreated library at the same path gets a fresh random cache key; first={firstKey}, second={secondKey}.");

      // Sweep removes the orphaned old cache directory and preserves all active/shared folders.
      var swept = await secondHome.SweepOrphanedCachesAsync();
      Require(swept.Any(path => string.Equals(path, firstCache, HostPaths.Comparison)), $"Orphaned cache {firstCache} must be swept.");
      Require(!Directory.Exists(firstCache), "Orphaned cache directory from deleted library is removed.");
      Require(Directory.Exists(secondCache), "New library cache directory stays intact.");
      Require(File.ReadAllText(weatherFile) == "weather", "State weather survives reset and sweep.");
      Require(File.ReadAllText(detailedMapFile) == "map", "State detailed-maps survive reset and sweep.");
      Require(File.ReadAllText(packFile) == "pack", "Packs survive reset and sweep.");
      Require(File.ReadAllText(vectorFile) == "vec", "Cache/text-vectors survives sweep.");
      Require(File.ReadAllText(geodataFile) == "idx", "Cache/geodata-index survives sweep.");
    }
    finally
    {
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  /// <summary>
  /// NFR-42: a missing custom data folder (MINNEX_PHOTOS_HOME, --data, or locations.json) stops the engine with exit
  /// code 2, creates no folder, and writes a parsable <c>MINNEX_DATA_FOLDER</c> JSON line; a file at the data path
  /// reports <c>not-a-folder</c>.
  /// </summary>
  private static void AMissingCustomDataFolderExitsWithCode2AndWritesStructuredLine(string repoRoot)
  {
    var root = NewFolder("minnex-missing-data-");
    try
    {
      var customFolder = Path.Combine(root, "CustomDrive", "Photos");
      var localRoot = Path.Combine(root, "local-root");
      var archiveHome = Path.Combine(root, "archive-home");
      var appsDir = Path.Combine(root, "apps");
      var packsDir = Path.Combine(root, "packs");
      var localAppData = Path.Combine(root, "local");
      var xdgState = Path.Combine(root, "state");
      var xdgCache = Path.Combine(root, "cache");
      var xdgConfig = Path.Combine(root, "config");

      ProcessStartInfo MakeStartInfo(string? customEnv = null, string? flagArg = null)
      {
        var startInfo = flagArg is null ? SidecarStartInfo(repoRoot) : SidecarStartInfo(repoRoot, "--data", flagArg);
        startInfo.Environment["MINNEX_SIDECAR_URL"] = "http://127.0.0.1:0";
        startInfo.Environment["MINNEX_LOCAL_ROOT"] = localRoot;
        startInfo.Environment["MINNEX_ARCHIVE_HOME"] = archiveHome;
        startInfo.Environment["MINNEX_APPS_DIR"] = appsDir;
        startInfo.Environment["MINNEX_PACKS_DIR"] = packsDir;
        startInfo.Environment["LOCALAPPDATA"] = localAppData;
        startInfo.Environment["XDG_STATE_HOME"] = xdgState;
        startInfo.Environment["XDG_CACHE_HOME"] = xdgCache;
        startInfo.Environment["XDG_CONFIG_HOME"] = xdgConfig;
        startInfo.Environment["HOME"] = root;
        startInfo.Environment["USERPROFILE"] = root;
        startInfo.Environment.Remove("MINNEX_HOME");
        if (customEnv is not null)
        {
          startInfo.Environment[LibraryLocation.HomeVariable] = customEnv;
        }
        else
        {
          startInfo.Environment.Remove(LibraryLocation.HomeVariable);
        }

        startInfo.Environment.Remove("MINNEX_LIBRARY_SOURCE_ROOT");
        return startInfo;
      }

      // Missing MINNEX_PHOTOS_HOME exits 2 with code 'missing'.
      var (exitCode, _, stderr) = Run(MakeStartInfo(customEnv: customFolder));
      Require(exitCode == 2, $"Missing MINNEX_PHOTOS_HOME data folder must exit with code 2; got {exitCode}.\n{stderr}");
      Require(!Directory.Exists(customFolder), "Without the user's choice, the engine must not create the missing custom folder.");
      var marker = stderr.Split('\n').Select(line => line.Trim()).SingleOrDefault(line => line.StartsWith("MINNEX_DATA_FOLDER ", StringComparison.Ordinal));
      Require(marker is not null, $"Stderr must contain one MINNEX_DATA_FOLDER structured line.\n{stderr}");
      using (var parsed = JsonDocument.Parse(marker!["MINNEX_DATA_FOLDER ".Length..]))
      {
        Require(parsed.RootElement.GetProperty("code").GetString() == "missing", $"Expected code 'missing'; got {marker}.");
        Require(string.Equals(parsed.RootElement.GetProperty("folder").GetString(), customFolder, HostPaths.Comparison), $"Expected folder '{customFolder}'; got {marker}.");
      }

      // Missing --data flag exits 2 with code 'missing'.
      var flagFolder = Path.Combine(root, "FlagDrive", "Photos");
      var (flagExit, _, flagStderr) = Run(MakeStartInfo(flagArg: flagFolder));
      Require(flagExit == 2 && !Directory.Exists(flagFolder), $"Missing --data folder must exit 2 without creating folder; got {flagExit}.\n{flagStderr}");
      var flagMarker = flagStderr.Split('\n').Select(line => line.Trim()).SingleOrDefault(line => line.StartsWith("MINNEX_DATA_FOLDER ", StringComparison.Ordinal));
      Require(flagMarker is not null && flagMarker.Contains("\"missing\"", StringComparison.Ordinal), $"Missing --data must emit missing marker.\n{flagStderr}");

      // Missing locations.json custom folder exits 2 with code 'missing'.
      var locFolder = Path.Combine(root, "LocationsDrive", "Photos");
      var locEnv = new Dictionary<string, string?>
      {
        ["LOCALAPPDATA"] = localAppData,
        ["XDG_CONFIG_HOME"] = xdgConfig,
      };
      var locPath = MinnexStorage.LocationsFilePath(MinnexStorage.CurrentPlatform, locEnv, root);
      LocationsFile.SetAppLocations(locPath, LibraryLocation.AppId, data: locFolder);
      var (locExit, _, locStderr) = Run(MakeStartInfo());
      Require(locExit == 2 && !Directory.Exists(locFolder), $"Missing locations.json folder must exit 2 without creating folder; got {locExit}.\n{locStderr}");
      var locMarker = locStderr.Split('\n').Select(line => line.Trim()).SingleOrDefault(line => line.StartsWith("MINNEX_DATA_FOLDER ", StringComparison.Ordinal));
      Require(locMarker is not null && locMarker.Contains("\"missing\"", StringComparison.Ordinal), $"Missing locations.json must emit missing marker.\n{locStderr}");

      // A plain file at the data folder path exits 2 with code 'not-a-folder'.
      Directory.CreateDirectory(Path.GetDirectoryName(customFolder)!);
      File.WriteAllText(customFolder, "not a directory");
      var (notFolderExit, _, notFolderStderr) = Run(MakeStartInfo(customEnv: customFolder));
      Require(notFolderExit == 2, $"Data path that is a file must exit with code 2; got {notFolderExit}.\n{notFolderStderr}");
      var notFolderMarker = notFolderStderr.Split('\n').Select(line => line.Trim()).SingleOrDefault(line => line.StartsWith("MINNEX_DATA_FOLDER ", StringComparison.Ordinal));
      Require(notFolderMarker is not null, $"Stderr must contain MINNEX_DATA_FOLDER for not-a-folder.\n{notFolderStderr}");
      using (var parsed = JsonDocument.Parse(notFolderMarker!["MINNEX_DATA_FOLDER ".Length..]))
      {
        Require(parsed.RootElement.GetProperty("code").GetString() == "not-a-folder", $"Expected code 'not-a-folder'; got {notFolderMarker}.");
        Require(string.Equals(parsed.RootElement.GetProperty("folder").GetString(), customFolder, HostPaths.Comparison), $"Expected folder '{customFolder}'; got {notFolderMarker}.");
      }
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  /// <summary>
  /// Negative cases for orphan cache sweeping: another live/existing library's cache, a locked library's cache,
  /// unowned/traversal/mismatched cache folders, and shared folders are never deleted.
  /// </summary>
  private static void OrphanCacheSweepPreservesActiveLockedSymlinkedAndSharedFolders()
  {
    var root = NewFolder("minnex-sweep-neg-");
    try
    {
      var localRoot = Path.Combine(root, "local");
      var envBase = new Dictionary<string, string?>
      {
        ["MINNEX_LOCAL_ROOT"] = localRoot,
        ["LOCALAPPDATA"] = localRoot,
        ["XDG_STATE_HOME"] = Path.Combine(localRoot, "state"),
        ["XDG_CACHE_HOME"] = Path.Combine(localRoot, "cache"),
      };

      // Active library A (running the sweep).
      var folderA = Path.Combine(root, "LibraryA");
      Directory.CreateDirectory(folderA);
      var resolvedA = LibraryLocation.Resolve(Input(root, new(envBase) { [LibraryLocation.HomeVariable] = folderA })).Folders!;
      var bootA = DatabaseBootstrap.Run(resolvedA.DatabasePath, null);
      Require(bootA.Ready, "Library A bootstraps.");
      var homeA = LibraryHome.Start(resolvedA, bootA.DatabasePath);

      // Existing sibling library B whose database still matches its own cache key.
      var folderB = Path.Combine(root, "LibraryB");
      Directory.CreateDirectory(folderB);
      var resolvedB = LibraryLocation.Resolve(Input(root, new(envBase) { [LibraryLocation.HomeVariable] = folderB })).Folders!;
      var bootB = DatabaseBootstrap.Run(resolvedB.DatabasePath, null);
      Require(bootB.Ready, "Library B bootstraps.");
      var homeB = LibraryHome.Start(resolvedB, bootB.DatabasePath);
      File.WriteAllText(Path.Combine(homeB.Folders.LibraryCache, "keep.txt"), "b");

      // Locked library C (no database file yet, but holds an active app lock in the current process).
      var folderC = Path.Combine(root, "LibraryC");
      Directory.CreateDirectory(folderC);
      var keyC = "cccccccccccccccc";
      var cacheC = Path.Combine(homeA.Folders.Paths.Cache, $"library-{keyC}");
      Directory.CreateDirectory(cacheC);
      File.WriteAllText(Path.Combine(cacheC, LibraryHome.OwnerFileName), folderC + Environment.NewLine + keyC + Environment.NewLine);
      using var lockC = MinnexStorage.AcquireAppLock(LibraryLocation.AppId, folderC, homeA.Folders.Paths.State);

      // Unowned cache folder (no library-folder.txt) and traversal/mismatched owner file.
      var unownedCache = Path.Combine(homeA.Folders.Paths.Cache, "library-1111111111111111");
      Directory.CreateDirectory(unownedCache);
      var traversalCache = Path.Combine(homeA.Folders.Paths.Cache, "library-2222222222222222");
      Directory.CreateDirectory(traversalCache);
      File.WriteAllText(Path.Combine(traversalCache, LibraryHome.OwnerFileName), Path.Combine(root, "..", "escape") + Environment.NewLine);

      // Deleted library D cache (valid orphan: owner folder has no database and is not locked).
      var folderD = Path.Combine(root, "DeletedLibraryD");
      var keyD = "dddddddddddddddd";
      var cacheD = Path.Combine(homeA.Folders.Paths.Cache, $"library-{keyD}");
      Directory.CreateDirectory(cacheD);
      File.WriteAllText(Path.Combine(cacheD, LibraryHome.OwnerFileName), folderD + Environment.NewLine + keyD + Environment.NewLine);
      File.WriteAllText(Path.Combine(cacheD, "stale.jpg"), "orphan");

      // Stale cache for Library B with an old key (owner exists, holds DB with different files.cacheKey).
      var oldKeyB = "bbbbbbbbbbbbbbbb";
      var staleCacheB = Path.Combine(homeA.Folders.Paths.Cache, $"library-{oldKeyB}");
      Directory.CreateDirectory(staleCacheB);
      File.WriteAllText(Path.Combine(staleCacheB, LibraryHome.OwnerFileName), folderB + Environment.NewLine + oldKeyB + Environment.NewLine);

      var swept = LibraryHome.SweepOrphanedCaches(homeA.Folders);

      Require(!Directory.Exists(cacheD), "Deleted library's orphaned cache is swept.");
      Require(!Directory.Exists(staleCacheB), "Previous cache for recreated library with different files.cacheKey is swept.");
      Require(swept.Count == 2, $"Expected exactly 2 swept directories; got {swept.Count}: {string.Join(", ", swept)}.");
      Require(Directory.Exists(homeA.Folders.LibraryCache), "Active library A cache is preserved.");
      Require(Directory.Exists(homeB.Folders.LibraryCache) && File.Exists(Path.Combine(homeB.Folders.LibraryCache, "keep.txt")), "Existing sibling library B cache is preserved.");
      Require(Directory.Exists(cacheC), "Locked library C cache is preserved.");
      Require(Directory.Exists(unownedCache), "Unowned cache without library-folder.txt is preserved.");
      Require(Directory.Exists(traversalCache), "Cache with invalid traversal path in library-folder.txt is preserved.");
    }
    finally
    {
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static async Task TheEngineKeepsTheLibraryWhereItIsToldAndNothingInTempAsync()
  {
    var temp = NewFolder("minnex-temp-");
    var library = NewFolder("minnex-library-");
    var source = NewFolder("minnex-source-");
    try
    {
      var databasePath = Path.Combine(library, LibraryLocation.DatabaseFileName);
      string cache;
      using (var sidecar = await IntentSidecarProcess.StartAsync(databasePath, source, environment: TempEnvironment(temp)))
      {
        var ready = await sidecar.Http.GetStringAsync("/api/app/ready");
        Require(ready.Contains("\"ready\":true", StringComparison.Ordinal), $"The engine opens the library it is told to; got {ready}.");
        Require(ready.Contains(JsonSerializer.Serialize(library), StringComparison.Ordinal), $"The engine names the library folder; got {ready}.");
        Require(sidecar.Output.Contains("\"event\":\"library.location\"", StringComparison.Ordinal), $"The engine says where the library is when it starts; got {sidecar.Output}.");
        var folders = await sidecar.Http.GetFromJsonAsync<JsonElement>("/api/app/library-folders");
        Require(folders.GetProperty("library").GetString() == library && folders.GetProperty("source").GetString() == "variable", $"The engine says where the library is and what chose it; got {folders}.");
        cache = folders.GetProperty("cache").GetString()!;
        Require(cache.StartsWith(IntentSidecarProcess.SystemFolderOf(databasePath), StringComparison.Ordinal) && Path.GetFileName(cache).StartsWith("library-", StringComparison.Ordinal), $"The library's cache is in the OS cache folder; got {cache}.");
        Require(folders.GetProperty("previews").GetString() == Path.Combine(cache, "thumbnails") && !folders.GetProperty("previewsInLibrary").GetBoolean(), $"The previews are in the cache by default; got {folders}.");
        await sidecar.StopAsync();
      }

      Require(File.Exists(databasePath), "The library database is in the library folder.");
      Require(File.Exists(Path.Combine(cache, "minnex.photos.facets.sqlite")) && !File.Exists(Path.Combine(library, "minnex.photos.facets.sqlite")), "The facets the filters read are in the cache folder, not in the library.");
      Require(File.Exists(Path.Combine(Path.GetDirectoryName(cache)!, "CACHEDIR.TAG")), "The cache folder is marked as a cache for backup tools.");
      Require(File.Exists(Path.Combine(library, "README.txt")), "A new library folder says what it is.");
      RequireNoLibraryFiles(temp);
    }
    finally
    {
      Directory.Delete(temp, recursive: true);
      Directory.Delete(library, recursive: true);
      Directory.Delete(source, recursive: true);
    }
  }

  /// <summary>
  /// Two copies of one library carry one cache key; the copy takes a part of the cache folder of its own while the
  /// library it was copied from is there, so an undo in one never deletes the other's previews. A moved library keeps
  /// the part of the folder it left.
  /// </summary>
  private static void CopiesOfALibraryEachHaveTheirOwnCachePart()
  {
    var home = NewFolder("minnex-home-");
    try
    {
      LibraryFolders Library(string name, bool withDatabase = true)
      {
        var folder = Path.Combine(home, name);
        Directory.CreateDirectory(folder);
        if (withDatabase)
        {
          File.WriteAllBytes(Path.Combine(folder, LibraryLocation.DatabaseFileName), Array.Empty<byte>());
        }

        return LibraryLocation.Resolve(Input(home, new() { [LibraryLocation.HomeVariable] = folder })).Folders!;
      }

      string Database(LibraryFolders folders) => Path.Combine(folders.Data, LibraryLocation.DatabaseFileName);
      var original = Library("Original");
      var copy = Library("Copy");
      var key = LibraryFolders.LibraryKey(original.Data);
      Require(LibraryHome.ClaimCachePart(original, key, Database(original)) == key, "A library takes the part of the cache folder its key names.");
      var originalOwner = LibraryHome.ReadOwnerRecord(Path.Combine(original.Paths.Cache, $"library-{key}"));
      Require(originalOwner is not null && originalOwner.Folder == original.Data && originalOwner.CacheKey == key,
          $"The part records both the library folder and cache key it belongs to; got {originalOwner}.");
      var moves = new List<string>();
      var copyKey = LibraryHome.ClaimCachePart(copy, key, Database(copy), moves);
      Require(copyKey != key && copyKey.Length == 16, "A copy that carries the key of the library it was copied from takes a part of its own while that library is there.");
      Require(moves.Any(move => move.Contains(original.Data, StringComparison.Ordinal)), $"The engine says why; got {string.Join(" | ", moves)}.");
      Require(LibraryHome.ClaimCachePart(original, key, Database(original)) == key && LibraryHome.ClaimCachePart(copy, copyKey, Database(copy)) == copyKey, "Each keeps its own part at the next start.");

      var left = Library("Left", withDatabase: false);
      var leftKey = LibraryFolders.LibraryKey(left.Data);
      Require(LibraryHome.ClaimCachePart(left, leftKey, Database(left)) == leftKey, "A library takes the part of its folder.");
      var moved = Library("Moved");
      Require(LibraryHome.ClaimCachePart(moved, leftKey, Database(moved)) == leftKey, "A moved library keeps the part of the folder it left, which holds no library now.");
      var movedOwner = LibraryHome.ReadOwnerRecord(Path.Combine(left.Paths.Cache, $"library-{leftKey}"));
      Require(movedOwner is not null && movedOwner.Folder == moved.Data && movedOwner.CacheKey == leftKey, "The part then records the folder and key of the library it belongs to now.");
    }
    finally
    {
      Directory.Delete(home, recursive: true);
    }
  }

  /// <summary>
  /// A preview move that copies (to another drive) and stopped part-way left its copy beside the new place; the next
  /// start copies what is missing, gives the copy the new place's name, and removes the old folder.
  /// </summary>
  private static void AMoveThatStoppedIsTakenUpAgain()
  {
    var home = NewFolder("minnex-home-");
    var skipped = MinnexFolders.Skipped;
    try
    {
      var library = Path.Combine(home, "Library");
      var previews = Path.Combine(library, "thumbnails", "ab");
      Directory.CreateDirectory(previews);
      var database = Path.Combine(library, LibraryLocation.DatabaseFileName);
      File.WriteAllBytes(database, Array.Empty<byte>());
      File.WriteAllText(Path.Combine(previews, "x_small.jpg"), "x-preview");
      File.WriteAllText(Path.Combine(previews, "y_small.jpg"), "y-preview");
      var folders = LibraryLocation.Resolve(Input(home, new() { [LibraryLocation.HomeVariable] = library })).Folders!;
      var cache = (folders with { CacheKey = LibraryFolders.LibraryKey(library) }).LibraryCache;
      var copying = Path.Combine(cache, "thumbnails" + LibraryHome.CopyingSuffix, "ab");
      Directory.CreateDirectory(copying);
      File.WriteAllText(Path.Combine(copying, "x_small.jpg"), "x-pre");

      var started = LibraryHome.Start(folders, database);

      Require(started.Folders.LibraryCache == cache, $"The library keeps its part of the cache folder; got {started.Folders.LibraryCache}.");
      Require(File.ReadAllText(Path.Combine(cache, "thumbnails", "ab", "x_small.jpg")) == "x-preview" && File.ReadAllText(Path.Combine(cache, "thumbnails", "ab", "y_small.jpg")) == "y-preview", "The copy is finished: every preview is whole in the new place.");
      Require(!Directory.Exists(Path.Combine(cache, "thumbnails" + LibraryHome.CopyingSuffix)) && !Directory.Exists(Path.Combine(library, "thumbnails")), "The copy took the new place's name and the old folder is gone.");
      Require(started.Moves.Any(move => move.Contains("2 files copied", StringComparison.Ordinal)), $"The engine says what it copied; got {string.Join(" | ", started.Moves)}.");
    }
    finally
    {
      MinnexFolders.Skip(skipped);
      Directory.Delete(home, recursive: true);
    }
  }

  /// <summary>
  /// The environment of a test engine puts its cache, state, log, app record and pack folders in its scratch folder on
  /// every OS (on macOS through a home folder of its own), never in the user's.
  /// </summary>
  private static void ATestEngineKeepsToItsScratchFolders()
  {
    var library = Path.Combine(Path.GetTempPath(), "minnex-library-" + Guid.NewGuid().ToString("N"));
    var databasePath = Path.Combine(library, LibraryLocation.DatabaseFileName);
    var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    IntentSidecarProcess.UseLibrary(environment, databasePath, makeFolder: false);
    var paths = MinnexStorage.Paths(new MinnexPathsInput
    {
      App = LibraryLocation.AppId,
      Platform = MinnexStorage.CurrentPlatform,
      Env = environment,
      Home = OperatingSystem.IsMacOS() ? environment["HOME"]! : MinnexStorage.CurrentHome(),
    });
    var scratch = IntentSidecarProcess.SystemFolderOf(databasePath) + Path.DirectorySeparatorChar;
    foreach (var (name, folder) in new[] { ("cache", paths.Cache), ("state", paths.State), ("logs", paths.Logs), ("apps", paths.Apps) })
    {
      Require(folder.StartsWith(scratch, HostPaths.Comparison), $"A test engine's {name} folder is in its scratch folder {scratch}; got {folder}.");
    }

    Require(paths.Data == library, $"The test library is the folder MINNEX_PHOTOS_HOME names; got {paths.Data}.");
    if (OperatingSystem.IsMacOS())
    {
    }
  }

  private static async Task OneEngineRunsPerLibraryFolderAsync()
  {
    var library = NewFolder("minnex-library-");
    var source = NewFolder("minnex-source-");
    try
    {
      var databasePath = Path.Combine(library, LibraryLocation.DatabaseFileName);
      using var first = await IntentSidecarProcess.StartAsync(databasePath, source);
      try
      {
        using var second = await IntentSidecarProcess.StartAsync(databasePath, source);
        throw new InvalidOperationException("A second engine on the same library folder must not start.");
      }
      catch (InvalidOperationException ex) when (ex.Message.Contains("already running with the data folder", StringComparison.Ordinal))
      {
      }

      await first.StopAsync();
    }
    finally
    {
      Directory.Delete(library, recursive: true);
      Directory.Delete(source, recursive: true);
    }
  }

  /// <summary>
  /// Previews an earlier engine kept in the library folder move to the cache at the next start, and back into the
  /// library folder when this computer keeps them there; the stored paths find them in both places.
  /// </summary>
  private static async Task PreviewsMoveToTheCacheAndBackAsync()
  {
    var library = NewFolder("minnex-library-");
    var source = NewFolder("minnex-source-");
    try
    {
      var databasePath = Path.Combine(library, LibraryLocation.DatabaseFileName);
      var old = Path.Combine(library, "thumbnails", "ab", "file_copy_revision_ab12_small.jpg");
      Directory.CreateDirectory(Path.GetDirectoryName(old)!);
      File.WriteAllText(old, "preview");
      File.WriteAllText(Path.Combine(library, "minnex.photos.facets.sqlite"), string.Empty);
      string cache;
      using (var sidecar = await IntentSidecarProcess.StartAsync(databasePath, source))
      {
        cache = (await sidecar.Http.GetFromJsonAsync<JsonElement>("/api/app/library-folders")).GetProperty("cache").GetString()!;
        Require(sidecar.Output.Contains("Moved the previews", StringComparison.Ordinal), $"The engine says that it moved the previews; got {sidecar.Output}.");
        using var set = await sidecar.Http.PostAsJsonAsync("/api/app/intent/settings.set", new { payload = new { key = IntentSettings.PreviewsInLibrary, value = true }, surface = "settings" });
        Require(set.IsSuccessStatusCode, $"This computer can keep the previews in the library folder; got {(int)set.StatusCode} {await set.Content.ReadAsStringAsync()}.");
        var after = await sidecar.Http.GetFromJsonAsync<JsonElement>("/api/app/library-folders");
        Require(!after.GetProperty("previewsInLibrary").GetBoolean() && after.GetProperty("previewsInLibraryNextStart").GetBoolean(), $"The setting takes effect at the next start; got {after}.");
        await sidecar.StopAsync();
      }

      Require(File.Exists(Path.Combine(cache, "thumbnails", "ab", "file_copy_revision_ab12_small.jpg")) && !Directory.Exists(Path.Combine(library, "thumbnails")), "The previews moved from the library folder to the cache.");
      Require(!File.Exists(Path.Combine(library, "minnex.photos.facets.sqlite")), "The facets view moved out of the library folder.");
      using (var sidecar = await IntentSidecarProcess.StartAsync(databasePath, source))
      {
        var folders = await sidecar.Http.GetFromJsonAsync<JsonElement>("/api/app/library-folders");
        Require(folders.GetProperty("previewsInLibrary").GetBoolean() && folders.GetProperty("previews").GetString() == Path.Combine(library, "thumbnails"), $"With the setting on, the previews are in the library folder; got {folders}.");
        await sidecar.StopAsync();
      }

      Require(File.ReadAllText(Path.Combine(library, "thumbnails", "ab", "file_copy_revision_ab12_small.jpg")) == "preview" && !Directory.Exists(Path.Combine(cache, "thumbnails")), "The previews moved back into the library folder.");
    }
    finally
    {
      Directory.Delete(library, recursive: true);
      Directory.Delete(source, recursive: true);
    }
  }

  /// <summary>No library database, facets database or preview anywhere in <paramref name="temp"/>.</summary>
  private static void RequireNoLibraryFiles(string temp)
  {
    var found = Directory.EnumerateFileSystemEntries(temp, "*", SearchOption.AllDirectories)
        .Where(path => path.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
            || path.Contains(".sqlite-", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).Equals("thumbnails", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).Equals("minnex.photos", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    Require(found.Length == 0, $"Nothing of the library is in the temp folder; found {string.Join(", ", found)}.");
  }

  private static ProcessStartInfo SidecarStartInfo(string repoRoot, params string[] arguments)
  {
    var startInfo = new ProcessStartInfo("dotnet")
    {
      WorkingDirectory = repoRoot,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var argument in new[] { "run", "--project", "sidecar/Minnex.Photos.Sidecar", "--no-build", "--no-restore", "--" }.Concat(arguments))
    {
      startInfo.ArgumentList.Add(argument);
    }

    return startInfo;
  }

  private static (int ExitCode, string Stdout, string Stderr) Run(ProcessStartInfo startInfo)
  {
    using var process = Process.Start(startInfo)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    if (!process.WaitForExit(60_000))
    {
      process.Kill(entireProcessTree: true);
      throw new InvalidOperationException("The engine did not exit within a minute.");
    }

    Task.WaitAll(stdout, stderr);
    return (process.ExitCode, stdout.Result, stderr.Result);
  }

  /// <summary>The system temp folder of the engine process, as each platform reads it.</summary>
  private static Dictionary<string, string> TempEnvironment(string temp) => new()
  {
    ["TMP"] = temp,
    ["TEMP"] = temp,
    ["TMPDIR"] = temp,
  };

  private static bool IsInTemp(string path)
  {
    var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    return Path.GetFullPath(path).StartsWith(temp + Path.DirectorySeparatorChar, HostPaths.Comparison);
  }

  private static string NewFolder(string prefix)
  {
    var folder = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    return folder;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
