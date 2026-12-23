using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The track formats that Minnex Health replaced. A library read before that holds track files and workout sources
/// under their stored names; they are removed when the library opens, the way a track file whose path went is removed
/// (<see cref="ReadTracksStageExecutor.ReleaseContent"/>): their paths, sources and visits go, the days of their visits
/// are marked for <c>merge_timeline</c>, and a workout that lost all its sources goes at the next
/// <c>merge_workouts</c>. The work is idempotent; with nothing retired in the library it reads two small tables.
/// </summary>
internal static class RetiredTrackFormats
{
  public static readonly IReadOnlyList<string> Names = ["hae", "apple_health", "strava_activities", "garmin_activities", "polar_session", "activity_archive"];

  public static LibrarySchemaPart SchemaPart { get; } = new("retired-track-formats", Array.Empty<string>(), Purge);

  /// <summary>Removes every track file and workout source of a retired format.</summary>
  public static void Purge(SqliteCommand command)
  {
    var names = System.Text.Json.JsonSerializer.Serialize(Names);
    var files = new List<string>();
    command.Parameters.Clear();
    command.CommandText = "SELECT file_key FROM track_files WHERE format IN (SELECT value FROM json_each($names));";
    command.Parameters.AddWithValue("$names", names);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        files.Add(reader.GetString(0));
      }
    }

    foreach (var file in files)
    {
      command.Parameters.Clear();
      command.CommandText = "DELETE FROM track_file_paths WHERE file_key = $key;";
      command.Parameters.AddWithValue("$key", file);
      command.ExecuteNonQuery();
      ReadTracksStageExecutor.ReleaseContent(command, file);
    }

    // Sources of an archive's entries carried the archive's key and an entry, so a source can outlive its file's row.
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM activity_sources WHERE format IN (SELECT value FROM json_each($names));";
    command.Parameters.AddWithValue("$names", names);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }
}
