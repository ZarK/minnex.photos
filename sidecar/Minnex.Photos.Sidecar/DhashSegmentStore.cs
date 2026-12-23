using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The dHash of every decoded revision cut into the five segments of <see cref="DhashSegments"/>, so copy detection
/// finds the file copies whose picture lies within 4 bits of a picture with five index lookups, for one file as for a
/// sweep. Triggers keep it with <c>perceptual_hashes</c>, whatever writes or removes a hash, and keep the count of
/// hashes it holds, which weighs its buckets, so no lookup counts the library. A library made before the index fills
/// it in the background (<see cref="FillUntilFilledAsync"/>), trying again after a failure; until it is filled, the
/// stages that look up hand their items back (<see cref="AwaitFilled"/>), so no file is decided without the library's
/// photos, and say they wait for it (<see cref="WaitReasons"/>).
/// </summary>
internal static class DhashSegmentStore
{
  /// <summary>
  /// Revisions filled in one write turn. Each turn writes again the index pages its hashes land on, which are spread
  /// over all of each index, so fewer, larger turns write far less.
  /// </summary>
  public const int RevisionsPerTurn = 20_000;

  /// <summary>The segment of a dHash as SQL, the same as <see cref="DhashSegments.Value"/>.</summary>
  private static string Segment(string hash, int segment) => segment switch
  {
    0 => $"(({hash} >> 51) & 8191)",
    1 => $"(({hash} >> 38) & 8191)",
    2 => $"(({hash} >> 25) & 8191)",
    3 => $"(({hash} >> 12) & 8191)",
    _ => $"({hash} & 4095)",
  };

  private static string Segments(string hash) => string.Join(", ", Enumerable.Range(0, DhashSegments.Count).Select(segment => Segment(hash, segment)));

  public static LibrarySchemaPart SchemaPart { get; } = new("dhash_segments", new[]
  {
    """
    -- The dHash of each decoded revision and its five segments (13, 13, 13, 13 and 12 bits): two dHashes at most 4 bits
    -- apart share at least one segment exactly. The triggers on perceptual_hashes keep it.
    CREATE TABLE IF NOT EXISTS dhash_segments (
        revision_id TEXT NOT NULL,
        dhash INTEGER NOT NULL,
        s0 INTEGER NOT NULL,
        s1 INTEGER NOT NULL,
        s2 INTEGER NOT NULL,
        s3 INTEGER NOT NULL,
        s4 INTEGER NOT NULL
    );
    """,
    "CREATE UNIQUE INDEX IF NOT EXISTS idx_dhash_segments_revision ON dhash_segments(revision_id);",
    "CREATE INDEX IF NOT EXISTS idx_dhash_segments_s0 ON dhash_segments(s0, dhash);",
    "CREATE INDEX IF NOT EXISTS idx_dhash_segments_s1 ON dhash_segments(s1, dhash);",
    "CREATE INDEX IF NOT EXISTS idx_dhash_segments_s2 ON dhash_segments(s2, dhash);",
    "CREATE INDEX IF NOT EXISTS idx_dhash_segments_s3 ON dhash_segments(s3, dhash);",
    "CREATE INDEX IF NOT EXISTS idx_dhash_segments_s4 ON dhash_segments(s4, dhash);",
    """
    -- How many revisions dhash_segments holds, kept by its triggers, and whether the hashes a library held before it
    -- existed were filled in.
    CREATE TABLE IF NOT EXISTS dhash_segment_counts (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        revisions INTEGER NOT NULL CHECK (revisions >= 0),
        filled INTEGER NOT NULL CHECK (filled IN (0, 1))
    );
    """,
    // A library without hashes has nothing to fill.
    """
    INSERT INTO dhash_segment_counts (id, revisions, filled)
    SELECT 1, 0, NOT EXISTS (SELECT 1 FROM perceptual_hashes WHERE dhash IS NOT NULL)
    WHERE NOT EXISTS (SELECT 1 FROM dhash_segment_counts);
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS perceptual_hashes_dhash_added AFTER INSERT ON perceptual_hashes WHEN NEW.dhash IS NOT NULL BEGIN
      DELETE FROM dhash_segments WHERE revision_id = NEW.revision_id;
      INSERT INTO dhash_segments (revision_id, dhash, s0, s1, s2, s3, s4) VALUES (NEW.revision_id, NEW.dhash, {Segments("NEW.dhash")});
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS perceptual_hashes_dhash_changed AFTER UPDATE OF dhash ON perceptual_hashes WHEN OLD.dhash IS NOT NEW.dhash BEGIN
      DELETE FROM dhash_segments WHERE revision_id = OLD.revision_id;
      INSERT INTO dhash_segments (revision_id, dhash, s0, s1, s2, s3, s4) SELECT NEW.revision_id, NEW.dhash, {Segments("NEW.dhash")} WHERE NEW.dhash IS NOT NULL;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS perceptual_hashes_dhash_removed AFTER DELETE ON perceptual_hashes BEGIN
      DELETE FROM dhash_segments WHERE revision_id = OLD.revision_id;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS dhash_segments_added AFTER INSERT ON dhash_segments BEGIN
      UPDATE dhash_segment_counts SET revisions = revisions + 1 WHERE id = 1;
    END;
    """,
    """
    CREATE TRIGGER IF NOT EXISTS dhash_segments_removed AFTER DELETE ON dhash_segments BEGIN
      UPDATE dhash_segment_counts SET revisions = revisions - 1 WHERE id = 1;
    END;
    """,
  });

