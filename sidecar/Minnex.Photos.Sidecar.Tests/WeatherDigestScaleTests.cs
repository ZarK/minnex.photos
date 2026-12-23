using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>The weather read of the import digest grows with the import, not with its square.</summary>
internal static class WeatherDigestScaleTests
{
  private const string JobId = "job_weather_scale";

  public static void Run()
  {
    TheWeatherReadOfTheDigestGrowsWithTheImportNotItsSquare();
    Console.WriteLine("Weather digest scale tests passed.");
  }

  private static void TheWeatherReadOfTheDigestGrowsWithTheImportNotItsSquare()
  {
    var (fromCacheAtOne, stepsAtOne) = Measure(1_000);
    var (fromCacheAtTwo, stepsAtTwo) = Measure(2_000);
    Console.WriteLine($"Weather digest: the count from the cache took {stepsAtOne:N0} steps at 1,000 photos and {stepsAtTwo:N0} at 2,000.");
    Require(fromCacheAtOne == 600 && fromCacheAtTwo == 1_200, $"60% of the photos got their weather from the cache; got {fromCacheAtOne} and {fromCacheAtTwo}.");
    Require(
        stepsAtTwo <= stepsAtOne + 50,
        $"From-cache counter lookup must stay O(1) regardless of import size; it took {stepsAtOne:N0} and {stepsAtTwo:N0}.");
  }

  /// <summary>
  /// A made-up library with weather on and <paramref name="photos"/> photos with an hour's weather, 60% of them settled
  /// by the cache stage. Answers the digest's count from the cache and the SQLite steps of its read.
  /// </summary>
  private static (long FromCache, long Steps) Measure(int photos)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var ids = Enumerable.Range(0, photos).Select(index => $"minnex_item_{index:D6}").ToArray();
    var cachedCount = photos * 6 / 10;
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path, Pooling = false, ForeignKeys = false }.ToString());
    connection.Open();
    using (var transaction = connection.BeginTransaction())
    {
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = $"""
          INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('weather.enabled', 'true', 'c', '2026-09-29T12:00:00.000Z');
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_cache', '{JobId}', 'weather_from_cache', 'weather_from_cache', '2026-09-29T12:00:00.000Z');
          INSERT INTO subtask_counts (subtask_id, counter, label, total) VALUES ('subtask_cache', '{WeatherImportDigestPart.FromCacheCounter}', '', {cachedCount});
          """;
      command.ExecuteNonQuery();
      command.CommandText = "INSERT INTO item_weather (minnex_item_id, state, stage_version, updated_at) VALUES ($id, 'hour', 1, '2026-09-29T12:00:00.000Z');";
      var id = command.Parameters.Add("$id", SqliteType.Text);
      for (var item = 0; item < photos; item++)
      {
        id.Value = ids[item];
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }

    var digest = new JsonObject();
    var items = ids.Select(minnexItemId => new ImportDigestItem("discovered_" + minnexItemId, "file_copy_" + minnexItemId, "revision_" + minnexItemId, minnexItemId, "2019", true)).ToArray();
    new WeatherImportDigestPart().Fill(new ImportDigestContext(connection, JobId, items, digest), CancellationToken.None);
    var fromCache = digest["weather"]!["fromCache"]!.GetValue<long>();
    return (fromCache, Steps(connection));
  }

  /// <summary>The VM steps of the digest's count from the cache, as SQLite counts them for the statement.</summary>
  private static long Steps(SqliteConnection connection)
  {
    var handle = connection.Handle!;
    Require(SQLitePCL.raw.sqlite3_prepare_v2(handle, WeatherImportDigestPart.FromCacheCount, out var statement) == SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_errmsg(handle).utf8_to_string());
    using (statement)
    {
      SQLitePCL.raw.sqlite3_bind_text(statement, SQLitePCL.raw.sqlite3_bind_parameter_index(statement, "$counter"), WeatherImportDigestPart.FromCacheCounter);
      SQLitePCL.raw.sqlite3_bind_text(statement, SQLitePCL.raw.sqlite3_bind_parameter_index(statement, "$stage"), "weather_from_cache");
      SQLitePCL.raw.sqlite3_bind_text(statement, SQLitePCL.raw.sqlite3_bind_parameter_index(statement, "$jobId"), JobId);
      Require(SQLitePCL.raw.sqlite3_step(statement) == SQLitePCL.raw.SQLITE_ROW, "The count answers one row.");
      return SQLitePCL.raw.sqlite3_stmt_status(statement, SQLitePCL.raw.SQLITE_STMTSTATUS_VM_STEP, 0);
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
