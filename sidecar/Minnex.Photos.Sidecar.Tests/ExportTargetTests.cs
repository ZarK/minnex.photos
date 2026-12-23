using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Unit tests for export target presets and <see cref="ExportSettings.Parse"/>: target presets are optional, unknown
/// or non-string targets are refused, target defaults fill unset settings without overriding explicit caller values,
/// unset layout falls back to source_folders, and PublicSettings omits scope keys.
/// </summary>
internal static class ExportTargetTests
{
  private static readonly string Folder = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-target-tests");

  public static void Run()
  {
    TargetIsOptionalAndValidated();
    OsxphotosFillsLayoutAndAlbumCopies();
    GivenSettingIsKept();
    TargetWithoutDefaultsUsesSourceFoldersAndRequiresAlbumCopiesForAlbums();
    EveryTargetParsesInSpecOrder();
    Console.WriteLine("  Export target presets: optional target validation, osxphotos defaults, explicit overrides, source_folders fallback, and spec target order.");
  }

  private static void TargetIsOptionalAndValidated()
  {
    // Omitting target or sending target: null is valid and defaults layout to source_folders.
    var omitted = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder });
    Require(omitted.Target is null && omitted.Layout == ExportSettings.SourceFoldersLayout && omitted.AlbumCopies is null,
        $"Omitted target parses with null Target and source_folders layout: {omitted.Stored}.");
    var omittedPublic = omitted.PublicSettings();
    Require(!omittedPublic.ContainsKey("target") && omittedPublic["layout"]?.GetValue<string>() == ExportSettings.SourceFoldersLayout
        && !omittedPublic.ContainsKey("view") && !omittedPublic.ContainsKey("albums") && !omittedPublic.ContainsKey("photos"),
        $"Omitted target PublicSettings omits target and scope keys: {omittedPublic.ToJsonString()}.");

    var explicitNull = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = null });
    Require(explicitNull.Target is null && explicitNull.Layout == ExportSettings.SourceFoldersLayout && !explicitNull.PublicSettings().ContainsKey("target"),
        $"Null target parses as unset without keeping target in Stored: {explicitNull.Stored}.");

    // Non-string or unknown target ids are refused with field target.
    const string ExpectedMessage = "target must be one of apple_photos, apple_photos_osxphotos, google_photos, lightroom, generic.";
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = 3 }, "target", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "lightroom_classic" }, "target", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "" }, "target", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "Generic" }, "target", ExpectedMessage);

    // Folder validation runs before target validation.
    Refused(new JsonObject { ["view"] = new JsonObject(), ["target"] = "lightroom_classic" }, "folder", "folder is required: the absolute path of the target folder.");
  }

  private static void OsxphotosFillsLayoutAndAlbumCopies()
  {
    var parsed = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "apple_photos_osxphotos" });
    Require(parsed.Target == "apple_photos_osxphotos" && parsed.Layout == ExportSettings.AlbumsLayout && parsed.AlbumCopies == ExportSettings.EachAlbum,
        $"apple_photos_osxphotos fills albums and each_album: {parsed.Stored}.");
    var stored = JsonNode.Parse(parsed.Stored)!.AsObject();
    Require(stored["target"]?.GetValue<string>() == "apple_photos_osxphotos"
        && stored["layout"]?.GetValue<string>() == ExportSettings.AlbumsLayout
        && stored["albumCopies"]?.GetValue<string>() == ExportSettings.EachAlbum,
        $"Stored settings persist filled defaults: {parsed.Stored}.");
    var pub = parsed.PublicSettings();
    Require(pub["target"]?.GetValue<string>() == "apple_photos_osxphotos"
        && pub["layout"]?.GetValue<string>() == ExportSettings.AlbumsLayout
        && pub["albumCopies"]?.GetValue<string>() == ExportSettings.EachAlbum
        && !pub.ContainsKey("view"),
        $"PublicSettings includes effective target/layout/albumCopies without scope: {pub.ToJsonString()}.");

    // Null layout and null albumCopies are treated as unset and filled by target defaults.
    var withNulls = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "apple_photos_osxphotos", ["layout"] = null, ["albumCopies"] = null });
    Require(withNulls.Layout == ExportSettings.AlbumsLayout && withNulls.AlbumCopies == ExportSettings.EachAlbum,
        $"Null layout/albumCopies take apple_photos_osxphotos defaults: {withNulls.Stored}.");
  }

  private static void GivenSettingIsKept()
  {
    // Explicit layout source_folders overrides osxphotos default and does not apply albumCopies.
    var sourceFolders = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "apple_photos_osxphotos", ["layout"] = ExportSettings.SourceFoldersLayout });
    Require(sourceFolders.Layout == ExportSettings.SourceFoldersLayout && sourceFolders.AlbumCopies is null,
        $"Explicit source_folders overrides osxphotos default: {sourceFolders.Stored}.");
    var sourcePublic = sourceFolders.PublicSettings();
    Require(sourcePublic["target"]?.GetValue<string>() == "apple_photos_osxphotos"
        && sourcePublic["layout"]?.GetValue<string>() == ExportSettings.SourceFoldersLayout
        && !sourcePublic.ContainsKey("albumCopies"),
        $"Explicit source_folders with osxphotos omits albumCopies: {sourcePublic.ToJsonString()}.");

    // Explicit albumCopies with source_folders is still refused.
    Refused(
        new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "apple_photos_osxphotos", ["layout"] = ExportSettings.SourceFoldersLayout, ["albumCopies"] = ExportSettings.Once },
        "albumCopies",
        "albumCopies is a setting of the layout albums only.");

    // Explicit albumCopies once overrides osxphotos each_album default (both with explicit and defaulted layout).
    var explicitOnce = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "apple_photos_osxphotos", ["layout"] = ExportSettings.AlbumsLayout, ["albumCopies"] = ExportSettings.Once });
    Require(explicitOnce.Layout == ExportSettings.AlbumsLayout && explicitOnce.AlbumCopies == ExportSettings.Once,
        $"Explicit albumCopies once is kept: {explicitOnce.Stored}.");
    var defaultedLayoutExplicitOnce = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "apple_photos_osxphotos", ["albumCopies"] = ExportSettings.Once });
    Require(defaultedLayoutExplicitOnce.Layout == ExportSettings.AlbumsLayout && defaultedLayoutExplicitOnce.AlbumCopies == ExportSettings.Once,
        $"Defaulted layout albums keeps explicit albumCopies once: {defaultedLayoutExplicitOnce.Stored}.");
  }

  private static void TargetWithoutDefaultsUsesSourceFoldersAndRequiresAlbumCopiesForAlbums()
  {
    var generic = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "generic" });
    Require(generic.Target == "generic" && generic.Layout == ExportSettings.SourceFoldersLayout && generic.AlbumCopies is null,
        $"generic without layout defaults to source_folders: {generic.Stored}.");
    Require(!generic.PublicSettings().ContainsKey("albumCopies"), $"generic PublicSettings has no albumCopies: {generic.PublicSettings().ToJsonString()}.");

    // Invalid explicit layout is still refused.
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "generic", ["layout"] = "folders" }, "layout", "layout must be source_folders, albums or template.");
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["layout"] = 42 }, "layout", "layout must be source_folders, albums or template.");

    // Albums layout without albumCopies for generic (or omitted target) is refused.
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = "generic", ["layout"] = ExportSettings.AlbumsLayout }, "albumCopies", "albumCopies is required with the layout albums: each_album or once.");
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["layout"] = ExportSettings.AlbumsLayout }, "albumCopies", "albumCopies is required with the layout albums: each_album or once.");
  }

  private static void EveryTargetParsesInSpecOrder()
  {
    var expectedIds = new[] { "apple_photos", "apple_photos_osxphotos", "google_photos", "lightroom", "generic" };
    var expectedNames = new[]
    {
      "Apple Photos",
      "Apple Photos through osxphotos import",
      "Google Photos",
      "Lightroom or a similar application",
      "Generic",
    };
    Require(ExportTargets.All.Select(target => target.Id).SequenceEqual(expectedIds),
        $"ExportTargets.All ids match spec order: {string.Join(", ", ExportTargets.All.Select(target => target.Id))}.");
    Require(ExportTargets.All.Select(target => target.Name).SequenceEqual(expectedNames),
        $"ExportTargets.All names match spec: {string.Join(", ", ExportTargets.All.Select(target => target.Name))}.");
    Require(ExportTargets.Find("Generic") is null, "ExportTargets.Find uses ordinal case-sensitive matching.");

    foreach (var target in ExportTargets.All)
    {
      var parsed = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = Folder, ["target"] = target.Id, ["layout"] = ExportSettings.SourceFoldersLayout });
      Require(parsed.Target == target.Id && parsed.Layout == ExportSettings.SourceFoldersLayout,
          $"Target {target.Id} parses with source_folders: {parsed.Stored}.");
    }
  }

  private static ExportSettings Parse(JsonObject body)
  {
    using var doc = JsonDocument.Parse(body.ToJsonString());
    return ExportSettings.Parse(doc.RootElement);
  }

  private static void Refused(JsonObject body, string field, string message)
  {
    try
    {
      Parse(body);
      throw new InvalidOperationException($"Expected refusal on {field} for {body.ToJsonString()}.");
    }
    catch (ExportRefusedException ex)
    {
      Require(ex.Status == 400 && ex.Code == "VALIDATION_ERROR" && ex.Field == field && ex.Message == message,
          $"Expected 400 VALIDATION_ERROR {field} '{message}' for {body.ToJsonString()}; got {ex.Status} {ex.Code} {ex.Field} '{ex.Message}'.");
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
