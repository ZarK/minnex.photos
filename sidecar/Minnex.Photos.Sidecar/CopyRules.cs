using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The version of the rules copies were found by, and of the rules a photo takes its time from its files by. A library
/// found by older rules (a recorded time kept any two files apart, a look-alike was compared only on its own day)
/// forgets the decisions the changed rules made and marks the files they touched unswept; this runs in the
/// background, a write turn at a time, and never blocks photos from showing. A user's "not the same photo" is never
/// forgotten. The markers are durable and only the work itself clears them, so every start asks again for what is
/// left: a file marked unswept stays so until a sweep takes it, and a photo whose time older rules chose says so in
/// its provenance until it is fused again.
/// </summary>
internal static class CopyRules
{
  /// <summary>
  /// 1: the decisions older rules made by a recorded time, or through a group, are forgotten; a look-alike at 0.95 or
  /// more is compared on any day. A recorded time keeps no files apart.
  /// 2: the decisions older rules made by camera counters, content identifiers, or exposure are forgotten too;
  /// metadata disagreements keep no files apart.
  /// </summary>
  public const int Version = 2;

  /// <summary>Decisions forgotten, or files marked unswept, in one write turn.</summary>
  public const int RowsPerTurn = 50_000;

  /// <summary>Photos whose time is checked against their files' stored facts in one read.</summary>
  private const int ItemsPerRead = 2_000;

  private const string Schema = """
      CREATE TABLE IF NOT EXISTS copy_rules (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          version INTEGER NOT NULL,                     -- The rules the copies were found by
          time_version INTEGER NOT NULL DEFAULT 0       -- The time rules every photo they can change took its time by
      );
      """;

  /// <summary>
  /// Brings a library found by older rules up to these rules, asks for the copies of every unswept file to be found
  /// again (<see cref="EngineDerivationRequests.CopyRules"/>), and for the photos whose time older rules chose to take
  /// their time again (<see cref="RequestStaleTimes"/>).
  /// </summary>
  /// <param name="rowsPerTurn">Decisions forgotten, or files marked unswept, in one write turn.</param>
  public static void RequestStale(string databasePath, EngineDerivationRequests derivations, int rowsPerTurn = RowsPerTurn)
  {
    ArgumentNullException.ThrowIfNull(derivations);
    ArgumentOutOfRangeException.ThrowIfLessThan(rowsPerTurn, 1);
    var (version, timeVersion) = StoredVersions(databasePath);
    if (version < Version)
    {
      ForgetChangedDecisions(databasePath, rowsPerTurn);
      MarkUnswept(databasePath, CanonicalCopiesWithLookAlikesOnOtherDays(databasePath), rowsPerTurn);
    }

    var unswept = UnsweptItems(databasePath);
    if (unswept.Count > 0)
    {
      // After the rules changed, or for the files an earlier start left unswept.
      derivations.Request(
          EngineDerivationRequests.CopyRules,
          unswept,
          version < Version ? EngineReason.ForRules(EngineDerivationRequests.CopyRules, "copy_rules", Version) : EngineReason.ForLibrary(EngineDerivationRequests.CopyRules));
    }

    if (timeVersion < CopyCaptureTimes.RulesVersion)
    {
      RequestStaleTimes(databasePath, derivations, unswept);
    }
  }

  /// <summary>
  /// The version the library's copies were found by, and the time rules version every photo they can change was
  /// fused by; 0 before there were versions. A table without the time version gains it.
  /// </summary>
  public static (long Version, long TimeVersion) StoredVersions(string databasePath)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = Schema + "SELECT COUNT(*) FROM pragma_table_info('copy_rules') WHERE name = 'time_version';";
    if ((long)command.ExecuteScalar()! == 0)
    {
      command.CommandText = "ALTER TABLE copy_rules ADD COLUMN time_version INTEGER NOT NULL DEFAULT 0;";
      command.ExecuteNonQuery();
    }

