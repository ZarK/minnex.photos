using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>A position on a workout route that the user moved a minnex item to, with the route time they chose.</summary>
public sealed record StoryRoutePlacement(string ActivityId, double RouteSeconds, GeoPoint Position, double? DistanceKm, int? ElevationMetres);

/// <summary>
/// A minnex item as the story stages read it: its dense ordinal, its effective capture time, its own
/// GPS (merged metadata), a place the user gave it, a position along a workout route the user moved
/// it to, the workouts the user left it out of, and its camera model.
/// </summary>
public sealed record StoryItem(
    int Ordinal,
    string Id,
    StoryCaptureTime Time,
    GeoPoint? Gps,
    GeoPoint? UserPosition = null,
    StoryRoutePlacement? HandPlacement = null,
    string? CameraModel = null,
    bool IsVideo = false,
    IReadOnlyList<string>? LeftOutOf = null)
{
  /// <summary>A place the user gave or a hand placement along a route.</summary>
  public bool HasPlacementOfItsOwn => UserPosition is not null || HandPlacement is not null;

  /// <summary>The place the user gave, else its own GPS, else a hand placement along a route.</summary>
  public GeoPoint? OwnPosition => UserPosition ?? Gps ?? HandPlacement?.Position;
}

/// <summary>
/// Reads the minnex items the story stages work on, with the user's intent applied: effective value =
/// the user value, else the derived value, else the merged value. The capture time is the minnex
/// item's merged value (its precision, its written zone, and the source of the resolved candidate)
/// unless the user set one; the position is the place the user gave, else the merged GPS.
/// </summary>
public static class StoryItems
{
  /// <summary>How many ordinals of minnex items one statement of <see cref="LoadAll(SqliteConnection, CancellationToken, bool, bool)"/> reads.</summary>
  private const int OrdinalsPerRead = 5_000;

  private const string SelectColumns = """
      SELECT m.ordinal, m.id, m.captured_at, m.captured_at_precision, m.captured_at_timezone, m.latitude, m.longitude,
             m.camera_model, m.mime_type, json_extract(p.doc, '$.fields.captured_at.category'),
             t.kind, t.local_datetime, t.date, t.precision, t.year, t.month, t.season, t.year_from, t.year_to,
             pl.latitude, pl.longitude, z.zone
      """;

  // A date a rough sort gave yields to a time of the photo's own, and an area is no position (OwnEvidence).
  private static readonly string JoinValues = $"""
      LEFT JOIN file_copy_provenance p ON p.revision_id = m.shown_revision_id
      LEFT JOIN item_capture_time_intent t ON t.minnex_item_id = m.id AND {OwnEvidence.TimeApplies("t", "m.id")}
      LEFT JOIN item_place_intent pl ON pl.minnex_item_id = m.id AND {OwnEvidence.Spot("pl")}
      LEFT JOIN item_time_zones z ON z.minnex_item_id = m.id
      """;

  /// <summary>
  /// The columns of <see cref="SelectColumns"/> without the source of the capture time, which trips never need (a merged
  /// time's source never makes a time of day count that would not count otherwise): the read skips the provenance of
  /// each item.
  /// </summary>
  private const string SourcelessColumns = """
      SELECT m.ordinal, m.id, m.captured_at, m.captured_at_precision, m.captured_at_timezone, m.latitude, m.longitude,
             m.camera_model, m.mime_type, NULL,
             t.kind, t.local_datetime, t.date, t.precision, t.year, t.month, t.season, t.year_from, t.year_to,
             pl.latitude, pl.longitude, z.zone
      """;

  private static readonly string SourcelessJoins = $"""
      LEFT JOIN item_capture_time_intent t ON t.minnex_item_id = m.id AND {OwnEvidence.TimeApplies("t", "m.id")}
      LEFT JOIN item_place_intent pl ON pl.minnex_item_id = m.id AND {OwnEvidence.Spot("pl")}
      LEFT JOIN item_time_zones z ON z.minnex_item_id = m.id
      """;

