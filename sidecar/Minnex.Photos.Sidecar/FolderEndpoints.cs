using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The folders photos came from: <c>GET /api/app/folders</c> lists them, <c>GET /api/app/folders/holding</c> says what
/// one holds, <c>POST /api/app/folders/leave-out</c> and <c>/keep</c> leave one out and bring it back,
/// <c>POST /api/app/folders/album</c> makes albums of one with its nesting, and <c>POST /api/app/folders/returned</c>
/// answers for the photos Tidy lists as come back.
/// </summary>
internal static class FolderEndpoints
{
  private sealed record FolderRequest(string SourceFolderId, string? FolderKey);

  private sealed record ReturnedRequest(string Answer);

  private sealed record PhotosRequest(IReadOnlyList<string> MinnexItemIds);

  private sealed record WatchRequest(string SourceFolderId, string? Every);

  public static IEndpointRouteBuilder MapFolderEndpoints(this IEndpointRouteBuilder app, string databasePath, LibraryFeed feed, FolderWatching watching)
  {
    var queries = new FolderQueries(databasePath);
    var readMethods = new[] { HttpMethods.Get, HttpMethods.Head };

    app.MapMethods("/api/app/folders", readMethods, (LibraryIdentityQueries identity) => Results.Json(queries.List(identity.ListSourceFolders())));

    app.MapPost("/api/app/folders/watch", (HttpContext context, WatchRequest request, LibraryIdentityQueries identity) =>
    {
      if (identity.ListSourceFolders(request.SourceFolderId).FirstOrDefault() is not { } folder)
      {
        return NotFound(context);
      }

      if (request.Every is not null && WatchEvery.Period(request.Every) is null)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_every", "A folder is watched live, hourly, daily or weekly.");
      }

      if (request.Every == WatchEvery.Live && (folder.RootPath is not { } root || !FolderWatching.CanWatchLive(root)))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "not_watchable", "A network folder does not report its changes. Scan it on a timer.");
      }

