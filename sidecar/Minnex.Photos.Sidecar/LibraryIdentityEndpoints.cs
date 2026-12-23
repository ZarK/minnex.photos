using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The library routes: minnex items and the pixels they show, file copies with their evidence and
/// resolutions, source folders, and the source folders an import job scanned.
/// </summary>
public static class LibraryIdentityEndpoints
{
  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };

  /// <summary>The web defaults of the other responses, for the minnex item detail that parts extend.</summary>
  private static readonly JsonSerializerOptions DetailJson = new(JsonSerializerDefaults.Web);

  /// <summary>
  /// Maps the library routes. Listing entries carry absolute image URLs built from the address each
  /// request came in on.
  /// </summary>
  public static IEndpointRouteBuilder MapLibraryIdentityEndpoints(this IEndpointRouteBuilder app, string cacheRoot, Action<string>? previewFileMissing = null) =>
      MapLibraryIdentityEndpoints(app, () => cacheRoot, previewFileMissing);

  public static IEndpointRouteBuilder MapLibraryIdentityEndpoints(this IEndpointRouteBuilder app, Func<string> resolveCacheRoot, Action<string>? previewFileMissing = null)
  {
    ArgumentNullException.ThrowIfNull(resolveCacheRoot);
    app.MapMethods("/api/app/minnex-items", ReadMethods, (HttpContext context, LibraryIdentityQueries queries) =>
    {
      var page = queries.ListMinnexItems(
          SidecarApi.ParseIntQuery(context, "limit", LibraryIdentityQueries.DefaultPageSize),
          SidecarApi.ParseIntQuery(context, "offset", 0),
          SidecarApi.ParseBoolQuery(context, "includeMissing", false));
      var baseUrl = SidecarApi.RequestBaseUrl(context);
      return Results.Json(new
      {
        items = page.Items.Select(item => ToListingResponse(baseUrl, item)),
        page = new { page.Limit, page.Offset, page.Total },
        traceId = SidecarApi.ReadTraceId(context),
        spanId = SidecarApi.ReadSpanId(context),
      });
    });

    app.MapMethods("/api/app/minnex-items/{minnexItemId}", ReadMethods, (HttpContext context, LibraryIdentityQueries queries, ResolutionQueryService resolutions, IServiceProvider services, string minnexItemId) =>
    {
      var detail = queries.GetMinnexItem(minnexItemId);
      if (detail is null)
      {
        return MinnexItemNotFound(context, minnexItemId);
      }

      var include = context.Request.Query["include"].ToString()
          .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
          .ToHashSet(StringComparer.Ordinal);
      var parts = MinnexItemDetails.Parts(services);
      var known = MinnexItemDetails.KnownIncludes(parts);
      var unknown = include.Except(known, StringComparer.Ordinal).FirstOrDefault();
      if (unknown is not null)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_include", $"Unknown include '{unknown}'; use {string.Join(", ", known)}.");
      }

      var id = detail.Listing.MinnexItemId;
      var baseUrl = SidecarApi.RequestBaseUrl(context);
      bool favorite;
      using (var favConn = PipelineSqlite.OpenRead(queries.DatabasePath))
      using (var favCmd = favConn.CreateCommand())
      {
        favCmd.CommandText = "SELECT EXISTS (SELECT 1 FROM item_favorite_intent WHERE minnex_item_id = $id);";
        favCmd.Parameters.AddWithValue("$id", id);
        favorite = Convert.ToInt64(favCmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
      }
      var minnexItem = JsonSerializer.SerializeToNode(new
      {
        listing = ToListingResponse(baseUrl, detail.Listing),
        detail.State,
        detail.DeletedAt,
        detail.CanonicalFileCopyId,
        detail.AllCopiesMissing,
        detail.HasUserIntent,
        favorite,
        detail.ValuesFrom,
        values = ToValuesResponse(detail.Values),
        detail.CreatedAt,
        detail.UpdatedAt,
        fileCopies = include.Contains("fileCopies") && !parts.ContainsKey("fileCopies") ? queries.ListFileCopies(id)?.Select(ToFileCopyListingResponse) : null,
        provenance = include.Contains("provenance") && !parts.ContainsKey("provenance") ? ToMinnexItemProvenanceResponse(resolutions.GetMinnexItemProvenance(id)) : null,
        history = include.Contains("history") && !parts.ContainsKey("history") ? queries.History(id, LibraryIdentityQueries.DefaultPageSize, 0)?.Select(ToEventResponse) : null,
      }, DetailJson)!.AsObject();
      MinnexItemDetails.AddParts(minnexItem, include, parts, services.GetService<IntentService>(), queries.DatabasePath, id, context.RequestAborted);
      return Results.Json(new
      {
        minnexItem,
        traceId = SidecarApi.ReadTraceId(context),
        spanId = SidecarApi.ReadSpanId(context),
      });
    });

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/provenance", ReadMethods, (HttpContext context, ResolutionQueryService resolutions, string minnexItemId) =>
    {
      var provenance = resolutions.GetMinnexItemProvenance(minnexItemId);
      return Results.Json(new
      {
        minnexItemId,
        provenance.FileCopyId,
        entries = provenance.Entries.Select(ToResolutionProvenanceResponse),
        traceId = SidecarApi.ReadTraceId(context),
        spanId = SidecarApi.ReadSpanId(context),
      });
    });

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/content", ReadMethods, (HttpContext context, LibraryIdentityQueries queries, string minnexItemId) =>
        OriginalResult(context, queries.FindShownFile(minnexItemId), $"Minnex item '{minnexItemId}' was not found."));

    // The motion of a Live Photo, for playing it where the photo is shown small.
    app.MapMethods("/api/app/minnex-items/{minnexItemId}/motion", ReadMethods, (HttpContext context, LibraryIdentityQueries queries, string minnexItemId) =>
        queries.MotionClipOf(minnexItemId) is { } clip
            ? Results.Redirect($"{context.Request.PathBase}/api/app/file-copies/{Uri.EscapeDataString(clip)}/content")
            : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "no_motion", "This minnex item has no motion clip that can be read."));

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/thumbnail", ReadMethods, (HttpContext context, LibraryIdentityQueries queries, string minnexItemId) =>
    {
      var sizeTier = context.Request.Query["size"].ToString();
      sizeTier = string.IsNullOrEmpty(sizeTier) ? ThumbnailTiers.Medium : sizeTier;
      if (sizeTier is not (ThumbnailTiers.Small or ThumbnailTiers.Medium or ThumbnailTiers.Large))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_thumbnail_size", "Thumbnail size must be small, medium or large.");
      }

      var cacheRoot = resolveCacheRoot();
      var requestedVersion = context.Request.Query["v"].ToString();
      var thumbnailCache = context.RequestServices.GetService<ThumbnailServingCache>();

      // Fast path for versioned tile requests: serve directly from the pre-warmed route cache with zero SQLite reads.
      if (!string.IsNullOrEmpty(requestedVersion)
          && thumbnailCache is not null
          && thumbnailCache.TryGet(minnexItemId, requestedVersion, out var cachedRoute)
          && cachedRoute.SelectTier(sizeTier) is { } cachedTier)
      {
        var filesFolder = LibraryFiles.Folder(queries.DatabasePath);
        var cachedFullPath = LibraryFiles.FullPath(filesFolder, cachedTier.StoredFilePath);
        if (ServeThumbnailFile(context, cacheRoot, cachedFullPath, cachedTier.Format, cachedTier.ContentSha256, cachedRoute.QuarterTurns) is { } cachedServed)
        {
          return cachedServed;
        }

        // The cached file vanished or moved; evict and verify against SQLite once before reporting missing.
        thumbnailCache.Evict(minnexItemId, requestedVersion);
      }

      var capturedGeneration = thumbnailCache?.CaptureGeneration() ?? 0;
      var (found, resolvedId, thumbnail, turns, cacheVersion, route) = queries.FindShownThumbnailWithTurns(minnexItemId, sizeTier);
      if (!found)
      {
        return MinnexItemNotFound(context, minnexItemId);
      }

      if (thumbnail is null)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "thumbnail_not_ready", "No thumbnail has been generated for this minnex item yet.");
      }

      if (ServeThumbnailFile(context, cacheRoot, thumbnail.FilePath, thumbnail.Format, thumbnail.ContentSha256, turns) is { } served)
      {
        // Only cache routes keyed by the canonical minnex_items.id (never retired aliases) and only if no eviction raced with our read.
        if (!string.IsNullOrEmpty(requestedVersion)
            && thumbnailCache is not null
            && route is not null
            && string.Equals(resolvedId, minnexItemId, StringComparison.Ordinal)
            && string.Equals(requestedVersion, cacheVersion, StringComparison.Ordinal))
        {
          thumbnailCache.SetIfUnchanged(minnexItemId, requestedVersion, route, capturedGeneration);
        }

        return served;
      }

      // The file is gone (the cache folder was emptied): the preview is made again, and the app asks again later.
      previewFileMissing?.Invoke(minnexItemId);
      return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "thumbnail_file_missing", "The thumbnail file of this minnex item is missing from the cache. It is made again.");
    });

    app.MapMethods("/api/app/minnex-items/{minnexItemId}/display", ReadMethods, async (HttpContext context, LibraryIdentityQueries queries, DisplayRenditionService renditions, string minnexItemId) =>
    {
      var shown = queries.FindShownFile(minnexItemId);
      if (shown.Error == "minnex_item_not_found")
      {
        return MinnexItemNotFound(context, minnexItemId);
      }

      if (shown.RevisionId is not { } revisionId)
      {
        return OriginalError(context, shown.Error!);
      }

      // The viewer shows these formats from the original. A native video gets its keyframe as a
      // rendition only on explicit request, when the player cannot play it.
      var format = shown.FileFormat ?? string.Empty;
      var keyframeOfNativeVideo = context.Request.Query["rendition"].ToString() == "1" && ViewerNativeFormats.IsVideo(format);
      var contentUrl = $"{context.Request.PathBase}/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}/content";
      if (ViewerNativeFormats.IsNative(format) && !keyframeOfNativeVideo)
      {
        return shown.Error is null
            ? Results.Redirect(contentUrl, permanent: false, preserveMethod: true)
            : OriginalError(context, shown.Error);
      }

      // A rendition made earlier is shown even while the original cannot be read.
      DisplayRendition rendition;
      try
      {
        if (renditions.FindCached(revisionId) is { } cached)
        {
          rendition = cached;
        }
        else if (shown.Error is not null)
        {
          return OriginalError(context, shown.Error);
        }
        else if (HttpMethods.IsHead(context.Request.Method))
        {
          // A HEAD request reads the cache only; it never starts a render.
          rendition = new DisplayRendition(DisplayRenditionStatus.NotFound);
        }
        else
        {
          var priority = context.Request.Query["prefetch"].ToString() == "1" ? DisplayRenditionPriority.Prefetch : DisplayRenditionPriority.View;
          rendition = await renditions.GetAsync(revisionId, priority, context.RequestAborted);
        }
      }
      catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
      {
        // The viewer moved on; nobody reads this response.
        return Results.Empty;
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        Console.Error.WriteLine($"Display image of minnex item '{minnexItemId}' could not be served: {ex.Message}");
        return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "display_render_error", "The display image could not be made right now.");
      }

      var cacheRoot = resolveCacheRoot();
      return rendition.Status switch
      {
        DisplayRenditionStatus.Ready => SidecarApi.CacheFile(context, cacheRoot, rendition.FilePath!, "image/jpeg", rendition.ContentSha256)
            ?? SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "display_file_missing", "The display image of this minnex item is missing from the cache."),
        DisplayRenditionStatus.NativeFormat => Results.Redirect(contentUrl, permanent: false, preserveMethod: true),
        DisplayRenditionStatus.SourceMissing => OriginalError(context, ShownStates.OriginalMissing),
        DisplayRenditionStatus.NotFound => SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "display_not_ready", "No display image has been made for this minnex item yet."),
        _ => SidecarApi.ErrorResult(context, StatusCodes.Status422UnprocessableEntity, "display_render_failed", "A display image could not be made from this file."),
      };
    });

    app.MapMethods("/api/app/file-copies/{fileCopyId}", ReadMethods, (HttpContext context, LibraryIdentityQueries queries, string fileCopyId) =>
    {
      var detail = queries.GetFileCopy(fileCopyId);
      return detail is null
          ? FileCopyNotFound(context, fileCopyId)
          : Results.Json(new
          {
            fileCopy = new
            {
              copy = ToFileCopyListingResponse(detail.Copy),
              detail.MinnexItemId,
              detail.FileFormat,
              detail.FirstSeenAt,
              detail.StateChangedAt,
              pathHistory = detail.PathHistory,
              revisions = detail.Revisions,
            },
            traceId = SidecarApi.ReadTraceId(context),
            spanId = SidecarApi.ReadSpanId(context),
          });
    });

    // A file of a deleted photo is never served, a Live Photo's motion included: the photo is gone from every view.
    app.MapMethods("/api/app/file-copies/{fileCopyId}/content", ReadMethods, (HttpContext context, LibraryIdentityQueries queries, string fileCopyId) =>
        OfDeletedItem(queries.DatabasePath, fileCopyId)
            ? FileCopyNotFound(context, fileCopyId)
            : OriginalResult(context, queries.FindFileCopyFile(fileCopyId), $"File copy '{fileCopyId}' was not found."));

    app.MapMethods("/api/app/file-copies/{fileCopyId}/metadata-record", ReadMethods, (HttpContext context, PipelineRestQueryService queryService, string fileCopyId) =>
    {
      var detail = queryService.GetRawMetadataRecord(fileCopyId, RevisionQuery(context), MetadataPage(context));
      return Results.Json(new
      {
        metadataRecord = ToRawMetadataRecordResponse(detail),
        traceId = SidecarApi.ReadTraceId(context),
        spanId = SidecarApi.ReadSpanId(context),
      });
    });

    app.MapMethods("/api/app/file-copies/{fileCopyId}/metadata-record/fields/{fieldName}", ReadMethods, (HttpContext context, PipelineRestQueryService queryService, string fileCopyId, string fieldName) =>
    {
      var values = queryService.GetRawMetadataFieldValues(fileCopyId, RevisionQuery(context), fieldName, MetadataPage(context));
      return Results.Json(new
      {
        fileCopyId,
        values.FieldName,
        values = values.Values.Select(ToRawMetadataFieldResponse),
        page = ToMetadataPageResponse(values.Page, values.Total),
        traceId = SidecarApi.ReadTraceId(context),
        spanId = SidecarApi.ReadSpanId(context),
      });
    });

    app.MapMethods("/api/app/file-copies/{fileCopyId}/resolution", ReadMethods, (HttpContext context, ResolutionQueryService resolutions, string fileCopyId) => Results.Json(new
    {
      resolution = ToFileCopyResolutionResponse(resolutions.GetFileCopyResolution(fileCopyId)),
      traceId = SidecarApi.ReadTraceId(context),
      spanId = SidecarApi.ReadSpanId(context),
    }));

    app.MapMethods("/api/app/file-copies/{fileCopyId}/resolution/provenance", ReadMethods, (HttpContext context, ResolutionQueryService resolutions, string fileCopyId) => Results.Json(new
    {
      fileCopyId,
      entries = resolutions.GetProvenance(fileCopyId).Select(ToResolutionProvenanceResponse),
      traceId = SidecarApi.ReadTraceId(context),
      spanId = SidecarApi.ReadSpanId(context),
    }));

    app.MapMethods("/api/app/file-copies/{fileCopyId}/resolution/provenance/{fieldName}", ReadMethods, (HttpContext context, ResolutionQueryService resolutions, string fileCopyId, string fieldName) =>
    {
      var include = context.Request.Query["include"].ToString()
          .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
          .ToHashSet(StringComparer.Ordinal);
      var unknown = include.FirstOrDefault(token => !string.Equals(token, "candidates", StringComparison.Ordinal));
      if (unknown is not null)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_include", $"Unknown include '{unknown}'; use candidates.");
      }

      var minnexItemId = context.Request.Query["minnexItemId"].ToString();
      var hasMinnexItemId = !string.IsNullOrEmpty(minnexItemId);
      if (hasMinnexItemId && !include.Contains("candidates"))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_query", "The minnexItemId parameter requires include=candidates.");
      }

      if (include.Contains("candidates"))
      {
        var detail = resolutions.GetFieldProvenanceWithCandidates(fileCopyId, fieldName, hasMinnexItemId ? minnexItemId : null);
        return Results.Json(new
        {
          fileCopyId,
          provenance = ToResolutionProvenanceResponse(detail.Provenance),
          candidates = detail.Candidates.Select(ToResolutionCandidateResponse),
          traceId = SidecarApi.ReadTraceId(context),
          spanId = SidecarApi.ReadSpanId(context),
        });
      }

      return Results.Json(new
      {
        fileCopyId,
        provenance = ToResolutionProvenanceResponse(resolutions.GetFieldProvenance(fileCopyId, fieldName)),
        traceId = SidecarApi.ReadTraceId(context),
        spanId = SidecarApi.ReadSpanId(context),
      });
    });

    app.MapMethods("/api/app/source-folders", ReadMethods, (HttpContext context, LibraryIdentityQueries queries) => Results.Json(new
    {
      sourceFolders = queries.ListSourceFolders(),
      traceId = SidecarApi.ReadTraceId(context),
      spanId = SidecarApi.ReadSpanId(context),
    }));

    app.MapMethods("/api/app/source-folders/{sourceFolderId}", ReadMethods, (HttpContext context, LibraryIdentityQueries queries, string sourceFolderId) =>
    {
      var folder = queries.ListSourceFolders(sourceFolderId).FirstOrDefault();
      return folder is null
          ? SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "source_folder_not_found", $"Source folder '{sourceFolderId}' was not found.")
          : Results.Json(new
          {
            sourceFolder = folder,
            traceId = SidecarApi.ReadTraceId(context),
            spanId = SidecarApi.ReadSpanId(context),
          });
    });

    app.MapMethods("/api/app/jobs/{jobId}/source-folders", ReadMethods, (HttpContext context, ImportDiscoveryRepository discoveryRepository, string jobId) => Results.Json(new
    {
      jobId,
      sourceFolders = discoveryRepository.ListJobSourceFolders(jobId).Select(folder => new
      {
        id = folder.JobSourceFolderId,
        folder.JobId,
        folder.Position,
        folder.SourceFolderId,
        folder.SourceFolderName,
        folder.RelativeRoot,
        folder.SelectedPath,
        folder.ScanState,
        counts = new
        {
          @checked = folder.Checked,
          unchanged = folder.Unchanged,
          @new = folder.New,
          changed = folder.Changed,
          moved = folder.Moved,
          missing = folder.Missing,
          foundAgain = folder.FoundAgain,
        },
        folder.CreatedAt,
      }),
      traceId = SidecarApi.ReadTraceId(context),
      spanId = SidecarApi.ReadSpanId(context),
    }));

    return app;
  }

  /// <summary>
  /// One minnex item of a listing, with the images the viewer shows for it. Derived image URLs
  /// carry the cache version of the shown revision's tiers.
  /// </summary>
  private static object ToListingResponse(string baseUrl, MinnexItemListing item)
  {
    var version = item.TierVersion is null ? null : SidecarApi.CacheVersion(item.TierVersion);
    var itemUrl = $"{baseUrl}/api/app/minnex-items/{Uri.EscapeDataString(item.MinnexItemId)}";
    var format = item.FileFormat ?? string.Empty;
    var contentUrl = $"{itemUrl}/content";
    var nativeDisplay = ViewerNativeFormats.IsNative(format);
    var video = ViewerNativeFormats.IsAnyVideo(format);
    var displayUrl = nativeDisplay
        ? contentUrl
        : $"{itemUrl}/display" + (version is null ? string.Empty : $"?v={version}");
    return new
    {
      item.MinnexItemId,
      item.Ordinal,
      item.DisplayName,
      item.CapturedAt,
      item.CapturedAtPrecision,
      item.AspectRatio,
      item.FileCopyCount,
      item.ShownState,
      item.ShownRevisionId,
      fileCopyId = item.ShownFileCopyId,
      fileName = item.RelativePath is null ? null : PathKeys.Split(item.RelativePath).Name,
      item.RelativePath,
      item.FileFormat,
      item.FileSize,
      item.FileModifiedDate,
      contentUrl,
      nativeDisplay,
      displayKind = video ? "video" : "image",
      thumbnailUrl = version is null ? null : $"{itemUrl}/thumbnail?size={ThumbnailTiers.Medium}&v={version}",
      displayUrl,

      // The keyframe of a video at display size. The viewer shows it for a video it cannot play: a
      // native one whose codec the player lacks, and every other video, whose display image it is.
      keyframeUrl = !video
          ? null
          : nativeDisplay
              ? $"{itemUrl}/display?rendition=1" + (version is null ? string.Empty : $"&v={version}")
              : displayUrl,
    };
  }

  /// <summary>The minnex item's values keyed in camel case, such as <c>capturedAt</c> for <c>captured_at</c>.</summary>
  private static IReadOnlyDictionary<string, object?> ToValuesResponse(IReadOnlyDictionary<string, object?> values) =>
      values.ToDictionary(
          pair => string.Concat(pair.Key.Split('_').Select((part, index) => index == 0 || part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..])),
          pair => pair.Value switch
          {
            string text when pair.Key is "title" or "description" or "display_name" => SidecarApi.BoundMetadataText(text, "string").Value,
            long flag when pair.Key == "flash_fired" => flag == 1,
            _ => pair.Value,
          },
          StringComparer.Ordinal);

  private static object ToFileCopyListingResponse(FileCopyListing copy) => new
  {
    copy.FileCopyId,
    copy.SourceFolderId,
    copy.SourceFolderName,
    copy.RelativePath,
    copy.State,
    copy.Availability,
    copy.CaptureRole,
    copy.IsCanonical,
    copy.IsShown,
    copy.ActiveRevision,
  };

  private static object ToEventResponse(MinnexItemEventRow row) => new
  {
    row.EventId,
    row.Kind,
    row.FileCopyId,
    detail = row.DetailJson is null ? (JsonElement?)null : ParseDetail(row.DetailJson),
    row.At,
  };

  private static JsonElement ParseDetail(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }

  private static object ToMinnexItemProvenanceResponse((string FileCopyId, IReadOnlyList<ResolutionProvenanceEntry> Entries) provenance) => new
  {
    provenance.FileCopyId,
    entries = provenance.Entries.Select(ToResolutionProvenanceResponse),
  };

  /// <summary>Streams an original the built-in viewer can show, or the reason it cannot be read now.</summary>
  private static IResult OriginalResult(HttpContext context, LibraryFileSource source, string notFoundMessage)
  {
    if (source.Error is "minnex_item_not_found" or "file_copy_not_found")
    {
      return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, source.Error, notFoundMessage);
    }

    if (source.Error is not null)
    {
      return OriginalError(context, source.Error);
    }

    if (!File.Exists(source.FilePath))
    {
      return OriginalError(context, ShownStates.OriginalMissing);
    }

    var contentType = ViewerNativeFormats.ContentType(source.FileFormat ?? source.FilePath!);
    if (contentType is null)
    {
      return SidecarApi.ErrorResult(context, StatusCodes.Status415UnsupportedMediaType, "preview_not_supported", "This media format cannot be shown by the built-in viewer yet.");
    }

    context.Response.Headers.CacheControl = "private, max-age=60";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    if (contentType == "image/svg+xml")
    {
      // An SVG opened directly on the sidecar origin must not run script against the local API.
      context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    }

    return Results.File(source.FilePath!, contentType, enableRangeProcessing: true);
  }

  private static IResult OriginalError(HttpContext context, string error) => error switch
  {
    "source_folder_not_connected" => SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, error, "The source folder of this file is not connected."),
    _ => SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, ShownStates.OriginalMissing, "The original file is missing."),
  };

  private static bool OfDeletedItem(string databasePath, string fileCopyId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT m.state FROM file_copies AS c JOIN minnex_items AS m ON m.id = c.minnex_item_id WHERE c.id = $id;";
    command.Parameters.AddWithValue("$id", fileCopyId);
    return command.ExecuteScalar() is string state && state != "active";
  }

  private static IResult? ServeThumbnailFile(
      HttpContext context,
      string cacheRoot,
      string filePath,
      string format,
      string? contentSha256,
      int turns)
  {
    var webp = format == ThumbnailTiers.WebpFormat;
    var contentType = webp ? "image/webp" : "image/jpeg";
    if (turns != 0)
    {
      // Fast path for already-materialized turned thumbnails: serves 304 with zero disk IO and existing files in one open.
      if (!string.IsNullOrEmpty(contentSha256))
      {
        var expectedTurned = TurnedThumbnails.PathFor(cacheRoot, contentSha256, webp, turns);
        var turnedTag = TurnedThumbnails.Tag(contentSha256, turns);
        if (SidecarApi.CacheFile(context, cacheRoot, expectedTurned, contentType, turnedTag) is { } cachedTurned)
        {
          return cachedTurned;
        }
      }

      if (ThumbnailCacheRoot.Contains(cacheRoot, filePath) && File.Exists(filePath))
      {
        if (TurnedThumbnails.Ensure(cacheRoot, filePath, contentSha256, webp, turns) is { } turnedFile)
        {
          return SidecarApi.CacheFile(context, cacheRoot, turnedFile, contentType, TurnedThumbnails.Tag(contentSha256!, turns));
        }

        var bytes = TurnedThumbnails.Turn(filePath, webp, turns);
        context.Response.Headers.CacheControl = context.Request.Query.ContainsKey("v") ? "private, max-age=31536000, immutable" : "private, no-cache";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(bytes, contentType);
      }
    }

    return SidecarApi.CacheFile(context, cacheRoot, filePath, contentType, contentSha256);
  }

  private static IResult MinnexItemNotFound(HttpContext context, string minnexItemId) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");

  private static IResult FileCopyNotFound(HttpContext context, string fileCopyId) =>
      SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "file_copy_not_found", $"File copy '{fileCopyId}' was not found.");

  private static string? RevisionQuery(HttpContext context) =>
      context.Request.Query["revision"].ToString() is { Length: > 0 } revision ? revision : null;

  private static RawMetadataCollectionPage MetadataPage(HttpContext context) => new(
      SidecarApi.ParseIntQuery(context, "limit", 100),
      SidecarApi.ParseIntQuery(context, "offset", 0));

  private static object ToRawMetadataRecordResponse(RawMetadataRecordDetail detail) => new
  {
    recordId = detail.Record.RecordId,
    jobId = detail.Record.JobId,
    fileCopyId = detail.Record.FileCopyId,
    revisionId = detail.Record.RevisionId,
    detail.Record.ExtractionVersion,
    detail.Record.ExtractedAt,
    counts = new
    {
      detail.Record.FieldCount,
      detail.Record.SourceCount,
      detail.Record.WarningCount,
      detail.Record.SidecarCount,
      detail.Record.TechnicalEvidenceCount,
    },
    fields = detail.Fields.Select(ToRawMetadataFieldResponse),
    warnings = detail.Warnings.Select(ToRawMetadataWarningResponse),
    sidecars = detail.Sidecars.Select(ToDetectedSidecarResponse),
    technicalProfileEvidence = detail.TechnicalProfileEvidence.Select(ToTechnicalEvidenceResponse),
    pages = new
    {
      fields = ToMetadataPageResponse(detail.Page, detail.FieldTotal),
      warnings = ToMetadataPageResponse(detail.Page, detail.WarningTotal),
      sidecars = ToMetadataPageResponse(detail.Page, detail.SidecarTotal),
      technicalProfileEvidence = ToMetadataPageResponse(detail.Page, detail.TechnicalEvidenceTotal),
    },
  };

  private static object ToRawMetadataFieldResponse(RawMetadataFieldRow field)
  {
    var normalized = SidecarApi.BoundMetadataText(field.NormalizedValue, field.ValueType);
    var raw = SidecarApi.BoundMetadataText(field.RawValue, field.ValueType);
    return new
    {
      fieldId = field.FieldId,
      field.NormalizedName,
      normalizedValue = normalized.Value,
      normalizedValueTruncated = normalized.Truncated,
      field.ValueType,
      rawValue = raw.Value,
      rawValueTruncated = raw.Truncated,
      field.Source,
      field.SourceCategory,
      field.ExtractedByAdapter,
      sourceFile = SidecarApi.SafeMetadataFileName(field.SourceFile),
      field.ConfidenceHint,
      field.RecordRelationship,
      field.FieldIndex,
    };
  }

  private static object ToRawMetadataWarningResponse(RawMetadataWarningRow warning)
  {
    var message = SidecarApi.BoundMetadataText(warning.Message, "string");
    return new
    {
      warningId = warning.WarningId,
      warning.WarningType,
      warning.Severity,
      message = message.Value,
      messageTruncated = message.Truncated,
      warning.Source,
      warning.SourceCategory,
      warning.ExtractedByAdapter,
      sourceFile = SidecarApi.SafeMetadataFileName(warning.SourceFile),
      contextAvailable = warning.ContextJson is not null,
      warning.CreatedAt,
    };
  }

  private static object ToDetectedSidecarResponse(DetectedSidecarRow sidecar) => new
  {
    sidecarId = sidecar.SidecarId,
    sidecarName = SidecarApi.SafeMetadataFileName(sidecar.SidecarPath),
    sidecar.SidecarType,
    sidecar.SourceCategory,
    sidecar.DetectedByAdapter,
    sidecar.DetectedAt,
    sidecar.Relationship,
    sidecar.Status,
  };

  private static object ToTechnicalEvidenceResponse(TechnicalMediaProfileEvidenceRow evidence)
  {
    var property = SidecarApi.BoundMetadataText(evidence.PropertyValue, evidence.ValueType);
    var raw = SidecarApi.BoundMetadataText(evidence.RawValue, evidence.ValueType);
    return new
    {
      evidenceId = evidence.EvidenceId,
      evidence.PropertyName,
      propertyValue = property.Value,
      propertyValueTruncated = property.Truncated,
      evidence.ValueType,
      rawValue = raw.Value,
      rawValueTruncated = raw.Truncated,
      evidence.Source,
      evidence.SourceCategory,
      evidence.ExtractedByAdapter,
      sourceFile = SidecarApi.SafeMetadataFileName(evidence.SourceFile),
      evidence.ConfidenceHint,
      evidence.EvidenceRelationship,
    };
  }

  private static object ToMetadataPageResponse(RawMetadataCollectionPage page, int total) => new
  {
    page.Limit,
    page.Offset,
    total,
  };

  private static object ToFileCopyResolutionResponse(ResolvedFileCopy resolution) => new
  {
    fileCopy = new
    {
      resolution.FileCopy.FileCopyId,
      resolution.FileCopy.RevisionId,
      resolution.FileCopy.MinnexItemId,
      resolution.FileCopy.SourceFolderId,
      fileName = PathKeys.Split(resolution.FileCopy.RelativePath).Name,
      resolution.FileCopy.RelativePath,
      resolution.FileCopy.FileSize,
      resolution.FileCopy.FileModifiedDate,
      resolution.FileCopy.FileFormat,
    },
    values = new
    {
      resolution.CapturedAt,
      resolution.CapturedAtPrecision,
      resolution.CapturedAtTimezone,
      resolution.Latitude,
      resolution.Longitude,
      resolution.Altitude,
      resolution.CameraMake,
      resolution.CameraModel,
      resolution.LensModel,
      resolution.Width,
      resolution.Height,
      resolution.AspectRatio,
      resolution.DurationSeconds,
      resolution.Orientation,
      resolution.MimeType,
      title = SidecarApi.BoundMetadataText(resolution.Title, "string").Value,
      description = SidecarApi.BoundMetadataText(resolution.Description, "string").Value,
      keywords = ParseResolvedKeywords(resolution.KeywordsJson),
      resolution.Aperture,
      resolution.ExposureTime,
      resolution.Iso,
      resolution.FocalLength,
      resolution.FlashFired,
    },
    displayName = SidecarApi.BoundMetadataText(resolution.DisplayName, "string").Value,
    resolution.ResolutionVersion,
    resolution.ResolvedAt,
  };

  private static object ToResolutionProvenanceResponse(ResolutionProvenanceEntry entry) => new
  {
    entry.FieldName,
    selectedValue = SidecarApi.BoundMetadataText(entry.SelectedValue, "string").Value,
    entry.RawFieldId,
    entry.Source,
    entry.SourceCategory,
    sourceFile = entry.SourceFile is null ? null : SidecarApi.SafeMetadataFileName(entry.SourceFile),
    entry.SelectedBy,
    entry.CandidateCount,
    entry.HadConflicts,
    warningSummary = new
    {
      warningCount = entry.HadConflicts ? 1 : 0,
      types = entry.HadConflicts ? new[] { "resolution_conflict" } : Array.Empty<string>(),
    },
    entry.ResolvedAt,
  };

  private static object ToResolutionCandidateResponse(ResolutionCandidateEntry candidate) => new
  {
    candidate.FieldId,
    value = SidecarApi.BoundMetadataText(candidate.Value, "string").Value,
    rawValue = SidecarApi.BoundMetadataText(candidate.RawValue, "string").Value,
    candidate.Precision,
    candidate.Source,
    candidate.SourceCategory,
    sourceFile = SidecarApi.SafeMetadataFileName(candidate.SourceFile),
    candidate.RulePriority,
    candidate.Valid,
    candidate.Selected,
    candidate.CountsAsConflict,
    candidate.FileCopyId,
    ageCheck = candidate.AgeCheck is null
        ? null
        : new
        {
          status = candidate.AgeCheck.Status,
          label = candidate.AgeCheck.Label,
          personId = candidate.AgeCheck.PersonId,
          personName = candidate.AgeCheck.PersonName,
        },
  };

  private static IReadOnlyList<string> ParseResolvedKeywords(string? keywordsJson)
  {
    if (string.IsNullOrWhiteSpace(keywordsJson))
    {
      return Array.Empty<string>();
    }

    try
    {
      using var document = JsonDocument.Parse(keywordsJson);
      return document.RootElement.ValueKind == JsonValueKind.Array
          ? document.RootElement.EnumerateArray()
              .Where(value => value.ValueKind == JsonValueKind.String)
              .Select(value => SidecarApi.BoundMetadataText(value.GetString(), "string").Value)
              .Where(value => value is not null)
              .Select(value => value!)
              .ToArray()
          : Array.Empty<string>();
    }
    catch (JsonException)
    {
      return Array.Empty<string>();
    }
  }
}
