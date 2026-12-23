using System.Text.Json;
using Microsoft.Data.Sqlite;
using static Minnex.Photos.Sidecar.SidecarApi;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Forwards the place stages' changes to the library's change sink and tells the map index which
/// minnex items moved.
/// </summary>
internal sealed class PlaceChangeSink : ILibraryChangeSink
{
  private readonly MapPointIndex map;
  private readonly Func<ILibraryChangeSink?> next;

  public PlaceChangeSink(MapPointIndex map, Func<ILibraryChangeSink?> next)
  {
    this.map = map;
    this.next = next;
  }

  public void Publish(LibraryChange change)
  {
    if (change.WholeLibrary)
    {
      map.Reset();
    }
    else if (change.MinnexItemIds.Count > 0)
    {
      map.Changed(change.MinnexItemIds);
    }

    next()?.Publish(change);
  }
}

/// <summary>
/// The map and place queries: <c>map.clusters</c> (the clusters of a view query at one zoom step,
/// with the inferred places as a separate set) and <c>places.photos</c> (the photos of a place and
/// the places under it). Both work over the result of the view query, so veiled items never show.
/// </summary>
internal static class PlaceEndpoints
{
  public const int DefaultPlacePhotos = 400;
  public const int MaxPlacePhotos = 5_000;

  /// <summary>How many days one <c>map.dayPlaces</c> request names.</summary>
  public const int MaxDayPlaces = 120;

  public static WebApplication MapPlaceEndpoints(this WebApplication app, string databasePath, MapPointIndex map)
  {
    app.MapPost("/api/app/map/clusters", async (HttpContext context) =>
    {
      var results = context.RequestServices.GetService<ILibraryResultSource>();
      if (results is null)
      {
        return ErrorResult(context, StatusCodes.Status503ServiceUnavailable, "library_query_unavailable", "The library query is not available, so the map cannot know which photos the view holds.");
      }

      using var body = await ReadBody(context);
      if (body is null)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "The body must be a JSON object.", new { field = "body" });
      }

      if (!TryClusterRequest(body.RootElement, out var request, out var problem))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", problem!.Value.Message, new { field = problem.Value.Field });
      }

