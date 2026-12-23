using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;
using StoryPrecision = Minnex.Photos.Sidecar.Stories.CapturePrecision;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What the place stages read from features that other stages derive: look-alikes from the
/// similar-items table, workout links and route positions the user set, the location history (its
/// merged timeline and stays), and content types. A library without one of those features returns
/// nothing for it; place inference then uses the sources that exist.
/// </summary>
internal interface IPlaceInferenceSources
{
  /// <summary>Each minnex item's look-alikes at <paramref name="minimumCosine"/> or more, most similar first.</summary>
  IReadOnlyDictionary<string, IReadOnlyList<(string MinnexItemId, float Cosine)>> LookAlikes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, float minimumCosine);

  /// <summary>The workout links that place their item: a route position inside the recording, from a workout the item was not left out of.</summary>
  IReadOnlyDictionary<string, (string ActivityId, GeoPoint Position)> RouteLinks(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds);

  /// <summary>Route positions the user set by dragging a photo onto a workout route; they count as the item's own position.</summary>
  IReadOnlyDictionary<string, GeoPoint> RoutePositionsSetByTheUser(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds);

  /// <summary>The stays of the location history that overlap the UTC span, with the visits no stay has been made of yet.</summary>
  IReadOnlyList<Stay> Stays(SqliteConnection connection, DateTime fromUtc, DateTime toUtc);

  /// <summary>The merged location history of the UTC days.</summary>
  TimelineWindow Timeline(SqliteConnection connection, IReadOnlyCollection<DateOnly> utcDays);

  /// <summary>The content type of each minnex item that has one (screenshot, document, photo and the others).</summary>
  IReadOnlyDictionary<string, string> ContentTypes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds);
}

/// <summary>A place the user gave a minnex item.</summary>
internal sealed record UserGivenPlace(double Latitude, double Longitude, string? PlaceId, string? UserPlaceId, string? Address);

/// <summary>The inferred place stored for a minnex item.</summary>
internal sealed record StoredInferredPlace(
    GeoPoint Position,
    string How,
    string? FromMinnexItemId,
    string? ActivityId,
    string? VisitId,
    string? VisitName,
    int? MinutesApart,
    string? PlaceId,
    bool ContextOnly,
    string? StayId = null,
    int? ErrorMetres = null,
    int? OffsetMinutes = null);

/// <summary>The location the library uses for a minnex item, with where it came from.</summary>
/// <param name="Source"><c>user</c>, <c>route</c> or <c>gps</c> for its own position; <c>route</c>, <c>copy</c>, <c>timeline</c>, <c>visit</c>, <c>nearby</c> or <c>coarse_timeline</c> for an inferred one.</param>
/// <param name="ContextOnly">An inferred place of a saved image: shown, but not drawn on maps or used for whose place.</param>
internal sealed record EffectiveLocation(GeoPoint Position, string Source, bool OwnPosition, bool ContextOnly);

/// <summary>A minnex item as the place stages read it.</summary>
internal sealed record PlaceItemInputs(
    string MinnexItemId,
    long Ordinal,
    StoryCaptureTime Time,
    GeoPoint? Gps,
    UserGivenPlace? UserPlace,
    GeoPoint? RoutePosition,
    bool NotHere,
    StoredInferredPlace? Inferred,
    string? StoredInputs,
    string? StoredDataVersion,
    string? StoredPlaceId,
    string? StoredSource,
    ApplePlaceNames? Apple = null,
    string? NamesOrder = null)
{
  /// <summary>A place the user gave, a route position the user set, or GPS of its own (never exactly 0, 0).</summary>
  public bool HasPositionOfItsOwn => UserPlace is not null || RoutePosition is not null || Gps is { IsNullIsland: false };

  /// <summary>The user's place, else the route position the user set, else its GPS, else its inferred place.</summary>
  public EffectiveLocation? Location
  {
    get
    {
      if (UserPlace is { } user)
      {
        return new EffectiveLocation(new GeoPoint(user.Latitude, user.Longitude), PlaceSources.User, true, false);
      }

      if (RoutePosition is { } route)
      {
        return new EffectiveLocation(route, PlaceSources.Route, true, false);
      }

      if (Gps is { IsNullIsland: false } gps)
      {
        return new EffectiveLocation(gps, PlaceSources.Gps, true, false);
      }

      return Inferred is { } inferred ? new EffectiveLocation(inferred.Position, inferred.How, false, inferred.ContextOnly) : null;
    }
  }

  /// <summary>The month of the effective capture time on the local clock, for whose place; a rough date gives the month of its representative moment.</summary>
  public int? Month => Time.Local is { } local && (Time.HasDay || Time.IsRough) ? People.MonthNumber.Of(local) : null;
}

