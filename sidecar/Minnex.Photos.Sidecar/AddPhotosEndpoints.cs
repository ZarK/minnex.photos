using System.Collections.Concurrent;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>The body of a folder look: the folder on the engine's computer.</summary>
internal sealed record FolderLookRequest(string? Path);

/// <summary>
/// The body of an import from the Add photos sheet: the folders, whether services on the internet may be asked, and
/// how hard the computer works (<c>gently</c>, <c>normal</c> or <c>fast</c>).
/// </summary>
internal sealed record AddPhotosRequest(
    IReadOnlyList<string>? Folders,
    bool Online = false,
    string? TimeZone = null,
    string? Speed = null,
    bool? ImportAlbums = null,
    bool? ImportFavorites = null);

/// <summary>The body of a live speed change on a running import (<c>gently</c>, <c>normal</c> or <c>fast</c>).</summary>
internal sealed record ImportSpeedRequest(string? Speed);

/// <summary>
/// What a quick look at one folder found, from file names and sizes alone: its photos and videos, its workout
/// files and location histories, how many of its files the library already has, and how many it could not open.
/// <paramref name="Samples"/> photos of it can be shown small. <paramref name="Partial"/> says the look stopped at its
/// limit in time or files before the folder was through: the counts are at least what it found.
/// </summary>
internal sealed record FolderLook(
    string LookId,
    string Path,
    string Name,
    int Photos,
    int Videos,
    long Bytes,
    int Workouts,
    int LocationHistories,
    long AlreadyHere,
    int Unreadable,
    int Samples,
    bool Partial = false);

/// <summary>
/// The routes of the Add photos sheet: a quick look at a folder (<c>POST /api/app/folders/look</c>), a few of its
/// photos small (<c>GET /api/app/folders/look/{lookId}/samples/{index}</c>), the kinds of files an import takes in
/// (<c>GET /api/app/formats</c>), and the import of chosen folders (<c>POST /api/app/imports</c>), which runs every
/// stage this computer can run. Only the stages that ask services on the internet wait for the user's yes.
/// </summary>
internal static class AddPhotosEndpoints
{
  /// <summary>How many photos of a folder a look keeps to show.</summary>
  public const int SampleCount = 5;

  /// <summary>The side of a sample picture, in pixels.</summary>
  public const int SampleSide = 240;

  /// <summary>How many looks keep their samples; the oldest are forgotten first.</summary>
  private const int LooksKept = 64;

  /// <summary>How long a look goes on through a folder before it tells what it has found so far.</summary>
  public static readonly TimeSpan LookBudget = TimeSpan.FromSeconds(5);

  /// <summary>How many files a look goes through before it tells what it has found so far.</summary>
  public const int LookMostFiles = 200_000;

  /// <summary>Files smaller than this are icons and the like, never shown as a sample.</summary>
  private const long SmallestSample = 20 * 1024;

  /// <summary>The photo files whose small picture a look can make at once (shrink on load).</summary>
  private static readonly string[] SampleExtensions = [".jpg", ".jpeg", ".png", ".webp"];

  private static readonly ConcurrentDictionary<string, string[]> SamplesOfLooks = new(StringComparer.Ordinal);
  private static readonly ConcurrentQueue<string> LookOrder = new();

