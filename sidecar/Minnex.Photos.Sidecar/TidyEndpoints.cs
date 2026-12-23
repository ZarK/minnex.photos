namespace Minnex.Photos.Sidecar;

/// <summary>
/// The Tidy routes: <c>GET /api/app/tidy/needs?room=&amp;show=&amp;order=&amp;offset=&amp;limit=</c>
/// (<c>tidy.needs</c>), <c>GET /api/app/tidy/time-hints?day=</c> (<c>tidy.timeHints</c>) and
/// <c>GET /api/app/tidy/place-plan?momentKey=</c> (<c>tidy.placePlan</c>), over the Tidy evidence
/// the application registers; and the Scans room's <c>GET /api/app/tidy/scans?show=&amp;offset=&amp;limit=</c>
/// (<c>tidy.scanSessions</c>) and <c>GET /api/app/tidy/scan-hints?session=</c> (<c>tidy.scanSuggestions</c>);
/// and <c>POST /api/app/tidy/capture-times</c> (<c>tidy.captureTimes</c>), the times many photos show, in one read.
/// </summary>
internal static class TidyEndpoints
{
  public static IEndpointRouteBuilder MapTidyEndpoints(this IEndpointRouteBuilder app, string databasePath)
  {
    var feed = app.ServiceProvider.GetService<LibraryFeed>();
    var tidy = new TidyQueries(databasePath, app.ServiceProvider.GetService<ITidyEvidence>(), feed);
    var readMethods = new[] { HttpMethods.Get, HttpMethods.Head };

    app.MapMethods("/api/app/tidy/needs", readMethods, async (HttpContext context) =>
    {
      var room = context.Request.Query["room"].ToString();
      var show = Choice(context, "show", "open", "open", "later");
      var order = Choice(context, "order", "newest", "newest", "oldest", "easiest");
      if (room is not ("place" or "time" or "out"))
      {
        return Invalid(context, "room", "room must be place, time or out.");
      }

      if (show is null || order is null)
      {
        return Invalid(context, show is null ? "show" : "order", "show must be open or later; order must be newest, oldest or easiest.");
      }

      return Results.Json(await tidy.NeedsAsync(
          room,
          show,
          order,
          SidecarApi.ParseIntQuery(context, "offset", 0),
          SidecarApi.ParseIntQuery(context, "limit", TidyQueries.DefaultPageSize),
          CameraOnly(context),
          fresh: false,
          context.RequestAborted));
    });

    app.MapMethods("/api/app/tidy/time-hints", readMethods, (HttpContext context) =>
    {
      var day = context.Request.Query["day"].ToString();
      return DateOnly.TryParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)
          ? Results.Json(tidy.TimeHints(day, context.RequestAborted, CameraOnly(context)))
          : Invalid(context, "day", "day must be YYYY-MM-DD.");
    });

    var scans = new TidyScans(databasePath, app.ServiceProvider.GetService<ITidyEvidence>(), feed);
    app.MapMethods("/api/app/tidy/scans", readMethods, async (HttpContext context) =>
    {
      var show = Choice(context, "show", "waiting", "waiting", "undated", "dated", "all");
      return show is null
          ? Invalid(context, "show", "show must be waiting, undated, dated or all.")
          : Results.Json(await scans.SessionsAsync(
              show,
              SidecarApi.ParseIntQuery(context, "offset", 0),
              SidecarApi.ParseIntQuery(context, "limit", TidyScans.DefaultPageSize),
              fresh: false,
              context.RequestAborted));
    });

    app.MapMethods("/api/app/tidy/scan-hints", readMethods, (HttpContext context) =>
    {
      var session = context.Request.Query["session"].ToString();
      return scans.Hints(session, context.RequestAborted) is { } hints
          ? Results.Json(hints)
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"No scanning session '{session}' exists.");
    });

    app.MapMethods("/api/app/tidy/place-plan", readMethods, (HttpContext context) =>
    {
      var momentKey = context.Request.Query["momentKey"].ToString();
      try
      {
        return tidy.PlacePlan(momentKey, context.RequestAborted, CameraOnly(context)) is { } plan
            ? Results.Json(plan)
            : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Moment '{momentKey}' has no photos that wait for a place.");
      }
      catch (ArgumentException ex)
      {
        return Invalid(context, "momentKey", ex.Message);
      }
    });
    app.MapPost("/api/app/tidy/place-plan", async (HttpContext context) =>
    {
      using var body = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
      if (body.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
          || !body.RootElement.TryGetProperty("minnexItemIds", out var list)
          || list.ValueKind != System.Text.Json.JsonValueKind.Array
          || list.GetArrayLength() is 0 or > 2_000
          || list.EnumerateArray().Any(id => id.ValueKind != System.Text.Json.JsonValueKind.String))
      {
        return Invalid(context, "minnexItemIds", "minnexItemIds must be 1 to 2,000 minnex item ids.");
      }

      var ids = list.EnumerateArray().Select(id => id.GetString()!).ToArray();
      return tidy.PlacePlanFor(ids, context.RequestAborted) is { } plan
          ? Results.Json(plan)
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", "None of these minnex items exists.");
    });
    app.MapPost("/api/app/tidy/capture-times", async (HttpContext context) =>
    {
      using var body = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
      if (body.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
          || !body.RootElement.TryGetProperty("minnexItemIds", out var list)
          || list.ValueKind != System.Text.Json.JsonValueKind.Array
          || list.GetArrayLength() > 2_000
          || list.EnumerateArray().Any(id => id.ValueKind != System.Text.Json.JsonValueKind.String))
      {
        return Invalid(context, "minnexItemIds", "minnexItemIds must be at most 2,000 minnex item ids.");
      }

      return Results.Json(tidy.CaptureTimes(list.EnumerateArray().Select(id => id.GetString()!).ToArray()));
    });
    return app;
  }

  /// <summary>from=camera keeps only what came straight from a camera; from=all, the default, keeps everything.</summary>
  private static bool CameraOnly(HttpContext context) => context.Request.Query["from"].ToString() == "camera";

  private static string? Choice(HttpContext context, string name, string fallback, params string[] allowed)
  {
    var value = context.Request.Query[name].ToString();
    return value.Length == 0 ? fallback : allowed.Contains(value, StringComparer.Ordinal) ? value : null;
  }

  private static IResult Invalid(HttpContext context, string field, string message) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", message, new { field });
}
