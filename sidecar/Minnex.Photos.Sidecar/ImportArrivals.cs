using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Whether an arriving minnex item may show in the Incoming view now, with what an arrival carries
/// from the AI reading, when the feed is read. Only a photo kept out of sight (<see cref="ShownItems.KeptOut"/>)
/// is not shown; how the rest is blurred is the veil's, by the library's settings.
/// </summary>
internal interface IArrivalAssessments
{
  /// <summary>The readings of the given minnex items; an item it does not return is not shown.</summary>
  IReadOnlyDictionary<string, ArrivalReading> Read(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds);
}

/// <param name="Shown">False when the item is kept out of sight.</param>
/// <param name="ContentType">The content type id, <c>photo</c> for an ordinary photo.</param>
/// <param name="PickScore">The fast-path pick score of 14 section 3.3, −60 to 80.</param>
internal sealed record ArrivalReading(bool Shown, string ContentType, int PickScore);

/// <summary>One arrival of an import: a minnex item that has its preview.</summary>
/// <param name="CapturedAt">The capture time as the photo recorded it, <c>YYYY-MM-DDTHH:MM:SS</c>, or null.</param>
/// <param name="Year">The capture year <c>YYYY</c>, or <c>none</c>.</param>
/// <param name="Source">The device label of the revision the item shows (14-incoming-and-import 3.5).</param>
/// <param name="Town">The town of the item's place, or the place's name when it has no town; null without a place.</param>
internal sealed record Arrival(long Seq, string MinnexItemId, string Year, string? CapturedAt, string ContentType, int PickScore, string? ThumbnailVersion, string Source, string? Town);

/// <summary>
/// The arrival feed of each import job (engine contract 1.28, 3.7 <c>library.arrivals</c>;
/// 14-incoming-and-import 3.3 and 4.2). The engine numbers every minnex item of the job when its
/// preview is stored, in the write that stores it, so a photo shows in the Incoming view as soon as
/// it can be drawn and long before the Library takes it in. The feed is filtered when it is read: a
/// photo kept out of sight is left out, and the veil blurs one by the library's settings until its
/// check has run.
/// </summary>
internal static class ImportArrivals
{
  /// <summary>The stage whose stored preview of an item makes it an arrival.</summary>
  public const string FeedingStageId = "generate_thumbnails";

  /// <summary>The newest arrivals a read returns.</summary>
  public const int FeedWindow = 400;

  /// <summary>The arrivals a year keeps for filling its row.</summary>
  public const int YearSamples = 60;

  /// <summary>The arrivals a month or a day keeps for filling its row.</summary>
  public const int PeriodSamples = 24;

  public static LibrarySchemaPart SchemaPart { get; } = new("import_arrivals", new[]
  {
    """
    -- Every assessed minnex item of a job, numbered in the order its assessment was written.
    CREATE TABLE IF NOT EXISTS job_arrivals (
        job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
        seq INTEGER NOT NULL CHECK (seq >= 1),
        minnex_item_id TEXT NOT NULL,
        arrived_at TEXT NOT NULL,
        PRIMARY KEY (job_id, seq),
        UNIQUE (job_id, minnex_item_id)
    ) WITHOUT ROWID;
    """,
    """
    -- The last digest made of each import, so Activity answers at once after a restart while a new one is made.
    CREATE TABLE IF NOT EXISTS job_digests (
        job_id TEXT PRIMARY KEY REFERENCES jobs(id) ON DELETE CASCADE,
        digest TEXT NOT NULL,
        made_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- Minnex items of a job that the assessment stage completed before their assessment exists: a
    -- reading of the revision the item shows arrives later, for example. They are numbered when the
    -- assessment is written.
    CREATE TABLE IF NOT EXISTS job_arrival_waiting (
        minnex_item_id TEXT NOT NULL,
        job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
        PRIMARY KEY (minnex_item_id, job_id)
    ) WITHOUT ROWID;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sensitivity_assessed_arrives AFTER UPDATE OF assessed ON item_sensitivity
    WHEN new.assessed = 1 AND old.assessed = 0
    BEGIN
        {ArriveWaitingSql}
    END;
    """,
    $"""
    CREATE TRIGGER IF NOT EXISTS item_sensitivity_assessed_arrives_new AFTER INSERT ON item_sensitivity
    WHEN new.assessed = 1
    BEGIN
        {ArriveWaitingSql}
    END;
    """,
  });

