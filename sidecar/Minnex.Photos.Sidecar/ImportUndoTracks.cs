using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What undoing the workouts or the location histories of an import takes out and keeps.</summary>
/// <param name="JobId">The import's own job that read them.</param>
/// <param name="Count">The workouts, or the location histories, that leave the library.</param>
/// <param name="Kept">Workouts that another file also holds; they stay.</param>
internal sealed record TrackUndoPlan(string JobId, int Count, int Kept, bool Undone);

/// <summary>
/// Undoing the workouts and the location histories a photo import read with its own jobs
/// (<see cref="ImportStoryJobs.Start"/>): the files those jobs read leave the library with what they gave (workout
/// sources, workouts no other file holds, visits, positions and moves), and the days of the timeline they touched are
/// merged again. A workout another file also holds stays. Nothing on disk is touched; importing the same folders again
/// reads the files as new.
/// </summary>
internal static class ImportUndoTracks
{
  public const string Workouts = "workouts";
  public const string Locations = "location histories";

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS import_track_undos (
          job_id TEXT NOT NULL,                     -- The photo import
          part TEXT NOT NULL CHECK (part IN ('workouts', 'location histories')),
          undone_at TEXT NOT NULL,
          count INTEGER NOT NULL,
          kept INTEGER NOT NULL,
          PRIMARY KEY (job_id, part)
      ) WITHOUT ROWID;
      """;

  public static void Ensure(SqliteCommand command) => Run(command, Schema);

  /// <summary>The job an import started for its workouts or location histories (<see cref="ImportStoryJobs.OwnJobCondition"/>).</summary>
  public static string? OwnJob(SqliteCommand command, string importJobId, string part)
  {
    command.Parameters.Clear();
    command.CommandText = $"""
        SELECT o.id FROM jobs AS i JOIN jobs AS o ON {ImportStoryJobs.OwnJobCondition}
        WHERE i.id = $job ORDER BY o.created_at LIMIT 1;
        """;
    command.Parameters.AddWithValue("$job", importJobId);
    command.Parameters.AddWithValue("$part", part);
    var id = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    return id;
  }

  /// <summary>What undoing one part would take out, or what it took out; null when the import read no such files.</summary>
  public static TrackUndoPlan? Plan(SqliteCommand command, string importJobId, string part)
  {
    if (OwnJob(command, importJobId, part) is not { } jobId)
    {
      return null;
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT count, kept FROM import_track_undos WHERE job_id = $job AND part = $part;";
    command.Parameters.AddWithValue("$job", importJobId);
    command.Parameters.AddWithValue("$part", part);
    using (var reader = command.ExecuteReader())
    {
      if (reader.Read())
      {
        return new TrackUndoPlan(jobId, reader.GetInt32(0), reader.GetInt32(1), Undone: true);
      }
    }

    if (part == Workouts)
    {
      SelectWorkouts(command, jobId);
      return new TrackUndoPlan(jobId, Count(command, "SELECT count(*) FROM undo_activities;"),
          Count(command, "SELECT count(DISTINCT activity_id) FROM undo_sources WHERE activity_id IS NOT NULL AND activity_id NOT IN (SELECT id FROM undo_activities);"), Undone: false);
    }

    SelectLocations(command, jobId);
    return new TrackUndoPlan(jobId, Count(command, "SELECT count(*) FROM undo_location_files;"), 0, Undone: false);
  }

  /// <summary>
  /// Takes out one part in the caller's transaction; returns the minnex items whose workout links went (to be linked
  /// again) with one member of each trip on the days of the workouts that went, or null when there was nothing to undo.
  /// </summary>
  public static (TrackUndoPlan Plan, IReadOnlyList<string> Relink)? Undo(SqliteCommand command, string importJobId, string part, string now)
  {
    if (Plan(command, importJobId, part) is not { Undone: false } plan)
    {
      return null;
    }

    var dirty = new HashSet<DateOnly>();
    var relink = new List<string>();
    if (part == Workouts)
    {
      relink.AddRange(Ids(command, "SELECT minnex_item_id FROM activity_links WHERE activity_id IN (SELECT id FROM undo_activities);"));
      // One member of each trip on the days of the workouts: the trips pass finds that trip again, so it lists its
      // workouts anew also where no photo was taken during one that goes.
      relink.AddRange(Ids(command, """
          SELECT MIN(i.minnex_item_id) FROM trips AS t JOIN trip_items AS i ON i.trip_id = t.id
          WHERE EXISTS (SELECT 1 FROM activities AS a WHERE a.id IN (SELECT id FROM undo_activities) AND a.local_date >= t.first_day AND a.local_date <= t.last_day)
          GROUP BY t.id;
          """));
      // The days the workouts' routes were merged into, and the days of the files' visits: they are merged again.
      command.Parameters.Clear();
      command.CommandText = "SELECT start_utc, end_utc FROM activities WHERE id IN (SELECT id FROM undo_activities);";
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          dirty.UnionWith(TimelineDirtyDays.DaysOf(StoryTimes.ParseUtc(reader.GetString(0)), StoryTimes.ParseUtc(reader.GetString(1))));
        }
      }

      foreach (var fileKey in Ids(command, "SELECT file_key FROM undo_track_files;"))
      {
        TimelineDirtyDays.MarkVisitsOfFile(command, fileKey);
      }

      Run(command, """
          DELETE FROM activity_links WHERE activity_id IN (SELECT id FROM undo_activities);
          DELETE FROM activity_weather WHERE activity_id IN (SELECT id FROM undo_activities);
          DELETE FROM activity_external_ids WHERE activity_id IN (SELECT id FROM undo_activities);
          DELETE FROM clock_corrections WHERE activity_id IN (SELECT id FROM undo_activities);
          UPDATE moves SET activity_id = NULL WHERE activity_id IN (SELECT id FROM undo_activities);
          DELETE FROM activities WHERE id IN (SELECT id FROM undo_activities);
          DELETE FROM activity_sources WHERE source_key IN (SELECT source_key FROM undo_sources);
          DELETE FROM visits WHERE file_key IN (SELECT file_key FROM undo_track_files);
          DELETE FROM track_file_paths WHERE file_key IN (SELECT file_key FROM undo_track_files);
          DELETE FROM track_files WHERE file_key IN (SELECT file_key FROM undo_track_files);
          """);
    }
    else
    {
      foreach (var fileKey in Ids(command, "SELECT file_key FROM undo_location_files;"))
      {
        LocationSourceRows.Remove(command, fileKey, dirty);
      }

      // A file with the same bytes, or an older backup of the same store, gave way to one that goes: it is read again
      // by the next import that finds it.
      Run(command, "DELETE FROM location_sources WHERE replaced_by IN (SELECT file_key FROM undo_location_files);");
    }

    TimelineDirtyDays.Mark(command, dirty);
    command.Parameters.Clear();
    command.CommandText = "INSERT INTO import_track_undos (job_id, part, undone_at, count, kept) VALUES ($job, $part, $now, $count, $kept);";
    command.Parameters.AddWithValue("$job", importJobId);
    command.Parameters.AddWithValue("$part", part);
    command.Parameters.AddWithValue("$now", now);
    command.Parameters.AddWithValue("$count", plan.Count);
    command.Parameters.AddWithValue("$kept", plan.Kept);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    return (plan with { Undone = true }, relink.Distinct(StringComparer.Ordinal).ToList());
  }

  /// <summary>
  /// The track files the workout job read (a file an earlier import read is that import's), their workout sources, and
  /// the workouts all of whose sources are among them.
  /// </summary>
  private static void SelectWorkouts(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        DROP TABLE IF EXISTS temp.undo_track_files; DROP TABLE IF EXISTS temp.undo_sources; DROP TABLE IF EXISTS temp.undo_activities;
        CREATE TEMP TABLE undo_track_files (file_key TEXT PRIMARY KEY);
        INSERT INTO undo_track_files SELECT file_key FROM track_files WHERE read_job = $job;
        CREATE TEMP TABLE undo_sources (source_key TEXT PRIMARY KEY, activity_id TEXT);
        INSERT OR IGNORE INTO undo_sources SELECT s.source_key, s.activity_id FROM activity_sources AS s JOIN undo_track_files AS f
          ON s.file_key = f.file_key;
        CREATE TEMP TABLE undo_activities (id TEXT PRIMARY KEY);
        INSERT OR IGNORE INTO undo_activities SELECT DISTINCT u.activity_id FROM undo_sources AS u
          WHERE u.activity_id IS NOT NULL
            AND NOT EXISTS (SELECT 1 FROM activity_sources AS o WHERE o.activity_id = u.activity_id AND o.source_key NOT IN (SELECT source_key FROM undo_sources));
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The location files the job read itself: a file read before it, and unchanged since, is that import's.</summary>
  private static void SelectLocations(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        DROP TABLE IF EXISTS temp.undo_location_files;
        CREATE TEMP TABLE undo_location_files (file_key TEXT PRIMARY KEY);
        INSERT OR IGNORE INTO undo_location_files
          SELECT s.file_key FROM location_sources AS s
          WHERE s.path IN (SELECT file_path FROM job_subtask_items WHERE subtask_id = $subtask AND file_path IS NOT NULL)
            AND s.read_at >= (SELECT created_at FROM jobs WHERE id = $job);
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$subtask", $"subtask_{jobId}_{LocationStageContracts.ReadLocationsStageId.Value}");
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  private static int Count(SqliteCommand command, string sql)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    return (int)(long)command.ExecuteScalar()!;
  }

  private static List<string> Ids(SqliteCommand command, string sql)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var ids = new List<string>();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  private static void Run(SqliteCommand command, string sql)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  public static object? Json(TrackUndoPlan? plan) => plan is null ? null : new { plan.Count, plan.Kept, plan.Undone };
}
