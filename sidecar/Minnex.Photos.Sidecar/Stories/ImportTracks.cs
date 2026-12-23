using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// What an import of photo folders brought in besides its photos (<c>GET /api/app/jobs/{jobId}/tracks</c>): the
/// workouts and the location histories its own jobs read (<see cref="ImportStoryJobs.Start"/>), for the Incoming
/// view. A file read by an earlier import is that import's, so an import of the same folders again brings nothing.
/// </summary>
internal static class ImportTracks
{
  /// <summary>The most routes the answer draws, newest first.</summary>
  public const int MostRoutes = 60;

  /// <summary>The most points of one drawn route.</summary>
  public const int RoutePoints = 40;

  public static IEndpointRouteBuilder MapImportTracks(this IEndpointRouteBuilder app, string databasePath)
  {
    app.MapMethods("/api/app/jobs/{jobId}/tracks", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string jobId) =>
        Read(databasePath, jobId, context.RequestAborted) is { } tracks
            ? Results.Json(tracks)
            : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Job '{jobId}' was not found."));
    return app;
  }

  /// <summary>The workouts and location histories of an import, each null when the import started no such job.</summary>
  public static JsonObject? Read(string databasePath, string jobId, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var job = Job(connection, "SELECT id, name, created_at, state FROM jobs WHERE id = $id;", ("$id", jobId));
    if (job is null)
    {
      return null;
    }

    cancellationToken.ThrowIfCancellationRequested();
    var workouts = OwnJob(connection, job.Value, ImportUndoTracks.Workouts);
    var locations = OwnJob(connection, job.Value, ImportUndoTracks.Locations);
    cancellationToken.ThrowIfCancellationRequested();
    var tracks = new JsonObject
    {
      ["workouts"] = workouts is { } w ? Workouts(connection, w, cancellationToken) : null,
      ["locations"] = locations is { } l ? Locations(connection, l, cancellationToken) : null,
    };
    // A part the user undid says so, with how many left the library.
    foreach (var (part, key) in new[] { (ImportUndoTracks.Workouts, "workouts"), (ImportUndoTracks.Locations, "locations") })
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (tracks[key] is JsonObject read && Undone(connection, jobId, part) is { } count)
      {
        read["undone"] = new JsonObject { ["count"] = count };
      }
    }

