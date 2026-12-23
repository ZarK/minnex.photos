using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using static Minnex.Photos.Sidecar.SidecarApi;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The body of a track import: files or folders of track files, and the IANA zone to read times without a zone in.</summary>
internal sealed record TrackImportRequest(IReadOnlyList<string>? Paths, string? TimeZone, string? Name);

/// <summary>
/// REST routes of the time and place stories: the calendar and special days, trips, workouts, visits
/// and track imports. Every route has a JSON-RPC mirror of the name in its summary.
/// </summary>
internal static class StoryEndpoints
{
  private const int MaxWorkoutPage = 500;
  private const int MaxComingUpDays = 366;

  public static WebApplication MapStoryEndpoints(this WebApplication app, StoryQueries queries)
  {
    string[] readMethods = [HttpMethods.Get, HttpMethods.Head];

    // calendar.days
    app.MapMethods("/api/app/calendar", readMethods, (HttpContext context) =>
    {
      if (!TryDate(context, "from", out var from) || !TryDate(context, "to", out var to) || from > to || to.DayNumber - from.DayNumber > 3_660)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_range", "from and to must be dates (YYYY-MM-DD) with from ≤ to, at most ten years apart.");
      }

      return Json(queries.CalendarDays(from, to));
    });

    // calendar.regions: the subdivisions of a country in the calendar data, for the home region in Settings.
    app.MapMethods("/api/app/calendar/regions", readMethods, (HttpContext context) =>
    {
      var country = context.Request.Query["country"].ToString();
      if (country.Length != 0 && (country.Length != 2 || !country.All(char.IsAsciiLetterUpper)))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_country", "country must be a two-letter country code, such as NO.");
      }

      return Json(queries.CalendarRegions(country.Length == 0 ? null : country));
    });

    // calendar.onThisDay
    app.MapMethods("/api/app/calendar/on-this-day", readMethods, (HttpContext context) =>
    {
      var date = DateOnly.FromDateTime(DateTime.Now);
      if (context.Request.Query.ContainsKey("date") && !TryDate(context, "date", out date))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_date", "date must be a date (YYYY-MM-DD).");
      }

      return Json(queries.OnThisDay(date));
    });

    // calendar.comingUp
    app.MapMethods("/api/app/calendar/coming-up", readMethods, (HttpContext context) =>
    {
      var days = ParseIntQuery(context, "days", 42);
      if (days is < 1 or > MaxComingUpDays)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_days", $"days must be 1 to {MaxComingUpDays}.");
      }

      var today = DateOnly.FromDateTime(DateTime.Now);
      if (context.Request.Query.ContainsKey("today") && !TryDate(context, "today", out today))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_date", "today must be a date (YYYY-MM-DD).");
      }

      return Json(queries.ComingUp(today, days));
    });

    // calendar.yearAfterYear
    app.MapMethods("/api/app/calendar/year-after-year", readMethods, (HttpContext _) => Json(queries.YearAfterYear()));

    // calendar.schoolHolidays
    app.MapMethods("/api/app/calendar/school-holidays", readMethods, (HttpContext context) =>
    {
      if (!TryDate(context, "from", out var from) || !TryDate(context, "to", out var to) || from > to || to.DayNumber - from.DayNumber > StoryQueries.SchoolHolidayRangeDays)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_range", "from and to must be dates (YYYY-MM-DD) with from ≤ to, at most ten years apart.");
      }

      return Json(queries.SchoolHolidays(from, to));
    });

    // trips.list (fields=card: what a list of trips draws), trips.get (include=items: every photo id), trips.days, trips.legs
    app.MapMethods("/api/app/trips", readMethods, (HttpContext context) =>
        Results.Text(queries.TripsText(cards: context.Request.Query["fields"].ToString() == "card"), "application/json"));
    app.MapMethods("/api/app/trips/{tripId}", readMethods, (HttpContext context, string tripId) =>
        queries.Trip(tripId, includeItems: Includes(context, "items")) is { } trip ? Json(trip) : ErrorResult(context, StatusCodes.Status404NotFound, "not_found", $"No trip '{tripId}' exists."));
    app.MapMethods("/api/app/trips/{tripId}/days", readMethods, (HttpContext context, string tripId) =>
    {
      var limit = ParseIntQuery(context, "limit", 24);
      var offset = ParseIntQuery(context, "offset", 0);
      if (limit is < 1 or > StoryQueries.MaxTripDays || offset < 0)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_page", $"limit must be 1 to {StoryQueries.MaxTripDays} and offset 0 or more.");
      }

      return queries.TripDays(tripId, offset, limit) is { } days ? Json(days) : ErrorResult(context, StatusCodes.Status404NotFound, "not_found", $"No trip '{tripId}' exists.");
    });
    app.MapMethods("/api/app/trips/{tripId}/legs", readMethods, (HttpContext context, string tripId) =>
        queries.TripLegsOf(tripId) is { } legs ? Json(legs) : ErrorResult(context, StatusCodes.Status404NotFound, "not_found", $"No trip '{tripId}' exists."));

    // activities.list, activities.get
    app.MapMethods("/api/app/activities", readMethods, (HttpContext context) =>
    {
      var limit = ParseIntQuery(context, "limit", 60);
      // after: the next of the page before, to go on where it ended.
      var afterText = context.Request.Query["after"].ToString();
      var after = afterText.Length == 0 ? null : StoryQueries.WorkoutsAfter.Parse(afterText);
      if (limit is < 1 or > MaxWorkoutPage || (afterText.Length != 0 && after is null))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_page", $"limit must be 1 to {MaxWorkoutPage} and after the next of an earlier page.");
      }

      // ids: only these workouts, as a page that shows some workouts of a trip.
      var idsText = context.Request.Query["ids"].ToString();
      var ids = idsText.Length == 0 ? null : idsText.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
      if (ids is { Length: > MaxWorkoutPage })
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_ids", $"ids can name at most {MaxWorkoutPage} workouts.");
      }

      var sport = context.Request.Query["sport"].ToString();
      return Json(queries.Activities(string.IsNullOrWhiteSpace(sport) ? null : sport, ParseBoolQuery(context, "withPhotos", false), limit, after, ids, withTotals: ParseBoolQuery(context, "totals", true)));
    });
    app.MapMethods("/api/app/activities/{activityId}", readMethods, (HttpContext context, string activityId) =>
        queries.Activity(activityId, includeRouteFull: Includes(context, "routeFull")) is { } activity ? Json(activity) : ErrorResult(context, StatusCodes.Status404NotFound, "not_found", $"No workout '{activityId}' exists."));

    // visits
    app.MapMethods("/api/app/visits", readMethods, (HttpContext context) =>
    {
      if (!TryUtc(context, "from", out var from) || !TryUtc(context, "to", out var to) || from > to)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_range", "from and to must be dates or UTC times with from ≤ to.");
      }

      return Json(queries.Visits(from, to));
    });

    // tracks.import
    app.MapPost("/api/app/tracks/import", (HttpContext context, PipelineJobCreationService creation, PipelineSchedulerService scheduler, TrackImportRequest request) =>
    {
      if (request.Paths is not { Count: > 0 } paths || paths.Any(string.IsNullOrWhiteSpace))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "paths must name one or more track files or folders.", new { field = "paths" });
      }

      if (request.TimeZone is { } zone && StoryTimeZones.Find(zone) is null)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", $"'{zone}' is not a time zone.", new { field = "timeZone" });
      }

      var (files, locations) = TrackImports.FindAll(paths);
      if (files.Count == 0 && locations.Count == 0)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "No workout, route, visit or location history files were found.", new { field = "paths" });
      }

      // Track files and location histories are read by two jobs: the location import commits as it reads.
      var created = files.Count > 0 ? creation.Create(TrackImports.JobRequest(files, request.TimeZone, request.Name)) : null;
      var locationJob = locations.Count > 0 ? creation.Create(LocationImports.JobRequest(locations, request.TimeZone, request.Name)) : null;
      scheduler.Wake();
      return Results.Json(
          new
          {
            jobId = (created ?? locationJob)!.JobId,
            trackFiles = files.Count,
            locationJobId = locationJob?.JobId,
            locationFiles = locations.Count,
            traceId = ReadTraceId(context),
            spanId = ReadSpanId(context),
          },
          statusCode: StatusCodes.Status201Created);
    });

    return app;
  }

  private static IResult Json(System.Text.Json.Nodes.JsonNode node) => Results.Text(node.ToJsonString(), "application/json");

  /// <summary>Whether the request's <c>include</c> (a comma-separated list) names a part.</summary>
  private static bool Includes(HttpContext context, string part) =>
      context.Request.Query["include"].ToString().Split(',', StringSplitOptions.TrimEntries).Contains(part, StringComparer.Ordinal);

  private static bool TryDate(HttpContext context, string name, out DateOnly date) =>
      DateOnly.TryParseExact(context.Request.Query[name].ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

  private static bool TryUtc(HttpContext context, string name, out DateTime utc)
  {
    var text = context.Request.Query[name].ToString();
    if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
    {
      utc = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
      return true;
    }

    if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc))
    {
      return true;
    }

    utc = default;
    return false;
  }
}