      IReadOnlyList<int> ordinals;
      try
      {
        ordinals = await results.ResultOrdinalsAsync(request.Query, context.RequestAborted);
      }
      catch (LibraryQueryValidationException ex)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", ex.Message, new { field = ex.Field });
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return ErrorResult(context, StatusCodes.Status503ServiceUnavailable, ex.Code, ex.Message);
      }

      // A photo a rough sort placed is drawn and counted as its area only, never also as a place found from the photos around it.
      var (rough, others) = RoughAreas(results.Facets, ordinals);
      var clusters = MapClusterer.Cluster(map.Current(), others, request.South, request.West, request.North, request.East, request.Zoom, request.RadiusPx, request.Representatives, context.RequestAborted);
      var ids = MinnexItemIds(databasePath, clusters.Own.Concat(clusters.Inferred).SelectMany(cluster => cluster.Representatives));
      return Results.Json(new
      {
        zoomStep = clusters.ZoomStep2 / 2.0,
        located = clusters.Located,
        inferredLocated = clusters.InferredLocated,
        roughLocated = rough.Sum(area => area.Count),
        clusters = clusters.Own.Select(cluster => ClusterJson(cluster, ids)),
        inferred = clusters.Inferred.Select(cluster => ClusterJson(cluster, ids)),
        rough = rough.Select(area => new
        {
          lat = area.Area.Latitude,
          lon = area.Area.Longitude,
          radiusM = area.Area.RadiusM,
          label = area.Area.Label,
          name = area.Area.Name,
          facetNode = area.Area.FacetNode,
          count = area.Count,
        }),
      });
    });

    app.MapPost("/api/app/places/photos", async (HttpContext context) =>
    {
      var results = context.RequestServices.GetService<ILibraryResultSource>();
      if (results is null)
      {
        return ErrorResult(context, StatusCodes.Status503ServiceUnavailable, "library_query_unavailable", "The library query is not available, so the place cannot know which photos the view holds.");
      }

      using var body = await ReadBody(context);
      if (body is null || body.RootElement.ValueKind != JsonValueKind.Object
          || !body.RootElement.TryGetProperty("placeId", out var placeElement) || placeElement.ValueKind != JsonValueKind.String
          || string.IsNullOrWhiteSpace(placeElement.GetString()))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "placeId must be a place id.", new { field = "placeId" });
      }

      var limit = DefaultPlacePhotos;
      if (body.RootElement.TryGetProperty("limit", out var limitElement))
      {
        if (limitElement.ValueKind != JsonValueKind.Number || !limitElement.TryGetInt32(out limit) || limit < 0 || limit > MaxPlacePhotos)
        {
          return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", $"limit must be 0 to {MaxPlacePhotos}.", new { field = "limit" });
        }
      }

      var query = body.RootElement.TryGetProperty("query", out var queryElement) ? queryElement.Clone() : EmptyQuery();
      IReadOnlyList<int> visible;
      try
      {
        visible = await results.ResultOrdinalsAsync(query, context.RequestAborted);
      }
      catch (LibraryQueryValidationException ex)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", ex.Message, new { field = ex.Field });
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return ErrorResult(context, StatusCodes.Status503ServiceUnavailable, ex.Code, ex.Message);
      }

      return Results.Json(PlacePhotos(databasePath, placeElement.GetString()!, visible, limit));
    });

    // map.dayPlaces: for days of a trip, the name each day's card carries, from the groups of that day's photos.
    app.MapPost("/api/app/map/day-places", async (HttpContext context) =>
    {
      var results = context.RequestServices.GetService<ILibraryResultSource>();
      if (results is null)
      {
        return ErrorResult(context, StatusCodes.Status503ServiceUnavailable, "library_query_unavailable", "The library query is not available, so the map cannot know which photos the trip holds.");
      }

      using var body = await ReadBody(context);
      if (body is null || body.RootElement.ValueKind != JsonValueKind.Object
          || !body.RootElement.TryGetProperty("tripId", out var tripElement) || tripElement.ValueKind != JsonValueKind.String
          || string.IsNullOrWhiteSpace(tripElement.GetString()))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "tripId must be a trip id.", new { field = "tripId" });
      }

      if (!body.RootElement.TryGetProperty("dates", out var datesElement) || datesElement.ValueKind != JsonValueKind.Array
          || datesElement.GetArrayLength() > MaxDayPlaces || datesElement.EnumerateArray().Any(date => date.ValueKind != JsonValueKind.String))
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", $"dates must be at most {MaxDayPlaces} dates (YYYY-MM-DD).", new { field = "dates" });
      }

      var tripId = tripElement.GetString()!;
      IReadOnlyList<int> visible;
      try
      {
        visible = await results.ResultOrdinalsAsync(JsonSerializer.SerializeToElement(new { scope = new { tripId } }), context.RequestAborted);
      }
      catch (LibraryQueryValidationException ex)
      {
        return ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", ex.Message, new { field = ex.Field });
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return ErrorResult(context, StatusCodes.Status503ServiceUnavailable, ex.Code, ex.Message);
      }

      var dates = datesElement.EnumerateArray().Select(date => date.GetString()!).Distinct(StringComparer.Ordinal).ToArray();
      return Results.Json(new { tripId, places = DayPlaces(databasePath, map.Current(), tripId, dates, visible, context.RequestAborted) });
    });

    foreach (var pattern in new[] { "/api/app/map/clusters", "/api/app/places/photos", "/api/app/map/day-places" })
    {
      app.MapMethods(pattern, [HttpMethods.Get, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete], (HttpContext context) =>
      {
        context.Response.Headers.Allow = "POST";
        return ErrorResult(context, StatusCodes.Status405MethodNotAllowed, "method_not_allowed", "Method not allowed.");
      });
    }

    return app;
  }

  internal sealed record ClusterRequest(JsonElement Query, double South, double West, double North, double East, double Zoom, double RadiusPx, int Representatives);

  internal static bool TryClusterRequest(JsonElement body, out ClusterRequest request, out (string Field, string Message)? problem)
  {
    request = null!;
    problem = null;
    if (body.ValueKind != JsonValueKind.Object)
    {
      problem = ("body", "The body must be a JSON object.");
      return false;
    }

    var query = body.TryGetProperty("query", out var queryElement) ? queryElement.Clone() : EmptyQuery();
    if (query.ValueKind != JsonValueKind.Object)
    {
      problem = ("query", "query must be a library query object.");
      return false;
    }

    if (!body.TryGetProperty("bbox", out var bbox) || bbox.ValueKind != JsonValueKind.Object
        || Number(bbox, "south") is not { } south || Number(bbox, "west") is not { } west
        || Number(bbox, "north") is not { } north || Number(bbox, "east") is not { } east
        || south < -90 || north > 90 || south > north || west < -180 || west > 180 || east < -180 || east > 180)
    {
      problem = ("bbox", "bbox must hold south, west, north and east in degrees, with south ≤ north.");
      return false;
    }

    if (Number(body, "zoom") is not { } zoom || zoom < 0 || zoom > 22)
    {
      problem = ("zoom", "zoom must be a web map zoom from 0 to 22.");
      return false;
    }

    double radius = MapClusterer.DefaultRadiusPx;
    if (body.TryGetProperty("radiusPx", out _))
    {
      if (Number(body, "radiusPx") is not { } givenRadius || givenRadius < 1 || givenRadius > 512)
      {
        problem = ("radiusPx", "radiusPx must be 1 to 512.");
        return false;
      }

      radius = givenRadius;
    }

    var representatives = 1;
    if (body.TryGetProperty("representatives", out var picks)
        && (picks.ValueKind != JsonValueKind.Number || !picks.TryGetInt32(out representatives) || representatives < 0 || representatives > MapClusterer.MaxRepresentatives))
    {
      problem = ("representatives", $"representatives must be 0 to {MapClusterer.MaxRepresentatives}.");
      return false;
    }

    request = new ClusterRequest(query, south, west, north, east, zoom, radius, representatives);
    return true;
  }

  /// <summary>
  /// The photos of a place and every place under it that the view holds, with their own positions:
  /// at most <paramref name="limit"/>, spread evenly through capture time, and the total and the
  /// time span of all of them. The capture time is the effective one (the user's time, the wall
  /// clock where the photo was taken); a photo not fused yet has its merged time.
  /// </summary>
  internal static object PlacePhotos(string databasePath, string placeId, IReadOnlyList<int> visible, int limit)
  {
    var visibleSet = new HashSet<int>(visible);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH RECURSIVE under(id) AS (
            SELECT $placeId
            UNION
            SELECT places.id FROM places INNER JOIN under ON places.parent_id = under.id
        )
        SELECT mi.id, mi.ordinal, item.latitude, item.longitude,
               CASE WHEN ev.minnex_item_id IS NULL THEN mi.captured_at ELSE ev.captured_at_local END AS captured
        FROM under
        INNER JOIN item_places AS item ON item.place_id = under.id AND item.own_position = 1
        INNER JOIN minnex_items AS mi ON mi.id = item.minnex_item_id AND mi.state = 'active'
        LEFT JOIN effective_values AS ev ON ev.minnex_item_id = mi.id
        ORDER BY captured IS NULL, captured, mi.id;
        """;
    command.Parameters.AddWithValue("$placeId", placeId);
    var rows = new List<(string Id, double Lat, double Lon, string? CapturedAt)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        if (visibleSet.Contains(reader.GetInt32(1)))
        {
          rows.Add((reader.GetString(0), reader.GetDouble(2), reader.GetDouble(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
      }
    }

    command.CommandText = "SELECT name, country FROM places WHERE id = $placeId;";
    string? name = null;
    string? country = null;
    using (var reader = command.ExecuteReader())
    {
      if (reader.Read())
      {
        name = reader.GetString(0);
        country = reader.GetString(1);
      }
    }

    var picked = rows.Count <= limit
        ? rows
        : Enumerable.Range(0, limit).Select(index => rows[(int)((index + 0.5) * rows.Count / limit)]).ToList();
    var dated = rows.Where(row => row.CapturedAt is not null).Select(row => row.CapturedAt!).ToArray();
    return new
    {
      placeId,
      name,
      country,
      total = rows.Count,
      from = dated.Length == 0 ? null : dated[0],
      to = dated.Length == 0 ? null : dated[^1],
      items = picked.Select(row => new { minnexItemId = row.Id, lat = row.Lat, lon = row.Lon, capturedAt = row.CapturedAt }),
    };
  }

  /// <summary>
  /// The place line of each day of a trip: the photos of the day that <paramref name="visible"/> holds are grouped as
  /// the map groups them over the whole world at zoom 8, and the day is named by the first part of the name of its most
  /// photographed named group, leaving out areas that only have a position. A day without one has an empty line.
  /// </summary>
  internal static Dictionary<string, string> DayPlaces(string databasePath, MapPointIndex.Snapshot index, string tripId, IReadOnlyList<string> dates, IReadOnlyList<int> visible, CancellationToken cancellationToken)
  {
    var shown = new HashSet<int>(visible);
    var byDay = dates.ToDictionary(date => date, _ => new List<int>(), StringComparer.Ordinal);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal, d.date FROM trip_items t
          JOIN item_days d ON d.minnex_item_id = t.minnex_item_id
          JOIN minnex_items m ON m.id = t.minnex_item_id
          WHERE t.trip_id = $tripId AND d.date IN (SELECT value FROM json_each($dates));
          """;
      command.Parameters.AddWithValue("$tripId", tripId);
      command.Parameters.AddWithValue("$dates", JsonSerializer.Serialize(dates));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (shown.Contains(reader.GetInt32(0)) && byDay.TryGetValue(reader.GetString(1), out var list))
        {
          list.Add(reader.GetInt32(0));
        }
      }
    }

    var lines = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var (date, ordinals) in byDay)
    {
      IReadOnlyList<MapCluster> clusters = ordinals.Count == 0 ? [] : MapClusterer.Cluster(index, ordinals, -85, -180, 85, 180, 8, 60, 0, cancellationToken).Own;
      var named = clusters
          .Where(cluster => cluster.Name.Length > 0 && !cluster.Name.StartsWith("Photo area near", StringComparison.OrdinalIgnoreCase))
          .OrderByDescending(cluster => cluster.Count)
          .FirstOrDefault();
      lines[date] = named is null ? string.Empty : named.Name.Split(',')[0].Trim();
    }

    return lines;
  }

  private static object ClusterJson(MapCluster cluster, IReadOnlyDictionary<int, string> ids) => new
  {
    count = cluster.Count,
    lat = Math.Round(cluster.Latitude, 6),
    lon = Math.Round(cluster.Longitude, 6),
    bounds = new { south = Math.Round(cluster.South, 6), west = Math.Round(cluster.West, 6), north = Math.Round(cluster.North, 6), east = Math.Round(cluster.East, 6) },
    name = cluster.Name,
    placeId = cluster.PlaceId,
    country = cluster.Country,
    minnexItemId = cluster.Count == 1 && cluster.Representatives.Count == 1 ? ids.GetValueOrDefault(cluster.Representatives[0]) : null,
    representatives = cluster.Representatives.Select(ordinal => ids.GetValueOrDefault(ordinal)).OfType<string>(),
  };

  private static Dictionary<int, string> MinnexItemIds(string databasePath, IEnumerable<int> ordinals)
  {
    var wanted = ordinals.Distinct().ToArray();
    var result = new Dictionary<int, string>(wanted.Length);
    if (wanted.Length == 0)
    {
      return result;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_items.ordinal, minnex_items.id FROM json_each($ordinals) AS wanted INNER JOIN minnex_items ON minnex_items.ordinal = wanted.value;";
    command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(wanted));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result[reader.GetInt32(0)] = reader.GetString(1);
    }

    return result;
  }

  /// <summary>
  /// The areas rough sorts gave the photos of a view that have no position of their own (<see cref="RoughPlaces"/>), one per
  /// row of the Places filter (centre, size and words) with how many of the view's photos it holds, largest first, and the
  /// other photos of the view in their order. They are drawn as areas, apart from the positions, wherever the map looks. The
  /// rows of the filter hold the photos already: one pass over the view, nothing read from the library.
  /// </summary>
  internal static (IReadOnlyList<(RoughPlaces.Area Area, int Count)> Areas, IReadOnlyList<int> Others) RoughAreas(FacetIndex? facets, IReadOnlyList<int> visible)
  {
    if (facets is null || visible.Count == 0)
    {
      return ([], visible);
    }

    var (rows, others) = facets.SplitBy(PlaceFacetSources.PlaceKey, RoughPlaces.FacetGroup, visible);
    var areas = rows
        .Select(row => (Area: RoughPlaces.FromFacetNode(row.Node.Id), row.Count))
        .Where(entry => entry.Area is not null)
        .Select(entry => (entry.Area!, entry.Count))
        .OrderByDescending(entry => entry.Count).ThenBy(entry => entry.Item1.FacetNode, StringComparer.Ordinal)
        .ToArray();
    return (areas, others);
  }

  private static async Task<JsonDocument?> ReadBody(HttpContext context)
  {
    try
    {
      return await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static JsonElement EmptyQuery()
  {
    using var document = JsonDocument.Parse("{}");
    return document.RootElement.Clone();
  }

  private static double? Number(JsonElement element, string name) =>
      element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
          ? number
          : null;
}