    command.CommandText = "SELECT COALESCE((SELECT version FROM copy_rules WHERE id = 1), 0), COALESCE((SELECT time_version FROM copy_rules WHERE id = 1), 0);";
    using var reader = command.ExecuteReader();
    reader.Read();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  /// <summary>
  /// The photos with a file a sweep would take that no sweep took at its revision: an active revision that is not
  /// damaged, in a photo that is not deleted (<see cref="SweepFile.Comparable"/>). A file no sweep can take never
  /// keeps a photo asked for.
  /// </summary>
  public static IReadOnlyList<string> UnsweptItems(string databasePath) => Items(databasePath, """
      SELECT DISTINCT c.minnex_item_id
      FROM (SELECT file_copy_id, revision_id FROM copy_file_facts WHERE swept_revision_id IS NULL) AS f
      CROSS JOIN file_copies AS c ON c.id = f.file_copy_id AND c.active_revision_id = f.revision_id
      CROSS JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
      WHERE COALESCE((SELECT r.state = 'damaged' FROM file_copy_revisions AS r WHERE r.file_copy_id = c.id ORDER BY r.seq DESC LIMIT 1), 0) = 0
      ORDER BY c.minnex_item_id;
      """);

  /// <summary>
  /// Asks for the photos whose time older rules chose (their provenance names no <c>timeRules</c> of this version)
  /// to be fused again: every photo of several files, and a photo whose time is a day a clock writes when it knows no
  /// date or before photographs. A photo whose time now comes from another file, or from none, takes its time again
  /// with what follows it (<see cref="EngineDerivationRequests.CopyTimes"/>); a photo whose time stays is only fused
  /// again, which records the rules (<see cref="EngineDerivationRequests.CopyTimeRules"/>). The photos of unswept files
  /// take their time when their copies are found again. Once no photo is left, the version is written.
  /// </summary>
  private static void RequestStaleTimes(string databasePath, EngineDerivationRequests derivations, IReadOnlyCollection<string> unswept)
  {
    var stale = StaleTimeItems(databasePath);
    if (stale.Count == 0)
    {
      WriteTimeVersion(databasePath);
      return;
    }

    var sweeping = unswept.ToHashSet(StringComparer.Ordinal);
    var moved = new List<string>();
    var kept = new List<string>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      foreach (var chunk in stale.Where(entry => !sweeping.Contains(entry.MinnexItemId)).Chunk(ItemsPerRead))
      {
        var copies = TimeCopies(connection, chunk.Select(entry => entry.MinnexItemId));
        foreach (var (minnexItemId, storedFrom) in chunk)
        {
          var (known, from) = TimeFrom(copies.GetValueOrDefault(minnexItemId) ?? new List<TimeCopy>());
          (known && from == storedFrom ? kept : moved).Add(minnexItemId);
        }
      }
    }

    if (moved.Count > 0)
    {
      derivations.Request(EngineDerivationRequests.CopyTimes, moved, EngineReason.ForRules(EngineDerivationRequests.CopyTimes, "copy_time_rules", CopyCaptureTimes.RulesVersion));
    }