    return tracks;
  }

  private static long? Undone(SqliteConnection connection, string jobId, string part)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'import_track_undos';";
    if ((long)command.ExecuteScalar()! == 0)
    {
      return null;
    }

    command.CommandText = "SELECT count FROM import_track_undos WHERE job_id = $job AND part = $part;";
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$part", part);
    return command.ExecuteScalar() is long count ? count : null;
  }

  private readonly record struct JobRow(string Id, string Name, string CreatedAt, string State);

  /// <summary>The job an import started for its workouts or location histories (<see cref="ImportStoryJobs.OwnJobCondition"/>).</summary>
  private static JobRow? OwnJob(SqliteConnection connection, JobRow import, string part) => Job(
      connection,
      $"SELECT o.id, o.name, o.created_at, o.state FROM jobs AS i JOIN jobs AS o ON {ImportStoryJobs.OwnJobCondition} WHERE i.id = $job ORDER BY o.created_at LIMIT 1;",
      ("$job", import.Id),
      ("$part", part));

  private static JobRow? Job(SqliteConnection connection, string sql, params (string Name, string Value)[] parameters)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    using var reader = command.ExecuteReader();
    return reader.Read() ? new JobRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)) : null;
  }

  /// <summary>How far a job's files are: { files, read, failed }, from the subtask counters.</summary>
  internal static (long Files, long Read, long Failed) Progress(SqliteConnection connection, string jobId, string stageId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT total_items, completed_items, failed_items
        FROM job_subtasks WHERE id = $subtask;
        """;
    command.Parameters.AddWithValue("$subtask", $"subtask_{jobId}_{stageId}");
    using var reader = command.ExecuteReader();
    return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)) : (0, 0, 0);
  }

  private static JsonObject Workouts(SqliteConnection connection, JobRow job, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var (files, read, failed) = Progress(connection, job.Id, StoryStageContracts.ReadTracksStageId.Value);
    // The workouts of the files this job read.
    const string Mine = """
        WITH files AS (SELECT file_key FROM track_files WHERE read_job = $job),
        mine AS (SELECT s.activity_id AS id FROM files f JOIN activity_sources s ON s.file_key = f.file_key WHERE s.activity_id IS NOT NULL)
        """;
    var sports = new Dictionary<string, (long Count, long Metres)>(StringComparer.Ordinal);
    var routes = new JsonArray();
    long count = 0, metres = 0;
    string? first = null, last = null;
    // The totals come from the workouts' rows alone, without their routes.
    using (var command = connection.CreateCommand())
    {
      command.CommandText = Mine + """
          SELECT a.sport, COUNT(*), COALESCE(SUM(a.distance_m), 0), MIN(a.local_date), MAX(a.local_date)
          FROM activities a JOIN mine ON mine.id = a.id GROUP BY a.sport;
          """;
      command.Parameters.AddWithValue("$job", job.Id);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        count += reader.GetInt64(1);
        metres += reader.GetInt64(2);
        sports[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        first = first is null || string.CompareOrdinal(reader.GetString(3), first) < 0 ? reader.GetString(3) : first;
        last = last is null || string.CompareOrdinal(reader.GetString(4), last) > 0 ? reader.GetString(4) : last;
      }
    }

    // The routes drawn are those of the newest workouts; a route of fewer than two points draws nothing, so a few more are read.
    using (var command = connection.CreateCommand())
    {
      command.CommandText = Mine + """
          SELECT a.id, a.sport, a.local_date, a.distance_m, a.route_simplified
          FROM activities a JOIN mine ON mine.id = a.id WHERE a.route_simplified IS NOT NULL
          ORDER BY a.start_utc DESC LIMIT $most;
          """;
      command.Parameters.AddWithValue("$job", job.Id);
      command.Parameters.AddWithValue("$most", MostRoutes * 2);
      using var reader = command.ExecuteReader();
      while (reader.Read() && routes.Count < MostRoutes)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var points = WorkoutRouteBlob.Decode((byte[])reader[4]);
        if (points.Count >= 2)
        {
          routes.Add(new JsonObject
          {
            ["id"] = reader.GetString(0),
            ["sport"] = reader.GetString(1),
            ["localDate"] = reader.GetString(2),
            ["distanceMetres"] = reader.IsDBNull(3) ? 0 : reader.GetInt64(3),
            ["points"] = new JsonArray(Thin(points.Count, RoutePoints).Select(index => (JsonNode)new JsonArray(Math.Round(points[index].Latitude, 5), Math.Round(points[index].Longitude, 5))).ToArray()),
          });
        }
      }
    }

    return new JsonObject
    {
      ["jobId"] = job.Id,
      ["state"] = job.State,
      ["files"] = files,
      ["read"] = read,
      ["failed"] = failed,
      ["count"] = count,
      ["distanceMetres"] = metres,
      ["firstDate"] = first,
      ["lastDate"] = last,
      ["sports"] = new JsonArray(sports.OrderByDescending(pair => pair.Value.Count).ThenBy(pair => pair.Key, StringComparer.Ordinal)
          .Select(pair => (JsonNode)new JsonObject { ["sport"] = pair.Key, ["count"] = pair.Value.Count, ["distanceMetres"] = pair.Value.Metres }).ToArray()),
      ["routes"] = routes,
    };
  }

  private static JsonObject Locations(SqliteConnection connection, JobRow job, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var (files, read, failed) = Progress(connection, job.Id, LocationStageContracts.ReadLocationsStageId.Value);
    using var command = connection.CreateCommand();
    // The histories of the files this job was given: its items name their files.
    command.CommandText = """
        SELECT s.app, MIN(s.first_utc), MAX(s.last_utc), SUM(s.point_count), SUM(s.visit_count), SUM(s.move_count)
        FROM location_sources s
        WHERE s.state = 'read' AND s.path IN (SELECT file_path FROM job_subtask_items WHERE subtask_id = $subtask)
        GROUP BY s.app ORDER BY SUM(s.point_count) DESC;
        """;
    command.Parameters.AddWithValue("$subtask", $"subtask_{job.Id}_{LocationStageContracts.ReadLocationsStageId.Value}");
    var apps = new JsonArray();
    long points = 0, visits = 0;
    long? firstUtc = null, lastUtc = null;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var first = reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1);
        var last = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2);
        points += reader.GetInt64(3);
        visits += reader.GetInt64(4);
        firstUtc = first is null ? firstUtc : Math.Min(firstUtc ?? long.MaxValue, first.Value);
        lastUtc = last is null ? lastUtc : Math.Max(lastUtc ?? long.MinValue, last.Value);
        apps.Add(new JsonObject
        {
          ["app"] = reader.GetString(0),
          ["firstDate"] = DateOf(first),
          ["lastDate"] = DateOf(last),
          ["points"] = reader.GetInt64(3),
          ["visits"] = reader.GetInt64(4),
          ["moves"] = reader.GetInt64(5),
        });
      }
    }

    return new JsonObject
    {
      ["jobId"] = job.Id,
      ["state"] = job.State,
      ["files"] = files,
      ["read"] = read,
      ["failed"] = failed,
      ["points"] = points,
      ["visits"] = visits,
      ["firstDate"] = DateOf(firstUtc),
      ["lastDate"] = DateOf(lastUtc),
      ["apps"] = apps,
    };
  }

  private static string? DateOf(long? unixSeconds) =>
      unixSeconds is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;

  /// <summary>At most <paramref name="most"/> indexes spread evenly over <paramref name="count"/> points, the first and last among them.</summary>
  public static IEnumerable<int> Thin(int count, int most)
  {
    if (count <= most)
    {
      return Enumerable.Range(0, count);
    }

    return Enumerable.Range(0, most).Select(index => (int)Math.Round(index * (count - 1) / (double)(most - 1))).Distinct();
  }
}
