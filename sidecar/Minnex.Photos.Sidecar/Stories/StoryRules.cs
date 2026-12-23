using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The version of the rules the day captions, chapters and trips were made by. A library made by older rules asks, at
/// startup, for the days and trips of the photos the change reaches to be made again.
/// </summary>
internal static class StoryRules
{
  /// <summary>
  /// 2: the people of a photo are told in its day's caption, its chapter and its trip (people never marked hidden or
  /// shown were left out before).
  /// 3: a workout import makes the days and trips around its workouts again, so a trip lists the workouts of its days
  /// and a day's caption the workouts of its photos (a workout imported after the photos was left out before).
  /// 4: a day's caption and chapter say whose place its photos were taken at ("At Anna’s place", "At home"), as the
  /// photo view does (the name of the area was told before).
  /// 5: a birthday heads a day's caption only when the person is in the day's photos.
  /// 6: a stay's key holds the record of the place, and a caption the record behind its place word, so that whose place
  /// it was is read when a page is read (the label was kept before, with the names of people hidden since).
  /// </summary>
  public const int Version = 6;

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS story_rules (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL
      );
      """;

  /// <summary>
  /// Asks for the days and trips of the photos the newer rules reach again when the library was made by older rules.
  /// The request and the version are written in one transaction, so a start that stops never leaves one without the other.
  /// </summary>
  public static void RequestStale(string databasePath, EngineDerivationRequests derivations)
  {
    ArgumentNullException.ThrowIfNull(derivations);
    Action requested;
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = Schema + "SELECT COALESCE((SELECT version FROM story_rules WHERE id = 1), 0);";
      var stored = (long)command.ExecuteScalar()!;
      if (stored >= Version)
      {
        return;
      }

      // More photos than one pass of the days and trips holds are made again in one pass over the library: a pass for
      // each few thousand of them would read the library each time.
      var stale = Stale(command, stored);
      var reason = EngineReason.ForRules(EngineDerivationRequests.StoryRules, "story_rules", Version);
      requested = stale.Count > FindTripsStageExecutor.ItemsPerPass
          ? derivations.SaveForLibrary(command, EngineDerivationRequests.StoryRules, reason)
          : derivations.Save(command, EngineDerivationRequests.StoryRules, stale, reason);
      command.CommandText = "INSERT INTO story_rules (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
      command.Parameters.AddWithValue("$version", Version);
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    requested();
  }

  /// <summary>The photos the rules newer than <paramref name="stored"/> reach.</summary>
  private static IReadOnlyList<string> Stale(SqliteCommand command, long stored)
  {
    var queries = new List<string>();
    if (stored < 2)
    {
      queries.Add("""
          SELECT ip.minnex_item_id AS id FROM item_people AS ip
          JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
          """);
    }

    if (stored < 3)
    {
      // The photos linked to a workout, and one member of each trip: trips are found again around their members' days.
      queries.Add("""
          SELECT l.minnex_item_id AS id FROM activity_links AS l
          JOIN minnex_items AS m ON m.id = l.minnex_item_id AND m.state = 'active'
          """);
      queries.Add("SELECT (SELECT minnex_item_id FROM trip_items WHERE trip_id = t.id LIMIT 1) AS id FROM trips AS t");
    }

    if (stored < 6)
    {
      // The photos taken at someone's home or at a workplace: their days say whose place it was, by the record.
      queries.Add("""
          SELECT a.minnex_item_id AS id FROM item_at_places AS a
          JOIN minnex_items AS m ON m.id = a.minnex_item_id AND m.state = 'active'
          """);
    }

    if (stored < 5)
    {
      // The photos taken on someone's birthday: their days no longer name a birthday without that person.
      queries.Add("""
          SELECT d.minnex_item_id AS id FROM item_days AS d
          JOIN minnex_items AS m ON m.id = d.minnex_item_id AND m.state = 'active'
          WHERE d.rough = 0 AND substr(d.date, 6, 5) IN (SELECT substr(born, 6, 5) FROM persons WHERE length(born) = 10)
          """);
    }

    command.CommandText = $"SELECT DISTINCT id FROM ({string.Join(" UNION ALL ", queries)}) WHERE id IS NOT NULL ORDER BY 1;";
    var items = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      items.Add(reader.GetString(0));
    }

    return items;
  }
}