/// <summary>
/// Finds track files and location histories, and makes the job that reads the track files: <c>read_tracks</c> on
/// parallel lanes, then <c>merge_workouts</c>, then <c>merge_timeline</c> for the visits and routes they gave.
/// </summary>
internal static class TrackImports
{
  /// <summary>
  /// The track files among the paths: each file that is one, and every track file below each folder. A file read
  /// with another one gives that file. Only a file's path decides for most formats; a file is opened only when its
  /// name leaves the format open (the first line of a CSV), so the other files of a folder are never read. A location history (a GPX or FIT log among
  /// them) is left to the location import.
  /// </summary>
  public static IReadOnlyList<string> Find(IReadOnlyList<string> paths) => FindAll(paths).Tracks;

  /// <summary>
  /// The track files and the location histories among the paths, from one walk. A file a location reader knows
  /// (by its content: a Google timeline, a logger's track, a GPX or FIT recording of more than 12 hours) is a
  /// location history; any other file a track format knows is a track file.
  /// </summary>
  public static (IReadOnlyList<string> Tracks, IReadOnlyList<string> Locations) FindAll(IReadOnlyList<string> paths)
  {
    var tracks = new SortedSet<string>(HostPaths.Comparer);
    var locations = new SortedSet<string>(HostPaths.Comparer);
    foreach (var path in paths)
    {
      var full = Path.GetFullPath(path);
      if (File.Exists(full))
      {
        AddItemOf(full, tracks, locations);
        continue;
      }

      if (!Directory.Exists(full))
      {
        continue;
      }

      foreach (var file in Walk(full))
      {
        AddItemOf(file, tracks, locations);
      }
    }

    return (tracks.ToArray(), locations.ToArray());
  }

