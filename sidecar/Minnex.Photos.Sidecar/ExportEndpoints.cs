using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The routes of exports: start an export of a view, of albums or of a selection to a folder
/// (<c>POST /api/app/exports</c>), see how it stands (<c>GET /api/app/exports/{jobId}</c>) and list the newest
/// (<c>GET /api/app/exports</c>), and preview what it writes
/// before it starts (<c>POST /api/app/exports/preview</c>, and its files, folders, groups, photos left
/// out and the details of one file). Pause, resume, cancel and the rerun of failed
/// files are the job's own routes.
/// </summary>
internal static class ExportEndpoints
{
  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };

  /// <summary>How many of the newest exports the list holds, by default and at most.</summary>
  private const int DefaultListed = 12;
  private const int MostListed = 100;

  /// <summary>The rows of a page of the folder, group and left-out reads of a preview when no limit is given.</summary>
  private const int DefaultPreviewPage = 200;

  public static IEndpointRouteBuilder MapExportEndpoints(this IEndpointRouteBuilder app)
  {
    app.MapPost("/api/app/exports", (HttpContext context, ExportJobs exports) => Answer(context, async (body, token) =>
    {
      var started = await exports.StartAsync(ExportSettings.Parse(body), token).ConfigureAwait(false);
      return Results.Json(
          new { jobId = started.JobId, exportId = started.ExportId, items = started.Items, files = started.Files, bytes = started.Bytes, settings = started.Settings },
          statusCode: StatusCodes.Status201Created);
    }));

    app.MapPost("/api/app/exports/preview", (HttpContext context, ExportJobs exports) => Answer(context, async (body, token) =>
        Results.Json(await exports.PreviewAsync(ExportSettings.Parse(body), token).ConfigureAwait(false))));

    app.MapMethods("/api/app/exports/preview/{previewId}/files", ReadMethods, (HttpContext context, ExportJobs exports, string previewId) =>
        Read(context, exports, previewId, preview =>
        {
          var (offset, limit) = PageOf(context, ExportPreviews.PageLimit);
          var folder = context.Request.Query.ContainsKey("folder") ? FolderOf(context, preview, "folder") : (int?)null;
          var sort = context.Request.Query.ContainsKey("sort") ? SortOf(context) : (ExportPreviewSort?)null;
          var set = SetOf(context, ExportFileFilter.AlreadyThereSet);
          var filter = new ExportFileFilter(folder, sort, FindOf(context), set is not null);
          return exports.Previews.Files(preview, filter, offset, limit, context.RequestAborted);
        }));

    app.MapMethods("/api/app/exports/preview/{previewId}/folder", ReadMethods, (HttpContext context, ExportJobs exports, string previewId) =>
        Read(context, exports, previewId, preview =>
        {
          var (offset, limit) = PageOf(context, DefaultPreviewPage);
          return ExportPreviews.Folder(preview, FolderOf(context, preview, "path"), SortOf(context), offset, limit);
        }));

    app.MapMethods("/api/app/exports/preview/{previewId}/groups", ReadMethods, (HttpContext context, ExportJobs exports, string previewId) =>
        Read(context, exports, previewId, preview =>
        {
          var (offset, limit) = PageOf(context, DefaultPreviewPage);
          var find = FindOf(context);
          var set = SetOf(context, ExportFileFilter.AlreadyThereSet, ExportFileFilter.LeftOutSet);
          if ((find is null) == (set is null))
          {
            throw ExportRefusedException.Invalid(find is null ? "find" : "set", "Give one of find and set.");
          }

          return ExportPreviews.Groups(preview, find, set, SortOf(context), offset, limit);
        }));

    app.MapMethods("/api/app/exports/preview/{previewId}/left-out", ReadMethods, (HttpContext context, ExportJobs exports, string previewId) =>
        Read(context, exports, previewId, preview =>
        {
          var (offset, limit) = PageOf(context, DefaultPreviewPage);
          string? folder = null;
          if (context.Request.Query.ContainsKey("folder"))
          {
            folder = context.Request.Query["folder"].ToString();
            if (!preview.Index.LeftOut.Any(photo => string.Equals(photo.Folder, folder, StringComparison.Ordinal)))
            {
              throw ExportRefusedException.Invalid("folder", "No photo of that folder is left out of this export preview.");
            }
          }

          return ExportPreviews.LeftOut(preview, folder, offset, limit);
        }));

    app.MapMethods("/api/app/exports/preview/{previewId}/file", ReadMethods, (HttpContext context, ExportJobs exports, string previewId) =>
        Read(context, exports, previewId, preview =>
        {
          var minnexItemId = context.Request.Query["minnexItemId"].ToString();
          if (minnexItemId.Length == 0)
          {
            throw ExportRefusedException.Invalid("minnexItemId", "minnexItemId is required.");
          }

          if (!int.TryParse(context.Request.Query["seq"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var seq))
          {
            throw ExportRefusedException.Invalid("seq", "seq is 0 or more.");
          }

          return exports.Previews.File(preview, minnexItemId, seq, context.RequestAborted);
        }));

    app.MapMethods("/api/app/exports", ReadMethods, (HttpContext context, ExportJobs exports) =>
    {
      var limit = DefaultListed;
      var limitText = context.Request.Query["limit"].ToString();
      if (limitText.Length > 0 && (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > MostListed))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", $"limit is 1 to {MostListed}.", new { field = "limit" });
      }

      return Results.Json(new { exports = exports.Reports.Recent(limit) });
    });

    app.MapMethods("/api/app/exports/targets", ReadMethods, () =>
    {
      var targets = new JsonArray();
      foreach (var target in ExportTargets.All)
      {
        var defaults = new JsonObject();
        foreach (var entry in target.Defaults)
        {
          defaults[entry.Key] = entry.Value;
        }

        targets.Add(new JsonObject
        {
          ["id"] = target.Id,
          ["name"] = target.Name,
          ["defaults"] = defaults,
        });
      }

      return Results.Json(new JsonObject { ["targets"] = targets });
    });

    // The id of the export job or of a run of it; the answer tells the latest run.
    app.MapMethods("/api/app/exports/{jobId}", ReadMethods, (HttpContext context, ExportJobs exports, string jobId) =>
        exports.Reports.Read(jobId) is { } export
            ? Results.Json(export)
            : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Export '{jobId}' was not found."));
    return app;
  }

  private static IResult UnknownPreview(HttpContext context) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", "That export preview is not known.");

  /// <summary>Answers a read of a kept preview: 404 for an unknown or forgotten one, 400 with the field for a value out of range.</summary>
  private static IResult Read(HttpContext context, ExportJobs exports, string previewId, Func<ExportPreview, System.Text.Json.Nodes.JsonObject> read)
  {
    if (exports.Previews.Get(previewId) is not { } preview)
    {
      return UnknownPreview(context);
    }

    try
    {
      return Results.Json(read(preview));
    }
    catch (ExportRefusedException ex)
    {
      return SidecarApi.ErrorResult(context, ex.Status, ex.Code, ex.Message, ex.Field is null ? null : new { field = ex.Field });
    }
  }

  /// <summary>The offset and limit of a page of a preview; refused with the field that is out of range.</summary>
  private static (long Offset, int Limit) PageOf(HttpContext context, int defaultLimit)
  {
    long offset = 0;
    var offsetText = context.Request.Query["offset"].ToString();
    if (offsetText.Length > 0 && (!long.TryParse(offsetText, NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset < 0))
    {
      throw ExportRefusedException.Invalid("offset", "offset is 0 or more.");
    }

    var limit = defaultLimit;
    var limitText = context.Request.Query["limit"].ToString();
    if (limitText.Length > 0 && (!int.TryParse(limitText, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > ExportPreviews.PageLimit))
    {
      throw ExportRefusedException.Invalid("limit", $"limit is 1 to {ExportPreviews.PageLimit}.");
    }

    return (offset, limit);
  }

  /// <summary>The order asked for: name (the default) or size.</summary>
  private static ExportPreviewSort SortOf(HttpContext context) => context.Request.Query["sort"].ToString() switch
  {
    "" or "name" => ExportPreviewSort.Name,
    "size" => ExportPreviewSort.Size,
    _ => throw ExportRefusedException.Invalid("sort", "sort is name or size."),
  };

  /// <summary>The number of the folder of the preview a parameter names; a missing value is the export folder.</summary>
  private static int FolderOf(HttpContext context, ExportPreview preview, string field) =>
      preview.Index.FolderOf(context.Request.Query[field].ToString())
          ?? throw ExportRefusedException.Invalid(field, "That folder is not a folder of this export preview.");

  /// <summary>The text of find; null when none is given.</summary>
  private static string? FindOf(HttpContext context) =>
      context.Request.Query["find"].ToString() is { Length: > 0 } find ? find : null;

  /// <summary>The set asked for, one of those allowed; null when none is given.</summary>
  private static string? SetOf(HttpContext context, params string[] allowed)
  {
    var set = context.Request.Query["set"].ToString();
    if (set.Length == 0)
    {
      return null;
    }

    return allowed.Contains(set, StringComparer.Ordinal) ? set : throw ExportRefusedException.Invalid("set", $"set is {string.Join(" or ", allowed)}.");
  }

  /// <summary>Reads the body as JSON and answers the refusals of an export and of the library's queries.</summary>
  private static async Task<IResult> Answer(HttpContext context, Func<JsonElement, CancellationToken, Task<IResult>> work)
  {
    JsonDocument document;
    try
    {
      document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }
    catch (JsonException)
    {
      return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "The body must be JSON.", new { field = "body" });
    }

    using (document)
    {
      try
      {
        return await work(document.RootElement, context.RequestAborted).ConfigureAwait(false);
      }
      catch (ExportRefusedException ex)
      {
        return SidecarApi.ErrorResult(context, ex.Status, ex.Code, ex.Message, ex.Field is null ? null : new { field = ex.Field });
      }
      catch (LibraryQueryValidationException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", ex.Message, new { field = ex.Field });
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return SidecarApi.ErrorResult(context, ex.Code == "library_not_ready" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status409Conflict, ex.Code, ex.Message);
      }
    }
  }
}
