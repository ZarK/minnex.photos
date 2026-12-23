// The capabilities of exports (preview, start and the report of one) and the controls of a job of any kind (pause,
// resume, cancel), through the engine's routes /api/app/exports and /api/app/jobs/{id}.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal sealed partial class PhotoCapabilities
{
  /// <summary>The most photos one export of a list of photos takes: the cap of the Library's selection bar.</summary>
  private const int MostExportPhotos = 20_000;

  /// <summary>The most failures, and the most files not exported, the report of an export lists.</summary>
  private const int MostReportEntries = 100;

  /// <summary>The most albums of one name the answer names, with their ids.</summary>
  private const int MostAlbumsNamed = 10;

  /// <summary>The refusal of an export folder that is not an absolute path.</summary>
  private const string FolderNotAbsolute = "folder must be an absolute path: from the root of a drive or of a network share on Windows, or from / on macOS and Linux.";

  /// <summary>The fields of an export's scope, of which exactly one is given, in the order they are checked.</summary>
  private static readonly string[] ExportScopes = { "albums", "view", "photos" };

  /// <summary>The optional boolean settings forwarded from a capability call to the export engine.</summary>
  private static readonly string[] ExportOptions = { "includeHidden", "includeBlurred", "includeSensitive", "embedMetadataInFiles", "includeCompanionRaw", "editedVersions", "aiValues", "allRegions" };

  private IEnumerable<PhotoCapability> ExportReads()
  {
    var preview = ExportFields();
    preview["limit"] = Integer("Files on each page, 1 to 100. Default 25.", 1, MaxLimit);
    preview["cursor"] = new JsonObject { ["type"] = "string", ["description"] = "Where the page starts: next of the page before." };
    yield return Read(
        "photos.exports.preview",
        "Preview an export",
        "Show what an export would write and write nothing: the number of photos and files, the total size, and the folder and name of each file. albums takes album names or ids. Then photos.exports.start with the same input. suffixed is true for a name that got a short suffix because another file in that folder has the same name. role is visual, pair or edited. After each file comes its XMP sidecar, a file of its own with role sidecar and bytes null until the export writes it.",
        preview,
        new[] { "folder" },
        PreviewExportAsync,
        ExportsTag,
        ExportPreviewOutputSchema(),
        PhotoPermissionGroup.Export);
    yield return Read(
        "photos.exports.get",
        "Get an export",
        "Get an export: its state, its folder, how many photos and files it holds, how many files are written, the files that could not be written, each with the reason, and the files left out because the import could not read them. id is the job id photos.exports.start returned.",
        new JsonObject { ["id"] = String("The job id photos.exports.start returned.") },
        new[] { "id" },
        ExportAsync,
        ExportsTag,
        ExportStatusOutputSchema());
  }

  private IEnumerable<PhotoCapability> ExportWrites()
  {
    var start = ExportFields();
    start["dryRun"] = new JsonObject { ["type"] = "boolean", ["description"] = "Run the preview and write nothing." };
    start["idempotencyKey"] = String("A repeat with the same key and input returns the first job and starts nothing.");
    yield return new PhotoCapability(
        "photos.exports.start",
        "Start an export",
        "Write copies of the photos of albums, of a view or of a list of photos to a folder. The engine writes in the background: follow it with photos.exports.get. albums takes album names or ids. dryRun runs the preview and writes nothing.",
        start,
        new[] { "folder" },
        StartExportAsync,
        PhotoPermissionGroup.Export,
        ExportsTag,
        ExportStartOutputSchema()) { Write = true };
  }

  /// <summary>The input fields an export preview and an export start share.</summary>
  private static JsonObject ExportFields() => new()
  {
    ["folder"] = String("The absolute path of the folder to write to, on the computer the library is on. It can be a network folder."),
    ["target"] = new JsonObject
    {
      ["type"] = "string",
      ["enum"] = new JsonArray(ExportTargets.All.Select(target => (JsonNode)target.Id).ToArray()),
      ["description"] = ExportTargetDescription(),
    },
    ["albums"] = new JsonObject { ["type"] = "array", ["items"] = String("An album name or id."), ["minItems"] = 1, ["description"] = "Album names or ids. The export holds the photos of all of them, each photo once." },
    ["view"] = new JsonObject { ["type"] = "object", ["description"] = "A view of the library, as POST /api/app/query takes it: { selections, scope, search }. {} is every photo the Library shows." },
    ["photos"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["minItems"] = 1, ["maxItems"] = MostExportPhotos, ["description"] = "Photo ids (minnex_item_...)." },
    ["layout"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(ExportSettings.SourceFoldersLayout, ExportSettings.AlbumsLayout, ExportSettings.TemplateLayout), ["description"] = "How the folders are made. Defaults to source_folders unless the chosen target defines a layout default. source_folders: each photo goes into the folder it has in the library. albums: each album is a folder, inside the folders of its album folders; a photo goes into the folders of the albums that hold it, and a photo in no album into the export folder itself. template: folders and file names come from folderTemplate and fileNameTemplate." },
    ["albumCopies"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(ExportSettings.EachAlbum, ExportSettings.Once), ["description"] = "With the layout albums: each_album writes the files of a photo that is in several albums in each album folder; once writes them once, in the folder of its first album, with the album list albums.json for the export." },
    ["folderTemplate"] = new JsonObject { ["type"] = "string", ["maxLength"] = 300, ["description"] = $"Folders made from fields of the photo, separated by /, for example {{place_country}}/{{place_town}}/. The fields are: {ExportTemplateFields.Listed}." },
    ["fileNameTemplate"] = new JsonObject { ["type"] = "string", ["maxLength"] = 300, ["description"] = "The file name without its extension, made from fields of the photo, for example {source_folder}_{file_name}. Each file keeps its own extension." },
    ["sidecar"] = new JsonObject
    {
      ["type"] = "string",
      ["enum"] = new JsonArray(ExportSettings.SidecarKinds.Select(kind => (JsonNode)kind).ToArray()),
      ["description"] = "The kind of sidecar file written beside each exported file: xmp (<name>.<ext>.xmp). When it is not given: the sidecar of the target, else xmp.",
    },
    ["includeHidden"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the hidden photos (the Sensitive choice Hide). Default false. Only with albums or view." },
    ["includeBlurred"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the photos the Library shows blurred. Default true. Only with albums or view." },
    ["includeSensitive"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include the photos the sensitivity setting hides (flagged photos while the setting of flagged photos is hide). Default false. Only with albums or view." },
    ["embedMetadataInFiles"] = new JsonObject { ["type"] = "boolean", ["description"] = "Write merged metadata into writable non-RAW exported files. Default false: exported files stay byte-identical and metadata is written to XMP sidecars only." },
    ["includeCompanionRaw"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include companion RAW files of RAW+JPEG pairs alongside the visual copy. Default false." },
    ["editedVersions"] = new JsonObject { ["type"] = "boolean", ["description"] = "Also write the edited versions of each photo: the edits made in Photos, the files marked as an edit, and the files their metadata states are edited versions. Each goes in the folder of the photo's file, under the photo's name; a second file with that name gets a short suffix. Default true." },
    ["aiValues"] = new JsonObject { ["type"] = "boolean", ["description"] = "Write the AI keywords into the files and their sidecars. Default true; false leaves them out." },
    ["allRegions"] = new JsonObject { ["type"] = "boolean", ["description"] = "Also write the face and pet regions that name no one. Default false: only the regions of named persons and pets." },
  };

  private async Task<JsonObject> PreviewExportAsync(JsonObject arguments, CancellationToken token)
  {
    var limit = Limit(arguments);
    var (previewId, offset) = Optional(arguments, "cursor") is { } cursor ? PreviewCursor(cursor) : (null, 0L);
    var body = await ExportBodyAsync(arguments, token).ConfigureAwait(false);
    JsonNode? totals = null;
    JsonNode page;
    if (previewId is null)
    {
      totals = await PostAsync("/api/app/exports/preview", body, token).ConfigureAwait(false);
      previewId = totals["previewId"]!.GetValue<string>();
      page = await PreviewPageAsync(previewId, offset, limit, token).ConfigureAwait(false);
    }
    else
    {
      try
      {
        page = await PreviewPageAsync(previewId, offset, limit, token).ConfigureAwait(false);
      }
      catch (CapabilityProblem problem) when (problem.Code == "not_found")
      {
        // The engine keeps a plan for a while only: the same input is planned again and read at the same place.
        totals = await PostAsync("/api/app/exports/preview", body, token).ConfigureAwait(false);
        previewId = totals["previewId"]!.GetValue<string>();
        page = await PreviewPageAsync(previewId, offset, limit, token).ConfigureAwait(false);
      }
    }

    var rows = page["rows"] as JsonArray ?? new JsonArray();
    var files = totals?["files"]?.GetValue<long>() ?? page["page"]?["total"]?.GetValue<long>() ?? 0;
    var end = offset + rows.Count;
    var items = rows.OfType<JsonObject>().Select(row => (JsonNode)new JsonObject
    {
      ["id"] = row["minnexItemId"]?.DeepClone(),
      ["role"] = row["role"]?.DeepClone(),
      ["folder"] = row["folder"]?.DeepClone(),
      ["name"] = row["name"]?.DeepClone(),
      ["bytes"] = row["bytes"]?.DeepClone(),
      ["suffixed"] = row["suffixed"]?.DeepClone(),
    }).ToArray();
    return Content(new JsonObject
    {
      ["photos"] = totals?["items"]?.DeepClone(),
      ["files"] = files,
      ["bytes"] = totals?["bytes"]?.DeepClone(),
      ["items"] = new JsonArray(items),
      ["next"] = rows.Count > 0 && end < files ? $"{previewId}:{end.ToString(CultureInfo.InvariantCulture)}" : null,
      ["albumList"] = totals?["albumList"]?.DeepClone(),
      ["settings"] = totals?["settings"]?.DeepClone(),
    });
  }

  private async Task<JsonNode> PreviewPageAsync(string previewId, long offset, int limit, CancellationToken token) =>
      await GetAsync($"/api/app/exports/preview/{Uri.EscapeDataString(previewId)}/files?offset={offset.ToString(CultureInfo.InvariantCulture)}&limit={limit.ToString(CultureInfo.InvariantCulture)}", token).ConfigureAwait(false);

  /// <summary>The plan and the place of a cursor of a preview: <c>&lt;previewId&gt;:&lt;offset&gt;</c>.</summary>
  private static (string PreviewId, long Offset) PreviewCursor(string cursor)
  {
    var colon = cursor.LastIndexOf(':');
    if (colon > 0 && long.TryParse(cursor.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
    {
      return (cursor[..colon], offset);
    }

    throw new CapabilityProblem("cursor is not a cursor from this list.", field: "cursor");
  }

  private async Task<JsonObject> StartExportAsync(JsonObject arguments, CancellationToken token)
  {
    var body = await ExportBodyAsync(arguments, token).ConfigureAwait(false);
    var folder = body["folder"]!.GetValue<string>();
    if (arguments["dryRun"]?.GetValueKind() == JsonValueKind.True)
    {
      var preview = await PostAsync("/api/app/exports/preview", body, token).ConfigureAwait(false);
      var photos = preview["items"]!.GetValue<long>();
      var files = preview["files"]!.GetValue<long>();
      var bytes = preview["bytes"]!.GetValue<long>();
      return new JsonObject
      {
        ["changeId"] = null,
        ["summary"] = $"An export to {folder} would write {Counted(photos, "photo")} in {Counted(files, "file")} ({bytes.ToString(CultureInfo.InvariantCulture)} bytes).",
        ["photos"] = photos,
        ["files"] = files,
        ["bytes"] = bytes,
        ["settings"] = preview["settings"]?.DeepClone(),
      };
    }

    if (Optional(arguments, "idempotencyKey") is { } key)
    {
      // Only a start that worked is kept, and the work is the engine's, not the first caller's.
      var entry = $"{key}\n{body.ToJsonString()}";
      var first = startedExports.GetOrAdd(entry, _ => new Lazy<Task<JsonObject>>(() => StartExportOnceAsync(body, folder, CancellationToken.None)));
      try
      {
        return (JsonObject)(await first.Value.ConfigureAwait(false)).DeepClone();
      }
      catch (CapabilityProblem)
      {
        startedExports.TryRemove(entry, out _);
        throw;
      }
    }

    return await StartExportOnceAsync(body, folder, token).ConfigureAwait(false);
  }

  private async Task<JsonObject> StartExportOnceAsync(JsonObject body, string folder, CancellationToken token)
  {
    var started = await PostAsync("/api/app/exports", body, token).ConfigureAwait(false);
    var jobId = started["jobId"]!.GetValue<string>();
    return new JsonObject
    {
      ["changeId"] = jobId,
      ["summary"] = $"Exporting {Counted(started["items"]!.GetValue<long>(), "photo")} to {folder}: job {jobId}.",
      ["settings"] = started["settings"]?.DeepClone(),
    };
  }

  /// <summary>
  /// The body of an export for the engine, from the input: the one scope (albums as ids, each once), the folder, the
  /// layout, albumCopies when given and each option given. The checks of the input come first, so a wrong input names its field; the engine
  /// checks the options.
  /// </summary>
  private async Task<JsonObject> ExportBodyAsync(JsonObject arguments, CancellationToken token)
  {
    var given = ExportScopes.Where(name => arguments[name] is not null).ToArray();
    if (given.Length != 1)
    {
      throw new CapabilityProblem("Give exactly one of albums, view or photos.", field: given.Length > 1 ? given[1] : "albums");
    }

    var folder = Optional(arguments, "folder");
    if (folder is null || !Path.IsPathFullyQualified(folder))
    {
      throw new CapabilityProblem(FolderNotAbsolute, field: "folder");
    }

    var body = new JsonObject();
    switch (given[0])
    {
      case "albums":
        body["albums"] = await AlbumIdsAsync(arguments["albums"]!.AsArray(), token).ConfigureAwait(false);
        break;
      case "view":
        body["view"] = arguments["view"]!.DeepClone();
        break;
      default:
        var photos = Texts(arguments["photos"]!.AsArray(), "photos", "photos is a list of photo ids.");
        if (photos.Count > MostExportPhotos)
        {
          throw new CapabilityProblem($"photos holds at most {MostExportPhotos.ToString("N0", CultureInfo.InvariantCulture)} photo ids.", field: "photos");
        }

        body["photos"] = new JsonArray(photos.Select(id => (JsonNode)id).ToArray());
        break;
    }

    body["folder"] = folder;
    if (arguments["target"] is { } target)
    {
      body["target"] = target.DeepClone();
    }

    if (arguments["layout"] is { } layout)
    {
      body["layout"] = layout.DeepClone();
    }

    if (arguments["albumCopies"] is { } albumCopies)
    {
      body["albumCopies"] = albumCopies.DeepClone();
    }

    if (arguments["folderTemplate"] is { } folderTemplate)
    {
      body["folderTemplate"] = folderTemplate.DeepClone();
    }

    if (arguments["fileNameTemplate"] is { } fileNameTemplate)
    {
      body["fileNameTemplate"] = fileNameTemplate.DeepClone();
    }

    if (arguments["sidecar"] is { } sidecar)
    {
      body["sidecar"] = sidecar.DeepClone();
    }

    foreach (var option in ExportOptions)
    {
      if (arguments[option] is { } value)
      {
        body[option] = value.DeepClone();
      }
    }

    return body;
  }

  /// <summary>
  /// The ids of albums given by id or by name: an album's own id, else the one album whose whole name it is, in any
  /// letter case. Each id once, in the order given.
  /// </summary>
  private async Task<JsonArray> AlbumIdsAsync(JsonArray values, CancellationToken token)
  {
    var wanted = Texts(values, "albums", "albums is a list of names or ids.");
    var albums = ((await GetAsync("/api/app/albums", token).ConfigureAwait(false))["albums"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var ids = new List<string>();
    foreach (var value in wanted)
    {
      var id = albums.Any(album => album["id"]?.GetValue<string>() == value) ? value : AlbumNamed(albums, value);
      if (!ids.Contains(id, StringComparer.Ordinal))
      {
        ids.Add(id);
      }
    }

    return new JsonArray(ids.Select(id => (JsonNode)id).ToArray());
  }

  private static string AlbumNamed(IReadOnlyList<JsonObject> albums, string name)
  {
    var named = albums.Where(album => album["name"]?.GetValueKind() == JsonValueKind.String && string.Equals(album["name"]!.GetValue<string>(), name, StringComparison.CurrentCultureIgnoreCase)).ToList();
    return named.Count switch
    {
      1 => named[0]["id"]!.GetValue<string>(),
      0 => throw new CapabilityProblem($"The library has no album called '{name}'.", "not_found", "albums"),
      _ => throw new CapabilityProblem(
          $"{named.Count.ToString(CultureInfo.InvariantCulture)} albums are called '{name}'. Give the id.",
          field: "albums",
          hint: string.Join("; ", named.Take(MostAlbumsNamed).Select(album => $"{album["name"]!.GetValue<string>()} ({album["id"]!.GetValue<string>()})"))),
    };
  }

  /// <summary>The entries of a list that must all be text, with at least one.</summary>
  private static List<string> Texts(JsonArray values, string field, string message)
  {
    var texts = values.Select(value => value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Length > 0
        ? text.GetValue<string>()
        : throw new CapabilityProblem(message, field: field)).ToList();
    return texts.Count > 0 ? texts : throw new CapabilityProblem(message, field: field);
  }

  private async Task<JsonObject> ExportAsync(JsonObject arguments, CancellationToken token)
  {
    var export = await GetAsync($"/api/app/exports/{Uri.EscapeDataString(Required(arguments, "id"))}", token).ConfigureAwait(false);
    var counts = export["counts"];
    var failures = (export["failed"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Take(MostReportEntries).Select(failure => (JsonNode)new JsonObject
    {
      ["photo"] = failure["minnexItemId"]?.DeepClone(),
      ["message"] = failure["message"]?.DeepClone(),
      ["files"] = new JsonArray((failure["files"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
          .Select(file => (JsonNode)new JsonObject { ["folder"] = file["folder"]?.DeepClone(), ["name"] = file["name"]?.DeepClone() }).ToArray()),
    }).ToArray();
    var notExported = (export["notExported"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Take(MostReportEntries).Select(entry => (JsonNode)new JsonObject
    {
      ["photo"] = entry["minnexItemId"]?.DeepClone(),
      ["path"] = entry["path"]?.DeepClone(),
    }).ToArray();
    return new JsonObject
    {
      ["id"] = export["jobId"]?.DeepClone(),
      ["state"] = export["state"]?.DeepClone(),
      ["folder"] = export["targetFolder"]?.DeepClone(),
      ["target"] = export["settings"]?["target"]?.DeepClone(),
      ["photos"] = counts?["items"]?.DeepClone(),
      ["files"] = counts?["files"]?.DeepClone(),
      ["written"] = counts?["written"]?.DeepClone(),
      ["notWritten"] = counts?["notWritten"]?.DeepClone(),
      ["failures"] = new JsonArray(failures),
      ["notExported"] = new JsonArray(notExported),
    };
  }

  private static string Counted(long count, string one) => $"{count.ToString("N0", CultureInfo.InvariantCulture)} {one}{(count == 1 ? string.Empty : "s")}";

  /// <summary>Builds the target field description from <see cref="ExportTargets.All"/>.</summary>
  private static string ExportTargetDescription()
  {
    var listed = string.Join(", ", ExportTargets.All.Select(target => $"{target.Id} ({target.Name})"));
    var withDefaults = ExportTargets.All
        .Where(target => target.Defaults.Count > 0)
        .Select(target => $"{target.Id} sets {string.Join(", ", target.Defaults.Select(entry => $"{entry.Key} {entry.Value}"))} when they are not given.");
    return $"Optional target application preset: {listed}. {string.Join(" ", withDefaults)} A setting that is given is used as given.";
  }
}