  /// <summary>Every file below a folder, leaving out the folders a format knows hold no track file.</summary>
  private static IEnumerable<string> Walk(string root)
  {
    var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
    var folders = new Stack<string>();
    folders.Push(root);
    while (folders.Count > 0)
    {
      var folder = folders.Pop();
      if (TrackFiles.LeavesOut(folder))
      {
        continue;
      }

      string[] files;
      string[] children;
      try
      {
        files = Directory.GetFiles(folder, "*", options);
        children = Directory.GetDirectories(folder, "*", options);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // A folder that went away or cannot be read holds nothing to import.
        continue;
      }

      foreach (var file in files)
      {
        yield return file;
      }

      foreach (var child in children)
      {
        folders.Push(child);
      }
    }
  }

  /// <param name="importJobId">The photo import that found the files, when one did (<see cref="ImportStoryJobs.Start"/>).</param>
  public static PipelineJobCreationRequest JobRequest(IReadOnlyList<string> files, string? timeZone, string? name, string? importJobId = null)
  {
    var jobParams = JsonSerializer.SerializeToElement(ImportStoryJobs.Parameters(new Dictionary<string, object?> { ["timeZone"] = timeZone }, importJobId, ImportUndoTracks.Workouts));
    return new PipelineJobCreationRequest(
        PipelineJobType.Import,
        string.IsNullOrWhiteSpace(name) ? "Track import" : name,
        new[] { StoryStageContracts.ReadTracksStageId, StoryStageContracts.MergeWorkoutsStageId, LocationStageContracts.MergeTimelineStageId },
        EnabledGates: new[] { StoryStageContracts.ActivitiesField },
        JobParams: jobParams,
        SeedItems: files.Select(file => new PipelineSeedItem(FilePath: file)).ToArray());
  }