  /// <summary>
  /// The minnex items an import found and has not fused yet, because the import runs, is paused or was stopped: they
  /// have no values of their own to tell a day or a trip by, and the import's own stages take them in once they are
  /// fused. Read from the minnex items without merged values, told by two scans of id indexes, and only those are looked
  /// up among the imports whose fusion has not completed: a stopped import keeps every file it found, so a read from
  /// the imports would cost the files of every import ever stopped.
  /// </summary>
  internal const string NotFusedYet = """
      SELECT m.id AS minnex_item_id
      FROM minnex_items AS m
      WHERE NOT EXISTS (SELECT 1 FROM effective_values AS e INDEXED BY idx_effective_values_item WHERE e.minnex_item_id = m.id)
        AND EXISTS (
            SELECT 1 FROM file_copies AS c
            JOIN discovered_files AS d ON d.file_copy_id = c.id
            JOIN job_subtasks AS s ON s.job_id = d.job_id AND s.stage_id = 'fuse_metadata' AND s.state <> 'completed'
            WHERE c.minnex_item_id = m.id)
      """;

  private const string NotFusedYetRange = """
      SELECT m.id AS minnex_item_id
      FROM minnex_items AS m
      WHERE m.ordinal >= $first AND m.ordinal <= $last
        AND NOT EXISTS (SELECT 1 FROM effective_values AS e INDEXED BY idx_effective_values_item WHERE e.minnex_item_id = m.id)
        AND EXISTS (
            SELECT 1 FROM file_copies AS c
            JOIN discovered_files AS d ON d.file_copy_id = c.id
            JOIN job_subtasks AS s ON s.job_id = d.job_id AND s.stage_id = 'fuse_metadata' AND s.state <> 'completed'
            WHERE c.minnex_item_id = m.id);
      """;

  /// <summary>
  /// Keeps the minnex items of a read by ids that came in whole (<see cref="NotFusedYet"/>): a fused item is one lookup
  /// in the narrow index of the items with merged values, and only an item not fused looks at the imports that found it.
  /// </summary>
  private const string WholeFilter = """
      AND (EXISTS (SELECT 1 FROM effective_values AS whole INDEXED BY idx_effective_values_item WHERE whole.minnex_item_id = m.id)
        OR NOT EXISTS (
            SELECT 1 FROM file_copies AS c
            JOIN discovered_files AS d ON d.file_copy_id = c.id
            JOIN job_subtasks AS s ON s.job_id = d.job_id AND s.stage_id = 'fuse_metadata' AND s.state <> 'completed'
            WHERE c.minnex_item_id = m.id))
      """;

  /// <summary>Above this many ids, a read tells the whole items by the set of items not fused yet instead of item by item.</summary>
  private const int ManyItems = 20_000;

  private static readonly string[] LocalFormats = { "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF" };

  /// <summary>
  /// Every active minnex item in ordinal order; with <paramref name="wholeOnly"/> only those that came in whole
  /// (<see cref="NotFusedYet"/>), and with <paramref name="timeSource"/> false without the source of each capture time.
  /// </summary>
  public static IReadOnlyList<StoryItem> LoadAll(SqliteConnection connection, CancellationToken cancellationToken = default, bool wholeOnly = false, bool timeSource = true) =>
      LoadAll(connection, OrdinalsPerRead, cancellationToken, wholeOnly, timeSource);

