using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// REST routes of the offline geodata and map archives: reverse address lookup, addresses in view,
/// search, naming a position, the time zone of a position, marked routes, the basemap outlines, the list of map archives and
/// byte-range reads of map files. Every answer comes from local files; nothing uses the network.
/// </summary>
public static class GeodataEndpoints
{
  private const int MaxReverseLimit = 100;
  private const double MaxReverseRadiusMetres = 5_000;
  private const int MaxSearchLimit = 50;

  /// <summary>
  /// Registers the routes over a shared geodata service. With <paramref name="databasePath"/>, the
  /// search also lists the user's own places of that library, before the registers' places.
  /// </summary>
  public static WebApplication MapGeodataEndpoints(this WebApplication app, GeodataService geodata, string? databasePath = null)
  {
    string[] readMethods = [HttpMethods.Get, HttpMethods.Head];

    app.MapMethods("/api/app/geodata/reverse", readMethods, async (HttpContext context) =>
    {
      if (!TryPosition(context, out var lat, out var lon))
      {
        return InvalidPosition(context);
      }

      var radius = Math.Clamp(QueryDouble(context, "radius") ?? AddressRegister.DefaultReverseRadiusMetres, 0, MaxReverseRadiusMetres);
      var limit = Math.Clamp(QueryInt(context, "limit") ?? AddressRegister.DefaultReverseLimit, 0, MaxReverseLimit);
      var addresses = await geodata.Addresses.WaitAsync(context.RequestAborted);
      return Results.Json(new
      {
        source = addresses is null ? null : AddressRegister.SourceName,
        results = addresses?.Reverse(lat, lon, radius, limit).Select(AddressJson) ?? [],
      });
    });

    app.MapMethods("/api/app/geodata/addresses", readMethods, async (HttpContext context) =>
    {
      if (QueryDouble(context, "s") is not { } s || QueryDouble(context, "w") is not { } w
              || QueryDouble(context, "n") is not { } n || QueryDouble(context, "e") is not { } e || s > n || w > e)
      {
        return Error(context, StatusCodes.Status400BadRequest, "invalid_bounds", "s, w, n and e must be numbers with s ≤ n and w ≤ e.");
      }

      var limit = Math.Clamp(QueryInt(context, "limit") ?? AddressRegister.DefaultBoxLimit, 0, AddressRegister.DefaultBoxLimit);
      var addresses = await geodata.Addresses.WaitAsync(context.RequestAborted);
      return Results.Json(new
      {
        source = addresses is null ? null : AddressRegister.SourceName,
        addresses = addresses?.InBox(s, w, n, e, limit).Select(label => new object[] { Math.Round(label.Lat, 6), Math.Round(label.Lon, 6), label.HouseNumber, label.Text }) ?? [],
      });
    });

    app.MapMethods("/api/app/geodata/search", readMethods, async (HttpContext context) =>
    {
      var query = context.Request.Query["q"].ToString();
      var limit = Math.Clamp(QueryInt(context, "limit") ?? AddressRegister.DefaultSearchLimit, 0, MaxSearchLimit);
      var names = await geodata.PlaceNames.WaitAsync(context.RequestAborted);
      var addresses = await geodata.Addresses.WaitAsync(context.RequestAborted);
      return Results.Json(new
      {
        sources = new[] { names is null ? null : PlaceNameRegister.SourceName, addresses is null ? null : AddressRegister.SourceName }.OfType<string>(),
        userPlaces = databasePath is null ? [] : UserPlaceSearch.Search(databasePath, query, limit),
        places = names?.Search(query, limit).Select(hit => new
        {
          name = hit.Name,
          kind = PlaceNameRegister.EnglishKind.GetValueOrDefault(hit.Type, hit.Type),
          municipality = names.Municipality(hit.MunicipalityNumber)?.Name,
          county = names.Municipality(hit.MunicipalityNumber)?.CountyName,
          lat = Math.Round(hit.Lat, 6),
          lon = Math.Round(hit.Lon, 6),
          placeNumber = hit.PlaceNumber,
        }).ToList() ?? [],
        results = addresses?.Search(query, limit).Select(AddressJson) ?? [],
      });
    });

    app.MapMethods("/api/app/geodata/name", readMethods, async (HttpContext context) =>
    {
      if (!TryPosition(context, out var lat, out var lon))
      {
        return InvalidPosition(context);
      }

      var namer = await geodata.Namer.WaitAsync(context.RequestAborted);
      return Results.Json(new { place = namer.Name(lat, lon) });
    });

    app.MapMethods("/api/app/geodata/zone", readMethods, async (HttpContext context) =>
    {
      if (!TryPosition(context, out var lat, out var lon))
      {
        return InvalidPosition(context);
      }

      var zones = await geodata.TimeZones.WaitAsync(context.RequestAborted);
      if (zones is null)
      {
        return Error(context, StatusCodes.Status404NotFound, "time_zones_missing", "No time-zone outlines are installed.");
      }

      var land = zones.LandZonesAt(lat, lon);
      return Results.Json(new
      {
        source = TimeZoneAreas.SourceName,
        zone = zones.ZoneAt(lat, lon),
        atSea = land.Count == 0,
        zones = land,
      });
    });

    app.MapMethods("/api/app/geodata/trails", readMethods, async (HttpContext context) =>
    {
      var trails = await geodata.Trails.WaitAsync(context.RequestAborted);
      var view = (QueryDouble(context, "s"), QueryDouble(context, "w"), QueryDouble(context, "n"), QueryDouble(context, "e"));
      var body = trails is not null && view is ({ } s, { } w, { } n, { } e)
              ? trails.InViewGeoJson(s, w, n, e)
              : """{"type":"FeatureCollection","features":[]}"""u8.ToArray();
      context.Response.Headers.CacheControl = "private, max-age=3600";
      return Results.Bytes(body, "application/json");
    });

    app.MapMethods("/api/app/geodata/basemap", readMethods, async (HttpContext context) =>
    {
      var document = await geodata.BasemapDocument.WaitAsync(context.RequestAborted);
      if (document is null)
      {
        return Error(context, StatusCodes.Status404NotFound, "basemap_missing", "No land or country outlines are installed.");
      }

      context.Response.Headers.CacheControl = "private, max-age=86400";
      return Results.Bytes(document, "application/json");
    });

    app.MapMethods("/api/app/geodata/status", readMethods, () => Results.Json(new
    {
      datasets = geodata.Reports(),
    }));

    app.MapMethods("/api/app/maps/archives", readMethods, (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-cache";
      return Results.Json(new { archives = geodata.Archives() });
    });

    app.MapMethods("/api/app/maps/files/{**name}", readMethods, (HttpContext context, string name) =>
    {
      var path = geodata.ResolveMapFile(name);
      if (path is null)
      {
        return Error(context, StatusCodes.Status404NotFound, "map_file_not_found", "No map archive or map asset has that name.");
      }

      context.Response.Headers.CacheControl = "private, max-age=3600";
      return Results.File(path, ContentType(path), enableRangeProcessing: true);
    });

    // Every route here reads: other methods get 405 with the methods allowed, as the other read routes do.
    string[] otherMethods = [HttpMethods.Post, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete];
    foreach (var pattern in RoutePatterns)
    {
      app.MapMethods(pattern, otherMethods, (HttpContext context) =>
      {
        context.Response.Headers.Allow = "GET, HEAD";
        return Error(context, StatusCodes.Status405MethodNotAllowed, "method_not_allowed", "Method not allowed.");
      });
    }

    return app;
  }