  private static void AddItemOf(string path, ISet<string> tracks, ISet<string> locations)
  {
    try
    {
      if (!LocationImports.NeverLocation(path) && LocationFiles.Match(new LocationFileCandidate(path)) is { } location)
      {
        if (File.Exists(location.ItemPath))
        {
          locations.Add(Path.GetFullPath(location.ItemPath));
        }

        return;
      }

      if (TrackFiles.Match(new TrackFileCandidate(path)) is { } match && File.Exists(match.ItemPath))
      {
        tracks.Add(Path.GetFullPath(match.ItemPath));
      }
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
  }
}

/// <summary>
/// The workout and location jobs of a photo import: the track files and location histories below the import's
/// source folders become the same two jobs the track import makes. The folders are walked in the background, so the
/// photo import starts at once; a workout read after its photos links them, as photos read after it link to it.
/// </summary>
internal static class ImportStoryJobs
{
  public const string SourceFoldersParameter = "sourceFolders";

  /// <summary>The job parameter of an import's own job that names the photo import it belongs to.</summary>
  public const string ImportJobParameter = "importJobId";

  /// <summary>The job parameter of an import's own job that says what it reads: workouts or location histories (<see cref="ImportUndoTracks"/>).</summary>
  public const string ImportPartParameter = "importPart";

  /// <summary>
  /// The SQL condition that the job <c>o</c> is the own job of the import <c>i</c> that reads the part <c>$part</c>: its
  /// parameters name the import and the part, or, for a job made before they did, it is named after the import and
  /// made after it.
  /// </summary>
  public const string OwnJobCondition = """
      o.type = 'import' AND o.created_at >= i.created_at
      AND CASE WHEN json_extract(o.job_params, '$.importJobId') IS NULL THEN o.name = i.name || ': ' || $part
               ELSE json_extract(o.job_params, '$.importJobId') = i.id AND json_extract(o.job_params, '$.importPart') = $part END
      """;

  /// <summary>The parameters of a workout or location job, with the photo import and the part it reads when an import started it.</summary>
  public static Dictionary<string, object?> Parameters(Dictionary<string, object?> parameters, string? importJobId, string part)
  {
    if (importJobId is not null)
    {
      parameters[ImportJobParameter] = importJobId;
      parameters[ImportPartParameter] = part;
    }

    return parameters;
  }

