using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The version of the rules that choose the file a photo shows. A library whose photos were merged by older rules (a
/// RAW never showed, then the RAW of a pair showed it; a copy saved smaller under its original's size counted as large
/// as it; a copy saved again showed in place of its original when it was found first) asks once, in the background, for
/// the photos these rules give another shown file to be merged again (<see cref="EngineDerivationRequests.ShownFiles"/>):
/// each then shows the file these rules choose, and its picture steps read that file once. A photo whose file the user chose keeps it, and so does a
/// photo whose other files are only as rich as the one it shows. The request and the version are written together, so a
/// start that stops before asks again at the next start.
/// </summary>
internal static class ShownFileRules
{
  /// <summary>
  /// 1: a RAW whose previews are as large as its stills' shows the photo, a file counts with the size its preview shows
  /// when that is smaller, and the original a shown file was saved again from (as rich, less compressed and written
  /// before it) shows in its place.
  /// 2: of two files of one format and size written at the same time (a copy whose tool kept the original's time), the
  /// less compressed shows.
  /// 3: the RAW of a RAW+JPEG pair never shows its photo unless the user chose it.
  /// </summary>
  public const int Version = 3;

  /// <summary>Photos whose shown file is chosen again in one read.</summary>
  private const int ItemsPerRead = 2_000;

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS shown_file_rules (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL                      -- The rules every photo's shown file was chosen by
      );
      """;

  /// <summary>
  /// Asks for the photos these rules give another shown file to be merged again, when the library's photos were merged
  /// by older rules, and records the version. Returns how many photos it asked for.
  /// </summary>
  public static int RequestStale(string databasePath, EngineDerivationRequests derivations)
  {
    ArgumentNullException.ThrowIfNull(derivations);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = Schema + "SELECT COALESCE((SELECT version FROM shown_file_rules WHERE id = 1), 0);";
      if ((long)command.ExecuteScalar()! >= Version)
      {
        return 0;
      }
    }

    var stale = Stale(databasePath);
    Action requested;
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      requested = derivations.Save(command, EngineDerivationRequests.ShownFiles, stale, EngineReason.ForRules(EngineDerivationRequests.ShownFiles, "shown_files", Version));
      command.CommandText = Schema + "INSERT INTO shown_file_rules (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
      command.Parameters.AddWithValue("$version", Version);
      command.ExecuteNonQuery();
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    requested();
    return stale.Count;
  }

  /// <summary>
  /// The active photos of several files the user chose no file for whose canonical copy is not the one these rules
  /// choose, read a page of photos at a time in the order of their ids, with the stored facts of their files.
  /// </summary>
  public static IReadOnlyList<string> Stale(string databasePath)
  {
    var stale = new List<string>();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var weights = VisualCopyWeights.Read(connection);
    using var page = connection.CreateCommand();
    page.CommandText = """
        SELECT m.id FROM minnex_items AS m
        WHERE m.id > $after AND m.state = 'active' AND m.file_copy_count >= 2
          AND NOT EXISTS (SELECT 1 FROM minnex_item_canonical_choices AS c WHERE c.minnex_item_id = m.id)
        ORDER BY m.id
        LIMIT $limit;
        """;
    var after = page.Parameters.AddWithValue("$after", string.Empty);
    page.Parameters.AddWithValue("$limit", ItemsPerRead);
    while (true)
    {
      var ids = new List<string>();
      using (var reader = page.ExecuteReader())
      {
        while (reader.Read())
        {
          ids.Add(reader.GetString(0));
        }
      }

      if (ids.Count == 0)
      {
        return stale;
      }

      var copies = FusionStore.ReadCopies(connection, ids);
      var facts = CopyFileFactsStore.Read(connection, copies.Values.SelectMany(list => list).Select(copy => copy.FileCopyId));
      foreach (var (id, list) in copies)
      {
        var withFacts = list.Select(copy => facts.TryGetValue(copy.FileCopyId, out var fact) && fact.RevisionId == copy.RevisionId ? copy with { Facts = fact } : copy).ToArray();
        if (withFacts.Any(copy => copy.Canonical))
        {
          var chosen = MinnexItemFusion.ChooseCanonical(withFacts, FusionIntent.None, weights).CanonicalFileCopyId;
          if (!withFacts.Single(copy => copy.FileCopyId == chosen).Canonical)
          {
            stale.Add(id);
          }
        }
      }

      after.Value = ids[^1];
    }
  }
}
