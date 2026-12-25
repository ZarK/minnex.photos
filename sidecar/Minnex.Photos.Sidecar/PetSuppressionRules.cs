using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One-time rule sweep for existing libraries that already stored nested auto-detected animal boxes (such as a cat's
/// tight head box inside its full-body box) before <see cref="Minnex.Node.Runtime.AnimalDetector"/> suppressed nested
/// containment. Only active items with more than one current auto animal face are inspected; folded items request
/// <see cref="EngineDerivationRequests.FoldedFaces"/> so pet learning and counts refresh cleanly.
/// </summary>
internal static class PetSuppressionRules
{
  /// <summary>1: nested auto-detected animal boxes on the same photo fold into the enclosing animal box.</summary>
  public const int Version = 1;

  /// <summary>Photos folded in one write turn.</summary>
  public const int ItemsPerTurn = 500;

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS pet_suppression_rules (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL
      );
      """;

  /// <summary>Folds nested animal faces in a library made by older rules; returns how many nested faces were collapsed.</summary>
  public static int Run(string databasePath, IntentService intent, EngineDerivationRequests derivations, int itemsPerTurn = ItemsPerTurn)
  {
    ArgumentNullException.ThrowIfNull(intent);
    ArgumentNullException.ThrowIfNull(derivations);
    ArgumentOutOfRangeException.ThrowIfLessThan(itemsPerTurn, 1);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = Schema + "SELECT COALESCE((SELECT version FROM pet_suppression_rules WHERE id = 1), 0);";
      if ((long)command.ExecuteScalar()! >= Version)
      {
        return 0;
      }
    }

    var folded = 0;
    var failed = false;
    var touched = new List<string>();
    foreach (var batch in Items(databasePath, MultiAnimalItems).Chunk(itemsPerTurn))
    {
      try
      {
        using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
        using var connection = PipelineSqlite.OpenReadWrite(databasePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        var batchTouched = new List<string>();
        var count = intent.FoldNestedAnimalFaces(connection, transaction, batch, batchTouched);
        transaction.Commit();
        if (count > 0)
        {
          folded += count;
          touched.AddRange(batchTouched);
        }
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        failed = true;
        Console.Error.WriteLine($"Nested pet faces on {batch.Length} photos could not be collapsed: {ex.Message}");
      }
    }

    var reason = EngineReason.ForRules(EngineDerivationRequests.FoldedFaces, "pet_suppression_rules", Version);
    if (failed)
    {
      if (touched.Count > 0)
      {
        derivations.Request(EngineDerivationRequests.FoldedFaces, touched, reason);
      }

      return folded;
    }

    Action requested;
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      requested = touched.Count > 0
          ? derivations.Save(command, EngineDerivationRequests.FoldedFaces, touched, reason)
          : () => { };
      command.CommandText = Schema + "INSERT INTO pet_suppression_rules (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
      command.Parameters.AddWithValue("$version", Version);
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    requested();
    return folded;
  }

  private const string MultiAnimalItems = """
      SELECT COALESCE(a.minnex_item_id, f.minnex_item_id) AS item_id
      FROM faces AS f
      LEFT JOIN minnex_item_aliases AS a ON a.alias_id = f.minnex_item_id
      JOIN minnex_items AS m ON m.id = COALESCE(a.minnex_item_id, f.minnex_item_id) AND m.state = 'active'
      WHERE f.kind = 'animal' AND f.detection_source = 'auto' AND f.state = 'current'
      GROUP BY item_id
      HAVING COUNT(*) > 1
      ORDER BY item_id;
      """;

  private static IReadOnlyList<string> Items(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var items = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      items.Add(reader.GetString(0));
    }

    return items;
  }
}
