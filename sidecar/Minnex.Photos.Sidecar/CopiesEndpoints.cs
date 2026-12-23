namespace Minnex.Photos.Sidecar;

/// <summary>
/// The routes of one photo, one tile: the compare view of a minnex item's file copies, its
/// look-alikes, its stack at a level of the stack slider, and the thumbnail of one file copy for a compare column.
/// </summary>
public static class CopiesEndpoints
{
  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };

  private static readonly string[] TierOrder = CopiesQueries.TierOrder;

  public static IEndpointRouteBuilder MapCopiesEndpoints(this IEndpointRouteBuilder app, string cacheRoot)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
    return MapCopiesEndpoints(app, () => cacheRoot);
  }

  public static IEndpointRouteBuilder MapCopiesEndpoints(this IEndpointRouteBuilder app, Func<string> resolveCacheRoot)
  {
    ArgumentNullException.ThrowIfNull(resolveCacheRoot);

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/file-copies", ReadMethods, (HttpContext context, CopiesQueries queries, string minnexItemId) =>
    {
      var view = queries.FileCopies(minnexItemId);
      if (view is null)
      {
        return MinnexItemNotFound(context, minnexItemId);
      }

      view["traceId"] = SidecarApi.ReadTraceId(context);
      view["spanId"] = SidecarApi.ReadSpanId(context);
      return Results.Json(view);
    });

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/similar", ReadMethods, (HttpContext context, CopiesQueries queries, string minnexItemId) =>
    {
      var view = queries.Similar(minnexItemId);
      if (view is null)
      {
        return MinnexItemNotFound(context, minnexItemId);
      }

      view["traceId"] = SidecarApi.ReadTraceId(context);
      view["spanId"] = SidecarApi.ReadSpanId(context);
      return Results.Json(view);
    });

    // The stack a minnex item is in at a level of the stack slider: ?level=photos|bursts|moments|lookAlikes|scenes, bursts by default.
    app.MapMethods("/api/app/minnex-items/{minnexItemId}/stack", ReadMethods, (HttpContext context, CopiesQueries queries, string minnexItemId) =>
    {
      var name = context.Request.Query["level"].ToString();
      if (StackLevels.Parse(string.IsNullOrEmpty(name) ? StackLevels.Name(StackLevel.Bursts) : name) is not { } level)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_stack_level", $"The stack level must be one of {string.Join(", ", StackLevels.Names)}.");
      }

      var view = queries.StackAt(minnexItemId, level);
      if (view is null)
      {
        return MinnexItemNotFound(context, minnexItemId);
      }

      view["traceId"] = SidecarApi.ReadTraceId(context);
      view["spanId"] = SidecarApi.ReadSpanId(context);
      return Results.Json(view);
    });

    app.MapMethods("/api/app/file-copies/{fileCopyId}/thumbnail", ReadMethods, (HttpContext context, CopiesQueries queries, string fileCopyId) =>
    {
      var sizeTier = context.Request.Query["size"].ToString();
      sizeTier = string.IsNullOrEmpty(sizeTier) ? ThumbnailTiers.Medium : sizeTier;
      var requested = Array.IndexOf(TierOrder, sizeTier);
      if (requested < 0)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_thumbnail_size", "Thumbnail size must be small, medium or large.");
      }

      var (found, tiers) = queries.FileCopyTiers(fileCopyId);
      if (!found)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "file_copy_not_found", $"File copy '{fileCopyId}' was not found.");
      }

      // The tier asked for, else the next larger, else the next smaller.
      var tier = TierOrder.Skip(requested).Concat(TierOrder.Take(requested).Reverse())
          .Select(name => tiers.FirstOrDefault(file => file.SizeTier == name))
          .FirstOrDefault(file => file is not null);
      if (tier is null)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "thumbnail_not_ready", "No thumbnail has been generated for this file copy yet.");
      }

      return SidecarApi.CacheFile(context, resolveCacheRoot(), tier.FilePath, tier.Format == ThumbnailTiers.WebpFormat ? "image/webp" : "image/jpeg", tier.ContentSha256)
          ?? SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "thumbnail_file_missing", "The thumbnail file of this file copy is missing from the cache.");
    });

    return app;
  }

  private static IResult MinnexItemNotFound(HttpContext context, string minnexItemId) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
}
