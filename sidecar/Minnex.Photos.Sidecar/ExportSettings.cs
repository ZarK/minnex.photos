using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Why an export cannot start or be previewed: the status and code of the answer, its message, and the field of the
/// request it names when it names one.
/// </summary>
internal sealed class ExportRefusedException : Exception
{
  public ExportRefusedException(int status, string code, string message, string? field = null)
      : base(message)
  {
    Status = status;
    Code = code;
    Field = field;
  }

  public int Status { get; }

  public string Code { get; }

  public string? Field { get; }

  public static ExportRefusedException Invalid(string field, string message) =>
      new(StatusCodes.Status400BadRequest, "VALIDATION_ERROR", message, field);
}

/// <summary>
/// The request body of an export and of its preview: exactly one scope (the photos of albums, of a view query, or a
/// selection of photos), the absolute target folder, an optional target application preset, the layout of the folders
/// in it (defaulting to the target's default or <see cref="SourceFoldersLayout"/>), with the album layout what is done
/// with a photo in several albums, and for albums and a view which photos the gallery keeps out or blurs are in it.
/// </summary>
/// <param name="Albums">The album ids, each once, in the order given; null when the scope is not albums.</param>
/// <param name="View">A view query as <c>POST /api/app/query</c> takes it; null when the scope is not a view.</param>
/// <param name="Photos">The minnex item ids in the order given; null when the scope is not a selection.</param>
/// <param name="Folder">The target folder as stored: a full path without a separator at its end.</param>
/// <param name="IncludeHidden">Whether the hidden photos (the Sensitive choice Hide) are in it; false by default.</param>
/// <param name="IncludeBlurred">Whether the photos the Library shows blurred are in it; true by default.</param>
/// <param name="IncludeSensitive">Whether the photos the sensitivity setting hides are in it; false by default.</param>
/// <param name="Stored">The request body with <c>folder</c> as stored, kept with the export.</param>
/// <param name="AlbumCopies">
/// With <see cref="AlbumsLayout"/>: <see cref="EachAlbum"/> or <see cref="Once"/>; null with another layout.
/// </param>
/// <param name="IncludeExcluded">Whether excluded minnex items are in it; false by default.</param>
/// <param name="EmbedMetadataInFiles">Whether merged metadata is written into writable non-RAW exported files; false by default.</param>
/// <param name="IncludeCompanionRaw">Whether companion RAW files of RAW+JPEG pairs are exported alongside the visual copy; false by default.</param>
/// <param name="FolderTemplate">With <see cref="TemplateLayout"/>: the parsed folder template; null with another layout.</param>
/// <param name="FileNameTemplate">With <see cref="TemplateLayout"/>: the parsed file-name template; null with another layout.</param>
/// <param name="EditedVersions">Whether stored edited versions of each photo are written alongside its visual file; true by default.</param>
/// <param name="AiValues">Whether AI keywords are written into exported files and their sidecars; true by default.</param>
/// <param name="AllRegions">Whether unnamed face and pet regions are written alongside named regions; false by default.</param>
/// <param name="Target">Optional target application preset identifier; null when no preset was chosen.</param>
/// <param name="Sidecar">Optional sidecar kind identifier (<see cref="XmpSidecar"/>); null when unset and not defaulted by the target.</param>
internal sealed record ExportSettings(
    IReadOnlyList<string>? Albums,
    JsonElement? View,
    IReadOnlyList<string>? Photos,
    string Folder,
    string Layout,
    bool IncludeHidden,
    bool IncludeBlurred,
    bool IncludeSensitive,
    string Stored,
    string? AlbumCopies = null,
    bool IncludeExcluded = false,
    bool EmbedMetadataInFiles = false,
    bool IncludeCompanionRaw = false,
    ExportTemplate? FolderTemplate = null,
    ExportTemplate? FileNameTemplate = null,
    bool EditedVersions = true,
    bool AiValues = true,
    bool AllRegions = false,
    string? Target = null,
    string? Sidecar = null)
{
  /// <summary>Each photo in its own folder, as the library holds it.</summary>
  public const string SourceFoldersLayout = "source_folders";

  /// <summary>Each album a folder, inside the folders of its album folders; a photo in the folders of its albums.</summary>
  public const string AlbumsLayout = "albums";

  /// <summary>The folder path and the file name come from templates of the photo's stored values.</summary>
  public const string TemplateLayout = "template";

  /// <summary>The files of a photo in several albums are written in each of its album folders.</summary>
  public const string EachAlbum = "each_album";

  /// <summary>The files of a photo in several albums are written once, and its albums are in the album list of the export.</summary>
  public const string Once = "once";

  /// <summary>An XMP sidecar named <c>&lt;exported file name&gt;.xmp</c> beside each exported file.</summary>
  public const string XmpSidecar = "xmp";

  /// <summary>The sidecar kind identifiers supported by export.</summary>
  public static readonly string[] SidecarKinds = { XmpSidecar };

  private static readonly string[] Fields =
  {
    "albums",
    "view",
    "photos",
    "folder",
    "target",
    "layout",
    "albumCopies",
    "folderTemplate",
    "fileNameTemplate",
    "sidecar",
    "includeExcluded",
    "includeHidden",
    "includeBlurred",
    "includeSensitive",
    "embedMetadataInFiles",
    "includeCompanionRaw",
    "editedVersions",
    "aiValues",
    "allRegions",
  };

  /// <summary>The field that names the scope, for an answer about the scope as a whole.</summary>
  public string ScopeField => Albums is not null ? "albums" : View is not null ? "view" : "photos";

  /// <summary>The effective settings this export runs with, without the scope fields.</summary>
  public JsonObject PublicSettings()
  {
    var copy = JsonNode.Parse(Stored)!.AsObject();
    copy.Remove("albums");
    copy.Remove("view");
    copy.Remove("photos");
    return copy;
  }

  /// <summary>
  /// Checks a request body in the order of the answers: the body, its fields, the scope, the folder, the optional
  /// target preset, the layout, albumCopies, templates, and options.
  /// </summary>
  public static ExportSettings Parse(JsonElement body)
  {
    if (body.ValueKind != JsonValueKind.Object)
    {
      throw ExportRefusedException.Invalid("body", "The body must be JSON.");
    }

    foreach (var property in body.EnumerateObject())
    {
      if (!Fields.Contains(property.Name, StringComparer.Ordinal))
      {
        throw ExportRefusedException.Invalid(property.Name, $"'{property.Name}' is not a setting of an export.");
      }
    }

    var albums = Ids(body, "albums", "albums must be a list of album ids.");
    var view = body.TryGetProperty("view", out var viewElement) && viewElement.ValueKind != JsonValueKind.Null ? viewElement.Clone() : (JsonElement?)null;
    var photos = Ids(body, "photos", "photos must be a list of photo ids.");
    if ((albums is null ? 0 : 1) + (view is null ? 0 : 1) + (photos is null ? 0 : 1) != 1)
    {
      throw ExportRefusedException.Invalid("scope", "Give one of albums, view and photos.");
    }

    const string FolderRequired = "folder is required: the absolute path of the target folder.";
    var folder = body.TryGetProperty("folder", out var folderElement) && folderElement.ValueKind == JsonValueKind.String ? folderElement.GetString() : null;
    if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder))
    {
      throw ExportRefusedException.Invalid("folder", FolderRequired);
    }

    string stored;
    try
    {
      stored = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
      throw ExportRefusedException.Invalid("folder", FolderRequired);
    }

    ExportTarget? target = null;
    if (body.TryGetProperty("target", out var targetElement) && targetElement.ValueKind != JsonValueKind.Null)
    {
      target = targetElement.ValueKind == JsonValueKind.String ? ExportTargets.Find(targetElement.GetString()!) : null;
      if (target is null)
      {
        throw ExportRefusedException.Invalid("target", $"target must be one of {string.Join(", ", ExportTargets.All.Select(entry => entry.Id))}.");
      }
    }

    string? layout;
    if (body.TryGetProperty("layout", out var layoutElement) && layoutElement.ValueKind != JsonValueKind.Null)
    {
      layout = layoutElement.ValueKind == JsonValueKind.String ? layoutElement.GetString() : null;
    }
    else
    {
      layout = TargetDefault(target, "layout") ?? SourceFoldersLayout;
    }

    if (layout is not (SourceFoldersLayout or AlbumsLayout or TemplateLayout))
    {
      throw ExportRefusedException.Invalid("layout", $"layout must be {SourceFoldersLayout}, {AlbumsLayout} or {TemplateLayout}.");
    }

    var albumCopies = AlbumCopiesOf(body, layout, target);
    var folderTemplate = TemplateOf(body, layout, "folderTemplate", fileName: false);
    var fileNameTemplate = TemplateOf(body, layout, "fileNameTemplate", fileName: true);
    var sidecar = SidecarOf(body, target);

    var includeExcluded = Option(body, "includeExcluded", false, photos is not null);
    var includeHidden = Option(body, "includeHidden", false, photos is not null);
    var includeBlurred = Option(body, "includeBlurred", true, photos is not null);
    var includeSensitive = Option(body, "includeSensitive", false, photos is not null);
    var embedMetadataInFiles = Flag(body, "embedMetadataInFiles", false);
    var includeCompanionRaw = Flag(body, "includeCompanionRaw", false);
    var editedVersions = Flag(body, "editedVersions", true);
    var aiValues = Flag(body, "aiValues", true);
    var allRegions = Flag(body, "allRegions", false);

    var settings = JsonNode.Parse(body.GetRawText())!.AsObject();
    settings["folder"] = stored;
    if (target is not null)
    {
      settings["target"] = target.Id;
      foreach (var entry in target.Defaults)
      {
        if (entry.Key == "albumCopies" && layout != AlbumsLayout)
        {
          continue;
        }

        if (!settings.TryGetPropertyValue(entry.Key, out var existing) || existing is null)
        {
          settings[entry.Key] = entry.Value;
        }
      }
    }
    else
    {
      settings.Remove("target");
    }

    settings["layout"] = layout;
    if (albumCopies is not null)
    {
      settings["albumCopies"] = albumCopies;
    }
    else
    {
      settings.Remove("albumCopies");
    }

    if (sidecar is not null)
    {
      settings["sidecar"] = sidecar;
    }
    else
    {
      settings.Remove("sidecar");
    }

    settings["embedMetadataInFiles"] = embedMetadataInFiles;
    settings["includeCompanionRaw"] = includeCompanionRaw;
    settings["editedVersions"] = editedVersions;
    settings["aiValues"] = aiValues;
    settings["allRegions"] = allRegions;
    if (photos is null)
    {
      // Kept as used, also when not given, so the export says what it held.
      settings["includeExcluded"] = includeExcluded;
      settings["includeHidden"] = includeHidden;
      settings["includeBlurred"] = includeBlurred;
      settings["includeSensitive"] = includeSensitive;
    }
    else
    {
      settings.Remove("includeExcluded");
      settings.Remove("includeHidden");
      settings.Remove("includeBlurred");
      settings.Remove("includeSensitive");
    }

    return new ExportSettings(
        albums?.Distinct(StringComparer.Ordinal).ToArray(),
        view,
        photos,
        stored,
        layout,
        includeHidden,
        includeBlurred,
        includeSensitive,
        settings.ToJsonString(),
        albumCopies,
        includeExcluded,
        embedMetadataInFiles,
        includeCompanionRaw,
        folderTemplate,
        fileNameTemplate,
        editedVersions,
        aiValues,
        allRegions,
        target?.Id,
        sidecar);
  }

  /// <summary>The sidecar kind written beside each exported file: from the request or the target default, else null.</summary>
  private static string? SidecarOf(JsonElement body, ExportTarget? target)
  {
    if (!body.TryGetProperty("sidecar", out var element) || element.ValueKind == JsonValueKind.Null)
    {
      return TargetDefault(target, "sidecar");
    }

    var value = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    return value is not null && SidecarKinds.Contains(value, StringComparer.Ordinal)
        ? value
        : throw ExportRefusedException.Invalid("sidecar", $"sidecar must be {string.Join(", ", SidecarKinds)}.");
  }

  /// <summary>One template setting: required with the template layout, refused with another.</summary>
  private static ExportTemplate? TemplateOf(JsonElement body, string layout, string field, bool fileName)
  {
    var given = body.TryGetProperty(field, out var element) && element.ValueKind != JsonValueKind.Null;
    if (layout != TemplateLayout)
    {
      return given ? throw ExportRefusedException.Invalid(field, $"'{field}' is a setting of the layout {TemplateLayout} only.") : null;
    }

    if (!given || element.ValueKind != JsonValueKind.String)
    {
      throw ExportRefusedException.Invalid(field, $"{field} is required with the layout {TemplateLayout}.");
    }

    return ExportTemplate.Parse(element.GetString()!, field, fileName);
  }

  /// <summary>What is done with a photo in several albums: required with the album layout, refused with another.</summary>
  private static string? AlbumCopiesOf(JsonElement body, string layout, ExportTarget? target)
  {
    var given = body.TryGetProperty("albumCopies", out var element) && element.ValueKind != JsonValueKind.Null;
    if (layout != AlbumsLayout)
    {
      return given ? throw ExportRefusedException.Invalid("albumCopies", $"albumCopies is a setting of the layout {AlbumsLayout} only.") : null;
    }

    var value = given
        ? (element.ValueKind == JsonValueKind.String ? element.GetString() : null)
        : TargetDefault(target, "albumCopies");
    return value is EachAlbum or Once
        ? value
        : throw ExportRefusedException.Invalid("albumCopies", $"albumCopies is required with the layout {AlbumsLayout}: {EachAlbum} or {Once}.");
  }

  /// <summary>The default value a target preset defines for a setting, or null.</summary>
  private static string? TargetDefault(ExportTarget? target, string field)
  {
    if (target is null)
    {
      return null;
    }

    foreach (var entry in target.Defaults)
    {
      if (string.Equals(entry.Key, field, StringComparison.Ordinal))
      {
        return entry.Value;
      }
    }

    return null;
  }

  /// <summary>One boolean option that applies to every export scope: its default when absent or null, else true or false.</summary>
  private static bool Flag(JsonElement body, string field, bool fallback)
  {
    if (!body.TryGetProperty(field, out var element) || element.ValueKind == JsonValueKind.Null)
    {
      return fallback;
    }

    if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
    {
      throw ExportRefusedException.Invalid(field, $"{field} must be true or false.");
    }

    return element.GetBoolean();
  }

  /// <summary>
  /// One option of which photos are in the export: its default when it is absent or null, else true or false. A
  /// selection is exported as it is given, so with <c>photos</c> an option is refused.
  /// </summary>
  private static bool Option(JsonElement body, string field, bool fallback, bool selection)
  {
    if (!body.TryGetProperty(field, out var element) || element.ValueKind == JsonValueKind.Null)
    {
      return fallback;
    }

    if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
    {
      throw ExportRefusedException.Invalid(field, $"{field} must be true or false.");
    }

    if (selection)
    {
      throw ExportRefusedException.Invalid(field, $"{field} is for an export of albums or a view. A list of photos is exported as it is given.");
    }

    return element.GetBoolean();
  }

  /// <summary>A list of ids; null when it is not given or empty.</summary>
  private static IReadOnlyList<string>? Ids(JsonElement body, string field, string message)
  {
    if (!body.TryGetProperty(field, out var element) || element.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    if (element.ValueKind != JsonValueKind.Array)
    {
      throw ExportRefusedException.Invalid(field, message);
    }

    var ids = new List<string>(element.GetArrayLength());
    foreach (var item in element.EnumerateArray())
    {
      if (item.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(item.GetString()))
      {
        throw ExportRefusedException.Invalid(field, message);
      }

      ids.Add(item.GetString()!);
    }

    return ids.Count == 0 ? null : ids;
  }
}