  /// <summary>
  /// <see cref="LoadAll(SqliteConnection, CancellationToken, bool, bool)"/> with another number of ordinals per statement.
  /// The items up to the highest ordinal at the start are read in ranges of ordinals, in ordinal order: one statement over
  /// a large library is a read of seconds, which keeps the write-ahead file from starting over while an import writes.
  /// </summary>
  internal static IReadOnlyList<StoryItem> LoadAll(SqliteConnection connection, int ordinalsPerRead, CancellationToken cancellationToken = default, bool wholeOnly = false, bool timeSource = true)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentOutOfRangeException.ThrowIfLessThan(ordinalsPerRead, 1);
    var routes = LoadRouteIntent(connection, null);
    var notWhole = wholeOnly ? NotFused(connection) : new HashSet<string>(StringComparer.Ordinal);
    long last;
    using (var highest = connection.CreateCommand())
    {
      highest.CommandText = "SELECT COALESCE(MAX(ordinal), -1) FROM minnex_items;";
      last = Convert.ToInt64(highest.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    using var command = connection.CreateCommand();
    const string Range = "WHERE m.state = 'active' AND m.ordinal >= $first AND m.ordinal <= $last ORDER BY m.ordinal;";
    command.CommandText = timeSource
        ? $"{SelectColumns} FROM minnex_items m {JoinValues} {Range}"
        : $"{SourcelessColumns} FROM minnex_items m {SourcelessJoins} {Range}";
    var from = command.Parameters.Add("$first", SqliteType.Integer);
    var to = command.Parameters.Add("$last", SqliteType.Integer);
    var items = new List<StoryItem>();
    long first;
    using (var lowest = connection.CreateCommand())
    {
      lowest.CommandText = "SELECT COALESCE(MIN(ordinal), 0) FROM minnex_items;";
      first = Convert.ToInt64(lowest.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    for (; first <= last; first += ordinalsPerRead)
    {
      from.Value = first;
      to.Value = Math.Min(last, first + ordinalsPerRead - 1);
      items.AddRange(Read(command, routes, cancellationToken));
    }

    if (notWhole.Count > 0)
    {
      items.RemoveAll(item => notWhole.Contains(item.Id));
    }

    return items;
  }

  /// <summary>
  /// Every active minnex item in ordinal order, opening and disposing a short-lived read connection per
  /// bounded ordinal batch so a full-library read never pins the SQLite WAL across chunks.
  /// </summary>
  public static IReadOnlyList<StoryItem> LoadAll(string databasePath, CancellationToken cancellationToken = default, bool wholeOnly = false, bool timeSource = true) =>
      LoadAll(databasePath, OrdinalsPerRead, cancellationToken, wholeOnly, timeSource);

  internal static IReadOnlyList<StoryItem> LoadAll(string databasePath, int ordinalsPerRead, CancellationToken cancellationToken = default, bool wholeOnly = false, bool timeSource = true)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentOutOfRangeException.ThrowIfLessThan(ordinalsPerRead, 1);
    RouteIntent routes;
    long first;
    long last;
    bool openFusion;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      routes = LoadRouteIntent(connection, null);
      (first, last) = OrdinalBounds(connection);
      openFusion = wholeOnly && HasOpenFusionSubtask(connection);
    }

    var notWhole = openFusion
        ? NotFusedChunked(databasePath, first, last, ordinalsPerRead, cancellationToken)
        : new HashSet<string>(StringComparer.Ordinal);
    const string Range = "WHERE m.state = 'active' AND m.ordinal >= $first AND m.ordinal <= $last ORDER BY m.ordinal;";
    var sql = timeSource
        ? $"{SelectColumns} FROM minnex_items m {JoinValues} {Range}"
        : $"{SourcelessColumns} FROM minnex_items m {SourcelessJoins} {Range}";
    var items = new List<StoryItem>();
    for (; first <= last; first += ordinalsPerRead)
    {
      cancellationToken.ThrowIfCancellationRequested();
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      command.Parameters.AddWithValue("$first", first);
      command.Parameters.AddWithValue("$last", Math.Min(last, first + ordinalsPerRead - 1));
      items.AddRange(Read(command, routes, cancellationToken));
    }

    if (notWhole.Count > 0)
    {
      items.RemoveAll(item => notWhole.Contains(item.Id));
    }

    return items;
  }

  /// <summary>The minnex items an import has not fused yet (<see cref="NotFusedYet"/>).</summary>
  internal static HashSet<string> NotFused(SqliteConnection connection)
  {
    var ids = new HashSet<string>(StringComparer.Ordinal);
    if (!HasOpenFusionSubtask(connection))
    {
      return ids;
    }

    var (first, last) = OrdinalBounds(connection);
    if (first > last)
    {
      return ids;
    }

    using var command = connection.CreateCommand();
    command.CommandText = NotFusedYetRange;
    var from = command.Parameters.Add("$first", SqliteType.Integer);
    var to = command.Parameters.Add("$last", SqliteType.Integer);
    for (; first <= last; first += OrdinalsPerRead)
    {
      from.Value = first;
      to.Value = Math.Min(last, first + OrdinalsPerRead - 1);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    return ids;
  }

  private static HashSet<string> NotFusedChunked(string databasePath, long first, long last, int ordinalsPerRead, CancellationToken cancellationToken)
  {
    var ids = new HashSet<string>(StringComparer.Ordinal);
    for (; first <= last; first += ordinalsPerRead)
    {
      cancellationToken.ThrowIfCancellationRequested();
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var command = connection.CreateCommand();
      command.CommandText = NotFusedYetRange;
      command.Parameters.AddWithValue("$first", first);
      command.Parameters.AddWithValue("$last", Math.Min(last, first + ordinalsPerRead - 1));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    return ids;
  }

  private static bool HasOpenFusionSubtask(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM job_subtasks WHERE stage_id = 'fuse_metadata' AND state <> 'completed');";
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
  }

  private static (long First, long Last) OrdinalBounds(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MIN(ordinal), 0), COALESCE(MAX(ordinal), -1) FROM minnex_items;";
    using var reader = command.ExecuteReader();
    reader.Read();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  /// <summary>
  /// The active minnex items with these ids (aliases are not resolved here), in ordinal order; with
  /// <paramref name="wholeOnly"/> only those that came in whole (<see cref="NotFusedYet"/>), and with
  /// <paramref name="timeSource"/> false without the source of each capture time.
  /// </summary>
  public static IReadOnlyList<StoryItem> Load(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, CancellationToken cancellationToken = default, bool wholeOnly = false, bool timeSource = true)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    if (minnexItemIds.Count == 0)
    {
      return Array.Empty<StoryItem>();
    }

    var idsJson = System.Text.Json.JsonSerializer.Serialize(minnexItemIds);
    var routes = LoadRouteIntent(connection, idsJson);
    using var command = connection.CreateCommand();
    // Driven by the ids, so each is one index lookup whatever the size of the library.
    // Many items are told whole from the few an import has not fused, rather than one by one.
    var many = minnexItemIds.Count > ManyItems;
    command.CommandText = $"{(timeSource ? SelectColumns : SourcelessColumns)} FROM (SELECT DISTINCT value AS id FROM json_each($ids)) j JOIN minnex_items m ON m.id = j.id {(timeSource ? JoinValues : SourcelessJoins)} WHERE m.state = 'active' {(wholeOnly && !many ? WholeFilter : string.Empty)};";
    command.Parameters.AddWithValue("$ids", idsJson);
    var items = Read(command, routes, cancellationToken);
    if (wholeOnly && many && NotFused(connection) is { Count: > 0 } notWhole)
    {
      items.RemoveAll(item => notWhole.Contains(item.Id));
    }

    items.Sort((left, right) => left.Ordinal.CompareTo(right.Ordinal));
    return items;
  }

  /// <summary>
  /// The active minnex items whose merged capture time, or the capture time the user gave, falls on a local day from
  /// <paramref name="firstDay"/> up to and not including <paramref name="endDay"/>: the items a change of workouts in
  /// those days may link or unlink. Driven by the capture time index, so its cost follows the days, not the library.
  /// </summary>
  public static IReadOnlyList<string> IdsCapturedBetween(SqliteConnection connection, DateOnly firstDay, DateOnly endDay)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id FROM minnex_items WHERE captured_at >= $from AND captured_at < $to AND state = 'active'
        UNION
        SELECT minnex_item_id FROM item_capture_time_intent WHERE kind = 'datetime' AND local_datetime >= $from AND local_datetime < $to;
        """;
    command.Parameters.AddWithValue("$from", firstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    command.Parameters.AddWithValue("$to", endDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>
  /// The effective capture time from a minnex item's merged value and the user's capture time
  /// intent, read in <paramref name="zone"/>, the time zone of the item's place that fusion found
  /// (<see cref="CaptureTimeZones"/>). A moment written in UTC (a trailing Z, the zone <c>UTC</c>)
  /// becomes the wall-clock time of the zone; a moment without an offset takes the zone's offset.
  /// Without a zone a UTC moment keeps its UTC clock with offset 0 (<see cref="StoryCaptureTime.UtcClock"/>),
  /// and its day is its UTC day.
  /// </summary>
  public static StoryCaptureTime Time(
      string? capturedAt,
      string? precision,
      string? timezone,
      string? sourceCategory,
      string? intentKind = null,
      string? intentLocal = null,
      string? intentDate = null,
      string? intentPrecision = null,
      int? intentYear = null,
      int? intentMonth = null,
      string? intentSeason = null,
      int? intentYearFrom = null,
      int? intentYearTo = null,
      string? zone = null)
  {
    var merged = Merged(capturedAt, precision, timezone, sourceCategory, zone);
    switch (intentKind)
    {
      case "datetime" when TryLocal(intentLocal, out var local):
        // The user's time is a wall clock: the zone's offset at it, else the offset the files wrote (never the UTC clock's).
        var userOffset = zone is null ? (merged.UtcClock ? null : merged.OffsetMinutes) : CaptureTimeZones.OffsetOfLocal(zone, local);
        return StoryCaptureTime.At(local, CaptureSource.User, userOffset);
      case "date" when TryDate(intentDate, out var date):
        return StoryCaptureTime.OnDate(date);
      case "rough":
        return Rough(intentPrecision, intentYear, intentMonth, intentSeason, intentYearFrom, intentYearTo) is { } rough
            ? new StoryCaptureTime(rough.Moment, rough.Precision, CaptureSource.User)
            : merged;
      case "date_kept" when merged.HasDay:
        return new StoryCaptureTime(merged.Day!.Value.ToDateTime(TimeOnly.MinValue), CapturePrecision.Date, merged.Source, merged.OffsetMinutes);
      default:
        return merged;
    }
  }

  private static StoryCaptureTime Merged(string? capturedAt, string? precision, string? timezone, string? sourceCategory, string? zone)
  {
    if (string.IsNullOrWhiteSpace(capturedAt) || precision is null or "unknown")
    {
      return StoryCaptureTime.None;
    }

    var source = CaptureTimeSource.OfCategory(sourceCategory) switch
    {
      CaptureTimeSource.FileName => CaptureSource.FileName,
      CaptureTimeSource.Folder => CaptureSource.Folder,
      CaptureTimeSource.FileDate => CaptureSource.FileDate,
      CaptureTimeSource.None => CaptureSource.None,
      _ => CaptureSource.Camera,
    };
    var text = capturedAt.Trim();
    int? offset = OffsetOf(timezone);

    // Only UTC notation (Z) puts a moment on the UTC clock, as fusion reads it: a written +00:00 is a local clock
    // whose offset is 0, even though its stored zone reads UTC.
    var utc = false;
    if (text.EndsWith('Z') || text.EndsWith('z'))
    {
      text = text[..^1];
      offset = 0;
      utc = true;
    }
    else if (text.Length > 19 && (text[^6] == '+' || text[^6] == '-') && text[^3] == ':')
    {
      offset ??= OffsetOf(text[^6..]);
      text = text[..^6];
    }

    if (!TryLocal(text, out var local))
    {
      if (!TryDate(text.Length >= 10 ? text[..10] : text, out var day))
      {
        return StoryCaptureTime.None;
      }

      local = day.ToDateTime(TimeOnly.MinValue);
    }

    if (precision == "datetime")
    {
      // As fusion reads it: a UTC moment that is not a stand-in time turns local; a wall clock takes the zone's offset.
      return new StoryCaptureTime(local, CapturePrecision.Datetime, source, offset, utc && !StoryCaptureTime.IsStandIn(local)).WithZone(zone);
    }

    return precision switch
    {
      "date" => new StoryCaptureTime(local.Date, CapturePrecision.Date, source, offset),
      "month" => new StoryCaptureTime(RoughDate.OfMonth(local.Year, local.Month).RepresentativeMoment, CapturePrecision.Month, source),
      "year" => new StoryCaptureTime(RoughDate.OfYear(local.Year).RepresentativeMoment, CapturePrecision.Year, source),
      _ => StoryCaptureTime.None,
    };
  }

  private static (DateTime Moment, CapturePrecision Precision)? Rough(string? precision, int? year, int? month, string? season, int? yearFrom, int? yearTo)
  {
    try
    {
      return precision switch
      {
        "month" when year is { } y && month is { } m => (RoughDate.OfMonth(y, m).RepresentativeMoment, CapturePrecision.Month),
        "season" when year is { } y && season is not null => (RoughDate.OfSeason(y, season).RepresentativeMoment, CapturePrecision.Season),
        "year" when year is { } y => (RoughDate.OfYear(y).RepresentativeMoment, CapturePrecision.Year),
        "about" when year is { } y => (RoughDate.About(y).RepresentativeMoment, CapturePrecision.About),
        "range" when yearFrom is { } from && yearTo is { } to => (RoughDate.OfRange(from, to).RepresentativeMoment, CapturePrecision.Range),
        _ => null,
      };
    }
    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
    {
      return null;
    }
  }

  /// <summary>Minutes from UTC of a written zone: <c>UTC</c> is 0, <c>+02:00</c> is 120; anything else is unknown.</summary>
  public static int? OffsetOf(string? zone)
  {
    if (string.IsNullOrWhiteSpace(zone))
    {
      return null;
    }

    zone = zone.Trim();
    if (zone is "UTC" or "Z" or "z")
    {
      return 0;
    }

    if (zone.Length == 6 && (zone[0] == '+' || zone[0] == '-') && zone[3] == ':'
        && int.TryParse(zone.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
        && int.TryParse(zone.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
    {
      return (zone[0] == '-' ? -1 : 1) * ((hours * 60) + minutes);
    }

    return null;
  }

  private static bool TryLocal(string? text, out DateTime local)
  {
    local = default;
    if (text is null || text.Length < 19)
    {
      return false;
    }

    if (!DateTime.TryParseExact(text, LocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out local))
    {
      return false;
    }

    local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
    return true;
  }

  private static bool TryDate(string? text, out DateOnly date) =>
      DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

  private static List<StoryItem> Read(SqliteCommand command, RouteIntent routes, CancellationToken cancellationToken)
  {
    var items = new List<StoryItem>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if ((items.Count & 4095) == 0)
      {
        cancellationToken.ThrowIfCancellationRequested();
      }

      var id = reader.GetString(1);
      var time = Time(
          Text(reader, 2),
          Text(reader, 3),
          Text(reader, 4),
          Text(reader, 9),
          Text(reader, 10),
          Text(reader, 11),
          Text(reader, 12),
          Text(reader, 13),
          Int(reader, 14),
          Int(reader, 15),
          Text(reader, 16),
          Int(reader, 17),
          Int(reader, 18),
          Text(reader, 21));
      GeoPoint? gps = reader.IsDBNull(5) || reader.IsDBNull(6) ? null : new GeoPoint(reader.GetDouble(5), reader.GetDouble(6));
      if (gps is { IsNullIsland: true })
      {
        gps = null;
      }

      GeoPoint? user = reader.IsDBNull(19) || reader.IsDBNull(20) ? null : new GeoPoint(reader.GetDouble(19), reader.GetDouble(20));
      var mime = Text(reader, 8);
      items.Add(new StoryItem(
          reader.GetInt32(0),
          id,
          time,
          gps,
          user,
          routes.Placements.GetValueOrDefault(id),
          Text(reader, 7),
          mime is not null && mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase),
          routes.Exclusions.GetValueOrDefault(id)));
    }

    return items;
  }

  private sealed record RouteIntent(Dictionary<string, StoryRoutePlacement> Placements, Dictionary<string, IReadOnlyList<string>> Exclusions);

  private static RouteIntent LoadRouteIntent(SqliteConnection connection, string? idsJson)
  {
    var placements = new Dictionary<string, StoryRoutePlacement>(StringComparer.Ordinal);
    var exclusions = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id, kind, activity_id, route_seconds, latitude, longitude, distance_km, elevation_m
        FROM item_route_intent
        """ + (idsJson is null ? ";" : " WHERE minnex_item_id IN (SELECT value FROM json_each($ids));");
    if (idsJson is not null)
    {
      command.Parameters.AddWithValue("$ids", idsJson);
    }

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (reader.GetString(1) == "placed")
      {
        placements[id] = new StoryRoutePlacement(
            reader.GetString(2),
            reader.GetDouble(3),
            new GeoPoint(reader.GetDouble(4), reader.GetDouble(5)),
            reader.IsDBNull(6) ? null : reader.GetDouble(6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7));
      }
      else
      {
        if (!exclusions.TryGetValue(id, out var list))
        {
          list = new List<string>();
          exclusions[id] = list;
        }

        list.Add(reader.GetString(2));
      }
    }

    return new RouteIntent(placements, exclusions.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<string>)entry.Value, StringComparer.Ordinal));
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static int? Int(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}
