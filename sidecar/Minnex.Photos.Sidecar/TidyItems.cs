using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>How an item's effective capture time counts in Tidy (10-tidy-mode 3.1).</summary>
internal enum TidyTimeKind
{
  /// <summary>A real capture time: a real hour that neither a stand-in nor the file's own time gave.</summary>
  Real,

  /// <summary>Only a date: a stand-in time, a date without a time in the files, or a date the user gave.</summary>
  DateOnly,

  /// <summary>The file's own time, which may be when it was copied.</summary>
  FileDate,

  /// <summary>A month, season, year, range or about: no day in Tidy.</summary>
  Rough,

  /// <summary>No capture time.</summary>
  None,
}

/// <summary>What the stages that read pixels say about an item (content type, origin, veil, sharpness) for Tidy.</summary>
/// <param name="ContentType">The content type id, or null while it is not known (it then counts as a photo).</param>
/// <param name="OriginKind">The capture origin kind (camera, screenshot, social, scan, none), or null while not known.</param>
/// <param name="Veiled">Kept out of sight at the current sensitivity setting or by the user's Hide, not assessed yet, or showing a hidden person.</param>
/// <param name="SharpnessPercentile">The sharpness rank against the library, 0 to 100, or null without a sharpness value.</param>
/// <param name="CopyTime">The camera time the look-alike time rule gave the item, <c>YYYY-MM-DDTHH:MM:SS</c>, or null.</param>
/// <param name="OriginApp">The capture origin app (for example WhatsApp, Snapchat, Messenger), or null when unknown.</param>
internal sealed record TidyReading(string? ContentType, string? OriginKind, bool Veiled, double? SharpnessPercentile, string? CopyTime, string? OriginApp = null);

/// <summary>One of an item's most similar items, with the cosine rounded to two decimals, most similar first.</summary>
internal sealed record TidyLookAlike(string MinnexItemId, double Similarity);

/// <summary>
/// Where the place stages put an item: an inferred place with its source (route, copy, visit,
/// nearby), whether it is context only, the place record of its spot, and a visit's name.
/// </summary>
internal sealed record TidyPlace(double? InferredLatitude, double? InferredLongitude, string? InferredSource, bool ContextOnly, string? PlaceId, string? InferredName);

/// <summary>
/// What Tidy reads from the stages of other features: readings, look-alikes and places. The
/// feature that computes each implements its member; without an implementation, content types and
/// veils are not known yet, an item has no look-alikes and no inferred place.
/// </summary>
internal interface ITidyEvidence
{
  /// <summary>The readings of the minnex items, or of every minnex item when <paramref name="minnexItemIds"/> is null.</summary>
  IReadOnlyDictionary<string, TidyReading> Readings(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds);

  /// <summary>The 12 most similar items of each item, most similar first, similarity rounded to two decimals.</summary>
  IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>> LookAlikes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds);

  /// <summary>The places of the minnex items, or of every minnex item when <paramref name="minnexItemIds"/> is null.</summary>
  IReadOnlyDictionary<string, TidyPlace> Places(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds);

  /// <summary>The minnex items whose time a look-alike lent them (<see cref="TidyReading.CopyTime"/>) falls on one of the days, <c>YYYY-MM-DD</c>.</summary>
  IReadOnlyCollection<string> CopyTimedOn(SqliteConnection connection, IReadOnlyCollection<string> days);
}