/// <summary>Where the location of a minnex item came from (<c>item_places.place_source</c>).</summary>
internal static class PlaceSources
{
  public const string User = "user";
  public const string Gps = "gps";
  public const string Route = "route";
  public const string Copy = "copy";
  public const string Timeline = "timeline";
  public const string Visit = "visit";
  public const string Nearby = "nearby";
  public const string CoarseTimeline = "coarse_timeline";

  public static string Of(InferredPlaceSource source) => source switch
  {
    InferredPlaceSource.Route => Route,
    InferredPlaceSource.Copy => Copy,
    InferredPlaceSource.Timeline => Timeline,
    InferredPlaceSource.Visit => Visit,
    InferredPlaceSource.CoarseTimeline => CoarseTimeline,
    _ => Nearby,
  };
}

/// <summary>
/// Reads the place inputs of minnex items: the effective capture time (the user's time, else the
/// merged time with its source), the merged GPS, the place the user gave, "Not here", the stored
/// inferred place, and what the item's place was last derived from.
/// </summary>
internal static class PlaceInputReader
{
  private const int ChunkSize = 2_000;

  // A date a rough sort gave yields to a time of the photo's own, and an area is no position (OwnEvidence).
  private static readonly string Sql = $"""
      SELECT mi.id, mi.ordinal, mi.captured_at, mi.captured_at_precision, mi.latitude, mi.longitude,
             json_extract(provenance.doc, '$.fields.captured_at.category'),
             time.kind, time.local_datetime, time.date, time.precision, time.year, time.month, time.season, time.year_from, time.year_to,
             place.latitude, place.longitude, place.place_id, place.user_place_id, place.address,
             rejection.minnex_item_id IS NOT NULL,
             inferred.latitude, inferred.longitude, inferred.how, inferred.from_minnex_item_id, inferred.activity_id, inferred.visit_id,
             inferred.visit_name, inferred.minutes_apart, inferred.place_id, inferred.context_only,
             stored.inputs, stored.data_version, stored.place_id, stored.place_source,
             inferred.stay_id, inferred.error_m, inferred.utc_offset_minutes, zone.zone
      FROM json_each($ids) AS wanted
      INNER JOIN minnex_items AS mi ON mi.id = wanted.value AND mi.state = 'active'
      LEFT JOIN file_copy_provenance AS provenance ON provenance.revision_id = mi.shown_revision_id
      LEFT JOIN item_capture_time_intent AS time ON time.minnex_item_id = mi.id AND {OwnEvidence.TimeApplies("time", "mi.id")}
      LEFT JOIN item_place_intent AS place ON place.minnex_item_id = mi.id AND {OwnEvidence.Spot("place")}
      LEFT JOIN item_place_rejections AS rejection ON rejection.minnex_item_id = mi.id
      LEFT JOIN item_inferred_places AS inferred ON inferred.minnex_item_id = mi.id
      LEFT JOIN item_places AS stored ON stored.minnex_item_id = mi.id
      LEFT JOIN item_time_zones AS zone ON zone.minnex_item_id = mi.id;
      """;

  /// <summary>The inputs of the active minnex items among <paramref name="minnexItemIds"/>, by id.</summary>
  public static Dictionary<string, PlaceItemInputs> Read(
      SqliteConnection connection,
      IReadOnlyCollection<string> minnexItemIds,
      IPlaceInferenceSources? sources,
      SqliteTransaction? transaction = null)
  {
    var result = new Dictionary<string, PlaceItemInputs>(minnexItemIds.Count, StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return result;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = Sql;
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in minnexItemIds.Distinct(StringComparer.Ordinal).Chunk(ChunkSize))
    {
      ids.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var item = ReadRow(reader);
        result[item.MinnexItemId] = item;
      }
    }

    if (sources is not null && result.Count > 0)
    {
      foreach (var (id, position) in sources.RoutePositionsSetByTheUser(connection, result.Keys.ToArray()))
      {
        if (result.TryGetValue(id, out var item) && !position.IsNullIsland)
        {
          result[id] = item with { RoutePosition = position };
        }
      }
    }