  public static IEndpointRouteBuilder MapAddPhotos(this IEndpointRouteBuilder app, string databasePath)
  {
    var catalog = MediaFormatCatalog.CreateDefault();

    app.MapPost("/api/app/folders/look", async (HttpContext context, FolderLookRequest request) =>
    {
      if (string.IsNullOrWhiteSpace(request.Path))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "A folder path is required.");
      }

      var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Path));
      if (!Directory.Exists(full))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "folder_not_found", "That folder does not exist on the engine's computer.");
      }

      try
      {
        var look = await Task.Run(() => Look(full, databasePath, catalog, context.RequestAborted), context.RequestAborted);
        return Results.Json(look);
      }
      catch (UnauthorizedAccessException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status403Forbidden, "folder_access_denied", "The engine may not read that folder.");
      }
    });

    app.MapMethods("/api/app/folders/look/{lookId}/samples/{index:int}", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string lookId, int index) =>
    {
      if (!SamplesOfLooks.TryGetValue(lookId, out var samples) || index < 0 || index >= samples.Length)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", "That sample is not known.");
      }

      try
      {
        LibvipsRuntime.EnsureConfigured();
        using var picture = Image.Thumbnail(samples[index], SampleSide, height: SampleSide, crop: Enums.Interesting.Centre);
        var bytes = picture.JpegsaveBuffer(q: 78, keep: Enums.ForeignKeep.None);
        context.Response.Headers.CacheControl = "private, max-age=3600";
        return Results.Bytes(bytes, "image/jpeg");
      }
      catch (Exception ex) when (ex is VipsException or IOException or UnauthorizedAccessException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status422UnprocessableEntity, "sample_unreadable", "That photo could not be shown.");
      }
    });

    app.MapMethods("/api/app/formats", new[] { HttpMethods.Get, HttpMethods.Head }, () => Results.Json(new
    {
      media = catalog.Entries
          .Where(entry => entry.DiscoverableByDiscovery)
          .Select(entry => new
          {
            entry.Label,
            kind = entry.Kind == MediaFormatKind.Video ? "video" : "photo",
            extensions = entry.IntakeExtensions,
          }),
      workouts = WorkoutSources,
      locations = LocationSources,
    }));

    app.MapPost("/api/app/imports", (HttpContext context, AddPhotosRequest request) =>
    {
      var folders = (request.Folders ?? Array.Empty<string>())
          .Where(folder => !string.IsNullOrWhiteSpace(folder))
          .Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
          .Distinct(HostPaths.Comparer)
          .ToArray();
      if (folders.Length == 0)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "Choose at least one folder.");
      }

      if (folders.FirstOrDefault(folder => !Directory.Exists(folder)) is { } missing)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "folder_not_found", $"The folder '{missing}' does not exist on the engine's computer.");
      }

      if (ProfileOf(request.Speed) is not { } profile)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "How hard the computer works is gently, normal or fast.");
      }

      var (jobId, stages) = StartImport(context.RequestServices, folders, request.Online, profile, request.TimeZone, ImportName(folders), request.ImportAlbums, request.ImportFavorites);
      return Results.Json(new { jobId, stages = stages.Select(stage => stage.Value) }, statusCode: StatusCodes.Status201Created);
    });

    app.MapPatch("/api/app/imports/{jobId}/speed", (HttpContext context, PipelineSchedulerService scheduler, string jobId, ImportSpeedRequest? request) =>
    {
      if (string.IsNullOrWhiteSpace(request?.Speed) || ProfileOf(request.Speed) is not { } profile)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "How hard the computer works is gently, normal or fast.");
      }

      var updated = scheduler.SetJobSpeed(jobId, profile);
      return Results.Json(new { jobId = updated.JobId, speed = updated.Speed, profile = updated.Profile });
    });

    return app;
  }

  /// <summary>An import of the folders that does everything this computer can.</summary>
  private static (string JobId, IReadOnlyList<StageId> Stages) StartImport(IServiceProvider services, IReadOnlyList<string> folders, bool online, string profile, string? timeZone, string name, bool? importAlbums = null, bool? importFavorites = null, bool retryUnfinished = true, bool watchScan = false)
  {
    var scheduler = services.GetRequiredService<PipelineSchedulerService>();
    var creationService = services.GetRequiredService<PipelineJobCreationService>();
    var (stages, gates) = Everything(services.GetRequiredService<IStageRegistry>(), services.GetRequiredService<IStageAvailabilityProvider>(), online);
    var jobParams = new Dictionary<string, object?>
    {
      ["sourceFolders"] = folders,
      ["fileFilters"] = new Dictionary<string, object>(),
      ["scanOptions"] = new Dictionary<string, object> { ["followSymlinks"] = true, ["includeHidden"] = false, ["retryUnfinished"] = retryUnfinished },
      ["timeZone"] = timeZone,
    };
    if (watchScan)
    {
      jobParams["watchScan"] = true;
    }

    var creation = new PipelineJobCreationRequest(
        PipelineJobType.Import,
        name,
        stages,
        gates,
        Profile: profile,
        JobParams: JsonSerializer.SerializeToElement(jobParams));
    var intent = services.GetRequiredService<IntentService>();
    ImportStoryJobs.TurnOnWeather(creation, intent);
    ImportedAlbums.SyncImportOption(importAlbums, intent);
    ImportedFavorites.SyncImportOption(importFavorites, intent);
    var created = creationService.Create(creation);
    scheduler.Wake();
    _ = ImportStoryJobs.Start(creation, created.JobId, creationService, scheduler, services.GetRequiredService<ILoggerFactory>().CreateLogger("Minnex.Photos.Sidecar.Import"));
    return (created.JobId, stages);
  }

  /// <summary>
  /// A scan of a watched folder, as an incremental import of its own that skips unchanged files and does not retry
  /// historical blocked or failed work from earlier imports, not online.
  /// </summary>
  public static string ScanWatched(IServiceProvider services, string root)
    => StartImport(services, new[] { root }, online: false, ProfileOf(null)!, TimeZoneInfo.Local.Id, $"Changes in {ImportName(new[] { root })}", retryUnfinished: false, watchScan: true).JobId;

  /// <summary>
  /// The stages of an import that does everything: every stage this computer can run, with the stages that ask
  /// services on the internet only when <paramref name="online"/>. A stage needs a chosen stage to make each field
  /// it requires, so a stage that cannot run leaves out the stages after it, and the stages of the workout and
  /// location jobs an import starts of its own (which read files the folders' walk is not given) stay out. Every
  /// optional gate of the chosen stages is opened.
  /// </summary>
  public static (IReadOnlyList<StageId> Stages, IReadOnlyList<FieldName> Gates) Everything(IStageRegistry registry, IStageAvailabilityProvider availability, bool online)
  {
    var chosen = registry.ListStages()
        .Where(stage => availability.GetAvailability(stage.StageId).Available)
        .Where(stage => online || stage.Category != StageCategory.ExternalEnrichment)
        // Reading location histories needs no field to start from, so only this keeps it to the location job.
        .Where(stage => stage.StageId != LocationStageContracts.ReadLocationsStageId)
        // Nor does storing the paths of the library's previews, which the engine asks for only for a library made before.
        .Where(stage => stage.StageId != LibraryPathStageContracts.StoreLibraryPathsStageId)
        // Food is read beside an import, not in it, so a slow reader holds no photo back (MealBackfill).
        .Where(stage => stage.StageId != AiStages.RecognizeMealStageId)
        // Writing an export belongs to an export job, never to an import.
        .Where(stage => stage.StageId != ExportStageContracts.WriteExportStageId)
        // The user's choice of the file that shows a photo runs after that choice, never in an import.
        .Where(stage => stage.StageId != CopyStageContracts.ChooseVisualCopyStageId)
        .ToList();
    var changed = true;
    while (changed)
    {
      var produced = chosen.SelectMany(stage => stage.Produces).ToHashSet();
      var kept = chosen.Where(stage => stage.Category == StageCategory.Core || stage.Requires.All(produced.Contains)).ToList();
      changed = kept.Count != chosen.Count;
      chosen = kept;
    }

    var gates = chosen.SelectMany(stage => stage.OptionalGates).Distinct().OrderBy(gate => gate.Value, StringComparer.Ordinal).ToArray();
    return (chosen.Select(stage => stage.StageId).OrderBy(stage => stage.Value, StringComparer.Ordinal).ToArray(), gates);
  }

  /// <summary>The engine's parallelism profile for how hard the computer works; null for a word it does not know.</summary>
  public static string? ProfileOf(string? speed) => (speed ?? "normal").ToLowerInvariant() switch
  {
    "gently" => "safe",
    "normal" => "standard",
    "fast" => "full",
    _ => null,
  };

  /// <summary>The plain speed word for a parallelism profile: <c>gently</c>, <c>normal</c> or <c>fast</c>.</summary>
  public static string SpeedOf(string? profile) => (profile ?? "standard").ToLowerInvariant() switch
  {
    "safe" => "gently",
    "full" or "max" => "fast",
    _ => "normal",
  };

  /// <summary>The name of an import: its folder, or its first folder and how many more.</summary>
  public static string ImportName(IReadOnlyList<string> folders)
  {
    var first = FolderName(folders[0]);
    return folders.Count switch
    {
      1 => first,
      2 => $"{first} and {FolderName(folders[1])}",
      _ => $"{first} and {folders.Count - 1} more",
    };
  }

  /// <summary>Looks through one folder: what it holds, by name and size, and what the library already has of it.</summary>
  public static FolderLook Look(string folder, string databasePath, MediaFormatCatalog catalog, CancellationToken cancellationToken, TimeSpan? budget = null, int? mostFiles = null)
  {
    var allowed = budget ?? LookBudget;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var trackSearch = Task.Run(() => TrackImports.FindAll(new[] { folder }), cancellationToken);
    int photos = 0, videos = 0, unreadable = 0, seen = 0, walkedFiles = 0;
    var partial = false;
    long bytes = 0;
    var samples = new List<string>(SampleCount);
    var random = new Random(HostPaths.Comparer.GetHashCode(folder));
    try
    {
      foreach (var walked in new DiscoveryFileWalker(catalog).Walk(folder, new DiscoveryWalkOptions(), () => cancellationToken.IsCancellationRequested || clock.Elapsed > allowed))
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (++walkedFiles > (mostFiles ?? LookMostFiles) || clock.Elapsed > allowed)
        {
          partial = true;
          break;
        }

        if (walked.Warning is not null)
        {
          unreadable++;
          continue;
        }

        if (walked.File is not { } file)
        {
          continue;
        }

        bytes += file.FileSize;
        if (catalog.Classify(file.FilePath)?.Entry.Kind == MediaFormatKind.Video)
        {
          videos++;
          continue;
        }

        photos++;
        if (file.FileSize < SmallestSample || !SampleExtensions.Contains(Path.GetExtension(file.FilePath), StringComparer.OrdinalIgnoreCase))
        {
          continue;
        }

        // One pass, any size of folder: each photo that can be shown is kept with an equal chance.
        seen++;
        if (samples.Count < SampleCount)
        {
          samples.Add(file.FilePath);
        }
        else if (random.Next(seen) < SampleCount)
        {
          samples[random.Next(SampleCount)] = file.FilePath;
        }
      }
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
      // The walk stopped at the time allowed, in the middle of a folder: what it found is told as it stands.
      partial = true;
    }

    // The workouts and location histories come from a walk of their own; what it has not found within the time is not told.
    IReadOnlyList<string> tracks = [], locations = [];
    if (trackSearch.Wait(allowed > clock.Elapsed ? allowed - clock.Elapsed : TimeSpan.Zero, cancellationToken))
    {
      (tracks, locations) = trackSearch.GetAwaiter().GetResult();
    }
    else
    {
      partial = true;
    }

    var lookId = "look_" + Guid.NewGuid().ToString("N");
    samples.Sort(HostPaths.Comparer);
    Keep(lookId, samples.ToArray());
    return new FolderLook(
        lookId,
        folder,
        FolderName(folder),
        photos,
        videos,
        bytes,
        tracks.Count,
        locations.Count,
        AlreadyHere(databasePath, folder),
        unreadable,
        samples.Count,
        partial);
  }

  internal const string AlreadyHereInAll = """
      SELECT COUNT(*) FROM file_copies WHERE source_folder_id = $folder AND state = 'present';
      """;

  internal const string AlreadyHereBelow = """
      SELECT COUNT(*) FROM file_copies
      WHERE source_folder_id = $folder AND state = 'present'
        AND (folder_key = $key OR (folder_key >= $key || '/' AND folder_key < $key || '0'));
      """;

  /// <summary>
  /// How many files of the folder the library has now, by their paths: the present file copies of the source folders
  /// this folder is in, below it, or holds.
  /// </summary>
  public static long AlreadyHere(string databasePath, string folder)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var locations = new List<(string SourceFolderId, string Root, bool IgnoresCase)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT l.source_folder_id, l.root_path, f.ignores_case
          FROM source_folder_locations AS l JOIN source_folders AS f ON f.id = l.source_folder_id
          WHERE l.host_id = $host AND f.retired_into_id IS NULL;
          """;
      command.Parameters.AddWithValue("$host", LibraryHost.Id);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        locations.Add((reader.GetString(0), Path.TrimEndingDirectorySeparator(reader.GetString(1)), reader.GetInt64(2) == 1));
      }
    }

    long count = 0;
    foreach (var (sourceFolderId, root, ignoresCase) in locations)
    {
      string? folderKey;
      if (IsAtOrBelow(folder, root))
      {
        folderKey = PathKeys.Key(PathKeys.ToRelative(Path.GetRelativePath(root, folder)), ignoresCase);
      }
      else if (IsAtOrBelow(root, folder))
      {
        folderKey = string.Empty;
      }
      else
      {
        continue;
      }

      using var command = connection.CreateCommand();
      // Each shape of the question is a statement of its own, so the index on the paths of present copies answers it.
      command.CommandText = folderKey.Length == 0 ? AlreadyHereInAll : AlreadyHereBelow;
      command.Parameters.AddWithValue("$folder", sourceFolderId);
      if (folderKey.Length > 0)
      {
        command.Parameters.AddWithValue("$key", folderKey);
      }

      count += (long)command.ExecuteScalar()!;
    }

    return count;
  }

  private static bool IsAtOrBelow(string path, string root) =>
      string.Equals(path, root, HostPaths.Comparison)
      || (path.Length > root.Length
          && path.StartsWith(root, HostPaths.Comparison)
          && (path[root.Length] == Path.DirectorySeparatorChar || root.EndsWith(Path.DirectorySeparatorChar)));

  private static string FolderName(string folder) => Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

  private static void Keep(string lookId, string[] samples)
  {
    SamplesOfLooks[lookId] = samples;
    LookOrder.Enqueue(lookId);
    while (LookOrder.Count > LooksKept && LookOrder.TryDequeue(out var oldest))
    {
      SamplesOfLooks.TryRemove(oldest, out _);
    }
  }

  /// <summary>Where the workouts come from: Minnex Health.</summary>
  private static readonly object[] WorkoutSources =
  [
      new { label = "Health", detail = "workouts and their routes come from Minnex Health; install it and connect your watch or phone there. GPX, TCX, FIT and Suunto recordings in the folders come along too" },
  ];

  /// <summary>The location histories an import reads.</summary>
  private static readonly object[] LocationSources =
  [
      new { label = "Google location history", detail = "Takeout, Semantic Location History and the phone's own Timeline export" },
      new { label = "Arc", detail = "the app's JSON exports" },
      new { label = "OwnTracks", detail = "the Recorder's month files and JSON exports" },
      new { label = "GPS loggers", detail = "KML and KMZ, GPSLogger CSV files, GeoJSON, and GPX or FIT logs of more than 12 hours" },
      new { label = "Rond", detail = "the app's backup file" },
  ];
}