  // Numbers a newly assessed minnex item in the feed of every job it waits in.
  private const string ArriveWaitingSql = """
      INSERT INTO job_arrivals (job_id, seq, minnex_item_id, arrived_at)
      SELECT w.job_id, (SELECT COALESCE(MAX(a.seq), 0) + 1 FROM job_arrivals AS a WHERE a.job_id = w.job_id), w.minnex_item_id, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')
      FROM job_arrival_waiting AS w WHERE w.minnex_item_id = new.minnex_item_id
      ON CONFLICT (job_id, minnex_item_id) DO NOTHING;
      DELETE FROM job_arrival_waiting WHERE minnex_item_id = new.minnex_item_id;
      """;

  // The import a job's arrivals belong to: the import itself, or the import a rerun goes on with (a paused import
  // resumed, its failed files tried again), whose photos arrive in that import as they would have without the pause.
  private const string ArrivalJob = "(SELECT CASE WHEN r.type = 'rerun' THEN r.source_job_id ELSE r.id END FROM jobs AS r WHERE r.id = $jobId)";

  // Only an import has an arrival feed: the assessments that a derivation job makes, or a rerun makes again for items
  // its import already showed, are no arrivals.
  private const string AppendSql = $"""
      INSERT INTO job_arrivals (job_id, seq, minnex_item_id, arrived_at)
      SELECT j.id, (SELECT COALESCE(MAX(a.seq), 0) + 1 FROM job_arrivals AS a WHERE a.job_id = j.id), $minnexItemId, $now
      FROM jobs AS j WHERE j.id = {ArrivalJob} AND j.type = 'import'
      ON CONFLICT (job_id, minnex_item_id) DO NOTHING;
      """;

  /// <summary>Numbers one minnex item of an import job whose preview was stored, inside the engine write that stored it.</summary>
  public static void Arrived(PipelineWriteContext ctx, string jobId, string minnexItemId)
  {
    var command = ctx.Command(AppendSql);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.Parameters.AddWithValue("$now", ctx.Now);
    command.ExecuteNonQuery();
  }

