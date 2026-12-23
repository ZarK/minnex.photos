using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The routes of the edited versions of a photo: <c>GET /api/app/photos/{item}/derivatives</c>, with whether the photo can
/// be edited at all, their picture and preview (<c>GET /api/app/derivatives/{id}/file</c> and <c>/thumb</c>), and
/// <c>POST /api/app/photos/{item}/edit-preview</c>, a recipe applied to the original as a JPEG for the editor. A version
/// follows its photo: when the photo is not shown (veiled, hidden through a person or a pet, left out or gone) the routes
/// answer as if there were none. Saving and removing a version are the intent commands <c>derivatives.create</c> and
/// <c>derivatives.delete</c>.
/// </summary>
internal static class DerivativeEndpoints
{
  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };

  public static IEndpointRouteBuilder MapDerivativeEndpoints(this IEndpointRouteBuilder app)
  {
    app.MapMethods("/api/app/photos/{minnexItemId}/derivatives", ReadMethods, (HttpContext context, DerivativeStore store, string minnexItemId) =>
    {
      var list = new JsonArray();
      foreach (var row in store.ListOf(minnexItemId))
      {
        var json = row.ToJson();
        json["fileUrl"] = Url(context, row, "file");
        json["thumbnailUrl"] = Url(context, row, "thumb");
        list.Add(json);
      }

      // Whether the photo can be edited is said only of a photo that is shown, like its versions.
      var notEditable = store.IsShown(minnexItemId) ? store.NotEditableReason(minnexItemId) : null;
      return Results.Json(new { derivatives = list, editable = notEditable is null, notEditable, traceId = SidecarApi.ReadTraceId(context), spanId = SidecarApi.ReadSpanId(context) });
    });

    app.MapMethods("/api/app/derivatives/{derivativeId}/file", ReadMethods, (HttpContext context, DerivativeStore store, string derivativeId) =>
        PictureAsync(context, store, derivativeId, thumbnail: false));
    app.MapMethods("/api/app/derivatives/{derivativeId}/thumb", ReadMethods, (HttpContext context, DerivativeStore store, string derivativeId) =>
        PictureAsync(context, store, derivativeId, thumbnail: true));

    app.MapPost("/api/app/photos/{minnexItemId}/edit-preview", async (HttpContext context, DerivativeStore store, string minnexItemId) =>
    {
      EditRecipe recipe;
      string? from = null;
      try
      {
        using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        var root = document.RootElement;
        recipe = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("recipe", out var element)
            ? EditRecipe.Parse(element, "recipe", allowEmpty: true)
            : throw new IntentValidationException("recipe", "recipe is required.");
        if (root.TryGetProperty("from", out var version))
        {
          from = version.ValueKind == JsonValueKind.String ? version.GetString() : throw new IntentValidationException("from", "from is the id of an edited version.");
        }
      }
      catch (JsonException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "The body must be a JSON object with a recipe.");
      }
      catch (IntentValidationException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", ex.Message, new { field = ex.Field });
      }

      try
      {
        var picture = await store.PreviewAsync(minnexItemId, recipe, from, context.RequestAborted);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(picture.Bytes, picture.ContentType);
      }
      catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
      {
        // The editor moved on; nobody reads this response.
        return Results.Empty;
      }
      catch (DerivativeException ex)
      {
        return SidecarApi.ErrorResult(context, ex.Code is "decode_failure" or DerivativeEditor.NotEditable ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status404NotFound, ex.Code, ex.Message);
      }
    });

    return app;
  }

  /// <summary>The address of a version's picture; the version in it names the bytes, so the browser keeps the picture.</summary>
  private static string Url(HttpContext context, DerivativeRow row, string part) => $"{context.Request.PathBase}/api/app/derivatives/{Uri.EscapeDataString(row.Id)}/{part}?v={row.Sha256[..16]}";

  /// <summary>
  /// A version's picture or preview. A GET makes a file that is gone again; a HEAD only says what a GET would answer, and
  /// makes nothing.
  /// </summary>
  private static async Task<IResult> PictureAsync(HttpContext context, DerivativeStore store, string derivativeId, bool thumbnail)
  {
    if (store.Find(derivativeId) is not { } row)
    {
      return NotFound(context, "derivative_not_found", $"No edited version '{derivativeId}' exists.");
    }

    var contentType = thumbnail ? "image/jpeg" : row.Format switch { "png" => "image/png", "mp4" => "video/mp4", "webm" => "video/webm", _ => "image/jpeg" };
    var tag = thumbnail ? $"{row.Sha256}.thumb" : row.Sha256;
    if (HttpMethods.IsHead(context.Request.Method) && store.ExistingFile(row, thumbnail) is null)
    {
      context.Response.Headers.CacheControl = "private, no-cache";
      context.Response.Headers.XContentTypeOptions = "nosniff";
      context.Response.Headers.ETag = $"\"{tag}\"";
      context.Response.ContentType = contentType;
      return Results.Empty;
    }

    try
    {
      var path = thumbnail ? await store.ThumbnailFileAsync(row, context.RequestAborted) : await store.PictureFileAsync(row, context.RequestAborted);
      return (path is null ? null : SidecarApi.CacheFile(context, store.Folder, path, contentType, tag))
          ?? NotFound(context, "derivative_file_missing", "The picture of this edited version cannot be made now.");
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
      return Results.Empty;
    }
    catch (DerivativeException ex)
    {
      return SidecarApi.ErrorResult(context, StatusCodes.Status422UnprocessableEntity, ex.Code, ex.Message);
    }
  }

  private static IResult NotFound(HttpContext context, string code, string message) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, code, message);
}
