using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The <c>read_locations</c> stage of a location import: a generator over the location files the job names
/// (<c>files</c>), read on a few parallel readers. Each file's positions, visits and moves are committed as they
/// are read, at the latest every 50,000 positions or every second, each commit marking the UTC days it changed
/// as dirty and emitting one item, so <c>merge_timeline</c> merges those days and photos are placed from them
/// while a large file is still being read. A file whose size and modified time did not change since it was read
/// is not read again; a file read again replaces what it gave before. A file with the same bytes as another
/// file already read is kept as a duplicate of it, and an older backup of a Rond store gives way to a newer one.
/// </summary>
public sealed class ReadLocationsStageExecutor : IItemSourceExecutor
{
  public const string FilesParameter = "files";

  /// <summary>The most positions one commit holds.</summary>
  public const int PointsPerCommit = 50_000;

  /// <summary>The most visits and moves one commit holds.</summary>
  public const int RecordsPerCommit = 5_000;

  /// <summary>A reading commits what it has at least this often.</summary>
  public static readonly TimeSpan CommitInterval = TimeSpan.FromSeconds(1);

  public const string FailedWarning = "location_file_failed";

  private readonly Func<DateTimeOffset> utcNow;
  private readonly int readers;

  public ReadLocationsStageExecutor(Func<DateTimeOffset>? utcNow = null, int? readers = null)
  {
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.readers = readers ?? Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
  }

  public StageId StageId => LocationStageContracts.ReadLocationsStageId;

  /// <summary>The location files of a job's parameters.</summary>
  public static IReadOnlyList<string> Files(JsonElement jobParams)
  {
    if (jobParams.ValueKind != JsonValueKind.Object || !jobParams.TryGetProperty(FilesParameter, out var files) || files.ValueKind != JsonValueKind.Array)
    {
      return [];
    }

    return files.EnumerateArray().Where(file => file.ValueKind == JsonValueKind.String).Select(file => file.GetString()!).Where(path => path.Length > 0).ToArray();
  }

  public void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(context);
    ArgumentNullException.ThrowIfNull(sink);
    var files = Files(context.JobParams);
    if (files.Count == 0)
    {
      return;
    }

    using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    using var commits = new BlockingCollection<LocationCommit>(boundedCapacity: 8);
    var queue = new ConcurrentQueue<string>(files);
    var tasks = Enumerable.Range(0, Math.Min(readers, files.Count))
        .Select(_ => Task.Run(() =>
        {
          while (!stop.IsCancellationRequested && queue.TryDequeue(out var file))
          {
            ReadFile(context.DatabasePath, file, commit => commits.Add(commit, stop.Token), stop.Token);
          }
        }))
        .ToArray();
    var readersDone = Task.WhenAll(tasks).ContinueWith(_ => commits.CompleteAdding(), TaskScheduler.Default);
    try
    {
      foreach (var commit in commits.GetConsumingEnumerable(stop.Token))
      {
        if (commit.Warning is { } warning)
        {
          sink.Warn(warning);
        }

        sink.Emit(commit.Apply);
      }
    }
    finally
    {
      stop.Cancel();
      try
      {
        readersDone.Wait(CancellationToken.None);
        Task.WaitAll(tasks);
      }
      catch (AggregateException ex) when (ex.InnerExceptions.All(inner => inner is OperationCanceledException))
      {
      }
    }