  /// <summary>Numbers minnex items of an import job on the caller's command and transaction.</summary>
  public static void Append(SqliteCommand command, string jobId, IEnumerable<string> minnexItemIds, string now)
  {
    command.Parameters.Clear();
    command.CommandText = AppendSql;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$now", now);
    var item = command.Parameters.Add("$minnexItemId", SqliteType.Text);
    foreach (var minnexItemId in minnexItemIds)
    {
      item.Value = minnexItemId;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>The feed's newest sequence number, 0 when nothing arrived.</summary>
  public static long NewestSeq(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM job_arrivals WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// The newest at most <see cref="FeedWindow"/> arrivals with a sequence number above
  /// <paramref name="after"/>, in ascending order, that are arrivals at the time of the read.
  /// </summary>
  public static IReadOnlyList<Arrival> After(SqliteConnection connection, string jobId, long after, IArrivalAssessments? assessments)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT seq, minnex_item_id FROM (
            SELECT seq, minnex_item_id FROM job_arrivals WHERE job_id = $jobId AND seq > $after ORDER BY seq DESC LIMIT $window)
        ORDER BY seq;
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$after", after);
    command.Parameters.AddWithValue("$window", FeedWindow);
    return Shown(connection, ReadEntries(command), assessments);
  }

  /// <summary>Rows read from <c>job_arrivals</c> per chunk when sampling by year or period.</summary>
  private const int SampleChunkSize = 2_000;

  /// <summary>Per capture year, the last <see cref="YearSamples"/> items that are arrivals now.</summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<Arrival>> YearSamplesOf(SqliteConnection connection, string jobId, IArrivalAssessments? assessments)
  {
    ArgumentNullException.ThrowIfNull(connection);
    return SampleByBucket(
        () => connection,
        disposeConnection: false,
        jobId,
        assessments,
        YearSamples,
        bucketLength: null,
        knownBuckets: null,
        expectedBucketCounts: null,
        neverArriving: null,
        CancellationToken.None);
  }

  /// <summary>
  /// Per capture year, the last <see cref="YearSamples"/> items that are arrivals now, scanning
  /// <c>job_arrivals</c> newest-first in short read connections using preloaded facts and visibility
  /// and stopping early once every active year reaches its sample cap.
  /// </summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<Arrival>> YearSamplesOf(
      string databasePath,
      string jobId,
      IArrivalAssessments? assessments,
      IReadOnlyDictionary<string, string>? knownYears,
      IReadOnlyDictionary<string, long>? expectedYearCounts,
      IReadOnlySet<string>? neverArriving,
      CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    return SampleByBucket(
        () => PipelineSqlite.OpenRead(databasePath),
        disposeConnection: true,
        jobId,
        assessments,
        YearSamples,
        bucketLength: null,
        knownYears,
        expectedYearCounts,
        neverArriving,
        cancellationToken);
  }

  /// <summary>
  /// Per capture month or day (the first <paramref name="length"/> characters of the capture time), the last
  /// <see cref="PeriodSamples"/> items that are arrivals now.
  /// </summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<Arrival>> PeriodSamplesOf(SqliteConnection connection, string jobId, IArrivalAssessments? assessments, int length)
  {
    ArgumentNullException.ThrowIfNull(connection);
    return SampleByBucket(
        () => connection,
        disposeConnection: false,
        jobId,
        assessments,
        PeriodSamples,
        bucketLength: length,
        knownBuckets: null,
        expectedBucketCounts: null,
        neverArriving: null,
        CancellationToken.None);
  }

  /// <summary>
  /// Per capture month or day, the last <see cref="PeriodSamples"/> items that are arrivals now, scanning
  /// <c>job_arrivals</c> newest-first in short read connections and stopping early once active periods fill.
  /// </summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<Arrival>> PeriodSamplesOf(
      string databasePath,
      string jobId,
      IArrivalAssessments? assessments,
      int length,
      IReadOnlyDictionary<string, string>? knownPeriods,
      IReadOnlyDictionary<string, long>? expectedPeriodCounts,
      IReadOnlySet<string>? neverArriving,
      CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    return SampleByBucket(
        () => PipelineSqlite.OpenRead(databasePath),
        disposeConnection: true,
        jobId,
        assessments,
        PeriodSamples,
        bucketLength: length,
        knownPeriods,
        expectedPeriodCounts,
        neverArriving,
        cancellationToken);
  }

