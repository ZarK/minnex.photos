using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The version of the rule that faces are asked about once per photo. A library whose photos still hold faces found
/// on their other files (merged before the rule) folds them into the faces of the files the photos show
/// (<see cref="IntentCarry.FoldCopyFaces"/>), in the background, a write turn per batch of photos, and then asks once
/// for the owners of the folded faces to be learnt again. Faces still recorded under a photo their file has left
/// follow their file first. The version is written once every batch folded; a start that stopped, or a batch that
/// failed, folds again at the next start, which changes nothing already folded, and asks again for the owners of
/// every photo that holds folded faces.
/// </summary>
internal static class FaceCopyRules
{
  /// <summary>1: a photo's faces are those of the file it shows; faces found on its other files fold into them.</summary>
  public const int Version = 1;

  /// <summary>Photos folded in one write turn.</summary>
  public const int ItemsPerTurn = 500;

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS face_copy_rules (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL
      );
      """;

  /// <summary>Folds the faces of a library made by older rules; returns how many faces stopped being current.</summary>
  /// <param name="itemsPerTurn">Photos folded in one write turn.</param>
  public static int Run(string databasePath, IntentService intent, EngineDerivationRequests derivations, int itemsPerTurn = ItemsPerTurn)
  {
    ArgumentNullException.ThrowIfNull(intent);
    ArgumentNullException.ThrowIfNull(derivations);
    ArgumentOutOfRangeException.ThrowIfLessThan(itemsPerTurn, 1);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = Schema + "SELECT COALESCE((SELECT version FROM face_copy_rules WHERE id = 1), 0);";
      if ((long)command.ExecuteScalar()! >= Version)
      {
        return 0;
      }

      // A face recorded under a photo its file has left goes to the photo that holds the file now.
      command.CommandText = """
          UPDATE faces SET minnex_item_id = (SELECT c.minnex_item_id FROM file_copies AS c WHERE c.id = faces.file_copy_id)
          WHERE file_copy_id IS NOT NULL
            AND EXISTS (SELECT 1 FROM file_copies AS c WHERE c.id = faces.file_copy_id)
            AND (SELECT c.minnex_item_id FROM file_copies AS c WHERE c.id = faces.file_copy_id)
                IS NOT COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = faces.minnex_item_id), faces.minnex_item_id);
          """;
      command.ExecuteNonQuery();
    }

    var folded = 0;
    var failed = false;
    foreach (var batch in Items(databasePath, CurrentFacesOfOtherFiles).Chunk(itemsPerTurn))
    {
      try
      {
        using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
        using var connection = PipelineSqlite.OpenReadWrite(databasePath);
        using var transaction = connection.BeginTransaction(deferred: false);
        folded += intent.FoldCopyFaces(connection, transaction, batch);
        transaction.Commit();
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        // The batch stays as it was and folds at the next start; the other batches go on.
        failed = true;
        Console.Error.WriteLine($"The faces of {batch.Length} photos found on several files could not be folded: {ex.Message}");
      }
    }

    // A learning pass learns the whole library: one request, seeded with every photo that holds folded faces, also
    // takes in the photos a start that stopped folded. The request and the version are written together: a start
    // that stops between them never leaves the version written without the request.
    var relearn = Items(databasePath, FoldedFaces);
    var reason = EngineReason.ForRules(EngineDerivationRequests.FoldedFaces, "face_copy_rules", Version);
    if (failed)
    {
      if (relearn.Count > 0)
      {
        derivations.Request(EngineDerivationRequests.FoldedFaces, relearn, reason);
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
      requested = derivations.Save(command, EngineDerivationRequests.FoldedFaces, relearn, reason);
      command.CommandText = Schema + "INSERT INTO face_copy_rules (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
      command.Parameters.AddWithValue("$version", Version);
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    requested();
    return folded;
  }

  /// <summary>
  /// The photos with a current detected face found on another file than the one their faces were detected on, when
  /// that detection found the faces of its file (an unreadable picture keeps the faces as they are).
  /// </summary>
  private const string CurrentFacesOfOtherFiles = """
      SELECT DISTINCT d.minnex_item_id
      FROM faces AS f
      LEFT JOIN minnex_item_aliases AS a ON a.alias_id = f.minnex_item_id
      JOIN face_detections AS d ON d.minnex_item_id = COALESCE(a.minnex_item_id, f.minnex_item_id)
      JOIN minnex_items AS m ON m.id = d.minnex_item_id AND m.state = 'active'
      WHERE f.detection_source = 'auto' AND f.state = 'current' AND f.revision_id IS NOT d.revision_id
        AND d.state IN ('detected', 'no_faces')
      ORDER BY d.minnex_item_id;
      """;

  /// <summary>The photos that hold a lost detected face of another file than the one their faces were detected on: faces a fold took.</summary>
  private const string FoldedFaces = """
      SELECT DISTINCT d.minnex_item_id
      FROM faces AS f
      JOIN face_detections AS d ON d.minnex_item_id = f.minnex_item_id
      JOIN minnex_items AS m ON m.id = d.minnex_item_id AND m.state = 'active'
      WHERE f.detection_source = 'auto' AND f.state = 'lost' AND f.revision_id IS NOT d.revision_id
      ORDER BY d.minnex_item_id;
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