    if (kept.Count > 0)
    {
      derivations.Request(EngineDerivationRequests.CopyTimeRules, kept, EngineReason.ForRules(EngineDerivationRequests.CopyTimeRules, "copy_time_rules", CopyCaptureTimes.RulesVersion));
    }
  }

  /// <summary>
  /// The photos whose time older rules chose and these rules can change, with the file copy their time comes from:
  /// active photos of several files, or with a time on an epoch day, the day before one, or before photographs.
  /// </summary>
  private static IReadOnlyList<(string MinnexItemId, string? From)> StaleTimeItems(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT e.minnex_item_id, json_extract(e.provenance, '$.capturedAt.fileCopyId')
        FROM effective_values AS e
        CROSS JOIN minnex_items AS m ON m.id = e.minnex_item_id
        WHERE m.state = 'active'
          AND (m.file_copy_count >= 2
               OR substr(e.captured_at_local, 1, 10) IN ('1970-01-01', '1969-12-31', '1980-01-01', '1979-12-31', '1904-01-01', '1903-12-31')
               OR e.captured_at_local < $firstYear)
          AND COALESCE(json_extract(e.provenance, '$.timeRules'), 0) < $version
        ORDER BY e.minnex_item_id;
        """;
    command.Parameters.AddWithValue("$firstYear", CopyCaptureTimes.FirstPhotoYear.ToString(System.Globalization.CultureInfo.InvariantCulture));
    command.Parameters.AddWithValue("$version", CopyCaptureTimes.RulesVersion);
    var items = new List<(string, string?)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      items.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
    }

    return items;
  }

  /// <summary>A file copy of a photo as its time reads it: its active revision, whether it is set aside, and its stored facts.</summary>
  private sealed record TimeCopy(string FileCopyId, string? RevisionId, bool SetAside, CopyFileFacts? Facts);

  private static Dictionary<string, List<TimeCopy>> TimeCopies(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.minnex_item_id, c.id, c.active_revision_id, COALESCE(i.set_aside, 0)
        FROM file_copies AS c
        LEFT JOIN file_copy_intent AS i ON i.file_copy_id = c.id
        WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids))
        ORDER BY c.minnex_item_id, c.first_seen_at, c.id;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var rows = new List<(string MinnexItemId, string FileCopyId, string? RevisionId, bool SetAside)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3) == 1));
      }
    }

    var facts = CopyFileFactsStore.Read(connection, rows.Select(row => row.FileCopyId));
    var copies = new Dictionary<string, List<TimeCopy>>(StringComparer.Ordinal);
    foreach (var row in rows)
    {
      if (!copies.TryGetValue(row.MinnexItemId, out var list))
      {
        list = new List<TimeCopy>();
        copies[row.MinnexItemId] = list;
      }

      list.Add(new TimeCopy(row.FileCopyId, row.RevisionId, row.SetAside, facts.GetValueOrDefault(row.FileCopyId)));
    }

    return copies;
  }

  /// <summary>
  /// The file copy a photo's time comes from by these rules, as fusion chooses it (<see cref="CopyCaptureTimes.Merge"/>),
  /// or null for no time; unknown while a file's facts at its active revision are not read yet.
  /// </summary>
  private static (bool Known, string? From) TimeFrom(IReadOnlyList<TimeCopy> copies)
  {
    if (copies.Count == 0 || copies.Any(copy => copy.RevisionId is not null && copy.Facts?.RevisionId != copy.RevisionId))
    {
      return (false, null);
    }

    if (copies.All(copy => copy.Facts is null))
    {
      return (true, null);
    }

    var merged = CopyCaptureTimes.Merge(copies
        .Select(copy => new CopyCaptureTime(copy.FileCopyId, copy.Facts?.Time ?? FileCaptureTime.None, copy.Facts?.Origin == CaptureOrigins.Camera, copy.SetAside))
        .ToArray());
    return (true, merged.Time.Local is null ? null : merged.CopyId);
  }

  private static void WriteTimeVersion(string databasePath)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = Schema + "UPDATE copy_rules SET time_version = $version WHERE id = 1;";
    command.Parameters.AddWithValue("$version", CopyCaptureTimes.RulesVersion);
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Forgets the pairs refused by metadata vetoes (recorded time, camera counters, content identifiers, or exposure),
  /// and those refused only through their groups, and marks their files unswept: each batch is read in the order of
  /// the pairs, then forgotten in a write turn of its own, so a stop leaves the rest for the next start.
  /// </summary>
  private static void ForgetChangedDecisions(string databasePath, int rowsPerTurn)
  {
    (string A, string B)? after = null;
    while (true)
    {
      var pairs = new List<(string A, string B)>();
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      using (var command = connection.CreateCommand())
      {
        // The row value keeps the read a seek on the primary key from where the last batch ended.
        command.CommandText = $"""
            SELECT file_copy_a_id, file_copy_b_id FROM copy_pair_decisions
            WHERE signal IN ('vetoed_by_time', 'vetoed_by_counter', 'vetoed_by_content_id', 'vetoed_by_exposure', 'vetoed_by_group'){(after is null ? string.Empty : " AND (file_copy_a_id, file_copy_b_id) > ($a, $b)")}
            ORDER BY file_copy_a_id, file_copy_b_id
            LIMIT $limit;
            """;
        if (after is { } last)
        {
          command.Parameters.AddWithValue("$a", last.A);
          command.Parameters.AddWithValue("$b", last.B);
        }

        command.Parameters.AddWithValue("$limit", rowsPerTurn);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          pairs.Add((reader.GetString(0), reader.GetString(1)));
        }
      }

      if (pairs.Count == 0)
      {
        return;
      }

      using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
      using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
      using (var transaction = connection.BeginTransaction(deferred: false))
      using (var command = connection.CreateCommand())
      {
        command.Transaction = transaction;
        // A pair a sweep decided again since the read keeps its new decision.
        command.CommandText = """
            DELETE FROM copy_pair_decisions
            WHERE (file_copy_a_id, file_copy_b_id) IN (SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]') FROM json_each($pairs))
              AND signal IN ('vetoed_by_time', 'vetoed_by_counter', 'vetoed_by_content_id', 'vetoed_by_exposure', 'vetoed_by_group');
            UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id IN (SELECT value FROM json_each($files));
            """;
        command.Parameters.AddWithValue("$pairs", JsonSerializer.Serialize(pairs.Select(pair => new[] { pair.A, pair.B })));
        command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(pairs.SelectMany(pair => new[] { pair.A, pair.B }).Distinct(StringComparer.Ordinal)));
        command.ExecuteNonQuery();
        transaction.Commit();
      }

      after = pairs[^1];
    }
  }

  /// <summary>
  /// The canonical copies of the minnex items with a look-alike at 0.95 or more taken on another day (both days
  /// sure) that no sweep decided yet: the older rules never compared them, and a sweep of the canonical copy does.
  /// </summary>
  private static IReadOnlyList<string> CanonicalCopiesWithLookAlikesOnOtherDays(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var items = Items(connection, "SELECT s.minnex_item_id FROM similar_items AS s JOIN minnex_items AS m ON m.id = s.minnex_item_id AND m.state = 'active' ORDER BY s.minnex_item_id;");
    var marked = new HashSet<string>(StringComparer.Ordinal);
    foreach (var chunk in items.Chunk(2_000))
    {
      var near = SimilarItemsStore.Read(connection, chunk)
          .SelectMany(list => list.Value.Neighbors
              .Where(neighbor => neighbor.Cosine >= CopyCandidates.AnyDayLookAlikeCosine && neighbor.MinnexItemId != list.Key)
              .Select(neighbor => (Item: list.Key, Neighbor: neighbor.MinnexItemId)))
          .ToArray();
      if (near.Length == 0)
      {
        continue;
      }

      var canonicalOf = CopySweepStore.CanonicalCopies(connection, near.SelectMany(pair => new[] { pair.Item, pair.Neighbor }));
      var facts = CopyFileFactsStore.Read(connection, canonicalOf.Values);
      CopyMoment? TimeOf(string minnexItemId) =>
          canonicalOf.TryGetValue(minnexItemId, out var copy) && facts.TryGetValue(copy, out var fact) ? fact.CopyMoment : null;
      var otherDays = near
          .Where(pair => TimeOf(pair.Item) is { IsWeak: false } own && TimeOf(pair.Neighbor) is { IsWeak: false } other && own.Day != other.Day)
          .Select(pair => (Copy: canonicalOf[pair.Item], Pair: CopyCandidate.Create(canonicalOf[pair.Item], canonicalOf[pair.Neighbor], CopyCandidateSource.LookAlike)))
          .ToArray();
      var decided = Decided(connection, otherDays.Select(entry => entry.Pair));
      marked.UnionWith(otherDays.Where(entry => !decided.Contains((entry.Pair.First, entry.Pair.Second))).Select(entry => entry.Copy));
    }

    return marked.OrderBy(id => id, StringComparer.Ordinal).ToArray();
  }

  /// <summary>The pairs among these that a sweep decided.</summary>
  private static HashSet<(string, string)> Decided(SqliteConnection connection, IEnumerable<CopyCandidate> pairs)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT file_copy_a_id, file_copy_b_id FROM copy_pair_decisions
        WHERE (file_copy_a_id, file_copy_b_id) IN (SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]') FROM json_each($pairs));
        """;
    command.Parameters.AddWithValue("$pairs", JsonSerializer.Serialize(pairs.Select(pair => new[] { pair.First, pair.Second })));
    var decided = new HashSet<(string, string)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      decided.Add((reader.GetString(0), reader.GetString(1)));
    }

    return decided;
  }

  /// <summary>Marks file copies unswept, a write turn per batch; the last turn writes the version.</summary>
  private static void MarkUnswept(string databasePath, IReadOnlyList<string> fileCopyIds, int rowsPerTurn)
  {
    var batches = fileCopyIds.Chunk(rowsPerTurn).ToList();
    if (batches.Count == 0)
    {
      batches.Add(Array.Empty<string>());
    }

    for (var index = 0; index < batches.Count; index++)
    {
      using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
      using var connection = PipelineSqlite.OpenReadWrite(databasePath);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = "UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id IN (SELECT value FROM json_each($files));";
      command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(batches[index]));
      command.ExecuteNonQuery();
      if (index == batches.Count - 1)
      {
        command.Parameters.Clear();
        command.CommandText = Schema + "INSERT INTO copy_rules (id, version) VALUES (1, $version) ON CONFLICT (id) DO UPDATE SET version = excluded.version;";
        command.Parameters.AddWithValue("$version", Version);
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }
  }

  private static IReadOnlyList<string> Items(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return Items(connection, sql);
  }

  private static IReadOnlyList<string> Items(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }
}