  private static readonly string[] RoutePatterns =
  [
    "/api/app/geodata/reverse",
    "/api/app/geodata/addresses",
    "/api/app/geodata/search",
    "/api/app/geodata/name",
    "/api/app/geodata/zone",
    "/api/app/geodata/trails",
    "/api/app/geodata/basemap",
    "/api/app/geodata/status",
    "/api/app/maps/archives",
    "/api/app/maps/files/{**name}",
  ];

  private static object AddressJson(AddressRecord address) => new
  {
    lat = Math.Round(address.Lat, 6),
    lon = Math.Round(address.Lon, 6),
    text = address.Text,
    postcode = address.Postcode,
    postTown = address.PostTown,
    municipality = address.Municipality,
    municipalityNumber = address.MunicipalityNumber,
    builtUpArea = address.BuiltUpArea,
    metres = address.Metres,
  };

  private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
  {
    ".pbf" => "application/x-protobuf",
    ".json" => "application/json",
    ".png" => "image/png",
    ".txt" => "text/plain; charset=utf-8",
    _ => "application/octet-stream",
  };

  private static bool TryPosition(HttpContext context, out double lat, out double lon)
  {
    lat = QueryDouble(context, "lat") ?? double.NaN;
    lon = QueryDouble(context, "lon") ?? double.NaN;
    return GeoMath.IsPosition(lat, lon);
  }

  private static IResult InvalidPosition(HttpContext context) =>
          Error(context, StatusCodes.Status400BadRequest, "invalid_position", "lat must be -90 to 90 and lon -180 to 180, not both 0.");

  private static double? QueryDouble(HttpContext context, string name) =>
          double.TryParse(context.Request.Query[name].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
                  ? value
                  : null;

  private static int? QueryInt(HttpContext context, string name) =>
          int.TryParse(context.Request.Query[name].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

  private static IResult Error(HttpContext context, int statusCode, string code, string message) => Results.Json(new
  {
    error = new
    {
      code,
      message,
      details = (object?)null,
      traceId = context.Items["traceId"] as string,
      spanId = context.Items["spanId"] as string,
    },
  }, statusCode: statusCode);
}