  /// <summary>
  /// Fills the index with the hashes a library held before it existed, a write turn per <paramref name="revisionsPerTurn"/>
  /// hashes in revision order, and records that it is filled; a library filled before is left at once. A start that
  /// stopped fills again from the start, skipping the hashes already in. One connection with the engine writer's page
  /// cache keeps the five indexes' pages between turns. Returns how many hashes it added.
  /// </summary>
  public static int Fill(string databasePath, int revisionsPerTurn = RevisionsPerTurn)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(revisionsPerTurn, 1);
    var added = 0;
    var after = string.Empty;
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using (var cache = connection.CreateCommand())
    {
      cache.CommandText = "PRAGMA cache_size = -65536;";
      cache.ExecuteNonQuery();
    }

    while (true)
    {
      using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = "SELECT filled FROM dhash_segment_counts WHERE id = 1;";
      if (command.ExecuteScalar() is long filled && filled == 1)
      {
        return added;
      }

      // The last revision of this turn's run of hashes, in the order of the hash table's key.
      command.CommandText = "SELECT MAX(revision_id), COUNT(*) FROM (SELECT revision_id FROM perceptual_hashes WHERE revision_id > $after ORDER BY revision_id LIMIT $count);";
      command.Parameters.AddWithValue("$after", after);
      command.Parameters.AddWithValue("$count", revisionsPerTurn);
      string? last;
      long read;
      using (var reader = command.ExecuteReader())
      {
        reader.Read();
        last = reader.IsDBNull(0) ? null : reader.GetString(0);
        read = reader.GetInt64(1);
      }

      if (last is not null)
      {
        command.Parameters.Clear();
        command.CommandText = $"""
            INSERT INTO dhash_segments (revision_id, dhash, s0, s1, s2, s3, s4)
            SELECT p.revision_id, p.dhash, {Segments("p.dhash")}
            FROM perceptual_hashes AS p
            WHERE p.revision_id > $after AND p.revision_id <= $last AND p.dhash IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM dhash_segments AS s WHERE s.revision_id = p.revision_id);
            """;
        command.Parameters.AddWithValue("$after", after);
        command.Parameters.AddWithValue("$last", last);
        added += command.ExecuteNonQuery();
        after = last;
      }

      if (read < revisionsPerTurn)
      {
        command.Parameters.Clear();
        command.CommandText = "UPDATE dhash_segment_counts SET filled = 1 WHERE id = 1;";
        command.ExecuteNonQuery();
      }

      transaction.Commit();
      if (read < revisionsPerTurn)
      {
        return added;
      }
    }
  }

  /// <summary>The first wait before a fill that failed is tried again; each failure doubles it, up to <see cref="FillRetryLongest"/>.</summary>
  private static readonly TimeSpan FillRetryFirst = TimeSpan.FromSeconds(1);

  private static readonly TimeSpan FillRetryLongest = TimeSpan.FromMinutes(1);

  /// <summary>
  /// Fills the index (<see cref="Fill"/>) until it is filled: a fill that fails (the library busy past its wait, a full
  /// disk) is reported and tried again after a wait that doubles with each failure, up to a minute, so the copy steps of
  /// an import never wait for the next start. Returns how many hashes the fill that ended it added.
  /// </summary>
  public static async Task<int> FillUntilFilledAsync(string databasePath, Action<Exception> failed, CancellationToken cancellationToken, TimeSpan? firstWait = null)
  {
    ArgumentNullException.ThrowIfNull(failed);
    var wait = firstWait ?? FillRetryFirst;
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      try
      {
        return Fill(databasePath);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        failed(ex);
      }

      await Task.Delay(wait, cancellationToken);
      wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, FillRetryLongest.Ticks));
    }
  }

  /// <summary>The steps that look up the index and so wait for it to be filled.</summary>
  private static readonly HashSet<string> LookingUp = new(StringComparer.Ordinal)
  {
    CopyStageContracts.JoinNearDuplicatesStageId.Value,
    CopyStageContracts.DetectDuplicatesStageId.Value,
  };

  /// <summary>
  /// Why the given subtasks that have not ended wait: the scheduler's reasons (<paramref name="scheduled"/>), and
  /// <see cref="PipelineWaitReason.PictureIndex"/> for each of a step that looks the index up while the index of a
  /// library made before it is still being filled, as its items are handed back until then.
  /// </summary>
  public static IReadOnlyDictionary<string, string> WaitReasons(string databasePath, IEnumerable<(string SubtaskId, string StageId)> unfinished, IReadOnlyDictionary<string, string> scheduled)
  {
    ArgumentNullException.ThrowIfNull(unfinished);
    ArgumentNullException.ThrowIfNull(scheduled);
    var waiting = unfinished.Where(subtask => LookingUp.Contains(subtask.StageId)).Select(subtask => subtask.SubtaskId).ToArray();
    if (waiting.Length == 0)
    {
      return scheduled;
    }

    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      if (IsFilled(connection))
      {
        return scheduled;
      }
    }

    var reasons = new Dictionary<string, string>(scheduled, StringComparer.Ordinal);
    foreach (var subtaskId in waiting)
    {
      reasons[subtaskId] = PipelineWaitReason.PictureIndex;
    }

    return reasons;
  }

  /// <summary>How long a lane waits for the index of a library made before it to be filled before it hands its items back.</summary>
  private static readonly TimeSpan FillWait = TimeSpan.FromSeconds(1);

  private static readonly TimeSpan FillPoll = TimeSpan.FromMilliseconds(100);

  /// <summary>Whether the index holds every hash of the library: one made before the index holds them once <see cref="Fill"/> is done.</summary>
  public static bool IsFilled(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE((SELECT filled FROM dhash_segment_counts WHERE id = 1), 0);";
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>
  /// Waits on a lane, a second at most, for the index of a library made before it to be filled, and returns whether it
  /// is. Opens and disposes a short-lived read connection per poll check so no SQLite snapshot stays pinned while waiting.
  /// </summary>
  public static bool AwaitFilled(string databasePath, CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    var waited = System.Diagnostics.Stopwatch.StartNew();
    while (true)
    {
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        if (IsFilled(connection))
        {
          return true;
        }
      }

      if (waited.Elapsed >= FillWait)
      {
        return false;
      }

      cancellationToken.WaitHandle.WaitOne(FillPoll);
      cancellationToken.ThrowIfCancellationRequested();
    }
  }

  /// <summary>
  /// Waits on a lane, a second at most, for the index of a library made before it to be filled, and returns whether it
  /// is. A lookup before then would not find the library's photos, so a stage that looks up hands its items back to run
  /// again rather than decide without them; the wait keeps those items from coming back at once.
  /// </summary>
  public static bool AwaitFilled(SqliteConnection connection, CancellationToken cancellationToken)
  {
    var waited = System.Diagnostics.Stopwatch.StartNew();
    while (!IsFilled(connection))
    {
      if (waited.Elapsed >= FillWait)
      {
        return false;
      }

      cancellationToken.WaitHandle.WaitOne(FillPoll);
      cancellationToken.ThrowIfCancellationRequested();
    }

    return true;
  }

  /// <summary>
  /// The current segment-index generation: indexed revision count, highest segment rowid, and whether initial fill
  /// has completed. All three are O(1) lookups used to detect hash changes without scanning the library.
  /// </summary>
  public static DhashSegmentGeneration Generation(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COALESCE((SELECT revisions FROM dhash_segment_counts WHERE id = 1), 0),
               COALESCE((SELECT MAX(rowid) FROM dhash_segments), 0),
               COALESCE((SELECT filled FROM dhash_segment_counts WHERE id = 1), 0);
        """;
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new DhashSegmentGeneration(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2) == 1)
        : new DhashSegmentGeneration(0, 0, false);
  }

  /// <summary>How many revisions the index holds, as its triggers counted them.</summary>
  public static long Population(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE((SELECT revisions FROM dhash_segment_counts WHERE id = 1), 0);";
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// The file copies whose active revision's dHash lies within <paramref name="maxDistance"/> bits of a query's own
  /// dHash or of one of its picture turned, with the fewest bits apart, for every query: what the index holds, and the
  /// queries whose revisions it does not hold yet, which count as held with their own dHashes. A segment value shared by
  /// more than <paramref name="bucketLimit"/> revisions says little and is not searched. A query never finds its own file copy.
  /// </summary>
  public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, int>> Near(
      SqliteConnection connection,
      IReadOnlyList<DhashQuery> queries,
      long bucketLimit,
      int maxDistance = CopyCandidates.IndexDhashDistance)
  {
    var near = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
    if (queries.Count == 0)
    {
      return near;
    }

    var indexed = IndexedRevisions(connection, queries.Select(query => query.RevisionId));
    var unindexed = queries.Where(query => !indexed.Contains(query.RevisionId)).ToArray();
    var ownBuckets = new Dictionary<(int Segment, int Value), List<int>>();
    for (var position = 0; position < unindexed.Length; position++)
    {
      for (var segment = 0; segment < DhashSegments.Count; segment++)
      {
        var key = (segment, DhashSegments.Value(unindexed[position].Dhash, segment));
        if (!ownBuckets.TryGetValue(key, out var list))
        {
          list = new List<int>();
          ownBuckets[key] = list;
        }

        list.Add(position);
      }
    }

    // A bucket holds index rows (positive keys) and the queries the index lacks (their positions, negated); a bucket over
    // the limit is null.
    var buckets = ReadBuckets(connection, queries.SelectMany(query => (query.Turned ?? Array.Empty<long>()).Prepend(query.Dhash)), bucketLimit);
    foreach (var (key, positions) in ownBuckets)
    {
      if (buckets[key] is { } rows)
      {
        rows.AddRange(positions.Select(position => (-1L - position, unindexed[position].Dhash)));
        buckets[key] = rows.Count > bucketLimit ? null : rows;
      }
    }

    using var resolve = connection.CreateCommand();
    resolve.CommandText = """
        SELECT c.id
        FROM dhash_segments AS s
        JOIN file_copies AS c ON c.active_revision_id = s.revision_id
        JOIN minnex_items AS m ON m.id = c.minnex_item_id
        WHERE s.rowid = $row AND m.state = 'active';
        """;
    var row = resolve.Parameters.Add("$row", SqliteType.Integer);
    var fileOfRow = new Dictionary<long, string?>();
    string? FileOf(long key)
    {
      if (key < 0)
      {
        return unindexed[(int)(-1L - key)].FileCopyId;
      }

      if (!fileOfRow.TryGetValue(key, out var file))
      {
        row.Value = key;
        file = resolve.ExecuteScalar() as string;
        fileOfRow[key] = file;
      }

      return file;
    }

    foreach (var query in queries)
    {
      var found = new Dictionary<string, int>(StringComparer.Ordinal);
      foreach (var hash in (query.Turned ?? Array.Empty<long>()).Prepend(query.Dhash))
      {
        for (var segment = 0; segment < DhashSegments.Count; segment++)
        {
          if (buckets[(segment, DhashSegments.Value(hash, segment))] is not { } bucket)
          {
            continue;
          }

          foreach (var (key, other) in bucket)
          {
            var distance = BitOperations.PopCount((ulong)(hash ^ other));
            if (distance > maxDistance || FileOf(key) is not { } file || file == query.FileCopyId)
            {
              continue;
            }

            if (!found.TryGetValue(file, out var known) || distance < known)
            {
              found[file] = distance;
            }
          }
        }
      }

      near[query.FileCopyId] = found;
    }

    return near;
  }

  /// <summary>Buckets read in one statement: the compound of a hundred lookups is prepared once per hundred buckets.</summary>
  private const int BucketsPerStatement = 100;

  /// <summary>
  /// The rows of every bucket the hashes look in, keyed by segment and value, each at most the limit and one more: a
  /// few compound statements read them all, each of its parts a lookup in one segment's index.
  /// </summary>
  private static Dictionary<(int Segment, int Value), List<(long Key, long Hash)>?> ReadBuckets(SqliteConnection connection, IEnumerable<long> hashes, long bucketLimit)
  {
    var wanted = hashes
        .SelectMany(hash => Enumerable.Range(0, DhashSegments.Count).Select(segment => (Segment: segment, Value: DhashSegments.Value(hash, segment))))
        .Distinct()
        .ToArray();
    var buckets = wanted.ToDictionary(key => key, _ => (List<(long Key, long Hash)>?)new List<(long, long)>());
    using var command = connection.CreateCommand();
    foreach (var chunk in wanted.Chunk(BucketsPerStatement))
    {
      command.CommandText = string.Join(
          " UNION ALL ",
          chunk.Select((key, part) => string.Create(CultureInfo.InvariantCulture, $"SELECT {part}, rowid, dhash FROM (SELECT rowid, dhash FROM dhash_segments WHERE s{key.Segment} = {key.Value} LIMIT {bucketLimit + 1})")));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        buckets[chunk[reader.GetInt32(0)]]!.Add((reader.GetInt64(1), reader.GetInt64(2)));
      }
    }

    foreach (var key in wanted)
    {
      if (buckets[key]!.Count > bucketLimit)
      {
        buckets[key] = null;
      }
    }

    return buckets;
  }

  /// <summary>
  /// Every active file copy whose active revision has a stored dHash, ordered by file copy id: used to build an
  /// in-memory <see cref="DhashIndex"/> with <c>t + 1</c> segments when the configured Hamming threshold exceeds 4.
  /// </summary>
  public static IReadOnlyList<(string FileCopyId, long Dhash)> All(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var rows = new List<(string FileCopyId, long Dhash)>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id, p.dhash
        FROM file_copies AS c
        JOIN minnex_items AS m ON m.id = c.minnex_item_id
        JOIN perceptual_hashes AS p ON p.revision_id = c.active_revision_id
        WHERE m.state = 'active' AND p.dhash IS NOT NULL
        ORDER BY c.id;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add((reader.GetString(0), reader.GetInt64(1)));
    }

    return rows;
  }

  /// <summary>
  /// The bucket limit of a library whose index holds <paramref name="population"/> revisions: the larger of
  /// <see cref="CopyCandidates.IndexBucketLimit"/> and 1/<see cref="CopyCandidates.IndexBucketShare"/> of them, as the dHash rule
  /// of <see cref="CopyCandidates"/> does over the files it indexes.
  /// </summary>
  public static long BucketLimit(long population) => Math.Max(CopyCandidates.IndexBucketLimit, population / CopyCandidates.IndexBucketShare);

  private static HashSet<string> IndexedRevisions(SqliteConnection connection, IEnumerable<string> revisionIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT revision_id FROM dhash_segments WHERE revision_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisionIds.Distinct(StringComparer.Ordinal)));
    var indexed = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      indexed.Add(reader.GetString(0));
    }

    return indexed;
  }
}

/// <summary>A file copy whose dHash neighbours are asked for: its active revision, its dHash and the dHashes of its picture turned.</summary>
internal sealed record DhashQuery(string FileCopyId, string RevisionId, long Dhash, IReadOnlyList<long>? Turned);

/// <summary>An O(1) snapshot token for <c>dhash_segments</c> used to decide whether a cached in-memory dHash index is still current.</summary>
internal readonly record struct DhashSegmentGeneration(long Population, long LastRowId, bool Filled);