  private static IReadOnlyDictionary<string, IReadOnlyList<Arrival>> SampleByBucket(
      Func<SqliteConnection> openConnection,
      bool disposeConnection,
      string jobId,
      IArrivalAssessments? assessments,
      int sampleLimit,
      int? bucketLength,
      IReadOnlyDictionary<string, string>? knownBuckets,
      IReadOnlyDictionary<string, long>? expectedBucketCounts,
      IReadOnlySet<string>? neverArriving,
      CancellationToken cancellationToken)
  {
    if (assessments is null)
    {
      return new Dictionary<string, IReadOnlyList<Arrival>>(StringComparer.Ordinal);
    }

    var collected = new Dictionary<string, List<(long Seq, string MinnexItemId)>>(StringComparer.Ordinal);
    var seenRaw = new HashSet<string>(StringComparer.Ordinal);
    var beforeSeq = long.MaxValue;
    var resolvedBuckets = new Dictionary<string, string?>(StringComparer.Ordinal);
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var chunk = new List<(long Seq, string MinnexItemId)>(SampleChunkSize);
      var connection = openConnection();
      try
      {
        using (var command = connection.CreateCommand())
        {
          command.CommandText = """
              SELECT seq, minnex_item_id
              FROM job_arrivals
              WHERE job_id = $jobId AND seq < $beforeSeq
              ORDER BY seq DESC
              LIMIT $limit;
              """;
          command.Parameters.AddWithValue("$jobId", jobId);
          command.Parameters.AddWithValue("$beforeSeq", beforeSeq);
          command.Parameters.AddWithValue("$limit", SampleChunkSize);
          using var reader = command.ExecuteReader();
          while (reader.Read())
          {
            chunk.Add((reader.GetInt64(0), reader.GetString(1)));
          }
        }

        if (chunk.Count == 0)
        {
          break;
        }

        beforeSeq = chunk[^1].Seq;

        // Resolve bucket keys only for arrivals not already known from preloaded facts.
        var unknownIds = new List<string>();
        foreach (var (_, minnexItemId) in chunk)
        {
          if (neverArriving?.Contains(minnexItemId) == true)
          {
            continue;
          }

          if (knownBuckets?.ContainsKey(minnexItemId) == true || resolvedBuckets.ContainsKey(minnexItemId))
          {
            continue;
          }

          unknownIds.Add(minnexItemId);
        }

        if (unknownIds.Count > 0)
        {
          ResolveBuckets(connection, unknownIds, bucketLength, resolvedBuckets);
        }
      }
      finally
      {
        if (disposeConnection)
        {
          connection.Dispose();
        }
      }

      foreach (var (seq, minnexItemId) in chunk)
      {
        if (!seenRaw.Add(minnexItemId) || neverArriving?.Contains(minnexItemId) == true)
        {
          continue;
        }

        string? bucket;
        if (knownBuckets is not null && knownBuckets.TryGetValue(minnexItemId, out var known))
        {
          bucket = known;
        }
        else if (!resolvedBuckets.TryGetValue(minnexItemId, out bucket))
        {
          bucket = bucketLength is null ? "none" : null;
        }

        if (bucket is null)
        {
          continue;
        }

        if (!collected.TryGetValue(bucket, out var list))
        {
          collected[bucket] = list = new List<(long, string)>();
        }

        if (list.Count < sampleLimit)
        {
          list.Add((seq, minnexItemId));
        }
      }

      if (chunk.Count < SampleChunkSize)
      {
        break;
      }

      if (expectedBucketCounts is { Count: > 0 } && AllBucketsSatisfied(expectedBucketCounts, collected, sampleLimit))
      {
        break;
      }
    }

    var candidates = collected.Values.SelectMany(list => list).OrderBy(entry => entry.Seq).ToArray();
    if (candidates.Length == 0)
    {
      return new Dictionary<string, IReadOnlyList<Arrival>>(StringComparer.Ordinal);
    }

    IReadOnlyList<Arrival> shown;
    var finalConnection = openConnection();
    try
    {
      shown = Shown(finalConnection, candidates, assessments);
    }
    finally
    {
      if (disposeConnection)
      {
        finalConnection.Dispose();
      }
    }