  /// <summary>
  /// Turns weather lookups on for the library when an import runs the weather stage: choosing Weather for an import is
  /// the user's choice to look the weather up. The setting is written as the user's decision on the import surface, so
  /// later passes over the library agree with the import. Nothing is written when weather is already on.
  /// </summary>
  internal static void TurnOnWeather(PipelineJobCreationRequest import, IntentService intent)
  {
    if (import.Type != PipelineJobType.Import || !import.EnabledStageIds.Contains(StoryStageContracts.FetchWeatherStageId))
    {
      return;
    }

    if (intent.Settings()["library"]?[IntentSettings.Weather]?["value"] is JsonValue on && on.TryGetValue<bool>(out var enabled) && enabled)
    {
      return;
    }

    intent.Execute(new IntentCommandRequest(
        "settings.set",
        Array.Empty<string>(),
        JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["key"] = IntentSettings.Weather, ["value"] = true }),
        IntentSurface.Import));
  }

  /// <summary>
  /// Starts the walk when the import runs a stage that uses workouts or location histories; returns the walk, or
  /// null when there is nothing to find.
  /// </summary>
  public static Task? Start(PipelineJobCreationRequest import, string importJobId, PipelineJobCreationService creation, PipelineSchedulerService scheduler, ILogger logger)
  {
    if (import.Type != PipelineJobType.Import || SourceFolders(import.JobParams) is not { Count: > 0 } folders)
    {
      return null;
    }

    var workouts = import.EnabledStageIds.Contains(StoryStageContracts.LinkWorkoutsStageId);
    var locations = import.EnabledStageIds.Contains(LocationStageContracts.MergeTimelineStageId);
    if (!workouts && !locations)
    {
      return null;
    }

    var timeZone = import.JobParams is { ValueKind: JsonValueKind.Object } parameters
        && parameters.TryGetProperty("timeZone", out var zone)
        && zone.ValueKind == JsonValueKind.String
            ? zone.GetString()
            : null;
    var name = string.IsNullOrWhiteSpace(import.Name) ? "Import" : import.Name;
    return Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      try
      {
        var (tracks, histories) = TrackImports.FindAll(folders);
        if (workouts && tracks.Count > 0)
        {
          creation.Create(TrackImports.JobRequest(tracks, timeZone, $"{name}: {ImportUndoTracks.Workouts}", importJobId));
        }

        if (locations && histories.Count > 0)
        {
          creation.Create(LocationImports.JobRequest(histories, timeZone, $"{name}: {ImportUndoTracks.Locations}", importJobId));
        }

        scheduler.Wake();
        logger.LogInformation("Import {JobId} found {Tracks} track files and {Histories} location histories.", importJobId, tracks.Count, histories.Count);
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Import {JobId} could not start its workout and location jobs.", importJobId);
      }
    });
  }

  private static IReadOnlyList<string>? SourceFolders(JsonElement? jobParams) =>
      jobParams is { ValueKind: JsonValueKind.Object } parameters
      && parameters.TryGetProperty(SourceFoldersParameter, out var folders)
      && folders.ValueKind == JsonValueKind.Array
          ? folders.EnumerateArray().Where(folder => folder.ValueKind == JsonValueKind.String).Select(folder => folder.GetString()!).Where(folder => folder.Length > 0).ToArray()
          : null;
}

/// <summary>
/// Finds location histories and makes the job that reads them: the <c>read_locations</c> generator over the files,
/// committing as it reads, and <c>merge_timeline</c> over the days its commits changed.
/// </summary>
internal static class LocationImports
{
  /// <summary>Media files whose metadata JSON sits next to them (a photo export's sidecar), never a location history.</summary>
  private static readonly string[] MediaExtensions =
  [
      ".jpg", ".jpeg", ".heic", ".heif", ".png", ".gif", ".webp", ".tif", ".tiff", ".dng", ".raw", ".cr2", ".cr3", ".nef", ".arw",
      ".mp4", ".mov", ".m4v", ".avi", ".3gp", ".mkv",
  ];

  /// <summary>The location histories among the paths (the same walk as the track import).</summary>
  public static IReadOnlyList<string> Find(IReadOnlyList<string> paths) => TrackImports.FindAll(paths).Locations;