/// <summary>One minnex item as Tidy sees it: its effective time and place with their sources, and what it is.</summary>
/// <param name="Day">The local calendar day of an exact or date-only time, <c>YYYY-MM-DD</c>; null for rough dates and no date.</param>
/// <param name="Minutes">The minute of the day of a real capture time, seconds as a fraction; null otherwise.</param>
/// <param name="TimeFrom">The Tidy facet's "time came from" row (3.16).</param>
/// <param name="PlaceFrom">The Tidy facet's "place came from" row (3.16).</param>
/// <param name="SpotLatitude">The drawable position: own position, else an inferred place that is not context only.</param>
internal sealed record TidyItem(
    string MinnexItemId,
    int Ordinal,
    string? Day,
    double? Minutes,
    string? LocalTime,
    TidyTimeKind TimeKind,
    string TimeFrom,
    bool KeptDateOnly,
    bool UserExactTime,
    string PlaceFrom,
    double? SpotLatitude,
    double? SpotLongitude,
    string? PlaceId,
    string? InferredName,
    bool HasPlaceRecordOnly,
    bool PhotoLike,
    string? ContentType,
    string? OriginKind,
    bool Veiled,
    bool LeftOut,
    bool DeferredPlace,
    bool DeferredTime,
    string? CameraModel,
    long? Pixels,
    double? SharpnessPercentile,
    string FileName,
    int FileCopyCount,
    int FileFormats,
    bool FileSetAside,
    bool RoughlyPlaced = false,
    string? OriginApp = null)
{
  public bool HasSpot => SpotLatitude is not null && SpotLongitude is not null;

  /// <summary>
  /// Photo-like, with an exact or date-only date, without a spot or place record and without an area a rough sort gave it
  /// (<see cref="RoughPlaces"/>), and neither veiled nor left out.
  /// </summary>
  public bool Unplaced => PhotoLike && Day is not null && !HasSpot && !HasPlaceRecordOnly && !RoughlyPlaced && !Veiled && !LeftOut;

  /// <summary>Photo-like, only a date or dated by the file, not kept date-only by the user, neither veiled nor left out.</summary>
  public bool WaitingForTime => PhotoLike && !Veiled && !LeftOut && !KeptDateOnly && TimeKind is TidyTimeKind.DateOnly or TidyTimeKind.FileDate;

  /// <summary>The place key of the spot: its place record, else an inferred place's name, else its grid cell.</summary>
  public string? PlaceKey => PlaceId ?? InferredName ?? (HasSpot ? TidyGeo.CellKey(SpotLatitude!.Value, SpotLongitude!.Value) : null);
}

/// <summary>Grid cells and distances of Tidy (10-tidy-mode 3.1).</summary>
internal static class TidyGeo
{
  /// <summary>round(latitude × 300) and round(longitude × 150): about 370 m square at 60° N.</summary>
  public static (long Row, long Column) Cell(double latitude, double longitude) =>
      ((long)Math.Round(latitude * 300, MidpointRounding.AwayFromZero), (long)Math.Round(longitude * 150, MidpointRounding.AwayFromZero));

  public static string CellKey(double latitude, double longitude)
  {
    var (row, column) = Cell(latitude, longitude);
    return string.Create(CultureInfo.InvariantCulture, $"cell:{row}:{column}");
  }

  public static double Kilometres(double latitudeA, double longitudeA, double latitudeB, double longitudeB)
  {
    const double Radius = 6371.0;
    var dLat = (latitudeB - latitudeA) * Math.PI / 180;
    var dLon = (longitudeB - longitudeA) * Math.PI / 180;
    var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
        + Math.Cos(latitudeA * Math.PI / 180) * Math.Cos(latitudeB * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
    return 2 * Radius * Math.Asin(Math.Min(1, Math.Sqrt(a)));
  }

  /// <summary>conf(n) = min(1, (n + 1) / 4): damps evidence from very few photos.</summary>
  public static double Confidence(int count) => Math.Min(1.0, (count + 1) / 4.0);
}

/// <summary>
/// Reads Tidy's items from the library: the minnex item record and the provenance of its shown
/// revision (the time's source), the capture-time, place, export and deferral intents, the file
/// copies, and the readings, look-alikes and places of <see cref="ITidyEvidence"/>. The effective
/// value is the user's, else the derived one (a look-alike's time), else the merged one.
/// </summary>
internal sealed class TidyLibrary
{
  private static readonly Regex Counter = new(@"(\d{2,})(?!.*\d{2,})", RegexOptions.CultureInvariant);