    cancellationToken.ThrowIfCancellationRequested();
  }

  /// <summary>Reads one file into commits; a file that cannot be read gives a commit that records why.</summary>
  public void ReadFile(string databasePath, string path, Action<LocationCommit> commit, CancellationToken cancellationToken)
  {
    if (!File.Exists(path) || LocationFiles.Match(new LocationFileCandidate(path)) is not { } match || !File.Exists(match.ItemPath))
    {
      return;
    }

    var itemPath = match.ItemPath;
    var info = new FileInfo(itemPath);
    var fileKey = LocationFiles.FileKey(itemPath);
    if (AlreadyRead(databasePath, fileKey, info.Length, info.LastWriteTimeUtc.Ticks))
    {
      return;
    }

    var buffer = new LocationBuffer(fileKey, itemPath, match.Reader, info.Length, info.LastWriteTimeUtc.Ticks, utcNow, commit, cancellationToken);
    try
    {
      match.Reader.Read(new LocationReadContext(itemPath, LocationFiles.OpenRead, cancellationToken), buffer);
      buffer.Finish(ContentHash(itemPath, cancellationToken));
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is not OutOfMemoryException)
    {
      buffer.Fail(ex.Message, new StageExecutionWarning(FailedWarning, "A location file could not be read.", new { path = itemPath, error = ex.Message }, EventPriority.High));
    }
  }

  private static bool AlreadyRead(string databasePath, string fileKey, long size, long modified)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (
            SELECT 1 FROM location_sources
            WHERE file_key = $key AND size = $size AND modified_time = $modified AND state IN ('read', 'duplicate', 'superseded'));
        """;
    command.Parameters.AddWithValue("$key", fileKey);
    command.Parameters.AddWithValue("$size", size);
    command.Parameters.AddWithValue("$modified", modified);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>The SHA-256 of a file's bytes, read once more after its records are in (from the cache, mostly).</summary>
  private static string ContentHash(string path, CancellationToken cancellationToken)
  {
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var bytes = new byte[1 << 20];
    int read;
    while ((read = stream.Read(bytes, 0, bytes.Length)) > 0)
    {
      cancellationToken.ThrowIfCancellationRequested();
      hash.AppendData(bytes, 0, read);
    }

    return Convert.ToHexStringLower(hash.GetHashAndReset());
  }
}

/// <summary>
/// What a reading holds between two commits: positions per device and UTC day, the offsets the file states,
/// visits and moves. It hands a commit on when it holds 50,000 positions or 5,000 records, or a second passed.
/// </summary>
internal sealed class LocationBuffer : ILocationRecords
{
  private readonly string fileKey;
  private readonly string path;
  private readonly ILocationSourceReader reader;
  private readonly long size;
  private readonly long modified;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Action<LocationCommit> commit;
  private readonly CancellationToken cancellation;
  private readonly Dictionary<string, SourceTotals> sources = new(StringComparer.Ordinal);
  private readonly Dictionary<(string Device, DateOnly Day), List<LocationPoint>> points = new();
  private readonly Dictionary<string, SortedList<long, int>> offsets = new(StringComparer.Ordinal);
  private readonly Dictionary<(string SourceId, DateOnly Day), int> sequences = new();
  private readonly List<(string SourceId, LocationVisit Visit)> visits = new();
  private readonly List<(string SourceId, LocationMove Move)> moves = new();
  private readonly Stopwatch sinceCommit = Stopwatch.StartNew();
  private int bufferedPoints;
  private bool committed;

  public LocationBuffer(string fileKey, string path, ILocationSourceReader reader, long size, long modified, Func<DateTimeOffset> utcNow, Action<LocationCommit> commit, CancellationToken cancellation)
  {
    this.fileKey = fileKey;
    this.path = path;
    this.reader = reader;
    this.size = size;
    this.modified = modified;
    this.utcNow = utcNow;
    this.commit = commit;
    this.cancellation = cancellation;
  }

  public void Point(string device, LocationPoint point)
  {
    var day = LocationFiles.DayOf(point.Utc);
    if (!points.TryGetValue((device, day), out var list))
    {
      list = new List<LocationPoint>();
      points[(device, day)] = list;
    }

    list.Add(point);
    Totals(device).Add(point.Utc, point.Utc, pointCount: 1);
    if (++bufferedPoints >= ReadLocationsStageExecutor.PointsPerCommit
        || ((bufferedPoints & 0x3FF) == 0 && sinceCommit.Elapsed >= ReadLocationsStageExecutor.CommitInterval))
    {
      Flush(final: null);
    }
  }

  public void Offset(string device, long utc, int minutes)
  {
    if (!offsets.TryGetValue(device, out var changes))
    {
      changes = new SortedList<long, int>();
      offsets[device] = changes;
    }

    if (InEffect(changes, utc) == minutes)
    {
      return;
    }

    changes[utc] = minutes;
  }

  public void Visit(LocationVisit visit)
  {
    visits.Add((SourceOf(visit.Device), visit));
    Totals(visit.Device).Add(LocationFiles.UnixSeconds(visit.ArrivalUtc), LocationFiles.UnixSeconds(visit.DepartureUtc), visitCount: 1);
    if (visits.Count + moves.Count >= ReadLocationsStageExecutor.RecordsPerCommit)
    {
      Flush(final: null);
    }
  }

  public void Move(LocationMove move)
  {
    moves.Add((SourceOf(move.Device), move));
    Totals(move.Device).Add(LocationFiles.UnixSeconds(move.StartUtc), LocationFiles.UnixSeconds(move.EndUtc), moveCount: 1);
    if (visits.Count + moves.Count >= ReadLocationsStageExecutor.RecordsPerCommit)
    {
      Flush(final: null);
    }
  }

  /// <summary>Hands on the last records with the file's content hash: the file is read.</summary>
  public void Finish(string contentHash) => Flush(new LocationFileEnd("read", contentHash, null, null));

  /// <summary>Hands on what was read before the failure (it stays) and records the reason.</summary>
  public void Fail(string error, StageExecutionWarning warning) => Flush(new LocationFileEnd("failed", null, error, warning));

  private SourceTotals Totals(string device)
  {
    if (!sources.TryGetValue(device, out var totals))
    {
      totals = new SourceTotals(LocationFiles.SourceId(fileKey, device), device);
      sources[device] = totals;
    }

    return totals;
  }

  private string SourceOf(string device) => Totals(device).SourceId;

  private static int? InEffect(SortedList<long, int> changes, long utc)
  {
    var keys = changes.Keys;
    var low = 0;
    var high = keys.Count - 1;
    var found = -1;
    while (low <= high)
    {
      var middle = (low + high) >> 1;
      if (keys[middle] <= utc)
      {
        found = middle;
        low = middle + 1;
      }
      else
      {
        high = middle - 1;
      }
    }

    return found >= 0 ? changes.Values[found] : null;
  }

  private void Flush(LocationFileEnd? final)
  {
    cancellation.ThrowIfCancellationRequested();
    var chunks = new List<LocationChunkRow>(points.Count);
    foreach (var ((device, day), list) in points.OrderBy(entry => entry.Key.Device, StringComparer.Ordinal).ThenBy(entry => entry.Key.Day))
    {
      list.Sort(static (a, b) => a.Utc.CompareTo(b.Utc));
      var sourceId = SourceOf(device);
      var stated = new List<UtcOffsetChange>();
      if (offsets.TryGetValue(device, out var changes) && changes.Count > 0)
      {
        // Each chunk carries the offset in effect at its first position, so it can be read alone.
        if (InEffect(changes, list[0].Utc) is { } first)
        {
          stated.Add(new UtcOffsetChange(list[0].Utc, first));
        }

        foreach (var (utc, minutes) in changes)
        {
          if (utc > list[0].Utc && utc <= list[^1].Utc)
          {
            stated.Add(new UtcOffsetChange(utc, minutes));
          }
        }
      }

      var sequence = sequences.GetValueOrDefault((sourceId, day));
      sequences[(sourceId, day)] = sequence + 1;
      var (codec, data) = LocationChunkCodec.Encode(list, stated);
      chunks.Add(new LocationChunkRow(sourceId, day, sequence, list[0].Utc, list[^1].Utc, list.Count, Box.Of(list), codec, data));
    }

    var pending = new LocationCommit(
        fileKey,
        path,
        LocationFiles.NameOf(reader.Format),
        reader.App,
        size,
        modified,
        replacePrevious: !committed,
        sources.Values.Select(totals => totals.Snapshot()).ToArray(),
        chunks,
        visits.ToArray(),
        moves.ToArray(),
        final,
        utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
    points.Clear();
    visits.Clear();
    moves.Clear();
    bufferedPoints = 0;
    committed = true;
    sinceCommit.Restart();
    commit(pending);
  }

  private sealed class SourceTotals(string sourceId, string device)
  {
    private long? first;
    private long? last;
    private int pointCount;
    private int visitCount;
    private int moveCount;

    public string SourceId => sourceId;

    public void Add(long from, long to, int pointCount = 0, int visitCount = 0, int moveCount = 0)
    {
      first = first is { } earliest ? Math.Min(earliest, from) : from;
      last = last is { } latest ? Math.Max(latest, to) : to;
      this.pointCount += pointCount;
      this.visitCount += visitCount;
      this.moveCount += moveCount;
    }

    public LocationSourceRow Snapshot() => new(sourceId, device, first, last, pointCount, visitCount, moveCount);
  }
}

/// <summary>A bounding box in 1e-7 degrees.</summary>
public readonly record struct Box(int South, int West, int North, int East)
{
  public static Box Of(IReadOnlyList<LocationPoint> points)
  {
    int south = int.MaxValue, west = int.MaxValue, north = int.MinValue, east = int.MinValue;
    foreach (var point in points)
    {
      south = Math.Min(south, point.LatitudeE7);
      north = Math.Max(north, point.LatitudeE7);
      west = Math.Min(west, point.LongitudeE7);
      east = Math.Max(east, point.LongitudeE7);
    }

    return new Box(south, west, north, east);
  }
}

internal sealed record LocationSourceRow(string SourceId, string Device, long? FirstUtc, long? LastUtc, int PointCount, int VisitCount, int MoveCount);

internal sealed record LocationChunkRow(string SourceId, DateOnly Day, int Sequence, long StartUtc, long EndUtc, int Count, Box Box, int Codec, byte[] Data);

/// <summary>How the reading of a file ended: read to its end (with its content hash) or failed (with the reason).</summary>
internal sealed record LocationFileEnd(string State, string? ContentHash, string? Error, StageExecutionWarning? Warning);

/// <summary>
/// One commit of a reading. It runs in the engine write transaction: the first commit of a file removes what an
/// earlier reading of it gave, every commit stores its rows and marks the UTC days they touch as dirty, and the
/// last one records how the reading ended, keeps a file with the same bytes as another as its duplicate, and
/// lets an older backup of a Rond store give way to the newest. It emits one item when it marked days dirty.
/// </summary>
public sealed class LocationCommit
{
  internal LocationCommit(
      string fileKey,
      string path,
      string format,
      string app,
      long size,
      long modified,
      bool replacePrevious,
      IReadOnlyList<LocationSourceRow> sources,
      IReadOnlyList<LocationChunkRow> chunks,
      IReadOnlyList<(string SourceId, LocationVisit Visit)> visits,
      IReadOnlyList<(string SourceId, LocationMove Move)> moves,
      LocationFileEnd? end,
      string readAt)
  {
    FileKey = fileKey;
    Path = path;
    Format = format;
    App = app;
    Size = size;
    Modified = modified;
    ReplacePrevious = replacePrevious;
    Sources = sources;
    Chunks = chunks;
    Visits = visits;
    Moves = moves;
    End = end;
    ReadAt = readAt;
  }

  public string FileKey { get; }

  public string Path { get; }

  public string Format { get; }

  public string App { get; }

  public long Size { get; }

  public long Modified { get; }

  public bool ReplacePrevious { get; }

  internal IReadOnlyList<LocationSourceRow> Sources { get; }

  internal IReadOnlyList<LocationChunkRow> Chunks { get; }

  internal IReadOnlyList<(string SourceId, LocationVisit Visit)> Visits { get; }

  internal IReadOnlyList<(string SourceId, LocationMove Move)> Moves { get; }

  internal LocationFileEnd? End { get; }

  public string ReadAt { get; }

  public StageExecutionWarning? Warning => End?.Warning;

  public int PointCount => Chunks.Sum(chunk => chunk.Count);

  /// <summary>Applies the commit on the writer's command; returns the item it emits, if it marked days dirty.</summary>
  public IReadOnlyList<Minnex.Photos.Sidecar.EmittedItem> Apply(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    var dirty = new HashSet<DateOnly>();
    if (ReplacePrevious)
    {
      LocationSourceRows.Remove(command, FileKey, dirty);
    }

    foreach (var source in Sources)
    {
      LocationSourceRows.Upsert(command, this, source);
    }

    foreach (var chunk in Chunks)
    {
      LocationSourceRows.InsertChunk(command, chunk);
      dirty.Add(chunk.Day);
    }

    foreach (var (sourceId, visit) in Visits)
    {
      LocationSourceRows.UpsertVisit(command, FileKey, sourceId, App, visit);
      dirty.UnionWith(TimelineDirtyDays.DaysOf(visit.ArrivalUtc.AddMinutes(-15), visit.DepartureUtc.AddMinutes(15)));
    }

    foreach (var (sourceId, move) in Moves)
    {
      LocationSourceRows.UpsertMove(command, sourceId, App, move);
      dirty.UnionWith(TimelineDirtyDays.DaysOf(move.StartUtc, move.EndUtc));
    }

    if (End is { } end)
    {
      LocationSourceRows.End(command, this, end, dirty);
    }

    TimelineDirtyDays.Mark(command, dirty);
    return dirty.Count == 0
        ? []
        : [new Minnex.Photos.Sidecar.EmittedItem(Path, null, null, new Dictionary<string, string>(StringComparer.Ordinal)
        {
          [LocationStageContracts.TimelineInputField.Value] = dirty.Count.ToString(CultureInfo.InvariantCulture),
        })];
  }
}

/// <summary>The writes of a location reading.</summary>
internal static class LocationSourceRows
{
  public static void Upsert(SqliteCommand command, LocationCommit reading, LocationSourceRow source)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO location_sources (id, file_key, path, format, app, device, size, modified_time, content_hash, state, replaced_by, error,
                                      first_utc, last_utc, point_count, visit_count, move_count, read_at)
        VALUES ($id, $key, $path, $format, $app, $device, $size, $modified, NULL, 'reading', NULL, NULL, $first, $last, $points, $visits, $moves, $readAt)
        ON CONFLICT (id) DO UPDATE SET path = excluded.path, format = excluded.format, app = excluded.app, size = excluded.size,
            modified_time = excluded.modified_time, first_utc = excluded.first_utc, last_utc = excluded.last_utc,
            point_count = excluded.point_count, visit_count = excluded.visit_count, move_count = excluded.move_count, read_at = excluded.read_at;
        """;
    command.Parameters.AddWithValue("$id", source.SourceId);
    command.Parameters.AddWithValue("$key", reading.FileKey);
    command.Parameters.AddWithValue("$path", reading.Path);
    command.Parameters.AddWithValue("$format", reading.Format);
    command.Parameters.AddWithValue("$app", reading.App);
    command.Parameters.AddWithValue("$device", source.Device);
    command.Parameters.AddWithValue("$size", reading.Size);
    command.Parameters.AddWithValue("$modified", reading.Modified);
    command.Parameters.AddWithValue("$first", (object?)source.FirstUtc ?? DBNull.Value);
    command.Parameters.AddWithValue("$last", (object?)source.LastUtc ?? DBNull.Value);
    command.Parameters.AddWithValue("$points", source.PointCount);
    command.Parameters.AddWithValue("$visits", source.VisitCount);
    command.Parameters.AddWithValue("$moves", source.MoveCount);
    command.Parameters.AddWithValue("$readAt", reading.ReadAt);
    command.ExecuteNonQuery();
  }

  public static void InsertChunk(SqliteCommand command, LocationChunkRow chunk)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT OR REPLACE INTO location_chunks (source_id, day_utc, seq, start_utc, end_utc, point_count, south, west, north, east, codec, data)
        VALUES ($source, $day, $seq, $start, $end, $count, $south, $west, $north, $east, $codec, $data);
        """;
    command.Parameters.AddWithValue("$source", chunk.SourceId);
    command.Parameters.AddWithValue("$day", StoryTimes.Day(chunk.Day));
    command.Parameters.AddWithValue("$seq", chunk.Sequence);
    command.Parameters.AddWithValue("$start", chunk.StartUtc);
    command.Parameters.AddWithValue("$end", chunk.EndUtc);
    command.Parameters.AddWithValue("$count", chunk.Count);
    command.Parameters.AddWithValue("$south", chunk.Box.South);
    command.Parameters.AddWithValue("$west", chunk.Box.West);
    command.Parameters.AddWithValue("$north", chunk.Box.North);
    command.Parameters.AddWithValue("$east", chunk.Box.East);
    command.Parameters.AddWithValue("$codec", chunk.Codec);
    command.Parameters.AddWithValue("$data", chunk.Data);
    command.ExecuteNonQuery();
  }

  public static void UpsertVisit(SqliteCommand command, string fileKey, string sourceId, string app, LocationVisit visit)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO visits (id, file_key, source_id, name, kind, arrival_utc, departure_utc, utc_offset_minutes, zone_name, latitude, longitude,
                            accuracy_m, source_accuracy_m, radius_m, place_key, semantic_type, user_confirmed, stay_id, source_app)
        VALUES ($id, $key, $source, $name, $kind, $arrival, $departure, $offset, $zone, $lat, $lon, $accuracy, $sourceAccuracy, $radius, $place,
                $semantic, $confirmed, NULL, $app)
        ON CONFLICT (id) DO UPDATE SET file_key = excluded.file_key, source_id = excluded.source_id, name = excluded.name, kind = excluded.kind,
            arrival_utc = excluded.arrival_utc, departure_utc = excluded.departure_utc, utc_offset_minutes = excluded.utc_offset_minutes,
            zone_name = excluded.zone_name, latitude = excluded.latitude, longitude = excluded.longitude, accuracy_m = excluded.accuracy_m,
            source_accuracy_m = excluded.source_accuracy_m, radius_m = excluded.radius_m, place_key = excluded.place_key,
            semantic_type = excluded.semantic_type, user_confirmed = excluded.user_confirmed, source_app = excluded.source_app;
        """;
    command.Parameters.AddWithValue("$id", VisitId(sourceId, visit.RecordKey));
    command.Parameters.AddWithValue("$key", fileKey);
    command.Parameters.AddWithValue("$source", sourceId);
    command.Parameters.AddWithValue("$name", (object?)visit.Name ?? DBNull.Value);
    command.Parameters.AddWithValue("$kind", (object?)visit.Kind ?? DBNull.Value);
    command.Parameters.AddWithValue("$arrival", StoryTimes.Utc(visit.ArrivalUtc));
    command.Parameters.AddWithValue("$departure", StoryTimes.Utc(visit.DepartureUtc));
    command.Parameters.AddWithValue("$offset", (object?)visit.OffsetMinutes ?? DBNull.Value);
    command.Parameters.AddWithValue("$zone", (object?)visit.ZoneName ?? DBNull.Value);
    command.Parameters.AddWithValue("$lat", Math.Round(visit.Position.Latitude, 5));
    command.Parameters.AddWithValue("$lon", Math.Round(visit.Position.Longitude, 5));
    command.Parameters.AddWithValue("$accuracy", (object?)visit.AccuracyMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$sourceAccuracy", (object?)visit.SourceAccuracyMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$radius", (object?)visit.RadiusMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$place", (object?)visit.PlaceKey ?? DBNull.Value);
    command.Parameters.AddWithValue("$semantic", (object?)visit.SemanticType ?? DBNull.Value);
    command.Parameters.AddWithValue("$confirmed", visit.UserConfirmed ? 1 : 0);
    command.Parameters.AddWithValue("$app", app);
    command.ExecuteNonQuery();
  }

  public static void UpsertMove(SqliteCommand command, string sourceId, string app, LocationMove move)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO moves (id, source_id, start_utc, end_utc, mode, source_mode, distance_m, from_visit_id, to_visit_id,
                           start_latitude, start_longitude, end_latitude, end_longitude, from_stay_id, to_stay_id, activity_id, path, source_app)
        VALUES ($id, $source, $start, $end, $mode, $sourceMode, $distance, $from, $to, $startLat, $startLon, $endLat, $endLon, NULL, NULL, NULL, $path, $app)
        ON CONFLICT (id) DO UPDATE SET source_id = excluded.source_id, start_utc = excluded.start_utc, end_utc = excluded.end_utc, mode = excluded.mode,
            source_mode = excluded.source_mode, distance_m = excluded.distance_m, from_visit_id = excluded.from_visit_id, to_visit_id = excluded.to_visit_id,
            start_latitude = excluded.start_latitude, start_longitude = excluded.start_longitude, end_latitude = excluded.end_latitude,
            end_longitude = excluded.end_longitude, path = excluded.path, source_app = excluded.source_app;
        """;
    command.Parameters.AddWithValue("$id", sourceId + "#" + move.RecordKey);
    command.Parameters.AddWithValue("$source", sourceId);
    command.Parameters.AddWithValue("$start", StoryTimes.Utc(move.StartUtc));
    command.Parameters.AddWithValue("$end", StoryTimes.Utc(move.EndUtc));
    command.Parameters.AddWithValue("$mode", (object?)move.Mode ?? DBNull.Value);
    command.Parameters.AddWithValue("$sourceMode", (object?)move.SourceMode ?? DBNull.Value);
    command.Parameters.AddWithValue("$distance", (object?)move.DistanceMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$from", move.FromVisitKey is { } from ? VisitId(sourceId, from) : DBNull.Value);
    command.Parameters.AddWithValue("$to", move.ToVisitKey is { } to ? VisitId(sourceId, to) : DBNull.Value);
    command.Parameters.AddWithValue("$startLat", (object?)move.Start?.Latitude ?? DBNull.Value);
    command.Parameters.AddWithValue("$startLon", (object?)move.Start?.Longitude ?? DBNull.Value);
    command.Parameters.AddWithValue("$endLat", (object?)move.End?.Latitude ?? DBNull.Value);
    command.Parameters.AddWithValue("$endLon", (object?)move.End?.Longitude ?? DBNull.Value);
    command.Parameters.AddWithValue("$path", move.Path is { Count: > 0 } path ? LocationChunkCodec.Pack(path.OrderBy(point => point.Utc).ToArray()) : DBNull.Value);
    command.Parameters.AddWithValue("$app", app);
    command.ExecuteNonQuery();
  }

  public static string VisitId(string sourceId, string recordKey) => sourceId + "#" + recordKey;

  /// <summary>Removes what the sources of a file gave, marking the days it touched as dirty.</summary>
  public static void Remove(SqliteCommand command, string fileKey, HashSet<DateOnly> dirty)
  {
    RemoveWhere(command, "file_key = $key", ("$key", fileKey), dirty);
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM location_sources WHERE file_key = $key;";
    command.Parameters.AddWithValue("$key", fileKey);
    command.ExecuteNonQuery();
  }

  /// <summary>Removes the positions, visits and moves of the sources that match, marking the days they touched as dirty.</summary>
  private static void RemoveWhere(SqliteCommand command, string sourceFilter, (string Name, object Value) parameter, HashSet<DateOnly> dirty)
  {
    var sources = $"(SELECT id FROM location_sources WHERE {sourceFilter})";
    command.Parameters.Clear();
    command.Parameters.AddWithValue(parameter.Name, parameter.Value);
    command.CommandText = $"SELECT DISTINCT day_utc FROM location_chunks WHERE source_id IN {sources};";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        dirty.Add(StoryTimes.ParseDay(reader.GetString(0)));
      }
    }

    command.CommandText = $"SELECT arrival_utc, departure_utc FROM visits WHERE source_id IN {sources} UNION ALL SELECT start_utc, end_utc FROM moves WHERE source_id IN {sources};";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        dirty.UnionWith(TimelineDirtyDays.DaysOf(StoryTimes.ParseUtc(reader.GetString(0)).AddMinutes(-15), StoryTimes.ParseUtc(reader.GetString(1)).AddMinutes(15)));
      }
    }

    command.CommandText = $"""
        DELETE FROM location_chunks WHERE source_id IN {sources};
        DELETE FROM visits WHERE source_id IN {sources};
        DELETE FROM moves WHERE source_id IN {sources};
        """;
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// Records how a file's reading ended. A file read to its end whose bytes another file already gave is kept as
  /// that file's duplicate; of the backups of one Rond store only the one reaching furthest in time stays.
  /// </summary>
  public static void End(SqliteCommand command, LocationCommit reading, LocationFileEnd end, HashSet<DateOnly> dirty)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE location_sources SET state = $state, content_hash = $hash, error = $error, size = $size, modified_time = $modified, read_at = $readAt
        WHERE file_key = $key;
        """;
    command.Parameters.AddWithValue("$state", end.State);
    command.Parameters.AddWithValue("$hash", (object?)end.ContentHash ?? DBNull.Value);
    command.Parameters.AddWithValue("$error", (object?)end.Error ?? DBNull.Value);
    command.Parameters.AddWithValue("$size", reading.Size);
    command.Parameters.AddWithValue("$modified", reading.Modified);
    command.Parameters.AddWithValue("$readAt", reading.ReadAt);
    command.Parameters.AddWithValue("$key", reading.FileKey);
    var sources = command.ExecuteNonQuery();
    if (sources == 0)
    {
      // A file that held nothing still records that it was read, so it is not read again.
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO location_sources (id, file_key, path, format, app, device, size, modified_time, content_hash, state, error, read_at)
          VALUES ($id, $key, $path, $format, $app, '', $size, $modified, $hash, $state, $error, $readAt);
          """;
      command.Parameters.AddWithValue("$id", LocationFiles.SourceId(reading.FileKey, string.Empty));
      command.Parameters.AddWithValue("$key", reading.FileKey);
      command.Parameters.AddWithValue("$path", reading.Path);
      command.Parameters.AddWithValue("$format", reading.Format);
      command.Parameters.AddWithValue("$app", reading.App);
      command.Parameters.AddWithValue("$size", reading.Size);
      command.Parameters.AddWithValue("$modified", reading.Modified);
      command.Parameters.AddWithValue("$hash", (object?)end.ContentHash ?? DBNull.Value);
      command.Parameters.AddWithValue("$state", end.State);
      command.Parameters.AddWithValue("$error", (object?)end.Error ?? DBNull.Value);
      command.Parameters.AddWithValue("$readAt", reading.ReadAt);
      command.ExecuteNonQuery();
    }

    if (end.State != "read" || end.ContentHash is not { } hash)
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT file_key FROM location_sources WHERE content_hash = $hash AND file_key <> $key AND state = 'read' ORDER BY file_key LIMIT 1;";
    command.Parameters.AddWithValue("$hash", hash);
    command.Parameters.AddWithValue("$key", reading.FileKey);
    if (command.ExecuteScalar() is string original)
    {
      Replace(command, reading.FileKey, "duplicate", original, dirty);
      return;
    }

    if (reading.Format == LocationFiles.NameOf(LocationFormat.RondBackup))
    {
      KeepNewestBackups(command, dirty);
    }
  }

  /// <summary>
  /// The backups of each Rond store (the same store id): the one whose history reaches furthest (then the
  /// largest) stays; the others give way to it, since a newer backup holds the store as the user left it.
  /// </summary>
  private static void KeepNewestBackups(SqliteCommand command, HashSet<DateOnly> dirty)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT file_key, device, COALESCE(MAX(last_utc), 0), MAX(size), MAX(path)
        FROM location_sources
        WHERE format = $format AND state = 'read'
        GROUP BY file_key, device;
        """;
    command.Parameters.AddWithValue("$format", LocationFiles.NameOf(LocationFormat.RondBackup));
    var backups = new List<(string FileKey, string Device, long Last, long Size, string Path)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        backups.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4)));
      }
    }

    foreach (var store in backups.GroupBy(backup => backup.Device, StringComparer.Ordinal).Where(store => store.Count() > 1))
    {
      var newest = store.OrderByDescending(backup => backup.Last).ThenByDescending(backup => backup.Size).ThenBy(backup => backup.Path, StringComparer.Ordinal).First();
      foreach (var older in store.Where(backup => backup.FileKey != newest.FileKey))
      {
        Replace(command, older.FileKey, "superseded", newest.FileKey, dirty);
      }
    }
  }

  private static void Replace(SqliteCommand command, string fileKey, string state, string replacedBy, HashSet<DateOnly> dirty)
  {
    RemoveWhere(command, "file_key = $key", ("$key", fileKey), dirty);
    command.Parameters.Clear();
    command.CommandText = "UPDATE location_sources SET state = $state, replaced_by = $by WHERE file_key = $key;";
    command.Parameters.AddWithValue("$state", state);
    command.Parameters.AddWithValue("$by", replacedBy);
    command.Parameters.AddWithValue("$key", fileKey);
    command.ExecuteNonQuery();
  }
}