    return bucketLength is { } length
        ? shown
            .Where(arrival => arrival.CapturedAt is { } at && at.Length >= length)
            .GroupBy(arrival => arrival.CapturedAt![..length], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<Arrival>)group.ToArray(), StringComparer.Ordinal)
        : shown
            .GroupBy(arrival => arrival.Year, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<Arrival>)group.ToArray(), StringComparer.Ordinal);
  }

  private static bool AllBucketsSatisfied(
      IReadOnlyDictionary<string, long> expected,
      Dictionary<string, List<(long Seq, string MinnexItemId)>> collected,
      int sampleLimit)
  {
    foreach (var (bucket, count) in expected)
    {
      var target = (int)Math.Min(sampleLimit, count);
      if (target > 0 && (!collected.TryGetValue(bucket, out var list) || list.Count < target))
      {
        return false;
      }
    }

    return true;
  }

  private static void ResolveBuckets(SqliteConnection connection, IReadOnlyList<string> ids, int? bucketLength, Dictionary<string, string?> buckets)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT e.value, m.captured_at
        FROM json_each($ids) AS e
        LEFT JOIN minnex_item_aliases AS alias ON alias.alias_id = e.value
        LEFT JOIN minnex_items AS m ON m.id = COALESCE(alias.minnex_item_id, e.value);
        """;
    command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids.Distinct(StringComparer.Ordinal)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var rawId = reader.GetString(0);
      var capturedAt = reader.IsDBNull(1) ? null : reader.GetString(1);
      if (bucketLength is { } length)
      {
        buckets[rawId] = capturedAt is { Length: >= 4 } && capturedAt.Length >= length ? capturedAt[..length] : null;
      }
      else
      {
        buckets[rawId] = capturedAt is { Length: >= 4 } && char.IsAsciiDigit(capturedAt[0]) ? capturedAt[..4] : "none";
      }
    }
  }

  private static List<(long Seq, string MinnexItemId)> ReadEntries(SqliteCommand command)
  {
    var entries = new List<(long, string)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      entries.Add((reader.GetInt64(0), reader.GetString(1)));
    }

    return entries;
  }

  /// <summary>
  /// The entries that are arrivals now: minnex items (aliases resolved) that still exist, with the
  /// capture time they show and a reading that shows them. Without a reading source no item can be
  /// told apart from one kept out of sight, so none is shown.
  /// </summary>
  private static IReadOnlyList<Arrival> Shown(SqliteConnection connection, IReadOnlyList<(long Seq, string MinnexItemId)> entries, IArrivalAssessments? assessments)
  {
    if (entries.Count == 0 || assessments is null)
    {
      return Array.Empty<Arrival>();
    }

    var items = new Dictionary<string, (string Id, string? CapturedAt, string? Version, string Source, string? Town)>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT e.value, m.id, m.captured_at,
                 (SELECT MIN(tier.generated_at) FROM thumbnail_artifacts AS tier WHERE tier.revision_id = m.shown_revision_id AND tier.size_tier <> 'display'),
                 r.camera_make, r.camera_model, COALESCE(place.town, place.label)
          FROM json_each($ids) AS e
          LEFT JOIN minnex_item_aliases AS alias ON alias.alias_id = e.value
          JOIN minnex_items AS m ON m.id = COALESCE(alias.minnex_item_id, e.value) AND m.state = 'active'
          LEFT JOIN file_copy_resolutions AS r ON r.revision_id = m.shown_revision_id
          LEFT JOIN item_places AS located ON located.minnex_item_id = m.id AND located.context_only = 0
          LEFT JOIN places AS place ON place.id = located.place_id;
          """;
      command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(entries.Select(entry => entry.MinnexItemId).Distinct(StringComparer.Ordinal)));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        items[reader.GetString(0)] = (
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            DeviceLabels.Of(reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)).Label,
            reader.IsDBNull(6) ? null : reader.GetString(6));
      }
    }

    var readings = assessments.Read(connection, items.Values.Select(item => item.Id).Distinct(StringComparer.Ordinal).ToArray());
    var arrivals = new List<Arrival>(entries.Count);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (seq, minnexItemId) in entries)
    {
      if (!items.TryGetValue(minnexItemId, out var item)
          || !readings.TryGetValue(item.Id, out var reading)
          || !reading.Shown
          || !seen.Add(item.Id))
      {
        continue;
      }

      var capturedAt = item.CapturedAt is { Length: >= 19 } moment ? moment[..19] : item.CapturedAt is { Length: 10 } day ? $"{day}T00:00:00" : null;
      var year = item.CapturedAt is { Length: >= 4 } value && char.IsAsciiDigit(value[0]) ? value[..4] : "none";
      arrivals.Add(new Arrival(seq, item.Id, year, capturedAt, reading.ContentType, reading.PickScore, item.Version, item.Source, item.Town));
    }

    return arrivals;
  }
}
