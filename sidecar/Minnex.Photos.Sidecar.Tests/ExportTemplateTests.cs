using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// Template parsing and settings validation for template exports: field names in specification order, literal and field
/// segments, refusals for unknown fields, unmatched braces, folder separators in file-name templates, dot or backslash
/// segments in folder templates, and template settings on non-template layouts.
/// </summary>
internal static class ExportTemplateTests
{
  public static void Run()
  {
    AllThirtyFieldsInOrder();
    ParseFieldsAndText();
    UnknownFieldRefused();
    BracesRefused();
    FileNameTemplateHasNoFolder();
    DotSegmentsRefused();
    TemplateWithOtherLayoutRefused();
    Console.WriteLine("  Export templates: 30 fields, segment parsing, unknown field, brace, separator, dot-segment, and layout refusals.");
  }

  private static void AllThirtyFieldsInOrder()
  {
    var expected = new[]
    {
      "year", "month", "day", "date", "time",
      "place_country", "place_country_code", "place_county", "place_town", "place_local", "place",
      "place_feature", "place_feature_kind",
      "album", "album_folder",
      "person", "keyword",
      "camera_make", "camera_model", "lens",
      "file_name", "file_ext", "folder", "source_folder",
      "title", "format", "kind", "width", "height", "duration",
    };
    Require(ExportTemplateFields.All.SequenceEqual(expected), $"Expected 30 fields in order, got {ExportTemplateFields.All.Count}: {ExportTemplateFields.Listed}.");
    var allTemplate = string.Join("_", expected.Select(name => $"{{{name}}}"));
    var parsed = ExportTemplate.Parse(allTemplate, "fileNameTemplate", fileName: true);
    Require(parsed.Used.Count == 30 && expected.All(parsed.Used.Contains), "Every field of ExportTemplateFields.All parses.");
    var values = expected.ToDictionary(name => name, name => $"v_{name}", StringComparer.Ordinal);
    Require(parsed.Render(values) == string.Join("_", expected.Select(name => $"v_{name}")), "Every field renders its value.");
  }

  private static void ParseFieldsAndText()
  {
    var folder = ExportTemplate.Parse("{place_country}/{place_town}/", "folderTemplate", fileName: false);
    Require(folder.Segments.Count == 2
        && folder.Segments[0] is [{ IsField: true, Text: "place_country" }]
        && folder.Segments[1] is [{ IsField: true, Text: "place_town" }]
        && folder.Used.SetEquals(new[] { "place_country", "place_town" }),
        $"Folder template parses into two single-field segments: {folder.Segments.Count}.");

    var file = ExportTemplate.Parse("IMG_{file_name}x", "fileNameTemplate", fileName: true);
    Require(file.Parts.Count == 3
        && file.Parts[0] == new ExportTemplatePart(false, "IMG_")
        && file.Parts[1] == new ExportTemplatePart(true, "file_name")
        && file.Parts[2] == new ExportTemplatePart(false, "x")
        && file.Render(new Dictionary<string, string> { ["file_name"] = "0001" }) == "IMG_0001x",
        "File-name template parses literal, field, literal.");

    var emptyFolder = ExportTemplate.Parse(string.Empty, "folderTemplate", fileName: false);
    Require(emptyFolder.Parts.Count == 0 && emptyFolder.Segments.Count == 0 && emptyFolder.Used.Count == 0 && emptyFolder.Render(new Dictionary<string, string>()) == string.Empty,
        "Empty folderTemplate is allowed and renders empty.");

    var dottedFolder = ExportTemplate.Parse("v1.0/2024.07/{year}/", "folderTemplate", fileName: false);
    Require(dottedFolder.Segments.Count == 3
        && dottedFolder.Render(new Dictionary<string, string> { ["year"] = "2024" }) == "v1.0/2024.07/2024/",
        "Dotted normal folder names like v1.0 and 2024.07 are allowed.");
  }

  private static void UnknownFieldRefused()
  {
    var city = Refused(() => ExportTemplate.Parse("{city}/{year}", "folderTemplate", fileName: false));
    Require(city.Field == "folderTemplate" && city.Message == $"'{{city}}' is not a template field. The fields are: {ExportTemplateFields.Listed}.",
        $"Unknown field {{city}} is refused with exact message: {city.Field} '{city.Message}'.");

    var upper = Refused(() => ExportTemplate.Parse("{Year}_{file_name}", "fileNameTemplate", fileName: true));
    Require(upper.Field == "fileNameTemplate" && upper.Message == $"'{{Year}}' is not a template field. The fields are: {ExportTemplateFields.Listed}.",
        $"Wrong-case field {{Year}} is refused with exact message: {upper.Field} '{upper.Message}'.");
  }

  private static void BracesRefused()
  {
    const string Expected = "The template has a '{' or a '}' that is not part of a field.";
    foreach (var bad in new[] { "{year", "year}", "{}", "{{year}}", "{year{month}}" })
    {
      var folder = Refused(() => ExportTemplate.Parse(bad, "folderTemplate", fileName: false));
      Require(folder.Field == "folderTemplate" && folder.Message == Expected, $"Folder '{bad}' refused: {folder.Field} '{folder.Message}'.");
      var file = Refused(() => ExportTemplate.Parse(bad, "fileNameTemplate", fileName: true));
      Require(file.Field == "fileNameTemplate" && file.Message == Expected, $"File '{bad}' refused: {file.Field} '{file.Message}'.");
    }
  }