/// <summary>
/// The UTC days whose inputs changed since <c>merge_timeline</c> merged them. Each change raises a day's
/// version, so a merge that read an older version leaves the day dirty for the next pass.
/// </summary>
internal static class TimelineDirtyDays
{
  public static void Mark(SqliteCommand command, IEnumerable<DateOnly> days)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO timeline_dirty_days (day_utc, version) VALUES ($day, 1)
        ON CONFLICT (day_utc) DO UPDATE SET version = version + 1;
        """;
    var day = command.Parameters.Add("$day", SqliteType.Text);
    foreach (var value in days)
    {
      day.Value = StoryTimes.Day(value);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>The UTC days a span touches, both ends included.</summary>
  public static IEnumerable<DateOnly> DaysOf(DateTime fromUtc, DateTime toUtc)
  {
    var first = DateOnly.FromDateTime(fromUtc);
    var last = DateOnly.FromDateTime(toUtc < fromUtc ? fromUtc : toUtc);
    for (var day = first; day <= last; day = day.AddDays(1))
    {
      yield return day;
    }
  }

  /// <summary>Marks the days of the visits of a track file (a visit CSV) as dirty; call it before and after they change.</summary>
  public static void MarkVisitsOfFile(SqliteCommand command, string fileKey)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT arrival_utc, departure_utc FROM visits WHERE file_key = $key;";
    command.Parameters.AddWithValue("$key", fileKey);
    var days = new HashSet<DateOnly>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        days.UnionWith(DaysOf(StoryTimes.ParseUtc(reader.GetString(0)).AddMinutes(-15), StoryTimes.ParseUtc(reader.GetString(1)).AddMinutes(15)));
      }
    }

    Mark(command, days);
  }
}
