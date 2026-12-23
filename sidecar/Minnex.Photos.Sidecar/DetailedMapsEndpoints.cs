using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// REST routes of the detailed map of the photos' areas (<see cref="DetailedMaps"/>): GET /api/app/maps/detail says where it
/// stands, POST /api/app/maps/detail/download downloads the areas offered, POST /api/app/maps/detail/decline does not offer
/// them again, and POST /api/app/maps/detail/automatic with <c>{"automatic": true}</c> or <c>false</c> says whether new
/// areas are downloaded without asking. Each answers with the status.
/// </summary>
public static class DetailedMapsEndpoints
{
  internal static WebApplication MapDetailedMapsEndpoints(this WebApplication app, DetailedMaps maps)
  {
    app.MapMethods("/api/app/maps/detail", [HttpMethods.Get, HttpMethods.Head], (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-cache";
      return Results.Json(maps.Status());
    });
    app.MapPost("/api/app/maps/detail/download", () => Results.Json(maps.Download()));
    app.MapPost("/api/app/maps/detail/decline", () => Results.Json(maps.Decline()));
    app.MapPost("/api/app/maps/detail/automatic", async (HttpContext context) =>
    {
      bool automatic;
      try
      {
        using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("automatic", out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || document.RootElement.EnumerateObject().Count() != 1)
        {
          return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "The body must be {\"automatic\": true} or {\"automatic\": false}.", new { field = "automatic" });
        }

        automatic = value.GetBoolean();
      }
      catch (JsonException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "The body must be JSON.", new { field = "body" });
      }

      return Results.Json(maps.SetAutomatic(automatic));
    });
    return app;
  }
}