  private static void FileNameTemplateHasNoFolder()
  {
    const string SepMessage = @"A file-name template makes a name, not a folder: it holds no '/' or '\'.";
    foreach (var bad in new[] { "a/{file_name}", @"a\{file_name}", "{year}/{file_name}" })
    {
      var refused = Refused(() => ExportTemplate.Parse(bad, "fileNameTemplate", fileName: true));
      Require(refused.Field == "fileNameTemplate" && refused.Message == SepMessage, $"'{bad}' refused: {refused.Field} '{refused.Message}'.");
    }

    var empty = Refused(() => ExportTemplate.Parse(string.Empty, "fileNameTemplate", fileName: true));
    Require(empty.Field == "fileNameTemplate" && empty.Message == "fileNameTemplate must not be empty.", $"Empty fileNameTemplate refused: {empty.Field} '{empty.Message}'.");
  }

  private static void DotSegmentsRefused()
  {
    foreach (var (template, segment) in new[]
    {
      ("../{place_country}", ".."),
      ("./x", "."),
      (".", "."),
      ("..", ".."),
      ("a/./b", "."),
      ("a/..", ".."),
      (@"a\b/{year}", @"a\b"),
      (@"{year}\x", @"{year}\x"),
    })
    {
      var refused = Refused(() => ExportTemplate.Parse(template, "folderTemplate", fileName: false));
      Require(refused.Field == "folderTemplate" && refused.Message == $"'{segment}' is not a folder name.",
          $"'{template}' refused for segment '{segment}': {refused.Field} '{refused.Message}'.");
    }
  }

  private static void TemplateWithOtherLayoutRefused()
  {
    var folder = Path.Combine(Path.GetTempPath(), "export-template-tests");

    ExportSettings Parse(object payload)
    {
      using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
      return ExportSettings.Parse(doc.RootElement);
    }

    var fileWithSource = Refused(() => Parse(new { view = new { }, folder, layout = "source_folders", fileNameTemplate = "{file_name}" }));
    Require(fileWithSource.Field == "fileNameTemplate" && fileWithSource.Message == "'fileNameTemplate' is a setting of the layout template only.",
        $"fileNameTemplate on source_folders refused: {fileWithSource.Field} '{fileWithSource.Message}'.");

    var folderWithAlbums = Refused(() => Parse(new { view = new { }, folder, layout = "albums", albumCopies = "once", folderTemplate = "{year}/" }));
    Require(folderWithAlbums.Field == "folderTemplate" && folderWithAlbums.Message == "'folderTemplate' is a setting of the layout template only.",
        $"folderTemplate on albums refused: {folderWithAlbums.Field} '{folderWithAlbums.Message}'.");

    var missingFolder = Refused(() => Parse(new { view = new { }, folder, layout = "template", fileNameTemplate = "{file_name}" }));
    Require(missingFolder.Field == "folderTemplate" && missingFolder.Message == "folderTemplate is required with the layout template.",
        $"Missing folderTemplate refused: {missingFolder.Field} '{missingFolder.Message}'.");

    var missingFile = Refused(() => Parse(new { view = new { }, folder, layout = "template", folderTemplate = "" }));
    Require(missingFile.Field == "fileNameTemplate" && missingFile.Message == "fileNameTemplate is required with the layout template.",
        $"Missing fileNameTemplate refused: {missingFile.Field} '{missingFile.Message}'.");

    var albumCopiesWithTemplate = Refused(() => Parse(new { view = new { }, folder, layout = "template", albumCopies = "once", folderTemplate = "", fileNameTemplate = "{file_name}" }));
    Require(albumCopiesWithTemplate.Field == "albumCopies" && albumCopiesWithTemplate.Message == "albumCopies is a setting of the layout albums only.",
        $"albumCopies on template layout refused: {albumCopiesWithTemplate.Field} '{albumCopiesWithTemplate.Message}'.");

    var badLayout = Refused(() => Parse(new { view = new { }, folder, layout = "folders" }));
    Require(badLayout.Field == "layout" && badLayout.Message == "layout must be source_folders, albums or template.",
        $"Invalid layout refused: {badLayout.Field} '{badLayout.Message}'.");

    var ok = Parse(new { view = new { }, folder, layout = "template", folderTemplate = "{year}/{place_country}/", fileNameTemplate = "{date}_{file_name}" });
    Require(ok.Layout == ExportSettings.TemplateLayout && ok.FolderTemplate is not null && ok.FileNameTemplate is not null
        && ok.FolderTemplate.Raw == "{year}/{place_country}/" && ok.FileNameTemplate.Raw == "{date}_{file_name}",
        "Valid template settings parse cleanly.");
  }

  private static ExportRefusedException Refused(Action action)
  {
    try
    {
      action();
    }
    catch (ExportRefusedException ex)
    {
      return ex;
    }

    throw new InvalidOperationException("Expected ExportRefusedException, but action succeeded.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
