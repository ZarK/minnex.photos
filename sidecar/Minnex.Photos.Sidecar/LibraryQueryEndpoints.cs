// The library query routes (engine contract 3.2 and 3.3), each mirrored by a JSON-RPC method of the
// desktop app: POST /api/app/query (library.query), GET /api/app/dimensions (library.dimensions),
// POST /api/app/library/tiles, /library/suggest, /library/representatives and /library/picks, GET
// /api/app/library/summary, POST /api/app/timeline/segments and /timeline/chapters, POST
// /api/app/search/photos, /search/like, /search/text-in-photos and /search/color, and GET
// /api/app/events, the library event stream the desktop app follows.
//
// library.query and the searches answer with the grid index: JSON by default, or the binary
// envelope when the request accepts application/vnd.minnex.grid-index (the desktop app does). The
// grid index carries a tag of what it lays out; a library.query that names the tag it holds
// ("ifTag") and would get the same grid is answered { same: true } with the version and counts only.

using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

public static class LibraryQueryEndpoints
{
  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };

  /// <summary>The longest a request of the event stream waits for events.</summary>
  private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

  public static IEndpointRouteBuilder MapLibraryQueryEndpoints(this IEndpointRouteBuilder app)
  {
    app.MapPost("/api/app/query", (HttpContext context, LibraryQueries queries) => Answer(context, queries, "library.query", async (body, token) =>
    {
      var request = LibraryQueryRequest.Parse(body);
      // "columns" adds what the default grid index leaves out: "pick" (the pick scores of the tiles, for
      // layouts that show a few photos for many), "time", "precision", "section", and "daySections"
      // (the day sections as columns instead of header JSON).
      var columns = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("columns", out var wanted) && wanted.ValueKind == JsonValueKind.Array
          ? wanted.EnumerateArray().Where(column => column.ValueKind == JsonValueKind.String).Select(column => column.GetString()!).ToHashSet(StringComparer.Ordinal)
          : new HashSet<string>(StringComparer.Ordinal);
      var picks = columns.Contains("pick") ? context.RequestServices.GetService<LibraryPickColumn>() : null;
      var index = await queries.QueryAsync(request, token, picks, columns).ConfigureAwait(false);
      var tag = index.Tag();
      if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("ifTag", out var held) && held.ValueKind == JsonValueKind.String && held.GetString() == tag)
      {
        return Json(new JsonObject
        {
          ["same"] = true,
          ["tag"] = tag,
          ["version"] = index.Header["version"]?.DeepClone(),
          ["counts"] = index.Header["counts"]?.DeepClone(),
        });
      }

      return GridIndex(context, index);
    }, request => SurfaceOf(request)));

    app.MapMethods("/api/app/dimensions", ReadMethods, async (HttpContext context, LibraryQueries queries) =>
    {
      try
      {
        await queries.Feed.Ready.WaitAsync(context.RequestAborted).ConfigureAwait(false);
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status503ServiceUnavailable, ex.Code, ex.Message);
      }

      // keys names the dimensions whose trees come with the list (all when none); nodes=0 leaves every tree out;
      // empty=1 lists the dimensions without values too.
      var keys = context.Request.Query["keys"].ToString();
      var nodes = context.Request.Query["nodes"].ToString();
      var (json, tag) = queries.Dimensions(
          string.IsNullOrWhiteSpace(keys) ? null : keys.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
          withNodes: nodes is not ("0" or "false" or "none"),
          withEmpty: context.Request.Query["empty"].ToString() is "1" or "true");
      context.Response.Headers.CacheControl = "private, no-cache";
      context.Response.Headers.ETag = tag;
      if (context.Request.Headers.IfNoneMatch.ToString().Contains(tag, StringComparison.Ordinal))
      {
        return Results.StatusCode(StatusCodes.Status304NotModified);
      }

      return Results.Bytes(json, "application/json");
    });

    app.MapMethods("/api/app/library/summary", ReadMethods, async (HttpContext context, LibrarySummaries summaries) =>
    {
      try
      {
        return Results.Text(await summaries.GetAsync(context.RequestAborted).ConfigureAwait(false), "application/json");
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status503ServiceUnavailable, ex.Code, ex.Message);
      }
    });

    app.MapPost("/api/app/library/tiles", (HttpContext context, LibraryQueries queries) => Answer(context, queries, "library.tiles", async (body, token) =>
    {
      await queries.Feed.Ready.WaitAsync(token).ConfigureAwait(false);
      // "idsOnly": true answers only the minnex item ids of up to 50,000 ordinals, for a choice an intent command takes.
      if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("idsOnly", out var idsOnly) && idsOnly.ValueKind == JsonValueKind.True)
      {
        return Json(queries.Ids(LibraryQueryRequest.Integers(Property(body, "ordinals"), "ordinals")));
      }

      // The tiles of a result by their ordinals, or the tiles of minnex items known by their ids.
      var ordinals = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("ordinals", out var list)
          ? LibraryQueryRequest.Integers(list, "ordinals")
          : body.ValueKind == JsonValueKind.Object && body.TryGetProperty("minnexItemIds", out var ids)
              ? queries.OrdinalsInOrder(LibraryQueryRequest.Strings(ids, "minnexItemIds"))
              : throw new LibraryQueryValidationException("ordinals", "ordinals or minnexItemIds is required: the tiles to show.");
      return Json(queries.Tiles(ordinals, SidecarApi.RequestBaseUrl(context), token));
    }, _ => null));

    app.MapPost("/api/app/library/suggest", (HttpContext context, LibraryQueries queries) => Answer(context, queries, "library.suggest", async (body, token) =>
    {
      var text = Required(body, "text");
      var request = LibraryQueryRequest.Parse(Property(body, "query"), "query");
      return Json(await queries.SuggestAsync(text, request, token).ConfigureAwait(false));
    }, SurfaceOf));

    app.MapPost("/api/app/library/representatives", (HttpContext context, LibraryQueries queries) => Answer(context, queries, "library.representatives", async (body, token) =>
    {
      var count = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("n", out var n) ? (n.TryGetInt32(out var value) ? value : 0) : 4;
      var ordinals = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("ordinals", out var list) && list.ValueKind != JsonValueKind.Null
          ? LibraryQueryRequest.Integers(list, "ordinals")
          : null;
      var request = ordinals is null ? LibraryQueryRequest.Parse(Property(body, "query"), "query") : null;
      return Json(await queries.RepresentativesAsync(request, ordinals, count, token).ConfigureAwait(false));
    }, SurfaceOf));

    // The covers and previews of many sets at once: { requests: [{ query, ordinals, n }] } answers
    // { answers: [{ count, tiles }] } in the same order, a set that cannot be read with its own error.
    app.MapPost("/api/app/library/picks", (HttpContext context, LibraryQueries queries) => Answer(context, queries, "library.picks", async (body, token) =>
    {
      var list = Property(body, "requests");
      if (list.ValueKind != JsonValueKind.Array)
      {
        throw new LibraryQueryValidationException("requests", "requests is required: the sets to pick from.");
      }

      var requests = new List<LibraryPickRequest>(list.GetArrayLength());
      foreach (var item in list.EnumerateArray())
      {
        var count = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("n", out var n) ? (n.TryGetInt32(out var value) ? value : 0) : 4;
        try
        {
          var ordinals = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("ordinals", out var chosen) && chosen.ValueKind != JsonValueKind.Null
              ? LibraryQueryRequest.Integers(chosen, "ordinals")
              : null;
          requests.Add(new LibraryPickRequest(ordinals is null ? LibraryQueryRequest.Parse(Property(item, "query"), "query") : null, ordinals, count));
        }
        catch (LibraryQueryValidationException ex)
        {
          requests.Add(new LibraryPickRequest(null, null, count, ex));
        }
      }

      return Json(await queries.PicksAsync(requests, SidecarApi.RequestBaseUrl(context), token).ConfigureAwait(false));
    }, SurfaceOf));

    app.MapPost("/api/app/timeline/segments", (HttpContext context, LibraryQueries queries) => Answer(context, queries, "timeline.segments", async (body, token) =>
    {
      var request = LibraryQueryRequest.Parse(Property(body, "query"), "query");
      var grouping = body.ValueKind == JsonValueKind.Object
          ? LibraryQueryRequest.Choice(body, "grouping", new[] { "year", "month", "day", "current" }, "current", "grouping")!
          : "current";
      return Json(await queries.SegmentsAsync(request, grouping, token).ConfigureAwait(false));
    }, SurfaceOf));

    app.MapPost("/api/app/library/counts", (HttpContext context, LibraryQueries queries) => Answer(context, queries, "library.counts", async (body, token) =>
    {
      var request = LibraryQueryRequest.Parse(Property(body, "query"), "query") with { Counts = LibraryQueryRequest.ParseCounts(body, "counts") };
      return Json(await queries.CountsAsync(request, token).ConfigureAwait(false));
    }, SurfaceOf));

    app.MapMethods("/api/app/albums", ReadMethods, async (HttpContext context, LibraryQueries queries) =>
    {
      try
      {
        return Results.Text(await queries.AlbumsAsync(context.RequestAborted).ConfigureAwait(false), "application/json");
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status503ServiceUnavailable, ex.Code, ex.Message);
      }
    });

    app.MapPost("/api/app/timeline/chapters", (HttpContext context, LibraryQueries queries, Stories.TimelineChapters chapters) => Answer(context, queries, "timeline.chapters", async (body, token) =>
    {
      var request = LibraryQueryRequest.Parse(Property(body, "query"), "query");
      // open: the chapters whose captions come along; captionDays: only these days' captions, their
      // chapters open; onlyOpen: only the open chapters; kinds: only chapters of these kinds; days:
      // false leaves out each chapter's days and a trip's path.
      var options = new Stories.TimelineChapterOptions(
          OpenChapterIds: StringList(body, "open"),
          Kinds: StringList(body, "kinds"),
          OnlyOpen: body.ValueKind == JsonValueKind.Object && body.TryGetProperty("onlyOpen", out var onlyOpen) && onlyOpen.ValueKind == JsonValueKind.True,
          CaptionDays: StringList(body, "captionDays"),
          WithDays: !(body.ValueKind == JsonValueKind.Object && body.TryGetProperty("days", out var days) && days.ValueKind == JsonValueKind.False));
      return Results.Text(await queries.ChaptersAsync(request, chapters, options, KeyOf(body), token).ConfigureAwait(false), "application/json");
    }, SurfaceOf));

    MapSearch(app, "/api/app/search/photos", "search.photos", body => new LibrarySearchRequest(LibrarySearchKinds.Photos, Required(body, "text"), null, null));
    MapSearch(app, "/api/app/search/like", "search.like", body => new LibrarySearchRequest(LibrarySearchKinds.Like, null, Required(body, "minnexItemId"), null));
    MapSearch(app, "/api/app/search/text-in-photos", "search.textInPhotos", body => new LibrarySearchRequest(LibrarySearchKinds.TextInPhotos, Required(body, "text"), null, null));
    MapSearch(app, "/api/app/search/color", "search.color", body => new LibrarySearchRequest(LibrarySearchKinds.Color, null, null, LibraryQueryRequest.Lab(body, "lab")));

    app.MapMethods("/api/app/events", ReadMethods, async (HttpContext context, LibraryEvents events) =>
    {
      var after = SidecarApi.ParseNullableLongQuery(context, "after") ?? events.Cursor;
      var limit = Math.Clamp(SidecarApi.ParseIntQuery(context, "limit", 500), 1, 2_000);
      var wait = TimeSpan.FromMilliseconds(Math.Clamp(SidecarApi.ParseIntQuery(context, "waitMs", 0), 0, (int)LongestWait.TotalMilliseconds));
      // names=a,b reads only those events; the cursor still moves past the others.
      var names = LibraryEventNames.Parse(context.Request.Query["names"].ToString());
      var bootId = context.Request.Query["bootId"].ToString();
      var page = await events.WaitAsync(
          after,
          limit,
          wait,
          context.RequestAborted,
          names,
          string.IsNullOrWhiteSpace(bootId) ? null : bootId.Trim()).ConfigureAwait(false);
      return Results.Bytes(page.ToJsonUtf8(), "application/json");
    });

    return app;
  }

  private static void MapSearch(IEndpointRouteBuilder app, string route, string method, Func<JsonElement, LibrarySearchRequest> read)
  {
    app.MapPost(route, (HttpContext context, LibraryQueries queries) => Answer(context, queries, method, async (body, token) =>
    {
      var search = read(body);
      var request = LibraryQueryRequest.Parse(Property(body, "query"), "query");
      request = search.Kind == LibrarySearchKinds.Color
          ? request with { ColorMatch = search, GroupBy = request.GroupBy == "match" ? "date" : request.GroupBy }
          : request with { Search = search, GroupBy = request.GroupBy == "none" ? "none" : "match" };
      try
      {
        return GridIndex(context, await queries.QueryAsync(request, token).ConfigureAwait(false));
      }
      catch (LibraryQueryUnavailableException ex) when (ex.Code != "library_not_ready")
      {
        // A search that cannot run answers so, and the page stays as it is. A library that is not
        // ready answers as every other library route does.
        return Json(new JsonObject
        {
          ["search"] = new JsonObject { ["kind"] = search.Kind, ["available"] = false, ["reason"] = ex.Message, ["code"] = ex.Code },
          ["itemCount"] = 0,
        });
      }
    }, SurfaceOf));
  }

  /// <summary>Reads the body, runs the work under the surface's supersession, and maps errors to the engine's error bodies.</summary>
  private static async Task<IResult> Answer(HttpContext context, LibraryQueries queries, string route, Func<JsonElement, CancellationToken, Task<IResult>> work, Func<JsonElement, string?> surface)
  {
    JsonDocument document;
    try
    {
      document = context.Request.ContentLength == 0
          ? JsonDocument.Parse("{}")
          : await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }
    catch (JsonException)
    {
      return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "The body must be JSON.", new { field = "body" });
    }

    using (document)
    {
      var body = document.RootElement;
      // Only a request that names its surface supersedes, and is superseded by, another.
      using var scope = queries.Begin(route, surface(body) ?? Guid.NewGuid().ToString("N"), context.RequestAborted);
      try
      {
        return await work(body, scope.Token).ConfigureAwait(false);
      }
      catch (LibraryQueryValidationException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", ex.Message, new { field = ex.Field });
      }
      catch (LibraryQueryUnavailableException ex)
      {
        return SidecarApi.ErrorResult(context, ex.Code == "library_not_ready" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status409Conflict, ex.Code, ex.Message);
      }
      catch (OperationCanceledException) when (scope.Token.IsCancellationRequested && !context.RequestAborted.IsCancellationRequested)
      {
        return SidecarApi.ErrorResult(context, 499, "request_superseded", "A newer request of the same surface replaced this one.");
      }
    }
  }

  private static IResult GridIndex(HttpContext context, LibraryGridIndex index)
  {
    var accept = context.Request.Headers.Accept.ToString();
    if (accept.Contains(LibraryGridIndex.ContentType, StringComparison.OrdinalIgnoreCase) || accept.Contains("application/octet-stream", StringComparison.OrdinalIgnoreCase))
    {
      return new GridIndexResult(index);
    }

    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      index.WriteJson(writer);
    }

    return Results.Bytes(buffer.ToArray(), "application/json");
  }

  private static IResult Json(JsonObject value) => Results.Text(value.ToJsonString(), "application/json");

  /// <summary>The binary grid index, written straight to the response.</summary>
  private sealed class GridIndexResult : IResult
  {
    private readonly LibraryGridIndex index;

    public GridIndexResult(LibraryGridIndex index) => this.index = index;

    public Task ExecuteAsync(HttpContext httpContext)
    {
      httpContext.Response.ContentType = LibraryGridIndex.ContentType;
      httpContext.Response.ContentLength = index.BinaryLength;
      return index.WriteBinaryAsync(httpContext.Response.Body, httpContext.RequestAborted);
    }
  }

  private static string? SurfaceOf(JsonElement body) =>
      body.ValueKind == JsonValueKind.Object && body.TryGetProperty("surface", out var surface) && surface.ValueKind == JsonValueKind.String
          ? surface.GetString()
          : body.ValueKind == JsonValueKind.Object && body.TryGetProperty("query", out var query) && query.ValueKind == JsonValueKind.Object
              && query.TryGetProperty("surface", out var nested) && nested.ValueKind == JsonValueKind.String
              ? nested.GetString()
              : null;

  private static string[]? StringList(JsonElement body, string name) =>
      body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
          ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray()
          : null;

  /// <summary>What a body asks for, as a key: its JSON without the surfaces, which only say who asks.</summary>
  private static string KeyOf(JsonElement body)
  {
    var buffer = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      Write(writer, body);
    }

    return Encoding.UTF8.GetString(buffer.WrittenSpan);

    static void Write(Utf8JsonWriter writer, JsonElement element)
    {
      if (element.ValueKind != JsonValueKind.Object)
      {
        element.WriteTo(writer);
        return;
      }

      writer.WriteStartObject();
      foreach (var property in element.EnumerateObject())
      {
        if (property.NameEquals("surface"))
        {
          continue;
        }

        writer.WritePropertyName(property.Name);
        Write(writer, property.Value);
      }

      writer.WriteEndObject();
    }
  }

  private static JsonElement Property(JsonElement body, string name) =>
      body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? value : default;

  private static string Required(JsonElement body, string name) =>
      body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
          ? value.GetString()!
          : throw new LibraryQueryValidationException(name, $"{name} is required.");
}
