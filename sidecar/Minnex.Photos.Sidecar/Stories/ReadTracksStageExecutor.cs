using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The <c>read_tracks</c> stage of a track import: reads one track file per item (a GPX, TCX, FIT or Suunto recording,
/// a workout summary CSV or a visit timeline CSV; <see cref="TrackFiles.Formats"/>) and stores its workout sources and
/// visits. An item that names a workout of Minnex Health (<see cref="HealthWorkoutRef"/>) is read from Health with its
/// route (<see cref="HealthWorkoutReads"/>), and kept the same way as a file: by its content, under its own path key.
/// A track file is its content: the SHA-256 of its bytes and of the files it is read with. The same content at two paths is read
/// once. A path whose size, modified time and companion files did not change since it was seen is not even hashed
/// again; a content read by an older reader is read again. A content no path holds any more is removed with its
/// sources and visits. The workouts themselves (one per session) come from <c>merge_workouts</c>.
/// </summary>
/// <remarks>
/// A file that names no zone of its own takes, with the full rules of the time-zone database, the
/// zone at its route's first position on land (<see cref="TrackTimeZones"/>); a visit without an
/// offset takes the zone at its place. Without a position: the job parameter <c>timeZone</c> (an
/// IANA id), else the zone of the user's home, else the machine's zone. The stage waits for the
/// zone outlines only when a file needs a zone and they are still loading.
/// </remarks>
public sealed class ReadTracksStageExecutor : ItemStageExecutor
{
  public const string MissingFileReason = "Missing track file";
  public const string NotATrackFileReason = "Not a track file";

  /// <summary>The version of the readers: a content read by an older version is read again.</summary>
  public const int ReaderVersion = 2;

  /// <summary>A file up to this size is hashed and read from one copy in memory; a larger one is read twice.</summary>
  private const long LargestFileInMemory = 64L * 1024 * 1024;

  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<Task<TimeZoneAreas?>>? timeZones;
  private readonly HealthLink? health;

  /// <param name="timeZones">The zone outlines (the geodata's time zones); null reads without them.</param>
  /// <param name="health">The way to Minnex Health, for the items that name a workout of it; null reads none.</param>
  public ReadTracksStageExecutor(Func<DateTimeOffset>? utcNow = null, Func<Task<TimeZoneAreas?>>? timeZones = null, HealthLink? health = null)
  {
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.timeZones = timeZones;
    this.health = health;
  }

  public override StageId StageId => StoryStageContracts.ReadTracksStageId;

  /// <summary>The stable key of a path: its full path (letter case ignored where the file system ignores it).</summary>
  public static string PathKey(string path)
  {
    // A workout of Minnex Health is no file: its reference is its path.
    var full = HealthWorkoutRef.IdOf(path) is null ? Path.GetFullPath(path) : path;
    if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
    {
      full = full.ToUpperInvariant();
    }

    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(full));
    return "track_path_" + Convert.ToHexStringLower(hash.AsSpan(0, 16));
  }

  /// <summary>
  /// The key of a track file's content: the SHA-256 of its bytes, then of each file it is read with, in order, each
  /// marked as there (with its length) or not.
  /// </summary>
  public static string ContentKey(string path, IReadOnlyList<string> companions, byte[]? bytes = null)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    if (bytes is not null)
    {
      hash.AppendData(bytes);
    }
    else
    {
      Append(hash, path);
    }

    Span<byte> length = stackalloc byte[8];
    foreach (var companion in companions)
    {
      if (!File.Exists(companion))
      {
        hash.AppendData([0]);
        continue;
      }

      BinaryPrimitives.WriteInt64LittleEndian(length, new FileInfo(companion).Length);
      hash.AppendData([1]);
      hash.AppendData(length);
      Append(hash, companion);
    }

    return "track_file_" + Convert.ToHexStringLower(hash.GetHashAndReset());
  }

  private static void Append(IncrementalHash hash, string path)
  {
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
    var buffer = new byte[1 << 16];
    int read;
    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
    {
      hash.AppendData(buffer, 0, read);
    }
  }

  /// <summary>The time zone a track import names in its job parameter <c>timeZone</c>, or null.</summary>
  public static TimeZoneInfo? ImportZoneOf(JsonElement jobParams) =>
      jobParams.ValueKind == JsonValueKind.Object
      && jobParams.TryGetProperty("timeZone", out var zone)
      && zone.ValueKind == JsonValueKind.String
          ? StoryTimeZones.Find(zone.GetString())
          : null;

  protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
  {
    if (HealthWorkoutRef.IdOf(item.FilePath) is { } workoutId)
    {
      return HealthWorkoutReads.Read(health, workoutId, context, utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture), () => ZonesOf(context), cancellationToken);
    }

    if (string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath))
    {
      return new ItemOutcome(new StageExecutionResult(false, BlockedReason: MissingFileReason, ErrorMessage: MissingFileReason));
    }

    // A file read with another one is read as that file.
    if (TrackFiles.Match(new TrackFileCandidate(item.FilePath)) is not { } match)
    {
      return new ItemOutcome(new StageExecutionResult(false, BlockedReason: NotATrackFileReason, ErrorMessage: NotATrackFileReason));
    }

    var path = match.ItemPath;
    if (!File.Exists(path))
    {
      return new ItemOutcome(new StageExecutionResult(false, BlockedReason: MissingFileReason, ErrorMessage: MissingFileReason));
    }

    var info = new FileInfo(path);
    var pathKey = PathKey(path);
    var modified = info.LastWriteTimeUtc.Ticks;
    var companionPaths = match.Format.CompanionsOf(path);
    var companions = TrackFiles.CompanionSignature(companionPaths);
    var seenAt = utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    var formatText = TrackFiles.NameOf(match.Format.Format);
    if (Seen(context.DatabasePath, pathKey, info.Length, modified, companions) is { } unchanged)
    {
      return new ItemOutcome(Result(unchanged.State, unchanged.Sources));
    }

    string fileKey;
    byte[]? bytes = null;
    try
    {
      bytes = info.Length <= LargestFileInMemory ? File.ReadAllBytes(path) : null;
      fileKey = ContentKey(path, companionPaths, bytes);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return new ItemOutcome(new StageExecutionResult(false, ErrorMessage: $"The track file could not be read: {ex.Message}"));
    }

    var pathRow = new PathRow(pathKey, path, fileKey, info.Length, modified, companions, seenAt);
    if (Content(context.DatabasePath, fileKey) is { } known)
    {
      // The same bytes were read at another path (or before): only the path is recorded.
      return new ItemOutcome(Result(known.State, known.Sources), command => StorePath(command, pathRow));
    }

    var zones = ZonesOf(context);
    TrackFileReading? reading = null;
    string? error = null;
    try
    {
      using Stream stream = bytes is not null
          ? new MemoryStream(bytes, writable: false)
          : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
      reading = match.Format.Read(stream, new TrackFileContext(fileKey, path, zones.OffsetAt, zones.OnLand));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or System.Xml.XmlException
        or System.Text.Json.JsonException or EndOfStreamException or ArgumentException or OverflowException)
    {
      error = ex.Message;
    }

    var state = error is not null ? "failed" : reading!.Sources.Count == 0 && reading.Visits.Count == 0 ? "no_workout" : "read";
    var sources = reading?.Sources ?? Array.Empty<WorkoutSource>();
    var visits = (reading?.Visits ?? Array.Empty<Visit>()).Select(visit => WithZone(visit, zones)).ToArray();
    var result = error is not null
        ? new StageExecutionResult(false, ErrorMessage: $"The track file could not be read: {error}")
        : Result(state, sources.Count);
    var reason = error ?? reading?.NoWorkoutReason;
    return new ItemOutcome(result, command =>
    {
      StoreContent(command, fileKey, formatText, info.Length, state, reason, seenAt, context.JobId, sources, visits);
      StorePath(command, pathRow);
    });
  }

  /// <summary>The zones a read works out an offset with: the import's zone, else the user's home, else the machine's.</summary>
  private TrackTimeZones ZonesOf(StageLaneContext context)
  {
    IReadOnlyList<HomePeriod> homes;
    using (var connection = PipelineSqlite.OpenRead(context.DatabasePath))
    {
      homes = StoryLibraryContext.LoadOwnHomes(connection);
    }

    return new TrackTimeZones(() => timeZones?.Invoke().GetAwaiter().GetResult(), ImportZoneOf(context.JobParams), homes);
  }

  /// <summary>A visit the file gave no offset takes the zone at its place at its arrival.</summary>
  internal static Visit WithZone(Visit visit, TrackTimeZones zones)
  {
    if (visit.OffsetMinutes is not null)
    {
      return visit;
    }

    var zone = zones.ZoneAt(visit.Position, visit.ArrivalUtc);
    return visit with
    {
      OffsetMinutes = (int)Math.Round(zone.GetUtcOffset(DateTime.SpecifyKind(visit.ArrivalUtc, DateTimeKind.Utc)).TotalMinutes),
      ZoneName = visit.ZoneName ?? TrackTimeZones.NameOf(zone),
    };
  }

  internal static StageExecutionResult Result(string state, int sources) => new(
      true,
      new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [StoryStageContracts.WorkoutSourceField.Value] = state == "read" ? sources.ToString(CultureInfo.InvariantCulture) : state,
      });

  /// <summary>The reading of a path that did not change since it was seen, when its content was read by this reader.</summary>
  internal static (string State, int Sources)? Seen(string databasePath, string pathKey, long size, long modified, string companions)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT f.read_state, f.source_count
        FROM track_file_paths p JOIN track_files f ON f.file_key = p.file_key
        WHERE p.path_key = $path AND p.size = $size AND p.modified_time = $modified AND p.companions = $companions
          AND f.read_state <> 'failed' AND f.reader_version = $version;
        """;
    command.Parameters.AddWithValue("$path", pathKey);
    command.Parameters.AddWithValue("$size", size);
    command.Parameters.AddWithValue("$modified", modified);
    command.Parameters.AddWithValue("$companions", companions);
    command.Parameters.AddWithValue("$version", ReaderVersion);
    using var reader = command.ExecuteReader();
    return reader.Read() ? (reader.GetString(0), reader.GetInt32(1)) : null;
  }

  /// <summary>The reading of a content this reader read before, at any path.</summary>
  internal static (string State, int Sources)? Content(string databasePath, string fileKey)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT read_state, source_count FROM track_files WHERE file_key = $key AND read_state <> 'failed' AND reader_version = $version;";
    command.Parameters.AddWithValue("$key", fileKey);
    command.Parameters.AddWithValue("$version", ReaderVersion);
    using var reader = command.ExecuteReader();
    return reader.Read() ? (reader.GetString(0), reader.GetInt32(1)) : null;
  }

  internal sealed record PathRow(string PathKey, string Path, string FileKey, long Size, long Modified, string Companions, string SeenAt);

  /// <summary>
  /// Records which content a path holds. The content the path held before goes, with its sources and visits, when
  /// no other path holds it.
  /// </summary>
  internal static void StorePath(SqliteCommand command, PathRow row)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT file_key FROM track_file_paths WHERE path_key = $path;";
    command.Parameters.AddWithValue("$path", row.PathKey);
    var before = command.ExecuteScalar() as string;

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO track_file_paths (path_key, path, file_key, size, modified_time, companions, seen_at)
        VALUES ($path, $fullPath, $file, $size, $modified, $companions, $seenAt)
        ON CONFLICT (path_key) DO UPDATE SET path = excluded.path, file_key = excluded.file_key, size = excluded.size,
            modified_time = excluded.modified_time, companions = excluded.companions, seen_at = excluded.seen_at;
        """;
    command.Parameters.AddWithValue("$path", row.PathKey);
    command.Parameters.AddWithValue("$fullPath", row.Path);
    command.Parameters.AddWithValue("$file", row.FileKey);
    command.Parameters.AddWithValue("$size", row.Size);
    command.Parameters.AddWithValue("$modified", row.Modified);
    command.Parameters.AddWithValue("$companions", row.Companions);
    command.Parameters.AddWithValue("$seenAt", row.SeenAt);
    command.ExecuteNonQuery();

    if (before is null || before == row.FileKey)
    {
      return;
    }

    ReleaseContent(command, before);
  }

  /// <summary>Removes a path, and the content it held when no other path holds it.</summary>
  internal static void RemovePath(SqliteCommand command, string pathKey)
  {
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM track_file_paths WHERE path_key = $path RETURNING file_key;";
    command.Parameters.AddWithValue("$path", pathKey);
    if (command.ExecuteScalar() is string before)
    {
      ReleaseContent(command, before);
    }
  }

  /// <summary>A content that no path holds goes with its sources and visits; the days of its visits are marked for merge_timeline.</summary>
  internal static void ReleaseContent(SqliteCommand command, string before)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM track_file_paths WHERE file_key = $old);";
    command.Parameters.AddWithValue("$old", before);
    if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
    {
      return;
    }

    // The days of the removed content's visits: merge_timeline makes their stays again.
    TimelineDirtyDays.MarkVisitsOfFile(command, before);

    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM activity_sources WHERE file_key = $old;
        DELETE FROM visits WHERE file_key = $old;
        DELETE FROM track_files WHERE file_key = $old;
        """;
    command.Parameters.AddWithValue("$old", before);
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Stores the reading of one content. A source keeps the workout it was placed in, so a content read again keeps its
  /// workout's id; sources and visits the content no longer gives are removed. A content that cannot be read keeps
  /// what an earlier read of it gave.
  /// </summary>
  internal static void StoreContent(
      SqliteCommand command,
      string fileKey,
      string format,
      long size,
      string state,
      string? error,
      string readAt,
      string jobId,
      IReadOnlyList<WorkoutSource> sources,
      IReadOnlyList<Visit> visits)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO track_files (file_key, format, size, reader_version, read_state, error, source_count, visit_count, read_at, read_job)
        VALUES ($key, $format, $size, $version, $state, $error, $sources, $visits, $readAt, $job)
        ON CONFLICT (file_key) DO UPDATE SET format = excluded.format, size = excluded.size, reader_version = excluded.reader_version,
            read_state = excluded.read_state, error = excluded.error, source_count = excluded.source_count, visit_count = excluded.visit_count,
            read_at = excluded.read_at, read_job = excluded.read_job;
        """;
    command.Parameters.AddWithValue("$key", fileKey);
    command.Parameters.AddWithValue("$format", format);
    command.Parameters.AddWithValue("$size", size);
    command.Parameters.AddWithValue("$version", ReaderVersion);
    command.Parameters.AddWithValue("$state", state);
    command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
    command.Parameters.AddWithValue("$sources", sources.Count);
    command.Parameters.AddWithValue("$visits", visits.Count);
    command.Parameters.AddWithValue("$readAt", readAt);
    command.Parameters.AddWithValue("$job", jobId);
    command.ExecuteNonQuery();
    if (state == "failed")
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM activity_sources
        WHERE file_key = $key AND source_key NOT IN (SELECT value FROM json_each($keys));
        """;
    command.Parameters.AddWithValue("$key", fileKey);
    command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(sources.Select(source => source.SourceKey)));
    command.ExecuteNonQuery();
    foreach (var source in sources)
    {
      WorkoutSourceRows.Upsert(command, source);
    }

    // The days of the file's visits before and after change: merge_timeline makes their stays again.
    TimelineDirtyDays.MarkVisitsOfFile(command, fileKey);
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM visits WHERE file_key = $key;";
    command.Parameters.AddWithValue("$key", fileKey);
    command.ExecuteNonQuery();
    foreach (var visit in visits)
    {
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO visits (id, file_key, name, kind, arrival_utc, departure_utc, utc_offset_minutes, zone_name, latitude, longitude, accuracy_m, source_app)
          VALUES ($id, $key, $name, $kind, $arrival, $departure, $offset, $zone, $lat, $lon, $accuracy, $app)
          ON CONFLICT (id) DO UPDATE SET file_key = excluded.file_key, name = excluded.name, kind = excluded.kind, arrival_utc = excluded.arrival_utc,
              departure_utc = excluded.departure_utc, utc_offset_minutes = excluded.utc_offset_minutes, zone_name = excluded.zone_name,
              latitude = excluded.latitude, longitude = excluded.longitude, accuracy_m = excluded.accuracy_m, source_app = excluded.source_app;
          """;
      command.Parameters.AddWithValue("$id", visit.Id);
      command.Parameters.AddWithValue("$key", fileKey);
      command.Parameters.AddWithValue("$name", (object?)visit.Name ?? DBNull.Value);
      command.Parameters.AddWithValue("$kind", (object?)visit.Kind ?? DBNull.Value);
      command.Parameters.AddWithValue("$arrival", StoryTimes.Utc(visit.ArrivalUtc));
      command.Parameters.AddWithValue("$departure", StoryTimes.Utc(visit.DepartureUtc));
      command.Parameters.AddWithValue("$offset", (object?)visit.OffsetMinutes ?? DBNull.Value);
      command.Parameters.AddWithValue("$zone", (object?)visit.ZoneName ?? DBNull.Value);
      command.Parameters.AddWithValue("$lat", Math.Round(visit.Position.Latitude, 5));
      command.Parameters.AddWithValue("$lon", Math.Round(visit.Position.Longitude, 5));
      command.Parameters.AddWithValue("$accuracy", (object?)visit.AccuracyMetres ?? DBNull.Value);
      command.Parameters.AddWithValue("$app", visit.SourceApp);
      command.ExecuteNonQuery();
    }

    TimelineDirtyDays.MarkVisitsOfFile(command, fileKey);
  }
}

/// <summary>UTC and local time texts of the stories: whole seconds, invariant.</summary>
internal static class StoryTimes
{
  public static string Utc(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

  public static DateTime ParseUtc(string text) =>
      DateTime.SpecifyKind(DateTime.ParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None), DateTimeKind.Utc);

  public static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

  public static DateOnly ParseDay(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);

  public static string Local(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
}