  /// <summary>
  /// Whether a file can be passed by from its name alone: a photo export's metadata sidecar (<c>IMG_1.jpg.json</c>,
  /// <c>IMG_1.jpg.supplemental-metadata.json</c>), which a photo library holds by the thousand.
  /// </summary>
  public static bool NeverLocation(string path)
  {
    var name = Path.GetFileName(path);
    if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    var stem = name[..^5];
    return stem.Contains(".supplemental-metadata", StringComparison.OrdinalIgnoreCase)
        || MediaExtensions.Any(extension => stem.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
  }

  /// <param name="importJobId">The photo import that found the files, when one did (<see cref="ImportStoryJobs.Start"/>).</param>
  public static PipelineJobCreationRequest JobRequest(IReadOnlyList<string> files, string? timeZone, string? name, string? importJobId = null)
  {
    var jobParams = JsonSerializer.SerializeToElement(ImportStoryJobs.Parameters(
        new Dictionary<string, object?>
        {
          [ReadLocationsStageExecutor.FilesParameter] = files,
          ["timeZone"] = timeZone,
        },
        importJobId,
        ImportUndoTracks.Locations));
    return new PipelineJobCreationRequest(
        PipelineJobType.Import,
        string.IsNullOrWhiteSpace(name) ? "Location import" : name,
        new[] { LocationStageContracts.ReadLocationsStageId, LocationStageContracts.MergeTimelineStageId },
        EnabledGates: new[] { LocationStageContracts.TimelineInputField },
        JobParams: jobParams);
  }
}

/// <summary>The stage executors of the time and place stories, for the engine's executor registry.</summary>
internal static class StoryStages
{
  /// <param name="weather">The one weather client of the process; null sends no weather request.</param>
  /// <param name="weatherDays">The weather the service gave, kept on this computer apart from every library.</param>
  /// <param name="facts">The places and people facts of minnex items, when those features are present.</param>
  /// <param name="changes">The engine's library change sink.</param>
  /// <param name="timeZones">The offline time zones of positions (the geodata's zone outlines), when installed.</param>
  /// <param name="regions">Finds the subdivision of the user's homes for the home calendars.</param>
  /// <param name="derivations">
  /// Where merge_timeline asks for the photos around a changed day to be placed again, merge_workouts for the days
  /// and trips around a changed workout to be made again, and the weather stages for the days and trips of the photos
  /// whose weather changed in a job that does not make them.
  /// </param>
  /// <param name="zoneOffsetAt">
  /// The offset of the time zone at a position and UTC time; by default the one of <paramref name="timeZones"/>.
  /// </param>
  /// <param name="health">The way to Minnex Health, for the workouts a track import reads from it; null reads none.</param>
  public static IReadOnlyList<Minnex.Photos.Pipeline.IPipelineStageExecutor> Executors(
      WeatherClient? weather,
      WeatherCellDayStore weatherDays,
      IStoryItemFacts? facts = null,
      ILibraryChangeSink? changes = null,
      Func<Task<TimeZoneAreas?>>? timeZones = null,
      CalendarRegions? regions = null,
      EngineDerivationRequests? derivations = null,
      Func<GeoPoint, DateTime, int?>? zoneOffsetAt = null,
      HealthLink? health = null) => new Minnex.Photos.Pipeline.IPipelineStageExecutor[]
  {
    new ReadTracksStageExecutor(timeZones: timeZones, health: health),
    new MergeWorkoutsStageExecutor(changes, derivations: derivations),
    new LinkWorkoutsStageExecutor(changes),
    new FindTripsStageExecutor(facts, changes),
    new SummarizeDaysStageExecutor(facts, changes, regions: regions),
    new FetchWeatherStageExecutor(weatherDays, weather, facts, changes, timeZones: timeZones, lookups: false, derivations: derivations),
    new FetchWeatherStageExecutor(weatherDays, weather, facts, changes, timeZones: timeZones, derivations: derivations),
    new ReadLocationsStageExecutor(),
    new MergeTimelineStageExecutor(zoneOffsetAt ?? ZoneOffsets(timeZones), derivations),
  };

  /// <summary>
  /// The offset of the zone whose outline holds a position (the nautical zone at sea) at a UTC time, or null while no
  /// zone outlines are installed. The outlines are read-only once loaded, so it may be called from several threads.
  /// </summary>
  private static Func<GeoPoint, DateTime, int?>? ZoneOffsets(Func<Task<TimeZoneAreas?>>? timeZones) =>
      timeZones is null
          ? null
          : (position, utc) => timeZones().GetAwaiter().GetResult() is { } areas
              ? StoryTimeZones.OffsetMinutes(areas.ZoneAt(position.Latitude, position.Longitude), utc)
              : null;
}
