using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The version of the rules the stacks above bursts were made by. A library made by older rules, or before there were
/// such stacks, asks at startup for every photo with a time of day to be folded again.
/// </summary>
internal static class StackLevelRules
{
  /// <summary>1: photos taken in the same moment, look-alikes and scenes (<see cref="StackLevels.Rules"/>).</summary>
  public const int Version = 1;

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS stack_level_rules (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL
      );
      """;

  /// <summary>
  /// Asks for the stacks above bursts of every photo that takes part in them when the library was made by older rules.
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
      command.CommandText = Schema + "SELECT COALESCE((SELECT version FROM stack_level_rules WHERE id = 1), 0);";
      if ((long)command.ExecuteScalar()! >= Version)
      {
        return;
      }

      command.CommandText = """
          SELECT e.minnex_item_id FROM effective_values AS e
          JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
          WHERE e.captured_at_precision = 'datetime' AND e.captured_at_sort_key IS NOT NULL AND COALESCE(e.is_scan, 0) = 0;
          """;
      var items = new List<string>();
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          items.Add(reader.GetString(0));
        }
      }

      requested = derivations.Save(command, EngineDerivationRequests.StackLevels, items, EngineReason.ForRules(EngineDerivationRequests.StackLevels, "stack_levels", Version));
      command.CommandText = "INSERT INTO stack_level_rules (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
      command.Parameters.AddWithValue("$version", Version);
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    requested();
  }
}