      watching.Set(request.SourceFolderId, request.Every);
      return Results.Json(new { every = request.Every });
    });

    // What reading a folder would download: nothing is read until the user has said yes.
    app.MapMethods("/api/app/folders/plan", readMethods, async (HttpContext context, LibraryIdentityQueries identity) =>
    {
      if (identity.ListSourceFolders(context.Request.Query["sourceFolderId"].ToString()).FirstOrDefault() is not { RootPath: { } root })
      {
        return NotFound(context);
      }

      var (plan, bytes, files) = await watching.PlanAsync(root).ConfigureAwait(false);
      return Results.Json(new { needsConfirmation = files.Count > 0, text = plan.Text, files = files.Count, bytes });
    });

    app.MapPost("/api/app/folders/download", async (HttpContext context, WatchRequest request, LibraryIdentityQueries identity) =>
    {
      if (identity.ListSourceFolders(request.SourceFolderId).FirstOrDefault() is not { RootPath: { } root })
      {
        return NotFound(context);
      }

      var (_, bytes, files) = await watching.PlanAsync(root).ConfigureAwait(false);
      if (new DriveInfo(Path.GetFullPath(root)).AvailableFreeSpace < bytes)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status409Conflict, "not_enough_space", "There is not enough room on the disk for these files.");
      }

      if (!watching.BeginDownload())
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status409Conflict, "already_downloading", "A download runs already.");
      }

      _ = Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        DownloadThenScan(files, request.SourceFolderId, root, watching);
      });
      return Results.Json(new { files = files.Count });
    });

    app.MapMethods("/api/app/folders/holding", readMethods, (HttpContext context) =>
    {
      var holding = queries.Holding(context.Request.Query["sourceFolderId"].ToString(), context.Request.Query["folderKey"].ToString());
      return holding is null ? NotFound(context) : Results.Json(holding);
    });

    app.MapPost("/api/app/folders/leave-out", (HttpContext context, FolderRequest request) => ChangeAsync(context, request, FolderRules.LeaveOut));
    app.MapPost("/api/app/folders/keep", (HttpContext context, FolderRequest request) => ChangeAsync(context, request, FolderRules.Keep));

    app.MapPost("/api/app/folders/returned", async (HttpContext context, ReturnedRequest request) =>
    {
      if (request.Answer is not ("keep" or "leave"))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_answer", "The answer must be keep or leave.");
      }

      IReadOnlyList<string> answered;
      using (var writer = Writer())
      {
        answered = FolderRules.AnswerReturned(writer.Connection, request.Answer == "leave");
      }

      await PublishAsync(answered);
      return Results.Json(new { photos = answered.Count, minnexItemIds = answered });
    });

    app.MapPost("/api/app/folders/keep-photos", async (PhotosRequest request) =>
    {
      using (var writer = Writer())
      {
        FolderRules.KeepPhotos(writer.Connection, request.MinnexItemIds);
      }

      await PublishAsync(request.MinnexItemIds);
      return Results.Json(new { photos = request.MinnexItemIds.Count });
    });

    app.MapPost("/api/app/folders/album", (HttpContext context, FolderRequest request, IntentService intent) =>
    {
      var outline = queries.Outline(request.SourceFolderId, request.FolderKey ?? string.Empty);
      if (outline is null)
      {
        return NotFound(context);
      }

      var group = $"folder_album_{Guid.NewGuid():N}";
      var albums = MakeAlbums(intent, request.SourceFolderId, outline, parentId: null, group);
      return Results.Json(new { albums, group });
    });

    return app;

    async Task<IResult> ChangeAsync(HttpContext context, FolderRequest request, Func<Microsoft.Data.Sqlite.SqliteConnection, string, IReadOnlyList<string>, FolderChange> change)
    {
      FolderChange done;
      using (var writer = Writer())
      {
        var source = SourceFolders.Find(writer.Connection, request.SourceFolderId);
        if (source is null)
        {
          return NotFound(context);
        }

        done = change(writer.Connection, source.Id, FolderQueries.RealFolders(writer.Connection, source.Id, source.IgnoresCase, request.FolderKey ?? string.Empty));
      }

      await PublishAsync(done.Touched);
      return Results.Json(new { photos = done.Changed.Count });
    }

    FolderWriter Writer() => new(databasePath);

    // The page reads the library next, so the answer waits for the library view, for a moment at most.
    async Task PublishAsync(IReadOnlyCollection<string> photos)
    {
      if (photos.Count > 0)
      {
        feed.Publish(new LibraryChange(photos.ToArray(), LibraryChangeCause.Write));
        await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
      }
    }
  }

  /// <summary>Reading a file makes its sync client download it. The next round finds the files on this computer and scans them.</summary>
  private static void DownloadThenScan(IReadOnlyList<string> files, string sourceFolderId, string root, FolderWatching watching)
  {
    var buffer = new byte[1 << 16];
    foreach (var file in files)
    {
      try
      {
        using var stream = File.OpenRead(file);
        while (stream.Read(buffer) > 0)
        {
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        Console.Error.WriteLine($"A file could not be downloaded now: {ex.Message}");
      }
    }

    watching.EndDownload();
    watching.ScanSoon(sourceFolderId, root);
  }

  /// <summary>
  /// One smart album for each folder, in album folders nested as the folders are: the albums follow what the folder
  /// holds, so photos a later scan finds show in them.
  /// </summary>
  private static int MakeAlbums(IntentService intent, string sourceFolderId, FolderOutline folder, string? parentId, string group, int level = 0)
  {
    var selections = new JsonObject
    {
      [FolderFacetSource.DimensionKey] = new JsonObject
      {
        ["selected"] = new JsonArray(new JsonObject { ["id"] = folder.FolderKey.Length == 0 ? FolderFacetSource.SourceFolderNodeId(sourceFolderId) : FolderFacetSource.FolderNodeId(sourceFolderId, folder.FolderKey), ["label"] = folder.Name }),
        ["excluded"] = new JsonArray(),
      },
    };
    // Folders nest only so deep: below that, the album of a folder also holds what is in its folders.
    if (folder.Subfolders.Count == 0 || level >= IntentAlbumCommands.MaxFolderDepth)
    {
      Run(intent, "albums.create", new JsonObject { ["name"] = folder.Name, ["kind"] = "smart", ["folderId"] = parentId, ["selections"] = selections }, group);
      return 1;
    }

    var created = Run(intent, "albumFolders.create", new JsonObject { ["name"] = folder.Name, ["parentId"] = parentId }, group);
    var albumFolderId = created.Created["folderId"]!.GetValue<string>();
    Run(intent, "albums.create", new JsonObject { ["name"] = folder.Name, ["kind"] = "smart", ["folderId"] = albumFolderId, ["selections"] = selections }, group);
    return 1 + folder.Subfolders.Sum(subfolder => MakeAlbums(intent, sourceFolderId, subfolder, albumFolderId, group, level + 1));
  }

  private static IntentCommandResult Run(IntentService intent, string command, JsonObject payload, string group)
    => intent.Execute(new IntentCommandRequest(command, Array.Empty<string>(), JsonSerializer.SerializeToElement(payload), "albums", group));

  private static IResult NotFound(HttpContext context)
    => SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "source_folder_not_found", "There is no such folder.");

  /// <summary>A write of its own turn, ahead of the import's, with the checkpoint left for after the turn.</summary>
  private sealed class FolderWriter : IDisposable
  {
    private readonly string databasePath;
    private readonly IDisposable turn;

    public FolderWriter(string databasePath)
    {
      this.databasePath = databasePath;
      Connection = PipelineSqlite.OpenInteractiveWriter(databasePath);
      turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    }

    public Microsoft.Data.Sqlite.SqliteConnection Connection { get; }

    public void Dispose()
    {
      PipelineSqlite.NoteCommit(Connection, databasePath);
      Connection.Dispose();
      turn.Dispose();
      PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
    }
  }
}
