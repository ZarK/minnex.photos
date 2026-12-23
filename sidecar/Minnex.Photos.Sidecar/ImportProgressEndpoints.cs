using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The routes of the Incoming view's import progress: <c>GET /api/app/jobs/{jobId}/tallies</c>
/// (<c>jobs.tallies</c>), <c>GET /api/app/jobs/{jobId}/arrivals?after=</c> (<c>jobs.arrivals</c>) and
/// <c>GET /api/app/imports/recent?limit=&amp;jobIds=</c>, the newest imports of photo folders (or just the ones named) with a short
/// summary each.
/// The digest parts and the arrival assessments are the ones the application registers. When the
/// application has a library event stream, the progress of running imports is pushed onto it as
/// <c>library.arrivals</c> and <c>jobs.tallies</c> until the application stops.
/// </summary>
internal static class ImportProgressEndpoints
{
  public static IEndpointRouteBuilder MapImportProgressEndpoints(this IEndpointRouteBuilder app, string databasePath, bool libraryReady)
  {
    var digests = new ImportDigestService(
        databasePath,
        app.ServiceProvider.GetServices<IImportDigestPart>(),
        app.ServiceProvider.GetService<IArrivalAssessments>(),
        // Arrivals also go out as events to every device, so their links are root-relative.
        () => string.Empty,
        refreshInBackground: true,
        peopleVersion: app.ServiceProvider.GetService<PeopleService>() is { } people ? () => people.Version : null);
    if (libraryReady && app.ServiceProvider.GetService<IHostApplicationLifetime>() is { } started)
    {
      // The digests of the newest imports are made once the engine has started, so Activity finds them ready.
      started.ApplicationStarted.Register(() => _ = Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        WarmNewestImports(databasePath, digests, started.ApplicationStopping);
      }));
    }

    if (libraryReady
        && app.ServiceProvider.GetService<LibraryEvents>() is { } events
        && app.ServiceProvider.GetService<IHostApplicationLifetime>() is { } lifetime)
    {
      var progress = new ImportProgressEvents(databasePath, digests, events);
      lifetime.ApplicationStarted.Register(progress.Start);
      lifetime.ApplicationStopping.Register(progress.Dispose);
    }

    var readMethods = new[] { HttpMethods.Get, HttpMethods.Head };

    var scheduler = app.ServiceProvider.GetService<PipelineSchedulerService>();
    app.MapMethods("/api/app/jobs/{jobId}/tallies", readMethods, (HttpContext context, string jobId) =>
    {
      // An undone import says what it took out, and one being undone says so; the digest itself is the import's as it ran.
      var extra = LiveTalliesExtra(UndoState(ImportUndo.UndoneImports(databasePath), databasePath, jobId), databasePath, jobId, scheduler);
      return digests.TalliesJson(jobId, extra, context.RequestAborted) is { } digest
          ? Results.Text(digest, "application/json")
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Job '{jobId}' was not found.");
    });

    app.MapMethods("/api/app/imports/recent", readMethods, (HttpContext context) =>
    {
      // A page that follows the imports running now asks for those alone, by id.
      var jobIds = context.Request.Query["jobIds"].ToString()
          .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
          .Distinct(StringComparer.Ordinal)
          .Take(MostNamedImports)
          .ToArray();
      return Results.Json(new JsonObject
      {
        ["imports"] = RecentImports(
            databasePath,
            digests,
            Math.Clamp(SidecarApi.ParseIntQuery(context, "limit", NewestImports), 1, 100),
            context.RequestAborted,
            context.Request.Query.ContainsKey("jobIds") ? jobIds : null,
            scheduler is null ? null : scheduler.ActiveSlowdown),
      });
    });

    app.MapMethods("/api/app/jobs/{jobId}/arrivals", readMethods, (HttpContext context, string jobId) =>
    {
      var after = SidecarApi.ParseNullableLongQuery(context, "after") ?? 0;
      return digests.Arrivals(jobId, after) is { } arrivals
          ? Results.Json(arrivals)
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Job '{jobId}' was not found.");
    });
    return app;
  }

  /// <summary>How many of the newest imports Activity shows, and so whose digests are made at start.</summary>
  private const int NewestImports = 12;

  /// <summary>The most imports one read names by id.</summary>
  private const int MostNamedImports = 50;

  /// <summary>How many digests are worked out side by side when a list is read: the first read after a start works each out.</summary>
  private const int SummariesAtOnce = 4;

  /// <summary>
  /// What the tallies of an import say of undoing it: what the undo took out and when, once it is written, or that it
  /// is being undone while the undo runs; null for an import that is not undone.
  /// </summary>
  /// <param name="undone">The imports that were undone (<see cref="ImportUndo.UndoneImports"/>).</param>
  internal static JsonObject? UndoState(IReadOnlyDictionary<string, ImportUndoPlan> undone, string databasePath, string jobId) =>
      undone.TryGetValue(jobId, out var plan) ? new JsonObject { ["undone"] = ImportUndo.UndoneJson(plan) }
      : ImportUndoEndpoints.IsUndoing(databasePath, jobId) ? new JsonObject { ["undoing"] = true }
      : null;

  private static JsonObject? SlowdownJson(PipelineJobSlowdown? slowed) => slowed is null
      ? null
      : new JsonObject
      {
        ["kind"] = slowed.Kind,
        ["text"] = slowed.Text,
        ["since"] = slowed.Since,
      };

  /// <summary>
  /// Adds live speed and slowdown of the job running the import (itself, or its active continuation) onto the tallies
  /// response so resumed imports report their current speed and governor state without an extra job request.
  /// </summary>
  private static JsonObject? LiveTalliesExtra(JsonObject? extra, string databasePath, string jobId, PipelineSchedulerService? scheduler)
  {
    string? activeJobId = null;
    string? activeProfile = null;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT id, state, profile FROM jobs
          WHERE source_job_id = $jobId
          ORDER BY created_at DESC LIMIT 1;
          """;
      command.Parameters.AddWithValue("$jobId", jobId);
      using var reader = command.ExecuteReader();
      if (reader.Read() && !PipelineJobStateValues.IsTerminal(reader.GetString(1)))
      {
        activeJobId = reader.GetString(0);
        activeProfile = reader.GetString(2);
      }
    }

    var slowed = scheduler?.ActiveSlowdown(activeJobId ?? jobId);
    if (activeProfile is null && slowed is null)
    {
      return extra;
    }

    var merged = extra ?? new JsonObject();
    if (activeProfile is not null)
    {
      merged["speed"] = AddPhotosEndpoints.SpeedOf(activeProfile);
    }

    if (SlowdownJson(slowed) is { } slowedJson)
    {
      merged["slowed"] = slowedJson;
    }

    return merged;
  }

  /// <summary>
  /// The newest imports of photo folders, newest first, each with the job's row, a short summary of its digest and
  /// the workouts and location histories its own jobs read. An import also starts jobs of its own for those; they read
  /// no photo folders and are not listed. With <paramref name="jobIds"/>, only those imports are listed (those that are
  /// imports of photo folders). An import whose digest cannot be read now is left out, and the others are listed.
  /// </summary>
  internal static JsonArray RecentImports(
      string databasePath,
      ImportDigestService digests,
      int limit,
      CancellationToken cancellationToken,
      IReadOnlyCollection<string>? jobIds = null,
      Func<string, PipelineJobSlowdown?>? activeSlowdown = null)
  {
    var rows = new List<JsonObject>();
    var own = new List<(string Name, string CreatedAt, long Total, string? ImportJobId, string? Part)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT id, name, state, total_items, completed_items, failed_items, warning_count, error_count, created_at, started_at, completed_at, profile
          FROM jobs WHERE type = 'import' AND EXISTS (SELECT 1 FROM job_source_folders AS f WHERE f.job_id = jobs.id)
            AND ($ids IS NULL OR id IN (SELECT value FROM json_each($ids)))
          ORDER BY created_at DESC, id DESC LIMIT $limit;
          """;
      command.Parameters.AddWithValue("$limit", jobIds is null ? limit : Math.Max(limit, jobIds.Count));
      command.Parameters.AddWithValue("$ids", jobIds is null ? DBNull.Value : new JsonArray(jobIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()).ToJsonString());
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          var id = reader.GetString(0);
          var profile = reader.GetString(11);
          var slowed = activeSlowdown?.Invoke(id);
          rows.Add(new JsonObject
          {
            ["jobId"] = id,
            ["type"] = "import",
            ["name"] = reader.GetString(1),
            ["state"] = reader.GetString(2),
            ["profile"] = profile,
            ["speed"] = AddPhotosEndpoints.SpeedOf(profile),
            ["slowed"] = SlowdownJson(slowed),
            ["counts"] = new JsonObject
            {
              ["totalItems"] = reader.GetInt32(3),
              ["completedItems"] = reader.GetInt32(4),
              ["failedItems"] = reader.GetInt32(5),
              ["warningCount"] = reader.GetInt32(6),
              ["errorCount"] = reader.GetInt32(7),
            },
            ["createdAt"] = reader.GetString(8),
            ["startedAt"] = reader.IsDBNull(9) ? null : reader.GetString(9),
            ["completedAt"] = reader.IsDBNull(10) ? null : reader.GetString(10),
          });
        }
      }

      command.CommandText = """
          SELECT name, created_at, total_items, json_extract(job_params, '$.importJobId'), json_extract(job_params, '$.importPart') FROM jobs
          WHERE type = 'import' AND (json_extract(job_params, '$.importJobId') IS NOT NULL OR name LIKE '%: workouts' OR name LIKE '%: location histories')
          ORDER BY created_at;
          """;
      command.Parameters.Clear();
      using var ownReader = command.ExecuteReader();
      while (ownReader.Read())
      {
        own.Add((ownReader.GetString(0), ownReader.GetString(1), ownReader.GetInt64(2), ownReader.IsDBNull(3) ? null : ownReader.GetString(3), ownReader.IsDBNull(4) ? null : ownReader.GetString(4)));
      }
    }

    var undone = ImportUndo.UndoneImports(databasePath);
    // The digests are read side by side: after a start, each of them is worked out by the first read.
    var summaries = new JsonObject?[rows.Count];
    Parallel.For(0, rows.Count, new ParallelOptions { MaxDegreeOfParallelism = SummariesAtOnce, CancellationToken = cancellationToken }, at =>
    {
      try
      {
        summaries[at] = digests.Summary(rows[at]["jobId"]!.GetValue<string>(), cancellationToken);
      }
      catch (Exception exception) when (exception is SqliteException or InvalidOperationException or IOException)
      {
        // One import that cannot be read now is left out; the others are listed.
      }
    });

    var imports = new JsonArray();
    for (var at = 0; at < rows.Count; at++)
    {
      var job = rows[at];
      var jobId = job["jobId"]!.GetValue<string>();
      if (summaries[at] is not { } summary)
      {
        continue;
      }

      foreach (var (key, value) in UndoState(undone, databasePath, jobId) ?? [])
      {
        summary[key] = value?.DeepClone();
      }

      // The job an import started for its workouts or location histories (ImportStoryJobs.OwnJobCondition): its
      // parameters name the import, or, made before they did, it is named after the import and made after it.
      long? Own(string part)
      {
        foreach (var (name, createdAt, total, importJobId, ownPart) in own)
        {
          var mine = importJobId is null ? name == $"{job["name"]!.GetValue<string>()}: {part}" : importJobId == jobId && ownPart == part;
          if (mine && string.CompareOrdinal(createdAt, job["createdAt"]!.GetValue<string>()) >= 0)
          {
            return total;
          }
        }

        return null;
      }

      imports.Add(new JsonObject
      {
        ["job"] = job,
        ["summary"] = summary,
        ["own"] = new JsonObject { ["workouts"] = Own(ImportUndoTracks.Workouts), ["locationHistories"] = Own(ImportUndoTracks.Locations) },
      });
    }

    return imports;
  }

  private static void WarmNewestImports(string databasePath, ImportDigestService digests, CancellationToken stopping)
  {
    try
    {
      var jobIds = new List<string>();
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = """
            SELECT id FROM jobs WHERE type = 'import' AND EXISTS (SELECT 1 FROM job_source_folders AS f WHERE f.job_id = jobs.id)
            ORDER BY created_at DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", NewestImports);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          jobIds.Add(reader.GetString(0));
        }
      }

      foreach (var jobId in jobIds)
      {
        if (stopping.IsCancellationRequested)
        {
          return;
        }

        digests.Tallies(jobId, stopping);
      }
    }
    catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or IOException or OperationCanceledException)
    {
      // A digest that was not made now is made when Activity first asks for it.
    }
  }
}