    AddAppleNames(connection, result, transaction);
    return result;
  }

  // The place names Apple Photos gave each photo (one copy's record that has names), and which names come first: read for
  // the batch at hand, never for the library.
  private static void AddAppleNames(SqliteConnection connection, Dictionary<string, PlaceItemInputs> result, SqliteTransaction? transaction)
  {
    if (result.Count == 0)
    {
      return;
    }

    string? order = null;
    using (var setting = connection.CreateCommand())
    {
      setting.Transaction = transaction;
      setting.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
      setting.Parameters.AddWithValue("$key", IntentSettings.PlaceNames);
      order = setting.ExecuteScalar() is string json ? JsonSerializer.Deserialize<string?>(json) : null;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT record.minnex_item_id, json_extract(record.record, '$.place'), json_extract(record.record, '$.search_info')
        FROM json_each($ids) AS wanted
        INNER JOIN item_apple_records AS record ON record.minnex_item_id = wanted.value
        ORDER BY record.minnex_item_id, record.file_copy_id;
        """;
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in result.Keys.ToArray().Chunk(ChunkSize))
    {
      ids.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        if (result[id].Apple is not null)
        {
          continue;
        }

        var names = ApplePlaceNames.Read(reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        if (names is not null)
        {
          result[id] = result[id] with { Apple = names, NamesOrder = order };
        }
      }
    }

    var withoutApple = result.Values.Where(item => item.Apple is null).Select(item => item.MinnexItemId).ToArray();
    if (withoutApple.Length == 0)
    {
      return;
    }

    using var fileCommand = connection.CreateCommand();
    fileCommand.Transaction = transaction;
    fileCommand.CommandText = """
        SELECT c.minnex_item_id, n.country, n.country_code, n.county, n.town, n.local, n.feature
        FROM json_each($ids) AS wanted
        INNER JOIN minnex_items AS m ON m.id = wanted.value
        INNER JOIN file_copies AS c ON c.minnex_item_id = m.id AND c.state = 'present'
        INNER JOIN file_place_names AS n ON n.revision_id = c.active_revision_id
        ORDER BY c.minnex_item_id, c.id = m.canonical_file_copy_id DESC, c.id;
        """;
    var fileIds = fileCommand.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in withoutApple.Chunk(ChunkSize))
    {
      fileIds.Value = JsonSerializer.Serialize(chunk);
      using var reader = fileCommand.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        if (result[id].Apple is not null)
        {
          continue;
        }

        var names = new FilePlaceNames(
            reader.GetString(1),
            Text(reader, 2),
            Text(reader, 3),
            Text(reader, 4),
            Text(reader, 5),
            Text(reader, 6));
        result[id] = result[id] with { Apple = ApplePlaceNames.From(names), NamesOrder = order };
      }
    }
  }

  private static PlaceItemInputs ReadRow(SqliteDataReader reader)
  {
    var id = reader.GetString(0);
    // Read in the time zone of the item's place, as fusion and the stories read it.
    var zone = Text(reader, 39);
    var merged = MergedMoment(Text(reader, 2), Text(reader, 3), Text(reader, 6)).WithZone(zone);
    var time = reader.IsDBNull(7)
        ? merged
        : UserMoment(reader.GetString(7), Text(reader, 8), Text(reader, 9), Text(reader, 10), Int(reader, 11), Int(reader, 12), Text(reader, 13), Int(reader, 14), Int(reader, 15), merged).WithZone(zone);
    GeoPoint? gps = reader.IsDBNull(4) || reader.IsDBNull(5) ? null : new GeoPoint(reader.GetDouble(4), reader.GetDouble(5));
    var user = reader.IsDBNull(16)
        ? null
        : new UserGivenPlace(reader.GetDouble(16), reader.GetDouble(17), Text(reader, 18), Text(reader, 19), Text(reader, 20));
    var inferred = reader.IsDBNull(22)
        ? null
        : new StoredInferredPlace(
            new GeoPoint(reader.GetDouble(22), reader.GetDouble(23)),
            reader.GetString(24),
            Text(reader, 25),
            Text(reader, 26),
            Text(reader, 27),
            Text(reader, 28),
            Int(reader, 29),
            Text(reader, 30),
            reader.GetInt64(31) == 1,
            Text(reader, 36),
            Int(reader, 37),
            Int(reader, 38));
    return new PlaceItemInputs(
        id,
        reader.GetInt64(1),
        time,
        gps,
        user,
        null,
        reader.GetInt64(21) == 1,
        inferred,
        Text(reader, 32),
        Text(reader, 33),
        Text(reader, 34),
        Text(reader, 35));
  }

  /// <summary>
  /// The merged capture time: the local wall-clock time of the stored value (an offset written in
  /// it is kept as minutes from UTC), its precision, and where it came from: file-system times are
  /// file dates, file names and folders are their own sources, any other source is the camera's.
  /// </summary>
  internal static StoryCaptureTime MergedMoment(string? value, string? precision, string? category)
  {
    if (string.IsNullOrWhiteSpace(value) || ParseLocal(value, out var offset) is not { } local)
    {
      return StoryCaptureTime.None;
    }

    var parsedPrecision = precision switch
    {
      "datetime" => StoryPrecision.Datetime,
      "date" => StoryPrecision.Date,
      "month" => StoryPrecision.Month,
      "year" => StoryPrecision.Year,
      _ => value.Length >= 19 ? StoryPrecision.Datetime : StoryPrecision.Date,
    };
    var source = category switch
    {
      "filesystem" => CaptureSource.FileDate,
      "filename" => CaptureSource.FileName,
      "folder" => CaptureSource.Folder,
      _ => CaptureSource.Camera,
    };
    if (parsedPrecision is StoryPrecision.Month)
    {
      local = new DateTime(local.Year, local.Month, 15, 12, 0, 0);
    }
    else if (parsedPrecision is StoryPrecision.Year)
    {
      local = new DateTime(local.Year, 7, 1, 12, 0, 0);
    }

    // A moment written in UTC (a trailing Z) is on the UTC clock until the zone of its place reads it (WithZone).
    var utcClock = parsedPrecision == StoryPrecision.Datetime && (value.TrimEnd().EndsWith('Z') || value.TrimEnd().EndsWith('z')) && !StoryCaptureTime.IsStandIn(local);
    return new StoryCaptureTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), parsedPrecision, source, offset, utcClock);
  }

  /// <summary>The time the user gave: an exact time, a date, a rough date at its representative moment, or the merged date kept without its time.</summary>
  internal static StoryCaptureTime UserMoment(
      string kind,
      string? localDateTime,
      string? date,
      string? precision,
      int? year,
      int? month,
      string? season,
      int? yearFrom,
      int? yearTo,
      StoryCaptureTime merged)
  {
    switch (kind)
    {
      case "datetime" when ParseLocal(localDateTime, out _) is { } local:
        return StoryCaptureTime.At(local, CaptureSource.User);
      case "date" when ParseLocal(date, out _) is { } day:
        return StoryCaptureTime.OnDate(DateOnly.FromDateTime(day));
      case "rough" when precision is not null:
        try
        {
          var rough = new RoughDate(precision, year, month, season, yearFrom, yearTo);
          var roughPrecision = precision switch
          {
            "month" => StoryPrecision.Month,
            "season" => StoryPrecision.Season,
            "year" => StoryPrecision.Year,
            "range" => StoryPrecision.Range,
            _ => StoryPrecision.About,
          };
          return new StoryCaptureTime(rough.RepresentativeMoment, roughPrecision, CaptureSource.User);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or KeyNotFoundException)
        {
          return merged;
        }

      case "date_kept" when merged.Local is { } kept:
        return new StoryCaptureTime(kept.Date, StoryPrecision.Date, merged.Source, merged.OffsetMinutes);
      default:
        return merged;
    }
  }

  /// <summary>Reads <c>yyyy</c>, <c>yyyy-MM</c>, <c>yyyy-MM-dd</c> or <c>yyyy-MM-ddTHH:mm:ss[.fff][Z|±HH:mm]</c> as a local wall-clock time.</summary>
  internal static DateTime? ParseLocal(string? value, out int? offsetMinutes)
  {
    offsetMinutes = null;
    if (string.IsNullOrWhiteSpace(value))
    {
      return null;
    }

    var text = value.Trim();
    if (text.Length > 19 && (text.EndsWith('Z') || text.EndsWith('z')))
    {
      offsetMinutes = 0;
      text = text[..^1];
    }
    else if (text.Length >= 25 && text[^6] is '+' or '-' && text[^3] == ':'
        && int.TryParse(text.AsSpan(text.Length - 5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
        && int.TryParse(text.AsSpan(text.Length - 2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
    {
      offsetMinutes = (text[^6] == '-' ? -1 : 1) * ((hours * 60) + minutes);
      text = text[..^6];
    }

    string[] formats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd' 'HH:mm:ss", "yyyy-MM-dd", "yyyy-MM", "yyyy"];
    return DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
        ? DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified)
        : null;
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  private static int? Int(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}