  private static readonly HashSet<string> PhotoContentTypes = new(StringComparer.Ordinal) { "photo", "print", "sign", "artwork" };
  private static readonly HashSet<string> ContextOnlyContentTypes = new(StringComparer.Ordinal)
  {
    "screenshot", "meme", "slide", "document", "receipt", "logo", "chart", "code", "whiteboard", "handwriting", "map",
  };

  // A date a rough sort gave yields to a time of the photo's own, and an area is no position (OwnEvidence).
  private static readonly string ItemsSql = $"""
      SELECT m.id, m.ordinal, m.captured_at, m.captured_at_precision, m.latitude, m.longitude, m.camera_model, m.width, m.height,
             json_extract(p.doc, '$.fields.captured_at.category'),
             t.kind, t.local_datetime, t.date,
             pl.latitude, pl.longitude, pl.place_id,
             x.minnex_item_id IS NOT NULL,
             EXISTS (SELECT 1 FROM item_deferrals AS dw WHERE dw.minnex_item_id = m.id AND dw.room = 'where'),
             EXISTS (SELECT 1 FROM item_deferrals AS dt WHERE dt.minnex_item_id = m.id AND dt.room = 'when'),
             m.file_name, m.file_copy_count,
             (SELECT COUNT(DISTINCT f.file_format) FROM file_copies AS f WHERE f.minnex_item_id = m.id),
             EXISTS (SELECT 1 FROM file_copies AS f JOIN file_copy_intent AS fi ON fi.file_copy_id = f.id WHERE f.minnex_item_id = m.id AND fi.set_aside = 1),
             rough.minnex_item_id IS NOT NULL
      FROM minnex_items AS m
      LEFT JOIN file_copy_provenance AS p ON p.revision_id = m.shown_revision_id
      LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id AND {OwnEvidence.TimeApplies("t", "m.id")}
      LEFT JOIN item_place_intent AS pl ON pl.minnex_item_id = m.id AND {OwnEvidence.Spot("pl")}
      LEFT JOIN item_place_intent AS rough ON rough.minnex_item_id = m.id AND {RoughPlaces.Applies("rough", "m.id")}
      LEFT JOIN item_export_intent AS x ON x.minnex_item_id = m.id
      """;

  private readonly ITidyEvidence? evidence;

  public TidyLibrary(ITidyEvidence? evidence)
  {
    this.evidence = evidence;
  }

  public ITidyEvidence? Evidence => evidence;

  /// <summary>Every active minnex item. The evidence of every item is read whole, without a list of ids.</summary>
  public IReadOnlyList<TidyItem> All(SqliteConnection connection, CancellationToken cancellationToken) =>
      Read(connection, $"{ItemsSql} WHERE m.state = 'active' ORDER BY m.ordinal;", null, every: true, cancellationToken);

