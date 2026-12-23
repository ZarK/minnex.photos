using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>The routes of the meals: the engine's own, which the capabilities read, and the file route of their thumbnails.</summary>
internal static class MealEndpoints
{
  public static IEndpointRouteBuilder MapMeals(this IEndpointRouteBuilder app, string databasePath, HttpClient ownRoutes, EngineLaunch? launch = null)
  {
    app.MapMethods("/api/app/meals", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      var query = context.Request.Query;
      var since = Position(query["cursor"]) ?? Position(query["since"]) ?? 0;
      var limit = int.TryParse(query["limit"], NumberStyles.None, CultureInfo.InvariantCulture, out var asked) ? Math.Clamp(asked, 1, MealQueries.MostLimit) : MealQueries.DefaultLimit;
      using var connection = PipelineSqlite.OpenRead(databasePath);
      return Results.Text(MealQueries.List(connection, since, Text(query["from"]), Text(query["to"]), limit).ToJsonString(), "application/json");
    });

    app.MapMethods("/api/app/meals/{id}", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string id) =>
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      return MealQueries.Get(connection, id) is { } meal
          ? Results.Text(meal.ToJsonString(), "application/json")
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "not_found", "The library has no such meal.");
    });

    // Bytes for a program that holds the token, as the app's own preview route has them, with the same rules for what
    // may be seen. The address stays the same as long as the photo is in a meal and in sight.
    app.MapMethods("/api/v1/files/{id}", new[] { HttpMethods.Get, HttpMethods.Head }, async (HttpContext context, string id) =>
    {
      if (launch is not null && !EngineSurfaces.IsAllowedOnApi(context, launch, databasePath, PhotoPermissionGroup.Read))
      {
        var surface = new CapabilityProblem(
            "Reading meal files requires the 'read' permission group.",
            "forbidden",
            field: "permission",
            hint: "Enable the 'read' permission group in Settings.").Surface();
        return Results.Text(surface.Body().ToJsonString(), "application/json", statusCode: surface.Status);
      }

      string? minnexItemId = null;
      if (id.StartsWith(MealThumbnails.FilePrefix, StringComparison.Ordinal))
      {
        using var connection = PipelineSqlite.OpenRead(databasePath);
        minnexItemId = MealQueries.PhotoOfFile(connection, id[MealThumbnails.FilePrefix.Length..]);
      }

      if (minnexItemId is null)
      {
        return Results.Json(new { error = new { code = "not_found", message = "There is no such file." } }, statusCode: StatusCodes.Status404NotFound);
      }

      using var answer = await ownRoutes.GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}/thumbnail?size=medium", context.RequestAborted);
      if (!answer.IsSuccessStatusCode)
      {
        return Results.Json(new { error = new { code = "not_found", message = "This photo has no preview yet." } }, statusCode: StatusCodes.Status404NotFound);
      }

      var bytes = await answer.Content.ReadAsByteArrayAsync(context.RequestAborted);
      return Results.File(bytes, answer.Content.Headers.ContentType?.ToString() ?? "application/octet-stream");
    });
    return app;
  }

  private static long? Position(string? text) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var position) ? position : null;

  private static string? Text(string? text) => string.IsNullOrEmpty(text) ? null : text;
}
