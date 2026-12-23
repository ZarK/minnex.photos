using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar.Studio;

/// <summary>
/// The routes of the Studio tools (contracts/studio-photos.md). Studio is an app the user starts; none of these routes
/// starts it.
/// <list type="bullet">
/// <item><c>GET /api/app/studio/status</c>: whether Studio is connected and which tools are ready, with the reason and what to do for each that is not; kept a few seconds, <c>?fresh=1</c> asks Studio again ("Check again").</item>
/// <item><c>POST /api/app/photos/{item}/studio</c> {tool, params, quality, from?}: starts a job in the engine and answers it at once (202); the job goes on when the page closes.</item>
/// <item><c>GET /api/app/photos/{item}/studio/jobs</c>: the jobs of the photo that run, wait for a word, or ended in the last day.</item>
/// <item><c>GET /api/app/studio/jobs/{id}</c>, <c>POST .../cancel</c>, <c>POST .../keep</c> (a preview is made again at full quality; that result, or one that could not be saved, becomes the version), <c>POST .../discard</c>, <c>GET .../result</c> (the picture of a result that waits for a word).</item>
/// </list>
/// A job follows its photo: when the photo is not shown (veiled, hidden through a person or a pet, left out or gone) the
/// routes answer as if there were none. A result is generated and not checked, and says so in every answer.
/// </summary>
internal static class StudioEndpoints
{
  public static IEndpointRouteBuilder MapStudioEndpoints(this IEndpointRouteBuilder app, StudioStatus status, StudioJobs jobs)
  {
    app.MapGet("/api/app/studio/status", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var state = await status.GetAsync(context.Request.Query.ContainsKey("fresh"), context.RequestAborted);
      return Results.Json(Wrap(context, state.ToJson()));
    });

    app.MapPost("/api/app/photos/{minnexItemId}/studio", async (HttpContext context, string minnexItemId) =>
    {
      StudioStart start;
      try
      {
        using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
          throw new JsonException();
        }

        start = new StudioStart(
            minnexItemId,
            Text(root, "tool") ?? throw new IntentValidationException("tool", "tool is required."),
            root.TryGetProperty("params", out var parameters) ? parameters.Clone() : null,
            Text(root, "quality") ?? StudioTools.FinalQuality,
            Text(root, "from"));
      }
      catch (JsonException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "The body must be a JSON object with a tool, its params and a quality.");
      }
      catch (IntentValidationException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", ex.Message, new { field = ex.Field });
      }

      try
      {
        var job = await jobs.StartAsync(start, context.RequestAborted);
        return Results.Json(Wrap(context, new JsonObject { ["job"] = job.ToJson() }), statusCode: StatusCodes.Status202Accepted);
      }
      catch (Exception ex) when (Failure(context, ex) is { } result)
      {
        return result;
      }
    });

    app.MapGet("/api/app/photos/{minnexItemId}/studio/jobs", (HttpContext context, DerivativeStore derivatives, string minnexItemId) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      // The photo's jobs are listed for a photo that is shown, like its versions.
      var list = new JsonArray();
      if (derivatives.IsShown(minnexItemId))
      {
        foreach (var job in jobs.ListOf(minnexItemId))
        {
          list.Add(job.ToJson());
        }
      }

      return Results.Json(Wrap(context, new JsonObject { ["jobs"] = list }));
    });

    app.MapGet("/api/app/studio/jobs/{jobId}", (HttpContext context, DerivativeStore derivatives, string jobId) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      return Visible(jobs, derivatives, jobId) is { } job
          ? Results.Json(Wrap(context, new JsonObject { ["job"] = job.ToJson() }))
          : NotFound(context);
    });

    app.MapPost("/api/app/studio/jobs/{jobId}/cancel", async (HttpContext context, DerivativeStore derivatives, string jobId) =>
    {
      if (Visible(jobs, derivatives, jobId) is null)
      {
        return NotFound(context);
      }

      var job = await jobs.CancelAsync(jobId, context.RequestAborted);
      return Results.Json(Wrap(context, new JsonObject { ["job"] = job?.ToJson() }));
    });

    app.MapPost("/api/app/studio/jobs/{jobId}/keep", async (HttpContext context, DerivativeStore derivatives, string jobId) =>
    {
      if (Visible(jobs, derivatives, jobId) is null)
      {
        return NotFound(context);
      }

      try
      {
        var job = await jobs.KeepAsync(jobId, context.RequestAborted);
        return Results.Json(Wrap(context, new JsonObject { ["job"] = job.ToJson() }), statusCode: StatusCodes.Status202Accepted);
      }
      catch (Exception ex) when (Failure(context, ex) is { } result)
      {
        return result;
      }
    });

    app.MapPost("/api/app/studio/jobs/{jobId}/discard", async (HttpContext context, DerivativeStore derivatives, string jobId) =>
    {
      if (Visible(jobs, derivatives, jobId) is null)
      {
        return NotFound(context);
      }

      var job = await jobs.DiscardAsync(jobId);
      return Results.Json(Wrap(context, new JsonObject { ["job"] = job?.ToJson() }));
    });

    app.MapMethods("/api/app/studio/jobs/{jobId}/result", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, DerivativeStore derivatives, string jobId) =>
    {
      if (Visible(jobs, derivatives, jobId) is not { } job || jobs.HeldResultFile(job) is not { } path)
      {
        return NotFound(context);
      }

      var contentType = job.ResultFormat switch { "png" => "image/png", "mp4" => "video/mp4", "webm" => "video/webm", _ => "image/jpeg" };
      context.Response.Headers.CacheControl = "no-store";
      context.Response.Headers.XContentTypeOptions = "nosniff";
      return SidecarApi.CacheFile(context, derivatives.Folder, path, contentType, job.ResultSha256) ?? NotFound(context);
    });

    return app;
  }

  private static string? Text(JsonElement root, string name) =>
      root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

  /// <summary>The job, when its photo is shown; otherwise it is not there.</summary>
  private static StudioJobRow? Visible(StudioJobs jobs, DerivativeStore derivatives, string jobId) =>
      jobs.Get(jobId) is { } job && derivatives.IsShown(job.MinnexItemId) ? job : null;

  private static JsonObject Wrap(HttpContext context, JsonObject body)
  {
    body["traceId"] = SidecarApi.ReadTraceId(context);
    body["spanId"] = SidecarApi.ReadSpanId(context);
    return body;
  }

  private static IResult NotFound(HttpContext context) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "studio_job_not_found", "There is no such job for a photo you can see.");

  /// <summary>The answer for a request that could not start a job; null for an exception that is no refusal (the caller lets it go).</summary>
  private static IResult? Failure(HttpContext context, Exception ex) => ex switch
  {
    IntentValidationException invalid => SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", invalid.Message, new { field = invalid.Field }),
    DerivativeException { Code: "minnex_item_not_found" or DerivativeStore.VersionNotFound } missing => SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, missing.Code, missing.Message),
    DerivativeException derivative => SidecarApi.ErrorResult(context, StatusCodes.Status422UnprocessableEntity, derivative.Code, derivative.Message),
    StudioUnavailableException unavailable => SidecarApi.ErrorResult(context, unavailable.Status, "studio_unavailable", unavailable.Message, new { state = unavailable.Code, unavailable.Hint }),
    _ => null,
  };
}