  /// <summary>The active minnex items with the given ids (aliases are not resolved).</summary>
  public IReadOnlyList<TidyItem> Of(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, CancellationToken cancellationToken) =>
      minnexItemIds.Count == 0
          ? Array.Empty<TidyItem>()
          : Read(connection, $"{ItemsSql} WHERE m.state = 'active' AND m.id IN (SELECT value FROM json_each($ids)) ORDER BY m.ordinal;", command =>
              command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds)), every: false, cancellationToken);

  /// <summary>
  /// The active minnex items whose effective day is one of <paramref name="days"/>: the recorded
  /// time falls on the day (the capture-time index), the user gave a time or date on it, or a
  /// look-alike lent a time on it.
  /// </summary>
  public IReadOnlyList<TidyItem> OnDays(SqliteConnection connection, IReadOnlyCollection<string> days, CancellationToken cancellationToken)
  {
    var ids = new HashSet<string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.id FROM json_each($days) AS d JOIN minnex_items AS m ON m.captured_at >= d.value AND m.captured_at < d.value || 'U' AND m.state = 'active'
          UNION
          SELECT minnex_item_id FROM item_capture_time_intent
          WHERE substr(COALESCE(local_datetime, date), 1, 10) IN (SELECT value FROM json_each($days));
          """;
      command.Parameters.AddWithValue("$days", JsonSerializer.Serialize(days));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }
    }

    if (evidence is not null)
    {
      ids.UnionWith(evidence.CopyTimedOn(connection, days));
    }

    var daySet = days.ToHashSet(StringComparer.Ordinal);
    return Of(connection, ids, cancellationToken).Where(item => item.Day is not null && daySet.Contains(item.Day)).ToArray();
  }

  /// <summary>The last run of two or more digits in the own name; 0 without one. It orders tray photos only.</summary>
  public static long CounterOf(string ownName) =>
      Counter.Match(ownName) is { Success: true } match && long.TryParse(match.Groups[1].Value.Length > 18 ? match.Groups[1].Value[^18..] : match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
          ? value
          : 0;

  /// <param name="every">Whether the rows are every active item, so the evidence is read for every item at once.</param>
  private IReadOnlyList<TidyItem> Read(SqliteConnection connection, string sql, Action<SqliteCommand>? bind, bool every, CancellationToken cancellationToken)
  {
    var rows = new List<Row>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = sql;
      bind?.Invoke(command);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (rows.Count % 4096 == 0)
        {
          cancellationToken.ThrowIfCancellationRequested();
        }

        rows.Add(new Row(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetDouble(4),
            reader.IsDBNull(5) ? null : reader.GetDouble(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) || reader.IsDBNull(8) ? null : reader.GetInt64(7) * reader.GetInt64(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetDouble(13),
            reader.IsDBNull(14) ? null : reader.GetDouble(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.GetInt64(16) != 0,
            reader.GetInt64(17) != 0,
            reader.GetInt64(18) != 0,
            reader.IsDBNull(19) ? null : reader.GetString(19),
            reader.GetInt32(20),
            reader.GetInt32(21),
            reader.GetInt64(22) != 0,
            reader.GetInt64(23) != 0));
      }
    }

    var ids = every ? null : rows.Select(row => row.Id).ToArray();
    var readings = evidence?.Readings(connection, ids) ?? new Dictionary<string, TidyReading>();
    var places = evidence?.Places(connection, ids) ?? new Dictionary<string, TidyPlace>();
    return rows.Select(row => Build(row, readings.GetValueOrDefault(row.Id), places.GetValueOrDefault(row.Id))).ToArray();
  }

  private static TidyItem Build(Row row, TidyReading? reading, TidyPlace? place)
  {
    // Time: the user's, else the look-alike's camera time, else the merged value.
    string? local = null;
    string? day = null;
    TidyTimeKind kind;
    string timeFrom;
    var keptDateOnly = row.IntentKind == "date_kept";
    var userExact = false;
    if (row.IntentKind == "datetime" && row.IntentLocal is { Length: 19 } userTime)
    {
      local = userTime;
      kind = TidyTimeKind.Real;
      timeFrom = "you";
      userExact = true;
    }
    else if (row.IntentKind == "date" && row.IntentDate is { Length: 10 } userDate)
    {
      day = userDate;
      kind = TidyTimeKind.DateOnly;
      timeFrom = "you";
    }
    else if (row.IntentKind == "rough")
    {
      kind = TidyTimeKind.Rough;
      timeFrom = "you";
    }
    else if (reading?.CopyTime is { Length: >= 19 } copyTime)
    {
      local = copyTime[..19];
      kind = TidyTimeKind.Real;
      timeFrom = "copy";
    }
    else
    {
      (local, day, kind, timeFrom) = Merged(row);
    }

    if (local is not null)
    {
      day = local[..10];
    }

    double? minutes = null;
    if (kind == TidyTimeKind.Real && local is not null && TimeOnly.TryParseExact(local[11..19], "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
    {
      minutes = clock.Hour * 60 + clock.Minute + clock.Second / 60.0;
    }

    // Place: the user's, else the camera's GPS, else an inferred place that is not context only.
    var contentType = reading?.ContentType;
    var contextOnly = place?.ContextOnly == true || (contentType is not null && ContextOnlyContentTypes.Contains(contentType));
    double? latitude, longitude;
    string placeFrom;
    if (row.PlaceLatitude is not null && row.PlaceLongitude is not null)
    {
      (latitude, longitude, placeFrom) = (row.PlaceLatitude, row.PlaceLongitude, "you");
    }
    else if (row.Latitude is not null && row.Longitude is not null)
    {
      (latitude, longitude, placeFrom) = (row.Latitude, row.Longitude, "camera");
    }
    else if (place?.InferredLatitude is not null && place.InferredLongitude is not null && !contextOnly)
    {
      (latitude, longitude, placeFrom) = (place.InferredLatitude, place.InferredLongitude, place.InferredSource ?? "nearby");
    }
    else
    {
      (latitude, longitude) = (null, null);
      placeFrom = place?.PlaceId is not null ? "name_only" : "nowhere";
    }

    var origin = reading?.OriginKind;
    var photoLike = (contentType is null || PhotoContentTypes.Contains(contentType)) && origin is not ("screenshot" or "social");
    return new TidyItem(
        row.Id,
        row.Ordinal,
        kind is TidyTimeKind.Real or TidyTimeKind.DateOnly or TidyTimeKind.FileDate ? day : null,
        minutes,
        local,
        kind,
        timeFrom,
        keptDateOnly,
        userExact,
        placeFrom,
        latitude,
        longitude,
        row.PlacePlaceId ?? place?.PlaceId,
        latitude is null ? null : place?.InferredName,
        latitude is null && place?.PlaceId is not null,
        photoLike,
        contentType,
        origin,
        reading?.Veiled == true,
        row.LeftOut,
        row.DeferredWhere,
        row.DeferredWhen,
        row.CameraModel,
        row.Pixels,
        reading?.SharpnessPercentile,
        FileNameWords.OwnNameOf(row.FileName),
        row.FileCopyCount,
        row.FileFormats,
        row.SetAside,
        row.RoughlyPlaced,
        reading?.OriginApp);
  }

  /// <summary>The merged capture time and its Tidy kind: stand-ins and dates without a time are date-only.</summary>
  private static (string? Local, string? Day, TidyTimeKind Kind, string TimeFrom) Merged(Row row)
  {
    if (row.CapturedAt is not { Length: >= 4 } value)
    {
      return (null, null, TidyTimeKind.None, "none");
    }

    var source = CaptureTimeSource.OfCategory(row.Category);
    var from = source switch
    {
      CaptureTimeSource.FileName or CaptureTimeSource.Folder => "file_name",
      CaptureTimeSource.FileDate => "file_date",
      _ => "recorded",
    };
    switch (row.Precision)
    {
      case CapturePrecision.Datetime when value.Length >= 19:
        return source == CaptureTimeSource.FileDate
            ? (value[..19], null, TidyTimeKind.FileDate, from)
            : (value[..19], null, TidyTimeKind.Real, from);
      case CapturePrecision.Date or CapturePrecision.Datetime when value.Length >= 10:
        return (null, value[..10], TidyTimeKind.DateOnly, "only_date");
      default:
        return (null, null, TidyTimeKind.Rough, from);
    }
  }

  private sealed record Row(
      string Id,
      int Ordinal,
      string? CapturedAt,
      string? Precision,
      double? Latitude,
      double? Longitude,
      string? CameraModel,
      long? Pixels,
      string? Category,
      string? IntentKind,
      string? IntentLocal,
      string? IntentDate,
      double? PlaceLatitude,
      double? PlaceLongitude,
      string? PlacePlaceId,
      bool LeftOut,
      bool DeferredWhere,
      bool DeferredWhen,
      string? FileName,
      int FileCopyCount,
      int FileFormats,
      bool SetAside,
      bool RoughlyPlaced);
}
