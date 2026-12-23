using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The merged metadata an export writes into its files: the command lines of a write, the tags of an image and of a video
/// file, the record of a minnex item on a real import with the user's values, which position is written, and real writes
/// read back with the extraction tool: every value present, removals gone, IPTC text kept, maker notes and picture data
/// unchanged, and a file exiftool refuses failed with nothing left.
/// </summary>
internal static class ExportMetadataTests
{
  internal const string Coco = "photos/coco_2017/val2017";
  private const string Jpeg = "import-10k/" + Coco + "/000000022192.jpg";
  internal const string Raw = "photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";
  internal const string Avi = "videos/ucf101/ApplyEyeMakeup/v_ApplyEyeMakeup_g01_c01.avi";
  internal const string Heic = "photos/libheif/examples/example.heic";
  /// <summary>A HEIF image in the compact form, which exiftool reads as an MP4 video: written as one, it no longer opens.</summary>
  private const string CompactHeif = "photos/libheif/tests/data/lightning_mini.heif";
  internal const string Mp4 = "photos/wikimedia_commons/video/sintel_webm_extract.mp4";
  private const double Latitude = 58.97397554534643;
  private const double Longitude = 5.742356510024992;

  private static readonly ExportPlaceNames FullPlace = new("Norway", "NO", "Innlandet", "Lom", "Bøverdalen", "Galdhøpiggen");

  /// <summary>A record with every value, as an import of a camera photo with a place gives it.</summary>
  private static readonly ExportItemMetadata Full = new(
      "minnex_item_full", "Harbour at dusk", "Boats in the harbour", ["harbour", "boats"],
      "2025-01-06T18:43:00", 60, "datetime", "25",
      new ExportPosition(Latitude, Longitude, 12.5, "gps"),
      "Canon", "Canon EOS 5D Mark IV", "EF24-70mm f/2.8L II USM", 2.8, 0.004, 400, 35, true, FullPlace);

  /// <summary>A record without any value.</summary>
  private static readonly ExportItemMetadata Empty = new("minnex_item_empty", null, null, [], null, null, "unknown", null, null, null, null, null, null, null, null, null, null);

  public static void RunCommandLines()
  {
    var tagsText = (string?)null;
    var launcher = new ScriptedLauncher(lines =>
    {
      if (lines.Contains("-listwf"))
      {
        return (["Writable file extensions:", "  360 3G2 JPG", "  MP4 HEIC"], string.Empty);
      }

      var json = lines.Single(line => line.StartsWith("-json=", StringComparison.Ordinal))[6..];
      tagsText = File.Exists(json) ? File.ReadAllText(json) : null;
      return lines[^1].EndsWith("bad.jpg", StringComparison.Ordinal)
          ? (["{status 1}"], "Warning: [minor] Ignored empty IPTC record - bad.jpg\nError: Not a valid JPG - bad.jpg\n")
          : (["{status 0}"], "    1 image files updated\n");
    });
    using var adapter = new ExiftoolWriteAdapter(launcher, new MetadataToolLocator(launcher), new MetadataExtractionToolOptions(ExiftoolPath: typeof(ExportMetadataTests).Assembly.Location));

    var extensions = adapter.WritableExtensions(out var error);
    Require(error is null && extensions!.SetEquals([".360", ".3g2", ".jpg", ".mp4", ".heic"]), $"-listwf gives the extensions lower case with a dot: {string.Join(",", extensions ?? new HashSet<string>())} {error}.");
    Require(launcher.Tool!.Batches.Single().SequenceEqual(["-listwf"]) && launcher.ToolStart!.Arguments.SequenceEqual(ExiftoolStayOpenAdapter.LaunchArguments),
        "The list is asked of a stay-open process started as the read adapter starts its own.");
    adapter.WritableExtensions(out _);
    Require(launcher.Tool.Batches.Count == 1, "The list is read once.");

    var recoded = new ExportTagSet(new JsonObject { ["IPTC:ObjectName"] = "東京の写真", ["IPTC:CodedCharacterSet"] = "UTF8" }, ["GPS:All", "XMP-exif:GPSLatitude"], RecodeIptc: true);
    var written = adapter.WriteTags("C:/photos/a.jpg", recoded, CancellationToken.None);
    var sent = launcher.Tool.Batches[^1];
    var tagsFile = sent[3][6..];
    Require(written is { Success: true, Error: null }, $"{{status 0}} is a write: {written}.");
    Require(sent.SequenceEqual(["-tagsfromfile", "@", "-IPTC:All", $"-json={tagsFile}", "-struct", "-GPS:All=", "-XMP-exif:GPSLatitude=", "-overwrite_original", "-echo3", "{status ${status}}", "C:/photos/a.jpg"]),
        $"A write that recodes IPTC sends the lines in their order: {string.Join(" | ", sent)}.");
    Require(Path.GetDirectoryName(tagsFile) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(tagsFile), "^minnex-export-tags-[0-9a-f]{32}\\.json$") && !File.Exists(tagsFile),
        $"The tags go to a file of their own in the temporary folder, gone after the call: {tagsFile}.");
    var listed = JsonNode.Parse(tagsText!)!.AsArray().Single()!.AsObject();
    Require(listed["SourceFile"]!.GetValue<string>() == "*" && listed["IPTC:ObjectName"]!.GetValue<string>() == "東京の写真" && listed.Count == 3, $"The tags file is a list of one object with SourceFile \"*\": {tagsText}.");

    adapter.WriteTags("C:/photos/b.jpg", new ExportTagSet(new JsonObject { ["XMP-dc:Title"] = "t" }, [], RecodeIptc: false), CancellationToken.None);
    sent = launcher.Tool.Batches[^1];
    Require(sent.SequenceEqual([sent[0], "-struct", "-overwrite_original", "-echo3", "{status ${status}}", "C:/photos/b.jpg"]) && sent[0].StartsWith("-json=", StringComparison.Ordinal),
        $"A write without IPTC sends no -tagsfromfile: {string.Join(" | ", sent)}.");

    var refused = adapter.WriteTags("C:/photos/bad.jpg", new ExportTagSet(new JsonObject { ["XMP-dc:Title"] = "t" }, [], RecodeIptc: false), CancellationToken.None);
    Require(refused is { Success: false, Error: "Error: Not a valid JPG - bad.jpg" }, $"{{status 1}} with an error line is a refusal with that line: {refused}.");
    Require(!File.Exists(launcher.Tool.Batches[^1][0][6..]), "The tags file is gone after a refusal too.");

    // A new sidecar: the tags file, -struct, no XMP toolkit tag, the status echo and the new .xmp file, in that order;
    // nothing is sent for a path that does not end in .xmp or names a file.
    var newSidecar = Path.Combine(Path.GetTempPath(), $"minnex-sidecar-lines-{Guid.NewGuid():N}.xmp");
    var made = adapter.CreateSidecar(newSidecar, new JsonObject { ["XMP-dc:Title"] = "東京の写真" }, CancellationToken.None);
    sent = launcher.Tool.Batches[^1];
    Require(made is { Success: true, Error: null } && sent.SequenceEqual([sent[0], "-struct", "-XMP-x:XMPToolkit=", "-echo3", "{status ${status}}", newSidecar]) && sent[0].StartsWith("-json=", StringComparison.Ordinal) && !File.Exists(sent[0][6..]),
        $"A new sidecar sends the lines in their order and the tags file is gone after it: {string.Join(" | ", sent)}.");
    var sidecarTags = JsonNode.Parse(tagsText!)!.AsArray().Single()!.AsObject();
    Require(sidecarTags["SourceFile"]!.GetValue<string>() == "*" && sidecarTags["XMP-dc:Title"]!.GetValue<string>() == "東京の写真" && sidecarTags.Count == 2, $"The sidecar's tags file is a list of one object with SourceFile \"*\": {tagsText}.");
    var batches = launcher.Tool.Batches.Count;
    var there = Path.Combine(Path.GetTempPath(), $"minnex-sidecar-there-{Guid.NewGuid():N}.xmp");
    File.WriteAllText(there, "there");
    try
    {
      foreach (var path in new[] { "C:/photos/a.jpg", "C:/photos/a.xmp.staged", there })
      {
        var notNew = adapter.CreateSidecar(path, new JsonObject { ["XMP-dc:Title"] = "t" }, CancellationToken.None);
        Require(notNew is { Success: false, Error: "The sidecar path must be a new .xmp file." }, $"A sidecar path {path} that is no new .xmp file is refused: {notNew}.");
      }

      Require(launcher.Tool.Batches.Count == batches && File.ReadAllText(there) == "there", "Nothing is sent for a path that is no new .xmp file, and the file there is unchanged.");
    }
    finally
    {
      File.Delete(there);
    }

    // A tool that never says it is ready: the write stops after the timeout and says so.
    var silent = new ScriptedLauncher(_ => (null, string.Empty));
    using var slow = new ExiftoolWriteAdapter(silent, new MetadataToolLocator(silent), new MetadataExtractionToolOptions(ExiftoolPath: typeof(ExportMetadataTests).Assembly.Location, StayOpenBatchTimeoutMs: 300));
    var timedOut = slow.WriteTags("C:/photos/a.jpg", new ExportTagSet(new JsonObject(), [], false), CancellationToken.None);
    Require(timedOut is { Success: false, Error: "exiftool write timed out after 300 ms." } && silent.Tool!.HasExited, $"A write that gets no answer times out and the process is stopped: {timedOut}.");

    // The content probe gets no answer: the format of the content is not known, so the file is refused and never
    // written, also not by a process started again for the write.
    var folder = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-probe", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      using var library = new FaceTestLibrary();
      var item = library.AddItem("x");
      var noProbe = new ScriptedLauncher(lines => lines.Contains("-listwf")
          ? (["Writable file extensions:", "  HEIF JPG MP4"], string.Empty)
          : lines.Contains("-FileTypeExtension") ? (null, string.Empty) : (["{status 0}"], string.Empty));
      using var probeTool = new ExiftoolWriteAdapter(noProbe, new MetadataToolLocator(noProbe), new MetadataExtractionToolOptions(ExiftoolPath: typeof(ExportMetadataTests).Assembly.Location, StayOpenBatchTimeoutMs: 300));
      var writer = new ExportMetadataWriter(library.Path, probeTool, MediaFormatCatalog.CreateDefault(), () => null);
      var staged = Path.Combine(folder, $"lightning_mini.heif.{Guid.NewGuid():N}.staged");
      File.WriteAllBytes(staged, [0, 0, 0, 24]);
      var message = writer.AfterCopy(staged, Row(item, "lightning_mini.heif"), new ExportWriteOptions(EmbedMetadataInFiles: true), CancellationToken.None);
      var sentBatches = noProbe.Tools.SelectMany(tool => tool.Batches).ToArray();
      Require(!sentBatches.Any(batch => batch.Any(line => line.StartsWith("-json=", StringComparison.Ordinal))), $"No write is sent after a failed probe: {string.Join(" / ", sentBatches.Select(batch => string.Join(" ", batch)))}.");
      Require(message == "exiftool write timed out after 300 ms." && !File.Exists(staged) && !Directory.EnumerateFileSystemEntries(folder).Any(),
          $"A failed content probe refuses the file with the probe's failure and leaves nothing: {message}; left {string.Join(",", Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName))}.");

      // With embedMetadataInFiles false (the default), AfterCopy never invokes exiftool and leaves staged bytes intact.
      var untouchedLauncher = new ScriptedLauncher(_ => throw new InvalidOperationException("exiftool must not run when embedMetadataInFiles is false."));
      using var untouchedTool = new ExiftoolWriteAdapter(untouchedLauncher, new MetadataToolLocator(untouchedLauncher), new MetadataExtractionToolOptions(ExiftoolPath: typeof(ExportMetadataTests).Assembly.Location));
      var untouchedWriter = new ExportMetadataWriter(library.Path, untouchedTool, MediaFormatCatalog.CreateDefault(), () => null);
      var untouchedStaged = Path.Combine(folder, $"plain.jpg.{Guid.NewGuid():N}.staged");
      File.WriteAllBytes(untouchedStaged, [1, 2, 3, 4]);
      var untouchedResult = untouchedWriter.AfterCopy(untouchedStaged, Row(item, "plain.jpg"), new ExportWriteOptions(EmbedMetadataInFiles: false), CancellationToken.None);
      Require(untouchedResult is null && untouchedLauncher.Tools.Count == 0 && File.ReadAllBytes(untouchedStaged).SequenceEqual(new byte[] { 1, 2, 3, 4 }),
          $"Default AfterCopy leaves file bytes untouched without launching exiftool: {untouchedResult}.");
      File.Delete(untouchedStaged);
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(folder);
    }

    // The minnex item of a file is no longer in the library when its sidecar is made: the sidecar is refused, so the
    // photo fails and no written file stays without its sidecar.
    var gone = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-sidecar-gone", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(gone);
    try
    {
      using var library = new FaceTestLibrary();
      var item = library.AddItem("gone");
      library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", item));
      var listOnly = new ScriptedLauncher(lines => lines.Contains("-listwf") ? (["Writable file extensions:", "  JPG"], string.Empty) : (["{status 0}"], string.Empty));
      using var listTool = new ExiftoolWriteAdapter(listOnly, new MetadataToolLocator(listOnly), new MetadataExtractionToolOptions(ExiftoolPath: typeof(ExportMetadataTests).Assembly.Location));
      var writer = new ExportMetadataWriter(library.Path, listTool, MediaFormatCatalog.CreateDefault(), () => null);
      var staged = Path.Combine(gone, $"gone.jpg.xmp.{Guid.NewGuid():N}.staged");
      var goneMessage = writer.WriteSidecar(staged, Row(item, "gone.jpg"), default, CancellationToken.None);
      Require(goneMessage == "The sidecar of gone.jpg could not be written: the photo is no longer in the library." && !Directory.EnumerateFileSystemEntries(gone).Any(),
          $"A photo no longer in the library refuses its sidecar and leaves no file: {goneMessage}.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(gone);
    }

    // A process whose input breaks without a text on standard error: the failure names no path of the system error.
    var broken = new ScriptedLauncher(lines => lines.Contains("-listwf") ? (["Writable file extensions:", "  JPG"], string.Empty) : (["{status 0}"], string.Empty));
    using var pipe = new ExiftoolWriteAdapter(broken, new MetadataToolLocator(broken), new MetadataExtractionToolOptions(ExiftoolPath: typeof(ExportMetadataTests).Assembly.Location));
    pipe.WritableExtensions(out _);
    broken.Tool!.BrokenInput = @"C:\engine\exports\a.jpg.staged";
    var lost = pipe.WriteTags(@"C:\engine\exports\a.jpg.staged", new ExportTagSet(new JsonObject { ["XMP-dc:Title"] = "t" }, [], false), CancellationToken.None);
    Require(lost is { Success: false, Error: "exiftool stay-open process failed." }, $"A broken input fails with a text of its own, without the system error and its path: {lost}.");

    Console.WriteLine("  Export writes: the lines of a write in their order, the tags file gone after it, {status 0} a write, an error line a refusal, a timeout, a broken input without the system text, a failed content probe refused.");
  }

  public static void RunTagSets()
  {
    var image = ExportMetadataTags.ForFile(Full, video: false);
    Require(image.RecodeIptc && image.Set["IPTC:CodedCharacterSet"]!.GetValue<string>() == "UTF8", "An image with IPTC values recodes IPTC as UTF-8.");
    Require(image.Set["EXIF:DateTimeOriginal"]!.GetValue<string>() == "2025:01:06 18:43:00" && image.Set["EXIF:SubSecTimeOriginal"]!.GetValue<string>() == "25"
        && image.Set["EXIF:OffsetTimeOriginal"]!.GetValue<string>() == "+01:00" && image.Set["XMP-photoshop:DateCreated"]!.GetValue<string>() == "2025:01:06 18:43:00.25+01:00",
        $"The capture time with its fraction and offset: {image.Set.ToJsonString()}.");
    Require(image.Set["EXIF:FNumber"]!.GetValueKind() == JsonValueKind.Number && image.Set["EXIF:ISO"]!.GetValue<int>() == 400 && image.Set["XMP-exif:FlashFired"]!.GetValue<string>() == "True"
        && image.Set["XMP-dc:Subject"]!.AsArray().Select(word => word!.GetValue<string>()).SequenceEqual(["harbour", "boats"]),
        "Numbers are JSON numbers, lists JSON arrays, the flash the text True.");
    Require(image.Set["EXIF:GPSLatitudeRef"]!.GetValue<string>() == "N" && image.Set["EXIF:GPSAltitudeRef"]!.GetValue<string>() == "Above Sea Level" && image.Set["XMP-exif:GPSAltitude"]!.GetValue<double>() == 12.5
        && image.Remove.SequenceEqual(["IPTC:Country-PrimaryLocationCode", "XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage", "XMP-MP:RegionInfoMP"]),
        $"A full record without people removes IPTC:Country-PrimaryLocationCode and the people tags: {string.Join(",", image.Remove)}.");
    Require(image.Set["XMP-photoshop:Country"]!.GetValue<string>() == "Norway"
        && image.Set["IPTC:Country-PrimaryLocationName"]!.GetValue<string>() == "Norway"
        && image.Set["XMP-iptcCore:CountryCode"]!.GetValue<string>() == "NO"
        && image.Set["XMP-photoshop:State"]!.GetValue<string>() == "Innlandet"
        && image.Set["IPTC:Province-State"]!.GetValue<string>() == "Innlandet"
        && image.Set["XMP-photoshop:City"]!.GetValue<string>() == "Lom"
        && image.Set["IPTC:City"]!.GetValue<string>() == "Lom"
        && image.Set["XMP-iptcCore:Location"]!.GetValue<string>() == "Bøverdalen"
        && image.Set["IPTC:Sub-location"]!.GetValue<string>() == "Bøverdalen"
        && image.Set["XMP-iptcExt:LocationCreated"]!["LocationName"]!.GetValue<string>() == "Galdhøpiggen",
        $"A full image sets every XMP and IPTC place tag: {image.Set.ToJsonString()}.");
    Require(!image.Set.ContainsKey("EXIF:Flash") && !image.Remove.Contains("EXIF:Flash") && !ExportMetadataTags.TagGroups.ContainsKey("EXIF:Flash") && !ExportMetadataTags.TagGroups.ContainsKey("EXIF:ImageDescription"),
        "EXIF:Flash and EXIF:ImageDescription are never set or removed.");

    var partialPlace = ExportMetadataTags.ForFile(Full with { Place = new ExportPlaceNames("Norway", "NO", null, "Lom", "Bøverdalen", null) }, video: false);
    Require(partialPlace.Remove.SequenceEqual(["IPTC:Country-PrimaryLocationCode", "XMP-photoshop:State", "IPTC:Province-State", "XMP-iptcExt:LocationCreated", "XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage", "XMP-MP:RegionInfoMP"])
        && partialPlace.Set["XMP-photoshop:Country"]!.GetValue<string>() == "Norway"
        && partialPlace.Set["XMP-photoshop:City"]!.GetValue<string>() == "Lom",
        $"A Place without county and feature removes their tags: {string.Join(",", partialPlace.Remove)}.");
    var noPlaceWithPosition = ExportMetadataTags.ForFile(Full with { Place = null }, video: false);
    Require(noPlaceWithPosition.Remove.SequenceEqual([
        "XMP-photoshop:Country", "IPTC:Country-PrimaryLocationName", "XMP-iptcCore:CountryCode", "IPTC:Country-PrimaryLocationCode",
        "XMP-photoshop:State", "IPTC:Province-State", "XMP-photoshop:City", "IPTC:City",
        "XMP-iptcCore:Location", "IPTC:Sub-location", "XMP-iptcExt:LocationCreated",
        "XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage", "XMP-MP:RegionInfoMP"]),
        $"Without Place, every place tag and IPTC:Country-PrimaryLocationCode are removed: {string.Join(",", noPlaceWithPosition.Remove)}.");

    var south = ExportMetadataTags.ForFile(Full with { Position = new ExportPosition(-33.5, -70.25, -12.5, "gps"), FlashFired = false }, video: false);
    Require(south.Set["EXIF:GPSLatitude"]!.GetValue<double>() == 33.5 && south.Set["EXIF:GPSLatitudeRef"]!.GetValue<string>() == "S" && south.Set["EXIF:GPSLongitude"]!.GetValue<double>() == 70.25 && south.Set["EXIF:GPSLongitudeRef"]!.GetValue<string>() == "W"
        && south.Set["XMP-exif:GPSLatitude"]!.GetValue<double>() == -33.5 && south.Set["XMP-exif:GPSLongitude"]!.GetValue<double>() == -70.25
        && south.Set["EXIF:GPSAltitude"]!.GetValue<double>() == 12.5 && south.Set["EXIF:GPSAltitudeRef"]!.GetValue<string>() == "Below Sea Level" && south.Set["XMP-exif:GPSAltitudeRef"]!.GetValue<string>() == "Below Sea Level"
        && south.Set["XMP-exif:FlashFired"]!.GetValue<string>() == "False",
        $"South, west and below the sea: absolute values with their references, signed values in XMP; flash False: {south.Set.ToJsonString()}.");

    var area = ExportMetadataTags.ForFile(Full with { Position = new ExportPosition(61.2, 7.1, null, "area"), Place = null }, video: false);
    Require(area.Remove.Contains("EXIF:GPSAltitude") && area.Remove.Contains("XMP-photoshop:Country") && area.Remove.Contains("IPTC:Country-PrimaryLocationCode") && area.Set["EXIF:GPSLatitude"]!.GetValue<double>() == 61.2,
        $"A rough place removes altitude and every place tag: {string.Join(",", area.Remove)}.");

    var none = ExportMetadataTags.ForFile(Empty, video: false);
    Require(none.Set.Count == 0 && !none.RecodeIptc, $"A record without values sets nothing: {none.Set.ToJsonString()}.");
    Require(none.Remove.SequenceEqual([
        "XMP-dc:Title", "IPTC:ObjectName", "XMP-dc:Description", "IPTC:Caption-Abstract", "XMP-dc:Subject", "IPTC:Keywords",
        "EXIF:Make", "EXIF:Model", "EXIF:LensModel", "EXIF:FNumber", "EXIF:ExposureTime", "EXIF:ISO", "EXIF:FocalLength", "XMP-exif:FlashFired",
        "XMP-photoshop:Country", "IPTC:Country-PrimaryLocationName", "XMP-iptcCore:CountryCode", "IPTC:Country-PrimaryLocationCode",
        "XMP-photoshop:State", "IPTC:Province-State", "XMP-photoshop:City", "IPTC:City",
        "XMP-iptcCore:Location", "IPTC:Sub-location", "XMP-iptcExt:LocationCreated",
        "XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage", "XMP-MP:RegionInfoMP",
        "GPS:All", "XMP-exif:GPSLatitude", "XMP-exif:GPSLongitude", "XMP-exif:GPSAltitude", "XMP-exif:GPSAltitudeRef"]),
        $"A record without values removes every tag but the dates: {string.Join(",", none.Remove)}.");
    var withoutParts = ExportMetadataTags.ForFile(Full with { Subsecond = null, OffsetMinutes = null }, video: false);
    Require(withoutParts.Remove.SequenceEqual(["EXIF:SubSecTimeOriginal", "EXIF:OffsetTimeOriginal", "IPTC:Country-PrimaryLocationCode", "XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage", "XMP-MP:RegionInfoMP"]) && withoutParts.Set["XMP-photoshop:DateCreated"]!.GetValue<string>() == "2025:01:06 18:43:00",
        $"A time without fraction or offset removes them: {string.Join(",", withoutParts.Remove)}.");
    var negative = ExportMetadataTags.ForFile(Full with { OffsetMinutes = -150 }, video: false);
    Require(negative.Set["EXIF:OffsetTimeOriginal"]!.GetValue<string>() == "-02:30", "An offset west of UTC is -HH:mm.");
    foreach (var precision in new[] { "date", "month", "year", "unknown" })
    {
      var rough = ExportMetadataTags.ForFile(Full with { Precision = precision }, video: false);
      Require(!rough.Set.Concat(rough.Remove.Select(tag => KeyValuePair.Create(tag, (JsonNode?)null))).Any(tag => ExportMetadataTags.TagGroups[tag.Key] == "date"), $"Precision {precision} touches no date tag.");
    }

    var video = ExportMetadataTags.ForFile(Full, video: true);
    Require(!video.RecodeIptc && video.Set.All(tag => !tag.Key.StartsWith("IPTC:", StringComparison.Ordinal) && !tag.Key.StartsWith("EXIF:", StringComparison.Ordinal)), "A video gets no EXIF or IPTC tag.");
    Require(video.Set["Keys:CreationDate"]!.GetValue<string>() == "2025:01:06 18:43:00+01:00" && video.Set["Keys:GPSCoordinates"]!.GetValue<string>() == "58.97397554534643, 5.742356510024992, 12.5"
        && video.Set["Keys:Make"]!.GetValue<string>() == "Canon" && video.Set["XMP-exifEX:LensModel"]!.GetValue<string>() == "EF24-70mm f/2.8L II USM" && video.Set["XMP-exif:ISO"]!.GetValue<int>() == 400
        && video.Remove.SequenceEqual(["XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage", "XMP-MP:RegionInfoMP", "UserData:GPSCoordinates", "ItemList:GPSCoordinates"]),
        $"A video holds its values in the tags of the video table: {video.Set.ToJsonString()} removing {string.Join(",", video.Remove)}.");
    var belowSea = ExportMetadataTags.ForFile(Full with { Position = new ExportPosition(-33.5, -70.25, -3, "gps") }, video: true);
    Require(belowSea.Set["Keys:GPSCoordinates"]!.GetValue<string>() == "-33.5, -70.25" && belowSea.Set["XMP-exif:GPSLatitude"]!.GetValue<double>() == -33.5,
        $"A video's coordinates are signed; an altitude below the sea, which import reads without its sign, is not written: {belowSea.Set.ToJsonString()}.");
    var videoNone = ExportMetadataTags.ForFile(Empty, video: true);
    Require(videoNone.Set.Count == 0 && videoNone.Remove.TakeLast(5).SequenceEqual(["UserData:GPSCoordinates", "ItemList:GPSCoordinates", "Keys:GPSCoordinates", "XMP-exif:GPSLatitude", "XMP-exif:GPSLongitude"]),
        $"A video without a position loses every GPS tag: {string.Join(",", videoNone.Remove)}.");

    foreach (var set in new[] { image, partialPlace, noPlaceWithPosition, south, area, none, withoutParts, video, belowSea, videoNone })
    {
      var outside = set.Set.Select(tag => tag.Key).Concat(set.Remove).Where(tag => !ExportMetadataTags.TagGroups.ContainsKey(tag)).ToArray();
      Require(outside.Length == 0, $"Every tag set or removed has a group: {string.Join(",", outside)}.");
    }

    foreach (var tag in new[] { "XMP-photoshop:Country", "IPTC:Country-PrimaryLocationName", "XMP-iptcCore:CountryCode", "IPTC:Country-PrimaryLocationCode", "XMP-photoshop:State", "IPTC:Province-State", "XMP-photoshop:City", "IPTC:City", "XMP-iptcCore:Location", "IPTC:Sub-location", "XMP-iptcExt:LocationCreated" })
    {
      Require(ExportMetadataTags.TagGroups.TryGetValue(tag, out var group) && group == "place", $"TagGroups maps {tag} to place.");
    }

    foreach (var tag in new[] { "XMP-photoshop:Country", "XMP-iptcCore:CountryCode", "XMP-photoshop:State", "XMP-photoshop:City", "XMP-iptcCore:Location", "XMP-iptcExt:LocationCreated" })
    {
      Require(ExportMetadataTags.SidecarTagGroups.TryGetValue(tag, out var group) && group == "place", $"SidecarTagGroups maps {tag} to place.");
    }

    foreach (var tag in new[] { "XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage", "XMP-MP:RegionInfoMP" })
    {
      Require(ExportMetadataTags.TagGroups.TryGetValue(tag, out var group) && group == "people", $"TagGroups maps {tag} to people.");
    }

    foreach (var tag in new[] { "XMP-mwg-rs:RegionInfo", "XMP-iptcExt:PersonInImage" })
    {
      Require(ExportMetadataTags.SidecarTagGroups.TryGetValue(tag, out var group) && group == "people", $"SidecarTagGroups maps {tag} to people.");
    }

    // Regions, boxless names, unnamed regions without Name key, no AppliedToDimensions, and aiValues toggle.
    var people = new ExportFilePeople(
        [new ExportRegion("Kari Nordmann", ExportPeople.FaceType, 0.25, 0.3, 0.15, 0.2), new ExportRegion(null, ExportPeople.PetType, 0.7, 0.6, 0.2, 0.22)],
        ["Ola Nordmann"]);
    var withPeopleAndAi = ExportMetadataTags.ForFile(Full with { AiKeywords = ["Beach", "harbour"] }, video: false, people, aiValues: true);
    var regionInfo = withPeopleAndAi.Set["XMP-mwg-rs:RegionInfo"]!.AsObject();
    Require(!regionInfo.ContainsKey("AppliedToDimensions"), "RegionInfo never writes AppliedToDimensions.");
    var regionList = regionInfo["RegionList"]!.AsArray();
    Require(regionList.Count == 2
        && regionList[0]!.AsObject()["Name"]!.GetValue<string>() == "Kari Nordmann"
        && regionList[0]!.AsObject()["Type"]!.GetValue<string>() == "Face"
        && !regionList[1]!.AsObject().ContainsKey("Name")
        && regionList[1]!.AsObject()["Type"]!.GetValue<string>() == "Pet"
        && regionList[1]!.AsObject()["Area"]!["Unit"]!.GetValue<string>() == "normalized",
        $"RegionInfo encodes named and unnamed regions cleanly: {regionInfo.ToJsonString()}");
    Require(withPeopleAndAi.Set["XMP-iptcExt:PersonInImage"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(["Ola Nordmann"]),
        "Boxless names write to XMP-iptcExt:PersonInImage.");
    Require(withPeopleAndAi.Remove.Contains("XMP-MP:RegionInfoMP") && !withPeopleAndAi.Remove.Contains("XMP-mwg-rs:RegionInfo") && !withPeopleAndAi.Remove.Contains("XMP-iptcExt:PersonInImage"),
        $"Image file always removes XMP-MP:RegionInfoMP and keeps written RegionInfo/PersonInImage: {string.Join(",", withPeopleAndAi.Remove)}");
    Require(withPeopleAndAi.Set["XMP-dc:Subject"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(["harbour", "boats", "Beach"])
        && withPeopleAndAi.Set["IPTC:Keywords"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(["harbour", "boats", "Beach"]),
        $"With aiValues true, AI keywords append after user/file keywords deduplicated by LabelKey: {withPeopleAndAi.Set["XMP-dc:Subject"]!.ToJsonString()}");

    var withoutAi = ExportMetadataTags.ForFile(Full with { AiKeywords = ["Beach", "harbour"] }, video: false, people, aiValues: false);
    Require(withoutAi.Set["XMP-dc:Subject"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(["harbour", "boats"]),
        $"With aiValues false, AI keywords are omitted: {withoutAi.Set["XMP-dc:Subject"]!.ToJsonString()}");

    var videoPeople = ExportMetadataTags.ForFile(Full, video: true, people, aiValues: true);
    Require(!videoPeople.Set.ContainsKey("XMP-mwg-rs:RegionInfo") && videoPeople.Remove.Contains("XMP-mwg-rs:RegionInfo")
        && videoPeople.Set["XMP-iptcExt:PersonInImage"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(["Ola Nordmann"])
        && videoPeople.Remove.Contains("XMP-MP:RegionInfoMP"),
        "A video removes RegionInfo and RegionInfoMP and writes PersonInImage.");

    Require(ExportMetadataTags.TagGroups.Keys.All(tag => !tag.Contains("Rating", StringComparison.Ordinal)),
        "No rating tag is written.");
    Console.WriteLine($"  Export tags: {image.Set.Count} image tags and {video.Set.Count} video tags of a full record; nulls removed; precision other than datetime touches no date.");
    SidecarTagSets();
  }

  /// <summary>The albums of the sidecar tests: one inside two album folders, one at the top level with a slash in its name.</summary>
  private static readonly ExportAlbumName[] SidecarAlbums = [new("Rome", ["Travel", "2019"]), new("a/b", [])];

  private static readonly string[] SidecarAlbumUris = ["minnex-photos:album/Travel/2019/Rome", "minnex-photos:album/a%2Fb"];

  private static void SidecarTagSets()
  {
    var fullPeople = new ExportFilePeople(
        [new ExportRegion("Kari Nordmann", ExportPeople.FaceType, 0.25, 0.3, 0.15, 0.2), new ExportRegion(null, ExportPeople.PetType, 0.7, 0.6, 0.2, 0.22)],
        ["Ola Nordmann"]);
    var full = ExportMetadataTags.ForSidecar(Full with { AiKeywords = ["Beach"] }, SidecarAlbums, fullPeople, aiValues: true);
    var outside = full.Select(tag => tag.Key).Where(tag => !ExportMetadataTags.SidecarTagGroups.ContainsKey(tag)).ToArray();
    Require(outside.Length == 0 && full.Count == ExportMetadataTags.SidecarTagGroups.Count, $"A full record with albums and people sets every sidecar tag, each with a group: {full.ToJsonString()}.");
    var unwritten = ExportMetadataTags.TagGroups.Values.Distinct().Where(group => !ExportMetadataTags.SidecarTagGroups.Values.Contains(group)).ToArray();
    Require(unwritten.Length == 0, $"Every group the file holds is in the sidecar: {string.Join(",", unwritten)}.");
    Require(ExportMetadataTags.SidecarTagGroups.Keys.All(tag => tag.StartsWith("XMP-", StringComparison.Ordinal)), "The sidecar holds XMP tags only.");
    Require(full["XMP-dc:Subject"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(["harbour", "boats", "Beach"]),
        $"Sidecar with aiValues true includes AI keywords: {full["XMP-dc:Subject"]!.ToJsonString()}");
    Require(!ExportMetadataTags.ForSidecar(Full with { AiKeywords = ["Beach"] }, SidecarAlbums, fullPeople, aiValues: false)["XMP-dc:Subject"]!.AsArray().Select(v => v!.GetValue<string>()).Contains("Beach"),
        "Sidecar with aiValues false omits AI keywords.");
    Require(full["XMP-mwg-rs:RegionInfo"]!["RegionList"]!.AsArray().Count == 2 && !full["XMP-mwg-rs:RegionInfo"]!.AsObject().ContainsKey("AppliedToDimensions")
        && full["XMP-iptcExt:PersonInImage"]!.AsArray().Select(v => v!.GetValue<string>()).SequenceEqual(["Ola Nordmann"]),
        "Sidecar carries RegionInfo without AppliedToDimensions and PersonInImage.");
    Require(full["XMP-tiff:Make"]!.GetValue<string>() == "Canon" && full["XMP-photoshop:DateCreated"]!.GetValue<string>() == "2025:01:06 18:43:00.25+01:00"
        && full["XMP-exif:FlashFired"]!.GetValue<string>() == "True" && full["XMP-exif:GPSAltitudeRef"]!.GetValue<string>() == "Above Sea Level"
        && full["XMP-mwg-coll:Collections"]!.AsArray().Select(entry => entry!["CollectionURI"]!.GetValue<string>()).SequenceEqual(SidecarAlbumUris)
        && full["XMP-mwg-coll:Collections"]![1]!["CollectionName"]!.GetValue<string>() == "a/b",
        $"The sidecar holds the values of the table: {full.ToJsonString()}.");

    var empty = ExportMetadataTags.ForSidecar(Empty, []);
    Require(empty.Count == 0, $"A record without values and without albums gives a sidecar without tags: {empty.ToJsonString()}.");
    var partialSidecar = ExportMetadataTags.ForSidecar(Full with { Place = new ExportPlaceNames("Norway", "NO", null, "Lom", "Bøverdalen", null) }, []);
    Require(partialSidecar["XMP-photoshop:Country"]!.GetValue<string>() == "Norway" && !partialSidecar.ContainsKey("XMP-photoshop:State") && !partialSidecar.ContainsKey("XMP-iptcExt:LocationCreated"),
        $"A sidecar leaves out null county and feature: {partialSidecar.ToJsonString()}.");
    var south = ExportMetadataTags.ForSidecar(Full with { Position = new ExportPosition(-33.8568, -151.2153, -4.5, "gps") }, []);
    Require(south["XMP-exif:GPSLatitude"]!.GetValue<double>() == -33.8568 && south["XMP-exif:GPSLongitude"]!.GetValue<double>() == -151.2153
        && south["XMP-exif:GPSAltitude"]!.GetValue<double>() == 4.5 && south["XMP-exif:GPSAltitudeRef"]!.GetValue<string>() == "Below Sea Level" && !south.ContainsKey("XMP-mwg-coll:Collections"),
        $"South and west are signed, an altitude below the sea is its size below sea level, no album gives no collection: {south.ToJsonString()}.");
    var noAltitude = ExportMetadataTags.ForSidecar(Full with { Position = new ExportPosition(61.2, 7.1, null, "area") }, []);
    Require(noAltitude.ContainsKey("XMP-exif:GPSLatitude") && !noAltitude.ContainsKey("XMP-exif:GPSAltitude") && !noAltitude.ContainsKey("XMP-exif:GPSAltitudeRef"), "A position without an altitude writes no altitude.");
    foreach (var precision in new[] { "date", "month", "year", "unknown" })
    {
      Require(!ExportMetadataTags.ForSidecar(Full with { Precision = precision }, []).ContainsKey("XMP-photoshop:DateCreated"), $"Precision {precision} writes no XMP-photoshop:DateCreated.");
    }

    Console.WriteLine($"  Export sidecar tags: {full.Count} XMP tags of a full record with albums, none of an empty one, every group of the file in the sidecar.");
  }

  /// <summary>
  /// A new sidecar of the full record with the albums, made by exiftool and read back as the import reads a sidecar: every
  /// tag of the table with its value and the album URIs in order; two sidecars of one record are the same bytes.
  /// </summary>
  private static void CreatesANewSidecarThatReadsBack(string folder, ExiftoolWriteAdapter tool, ExiftoolStayOpenAdapter reader)
  {
    var path = Path.Combine(folder, "every.jpg.xmp");
    var tags = ExportMetadataTags.ForSidecar(Full, SidecarAlbums);
    var created = tool.CreateSidecar(path, tags, CancellationToken.None);
    Require(created.Success && File.Exists(path), $"The new sidecar is made: {created.Error}.");
    var read = Read(reader, path);
    (string Key, object Value)[] expected =
    [
      ("XMP-dc:Title", "Harbour at dusk"),
      ("XMP-dc:Description", "Boats in the harbour"),
      ("XMP-dc:Subject", new[] { "harbour", "boats" }),
      ("XMP-photoshop:DateCreated", "2025:01:06 18:43:00.25+01:00"),
      ("XMP-exif:GPSLatitude", Latitude),
      ("XMP-exif:GPSLongitude", Longitude),
      ("Composite:GPSAltitude", 12.5),
      ("XMP-tiff:Make", "Canon"),
      ("XMP-tiff:Model", "Canon EOS 5D Mark IV"),
      ("XMP-exifEX:LensModel", "EF24-70mm f/2.8L II USM"),
      ("XMP-exif:FNumber", 2.8),
      ("XMP-exif:ExposureTime", 0.004),
      ("XMP-exif:ISO", 400.0),
      ("XMP-exif:FocalLength", 35.0),
      ("XMP-exif:FlashFired", true),
      ("XMP-photoshop:Country", "Norway"),
      ("XMP-iptcCore:CountryCode", "NO"),
      ("XMP-photoshop:State", "Innlandet"),
      ("XMP-photoshop:City", "Lom"),
      ("XMP-iptcCore:Location", "Bøverdalen"),
      ("XMP-iptcExt:LocationCreatedLocationName", "Galdhøpiggen"),
      ("XMP-mwg-coll:CollectionURI", SidecarAlbumUris),
    ];
    foreach (var (key, value) in expected)
    {
      Require(read.TryGetValue(key, out var actual) && Same(actual, value), $"The sidecar reads back {key} = {Describe(value)}: {(read.TryGetValue(key, out var found) ? found.GetRawText() : "absent")}.");
    }

    var again = Path.Combine(folder, "again.xmp");
    Require(tool.CreateSidecar(again, tags, CancellationToken.None).Success && File.ReadAllBytes(again).AsSpan().SequenceEqual(File.ReadAllBytes(path)), "Two sidecars of one record are the same bytes.");
    var below = Path.Combine(folder, "below.xmp");
    Require(tool.CreateSidecar(below, ExportMetadataTags.ForSidecar(Full with { Position = new ExportPosition(-33.8568, 151.2153, -12.5, "gps") }, []), CancellationToken.None).Success
        && Same(Read(reader, below)["Composite:GPSAltitude"], -12.5) && Same(Read(reader, below)["XMP-exif:GPSLatitude"], -33.8568),
        "An altitude below the sea reads back below zero, a south latitude below zero.");
    Require(tool.CreateSidecar(path, tags, CancellationToken.None) is { Success: false, Error: "The sidecar path must be a new .xmp file." }, "A sidecar is never made over a file that is there.");
    var none = Path.Combine(folder, "none.xmp");
    var emptyMade = tool.CreateSidecar(none, ExportMetadataTags.ForSidecar(Empty, []), CancellationToken.None);
    var emptyRead = emptyMade.Success ? Read(reader, none) : new Dictionary<string, JsonElement>();
    Require(emptyMade.Success && File.Exists(none) && Same(emptyRead["File:FileType"], "XMP") && !emptyRead.Keys.Any(key => key.StartsWith("XMP-", StringComparison.Ordinal)),
        $"A record without any value still gets a sidecar, an XMP file without tags: {emptyMade.Error}; {string.Join(",", emptyRead.Keys)}.");
    Require(!File.ReadAllText(path).Contains("xmptk", StringComparison.Ordinal), "The sidecar names no version of exiftool.");
    Console.WriteLine($"  Export sidecar: {expected.Length} values read back from a new XMP file, the albums as two collection URIs in order, the same bytes twice.");
  }

  /// <summary>The record on a real import of twenty photos with tags of their own, after the user's title, caption, keyword and place.</summary>
  public static async Task RunImportedRecordAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "import-10k");
    await GoalFolder.UseAsync("export-record", async root =>
    {
      await using var source = await SourceLibrary.PlantAsync(repoRoot, root, extras: false);
      Dictionary<string, ExportItemMetadata> records;
      using (var connection = PipelineSqlite.OpenRead(source.Engine.DatabasePath))
      {
        records = ExportMetadataReader.Read(connection, source.Photos, new LibraryPlaceSources());
      }

      ExportItemMetadata Photo(int number) => records[source.Photos[number - 1]];
      Require(records.Count == 20, $"Every active photo has a record: {records.Count}.");
      Require(Photo(1).Title == "Owner title" && Photo(1).FlashFired == true, $"Photo 1: the user's title and the flash of its file: {Photo(1)}.");
      Require(Photo(2).Description is null && Photo(2).Title == "File title", $"Photo 2: the caption the user cleared is none: {Photo(2)}.");
      Require(Photo(3).Keywords.SequenceEqual(["harbour", "boats", "Hytta"]), $"Photo 3: the file's keywords, then the user's: {string.Join(",", Photo(3).Keywords)}.");
      Require(Photo(4).Position is { Latitude: 59.9, Longitude: 10.7, Source: "user", Altitude: null } && Photo(4).FlashFired is null, $"Photo 4: the user's point without an altitude: {Photo(4)}.");
      Require(Photo(5).Position is null, $"Photo 5: no position: {Photo(5)}.");
      var (latitude, longitude) = source.PositionOf(6);
      Require(Photo(6).Position is { Source: "gps", Altitude: 12.5 } six && Math.Abs(six.Latitude - latitude) < 1e-7 && Math.Abs(six.Longitude - longitude) < 1e-7, $"Photo 6: its GPS with the altitude: {Photo(6)}.");
      Require(records.Values.All(record => record is { CameraMake: "Canon", CameraModel: "Canon EOS 5D Mark IV", LensModel: "EF24-70mm f/2.8L II USM", Aperture: 2.8, ExposureTime: 0.004, Iso: 400, FocalLength: 35, Precision: "datetime" }),
          $"Every photo has the camera values and a capture time: {string.Join("; ", records.Values.Where(record => record.CameraMake != "Canon" || record.Precision != "datetime"))}.");
      Console.WriteLine("  Export record of an import: the user's title, a cleared caption, an added keyword and point, the file's GPS with altitude and camera values.");
      return true;
    });
  }

  /// <summary>Which position is written: an inferred place gives none, a rough place its centre.</summary>
  public static void RunPositionRule()
  {
    using (var library = new PlacesTestLibrary())
    {
      var early = library.AddItem("2021-05-17T14:10:00");
      var gps = library.AddItem("2021-05-17T14:00:00", GeodataTests.Town.Lat, GeodataTests.Town.Lon);
      library.Name(early);
      library.Infer(early);
      library.Name(gps);
      library.Infer(gps);
      Require(library.Scalar<string>("SELECT how FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", early)) == "nearby", "The photo without GPS got the inferred place nearby.");
      using var connection = PipelineSqlite.OpenRead(library.Path);
      var records = ExportMetadataReader.Read(connection, [early, gps], library.Sources);
      Require(records[early].Position is null && records[early].Place is null && ExportMetadataTags.ForFile(records[early], video: false).Remove.Contains("GPS:All"), $"An inferred place gives no position or place, and the GPS tags are removed: {records[early]}.");
      Require(records[gps].Position is { Source: "gps", Latitude: 60.0, Longitude: 10.0 } && records[gps].Place is { Country: "Norway", CountryCode: "NO", Town: "Oslo", Local: "Sentrum" }, $"The GPS of the files is the position with its stored place: {records[gps]}.");

      // Unnamed area gives Place null; user_place gives its columns and never its label; non-ISO country_code becomes null.
      var unnamed = library.AddItem("2021-05-17T14:20:00", 60.5, 10.5);
      var userPlaceItem = library.AddItem("2021-05-17T14:25:00", GeodataTests.Town.Lat, GeodataTests.Town.Lon);
      var badCodeItem = library.AddItem("2021-05-17T14:30:00", GeodataTests.Town.Lat, GeodataTests.Town.Lon);
      library.Execute("""
          INSERT INTO places (id, level, kind, label, name, parent_id, local, town, county, country, country_code, latitude, longitude, updated_at)
          VALUES ('unnamed:test', 'unnamed_area', 'unnamed_area', 'Photo area near 60.5, 10.5', 'Photo area near 60.5, 10.5', NULL, NULL, NULL, NULL, 'Unnamed areas', NULL, 60.5, 10.5, '2026-01-01T00:00:00Z'),
                 ('user_place:cabin', 'user_place', 'spot', 'Secret Cabin Label', 'Secret Cabin Label, Oslo', NULL, 'Nordmarka', 'Oslo', 'Oslo', 'Norway', 'NO', 60.0, 10.0, '2026-01-01T00:00:00Z'),
                 ('town:badcode', 'town', 'named', 'Oslo', 'Oslo', NULL, NULL, 'Oslo', 'Oslo', 'Norway', 'nor', 60.0, 10.0, '2026-01-01T00:00:00Z');
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
          VALUES ($unnamed, 60.5, 10.5, 'gps', 1, 0, 'unnamed:test', 'u', 1, 'name_places', '2026-01-01T00:00:00Z'),
                 ($userItem, 60.0, 10.0, 'user', 1, 0, 'user_place:cabin', 'p', 1, 'name_places', '2026-01-01T00:00:00Z'),
                 ($badCode, 60.0, 10.0, 'gps', 1, 0, 'town:badcode', 'b', 1, 'name_places', '2026-01-01T00:00:00Z');
          """, ("$unnamed", unnamed), ("$userItem", userPlaceItem), ("$badCode", badCodeItem));
      var extra = ExportMetadataReader.Read(connection, [unnamed, userPlaceItem, badCodeItem], library.Sources);
      Require(extra[unnamed].Position is not null && extra[unnamed].Place is null, $"An unnamed area gives Place null: {extra[unnamed]}.");
      Require(extra[userPlaceItem].Place == new ExportPlaceNames("Norway", "NO", "Oslo", "Oslo", "Nordmarka", null),
          $"A user_place gives its hierarchy columns and never its label: {extra[userPlaceItem].Place}.");
      Require(extra[badCodeItem].Place == new ExportPlaceNames("Norway", null, "Oslo", "Oslo", null, null),
          $"A non-uppercase-2-letter country_code in places becomes null: {extra[badCodeItem].Place}.");
    }

    using (var library = new FaceTestLibrary())
    {
      var photos = new[] { library.AddItem("p0"), library.AddItem("p1") };
      foreach (var id in photos)
      {
        library.Execute("""
            INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, out_of_sight, assessed_at, state,
                standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p)
            VALUES ($id, 1, 'p', 'no_faces', 'read', 0, '2026-01-01T00:00:00Z', 'not_sensitive', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0);
            """, ("$id", id));
      }

      library.Execute("""
          INSERT INTO item_place_intent (minnex_item_id, latitude, longitude, how, radius_m, area_label, change_id)
          VALUES ($id, 61.2, 7.1, 'rough_sort', 60000, 'Sogn', 'seed');
          """, ("$id", photos[0]));
      Require(library.Scalar<string>("SELECT latitude || '|' || longitude || '|' || CAST(radius_m AS INTEGER) FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", photos[0])) == "61.2|7.1|60000", "The photo has a rough place area.");
      using var connection = PipelineSqlite.OpenRead(library.Path);
      var record = ExportMetadataReader.Read(connection, [photos[0]], null)[photos[0]];
      var tags = ExportMetadataTags.ForFile(record, video: false);
      Require(record.Position is { Latitude: 61.2, Longitude: 7.1, Altitude: null, Source: "area" } && record.Place is null
          && tags.Set["EXIF:GPSLatitude"]!.GetValue<double>() == 61.2 && tags.Remove.Contains("EXIF:GPSAltitude") && tags.Remove.Contains("XMP-photoshop:Country"),
          $"A rough place gives its centre without an altitude or place names: {record}.");
    }

    Console.WriteLine("  Export position: an inferred place writes no GPS, a rough place its centre.");
  }

  /// <summary>Real writes on copies of corpus files, read back with the extraction tool.</summary>
  public static void RunWrites(string repoRoot)
  {
    foreach (var corpus in new[] { "import-10k", "extended-formats", "video" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    var folder = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-writes", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var launcher = new DefaultExternalProcessLauncher();
    var options = MetadataExtractionToolOptions.FromEnvironment(Environment.GetEnvironmentVariable);
    using var tool = new ExiftoolWriteAdapter(launcher, new MetadataToolLocator(launcher), options);
    using var reader = new ExiftoolStayOpenAdapter(launcher, new MetadataToolLocator(launcher), options);
    if (tool.WritableExtensions(out var unavailable) is null)
    {
      throw new GroupSkippedException($"exiftool on the PATH ({unavailable})");
    }

    try
    {
      Console.WriteLine($"  Export writes with exiftool {ExportTestSupport.Exiftool("-ver").Trim()}.");
      WritesEveryImageTagAndRemovesNulls(repoRoot, folder, tool, reader);
      KeepsIptcTextAndWritesOtherLetters(repoRoot, folder, tool, reader);
      WritesOtherImageFormats(repoRoot, folder, tool, reader);
      WritesEveryVideoTag(repoRoot, folder, tool, reader);
      LeavesRawAndUnwritableFilesAndFailsRefusedOnes(repoRoot, folder, tool);
      KeepsMakerNotesAndPictureData(repoRoot, folder, tool);
      ReplacesSourceAndMicrosoftPeopleRegions(repoRoot, folder, tool, reader);
      CreatesANewSidecarThatReadsBack(folder, tool, reader);
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(folder);
    }
  }

  private static void WritesEveryImageTagAndRemovesNulls(string repoRoot, string folder, ExiftoolWriteAdapter tool, ExiftoolStayOpenAdapter reader)
  {
    var path = CopyOf(repoRoot, Jpeg, folder, "every.jpg");
    ExportTestSupport.Exiftool("-overwrite_original", "-q", "-IPTC:Country-PrimaryLocationCode=NOR", path);
    var tags = ExportMetadataTags.ForFile(Full, video: false);
    Require(tool.WriteTags(path, tags, CancellationToken.None) is { Success: true }, "The JPEG is written.");
    var read = Read(reader, path);
    (string Tag, string Key, object Value)[] expected =
    [
      ("XMP-dc:Title", "XMP-dc:Title", "Harbour at dusk"),
      ("IPTC:ObjectName", "IPTC:ObjectName", "Harbour at dusk"),
      ("IPTC:CodedCharacterSet", "IPTC:CodedCharacterSet", "\u001b%G"),
      ("XMP-dc:Description", "XMP-dc:Description", "Boats in the harbour"),
      ("IPTC:Caption-Abstract", "IPTC:Caption-Abstract", "Boats in the harbour"),
      ("XMP-dc:Subject", "XMP-dc:Subject", new[] { "harbour", "boats" }),
      ("IPTC:Keywords", "IPTC:Keywords", new[] { "harbour", "boats" }),
      ("EXIF:DateTimeOriginal", "ExifIFD:DateTimeOriginal", "2025:01:06 18:43:00"),
      ("EXIF:SubSecTimeOriginal", "ExifIFD:SubSecTimeOriginal", "25"),
      ("EXIF:OffsetTimeOriginal", "ExifIFD:OffsetTimeOriginal", "+01:00"),
      ("XMP-photoshop:DateCreated", "XMP-photoshop:DateCreated", "2025:01:06 18:43:00.25+01:00"),
      ("EXIF:Make", "IFD0:Make", "Canon"),
      ("EXIF:Model", "IFD0:Model", "Canon EOS 5D Mark IV"),
      ("EXIF:LensModel", "ExifIFD:LensModel", "EF24-70mm f/2.8L II USM"),
      ("EXIF:FNumber", "ExifIFD:FNumber", 2.8),
      ("EXIF:ExposureTime", "ExifIFD:ExposureTime", 0.004),
      ("EXIF:ISO", "ExifIFD:ISO", 400.0),
      ("EXIF:FocalLength", "ExifIFD:FocalLength", 35.0),
      ("XMP-exif:FlashFired", "XMP-exif:FlashFired", true),
      ("XMP-photoshop:Country", "XMP-photoshop:Country", "Norway"),
      ("IPTC:Country-PrimaryLocationName", "IPTC:Country-PrimaryLocationName", "Norway"),
      ("XMP-iptcCore:CountryCode", "XMP-iptcCore:CountryCode", "NO"),
      ("XMP-photoshop:State", "XMP-photoshop:State", "Innlandet"),
      ("IPTC:Province-State", "IPTC:Province-State", "Innlandet"),
      ("XMP-photoshop:City", "XMP-photoshop:City", "Lom"),
      ("IPTC:City", "IPTC:City", "Lom"),
      ("XMP-iptcCore:Location", "XMP-iptcCore:Location", "Bøverdalen"),
      ("IPTC:Sub-location", "IPTC:Sub-location", "Bøverdalen"),
      ("XMP-iptcExt:LocationCreated", "XMP-iptcExt:LocationCreatedLocationName", "Galdhøpiggen"),
      ("EXIF:GPSLatitude", "GPS:GPSLatitude", Latitude),
      ("EXIF:GPSLatitudeRef", "GPS:GPSLatitudeRef", "N"),
      ("EXIF:GPSLongitude", "GPS:GPSLongitude", Longitude),
      ("EXIF:GPSLongitudeRef", "GPS:GPSLongitudeRef", "E"),
      ("XMP-exif:GPSLatitude", "XMP-exif:GPSLatitude", Latitude),
      ("XMP-exif:GPSLongitude", "XMP-exif:GPSLongitude", Longitude),
      ("EXIF:GPSAltitude", "GPS:GPSAltitude", 12.5),
      ("EXIF:GPSAltitudeRef", "GPS:GPSAltitudeRef", 0.0),
      ("XMP-exif:GPSAltitude", "XMP-exif:GPSAltitude", 12.5),
      ("XMP-exif:GPSAltitudeRef", "XMP-exif:GPSAltitudeRef", 0.0),
    ];
    Require(tags.Set.Select(tag => tag.Key).Order(StringComparer.Ordinal).SequenceEqual(expected.Select(row => row.Tag).Order(StringComparer.Ordinal)), $"The table reads back every tag set: {string.Join(",", tags.Set.Select(tag => tag.Key))}.");
    foreach (var (tag, key, value) in expected)
    {
      Require(read.TryGetValue(key, out var actual) && Same(actual, value), $"{tag} reads back as {key} = {Describe(value)}: {(read.TryGetValue(key, out var found) ? found.GetRawText() : "absent")}; read {string.Join(", ", read.Where(entry => entry.Key.Contains(key.Split(':')[^1], StringComparison.Ordinal)).Select(entry => $"{entry.Key}={entry.Value.GetRawText()}"))}.");
    }

    Require(!read.ContainsKey("IPTC:Country-PrimaryLocationCode"), "IPTC:Country-PrimaryLocationCode is always removed.");
    var extractedPlace = FilePlaceNames.Of(EvidenceFrom(reader, path));
    Require(extractedPlace == new FilePlaceNames("Norway", "NO", "Innlandet", "Lom", "Bøverdalen", "Galdhøpiggen"),
        $"FilePlaceNames.Of on JPEG ExifTool output reads back the written place: {extractedPlace}.");

    Require(Same(read["Composite:SubSecDateTimeOriginal"], "2025:01:06 18:43:00.25+01:00") && Same(read["Composite:GPSAltitude"], 12.5), "The import's composite date and altitude read the written values.");

    // Non-Latin place names (Japanese) also write and read back cleanly on JPEG.
    var tokyoPlace = new ExportPlaceNames("Japan", "JP", "東京都", "渋谷区", null, null);
    Require(tool.WriteTags(path, ExportMetadataTags.ForFile(Full with { Place = tokyoPlace }, video: false), CancellationToken.None) is { Success: true }, "The JPEG with Japanese place names is written.");
    var tokyoRead = Read(reader, path);
    Require(Same(tokyoRead["XMP-photoshop:State"], "東京都") && Same(tokyoRead["IPTC:Province-State"], "東京都") && Same(tokyoRead["XMP-photoshop:City"], "渋谷区") && Same(tokyoRead["IPTC:City"], "渋谷区")
        && FilePlaceNames.Of(EvidenceFrom(reader, path)) == new FilePlaceNames("Japan", "JP", "東京都", "渋谷区", null, null),
        "Japanese place names read back from JPEG and parse via FilePlaceNames.Of.");

    var cleared = Full with { Description = null, Position = null, Place = null };
    Require(tool.WriteTags(path, ExportMetadataTags.ForFile(cleared, video: false), CancellationToken.None) is { Success: true }, "The second write is written.");
    read = Read(reader, path);
    var gps = read.Keys.Where(key => key.Contains("GPS", StringComparison.Ordinal)).ToArray();
    var placeLeft = read.Keys.Where(IsPlaceReadbackKey).ToArray();
    Require(!read.ContainsKey("XMP-dc:Description") && !read.ContainsKey("IPTC:Caption-Abstract") && gps.Length == 0 && placeLeft.Length == 0 && Same(read["XMP-dc:Title"], "Harbour at dusk"),
        $"A caption, position and place the record does not have are removed: GPS keys {string.Join(",", gps)}; place keys {string.Join(",", placeLeft)}.");

    var oddName = Path.Combine(folder, "Fja\u030Ard_写真", "Fja\u030Ard_写真.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(oddName)!);
    File.Copy(ExportTestSupport.CorpusFile(repoRoot, "import-10k", Jpeg["import-10k/".Length..]), oddName);
    Require(tool.WriteTags(oddName, tags, CancellationToken.None) is { Success: true } && Same(Read(reader, oddName)["XMP-dc:Title"], "Harbour at dusk"), "A file whose path holds a decomposed å and Japanese is written.");
    Console.WriteLine($"  Export JPEG write: {expected.Length} tags read back; a cleared caption and position removed; a name with a decomposed a-ring and Japanese written.");
  }

  private static void KeepsIptcTextAndWritesOtherLetters(string repoRoot, string folder, ExiftoolWriteAdapter tool, ExiftoolStayOpenAdapter reader)
  {
    var path = CopyOf(repoRoot, Jpeg, folder, "latin.jpg");
    ExportTestSupport.Exiftool("-overwrite_original", "-q", "-charset", "iptc=Latin", "-IPTC:By-line=Bjørn", path);
    var before = Read(reader, path);
    Require(Same(before["IPTC:By-line"], "Bjørn") && !before.ContainsKey("IPTC:CodedCharacterSet"), $"The source holds a Latin IPTC by-line: {before.GetValueOrDefault("IPTC:By-line").GetRawText()}.");
    Require(tool.WriteTags(path, ExportMetadataTags.ForFile(Empty with { Title = "東京の写真" }, video: false), CancellationToken.None) is { Success: true }, "The title outside the Latin letters is written.");
    var read = Read(reader, path);
    Require(Same(read["IPTC:ObjectName"], "東京の写真") && Same(read["XMP-dc:Title"], "東京の写真") && Same(read["IPTC:By-line"], "Bjørn"),
        $"The title reads back as written and the by-line keeps its text: {read["IPTC:ObjectName"].GetRawText()} {read["IPTC:By-line"].GetRawText()}.");
    Console.WriteLine("  Export IPTC: a Japanese title reads back as written, a Latin by-line keeps its letters.");
  }

  private static void WritesOtherImageFormats(string repoRoot, string folder, ExiftoolWriteAdapter tool, ExiftoolStayOpenAdapter reader)
  {
    foreach (var corpusPath in new[] { Heic, "photos/burkardt_data/png/underwater_bmx.png", "photos/imagemagick/PerlMagick/t/tiff/input_truecolor.tiff", "photos/wikimedia_commons/webp/barrier_guard_railing.webp" })
    {
      var path = CopyOf(repoRoot, "extended-formats/" + corpusPath, folder, Path.GetFileName(corpusPath));
      var written = tool.WriteTags(path, ExportMetadataTags.ForFile(Full, video: false), CancellationToken.None);
      Require(written.Success, $"{Path.GetFileName(path)} is written: {written.Error}.");
      var read = Read(reader, path);
      Require(Same(read["XMP-dc:Title"], "Harbour at dusk") && read.TryGetValue("Composite:GPSLatitude", out var latitude) && Same(latitude, Latitude),
          $"{Path.GetFileName(path)} holds the title and the position: {(read.TryGetValue("Composite:GPSLatitude", out var found) ? found.GetRawText() : "no latitude")}.");
    }

    Console.WriteLine("  Export HEIC, PNG, TIFF and WebP: each holds the title and the position.");
  }

  private static void WritesEveryVideoTag(string repoRoot, string folder, ExiftoolWriteAdapter tool, ExiftoolStayOpenAdapter reader)
  {
    var path = CopyOf(repoRoot, "extended-formats/" + Mp4, folder, "clip.mp4");
    ExportTestSupport.Exiftool("-overwrite_original", "-q", "-UserData:GPSCoordinates=10, 20", path);
    Require(Read(reader, path).ContainsKey("UserData:GPSCoordinates"), "The clip holds a UserData position before the write.");
    var tags = ExportMetadataTags.ForFile(Full, video: true);
    Require(tool.WriteTags(path, tags, CancellationToken.None) is { Success: true }, "The MP4 is written.");
    var read = Read(reader, path);
    (string Tag, string Key, object Value)[] expected =
    [
      ("XMP-dc:Title", "XMP-dc:Title", "Harbour at dusk"),
      ("XMP-dc:Description", "XMP-dc:Description", "Boats in the harbour"),
      ("XMP-dc:Subject", "XMP-dc:Subject", new[] { "harbour", "boats" }),
      ("Keys:CreationDate", "Keys:CreationDate", "2025:01:06 18:43:00+01:00"),
      ("XMP-photoshop:DateCreated", "XMP-photoshop:DateCreated", "2025:01:06 18:43:00.25+01:00"),
      ("Keys:Make", "Keys:Make", "Canon"),
      ("Keys:Model", "Keys:Model", "Canon EOS 5D Mark IV"),
      ("XMP-exifEX:LensModel", "XMP-exifEX:LensModel", "EF24-70mm f/2.8L II USM"),
      ("XMP-exif:FNumber", "XMP-exif:FNumber", 2.8),
      ("XMP-exif:ExposureTime", "XMP-exif:ExposureTime", 0.004),
      ("XMP-exif:ISO", "XMP-exif:ISO", 400.0),
      ("XMP-exif:FocalLength", "XMP-exif:FocalLength", 35.0),
      ("XMP-exif:FlashFired", "XMP-exif:FlashFired", true),
      ("XMP-photoshop:Country", "XMP-photoshop:Country", "Norway"),
      ("XMP-iptcCore:CountryCode", "XMP-iptcCore:CountryCode", "NO"),
      ("XMP-photoshop:State", "XMP-photoshop:State", "Innlandet"),
      ("XMP-photoshop:City", "XMP-photoshop:City", "Lom"),
      ("XMP-iptcCore:Location", "XMP-iptcCore:Location", "Bøverdalen"),
      ("XMP-iptcExt:LocationCreated", "XMP-iptcExt:LocationCreatedLocationName", "Galdhøpiggen"),
      ("Keys:GPSCoordinates", "Composite:GPSAltitude", 12.5),
      ("XMP-exif:GPSLatitude", "XMP-exif:GPSLatitude", Latitude),
      ("XMP-exif:GPSLongitude", "XMP-exif:GPSLongitude", Longitude),
    ];
    Require(tags.Set.Select(tag => tag.Key).Order(StringComparer.Ordinal).SequenceEqual(expected.Select(row => row.Tag).Order(StringComparer.Ordinal)), $"The table reads back every video tag set: {string.Join(",", tags.Set.Select(tag => tag.Key))}.");
    foreach (var (tag, key, value) in expected)
    {
      Require(read.TryGetValue(key, out var actual) && Same(actual, value), $"{tag} reads back as {key} = {Describe(value)}: {(read.TryGetValue(key, out var found) ? found.GetRawText() : "absent")}; read {string.Join(", ", read.Where(entry => entry.Key.Contains(key.Split(':')[^1], StringComparison.Ordinal)).Select(entry => $"{entry.Key}={entry.Value.GetRawText()}"))}.");
    }

    Require(FilePlaceNames.Of(EvidenceFrom(reader, path)) == new FilePlaceNames("Norway", "NO", "Innlandet", "Lom", "Bøverdalen", "Galdhøpiggen"),
        "FilePlaceNames.Of on MP4 ExifTool output reads back the written place.");
    Require(Same(read["Composite:GPSLatitude"], Latitude) && Same(read["Composite:GPSLongitude"], Longitude) && read.ContainsKey("Keys:GPSCoordinates") && !read.ContainsKey("UserData:GPSCoordinates"),
        "The position is the written one, in the Keys coordinates; the UserData position is gone.");

    var tokyoPlace = new ExportPlaceNames("Japan", "JP", "東京都", "渋谷区", null, null);
    Require(tool.WriteTags(path, ExportMetadataTags.ForFile(Full with { Place = tokyoPlace }, video: true), CancellationToken.None) is { Success: true }, "The MP4 with Japanese place names is written.");
    Require(FilePlaceNames.Of(EvidenceFrom(reader, path)) == new FilePlaceNames("Japan", "JP", "東京都", "渋谷区", null, null),
        "Japanese place names read back from MP4 via FilePlaceNames.Of.");

    Require(tool.WriteTags(path, ExportMetadataTags.ForFile(Full with { Position = null, Place = null }, video: true), CancellationToken.None) is { Success: true }, "The MP4 is written without a position or place.");
    var afterClear = Read(reader, path);
    var gps = afterClear.Keys.Where(key => key.Contains("GPS", StringComparison.Ordinal)).ToArray();
    var placeLeft = afterClear.Keys.Where(IsPlaceReadbackKey).ToArray();
    Require(gps.Length == 0 && placeLeft.Length == 0, $"A video without a position or place holds no GPS or place key: GPS={string.Join(",", gps)} place={string.Join(",", placeLeft)}.");
    Console.WriteLine($"  Export MP4 write: {expected.Length} tags read back; without a position or place no GPS or place key is left.");
  }

  private static void LeavesRawAndUnwritableFilesAndFailsRefusedOnes(string repoRoot, string folder, ExiftoolWriteAdapter tool)
  {
    var text = Path.Combine(folder, "x.jpg");
    File.WriteAllText(text, "This is not a picture.");
    var refused = tool.WriteTags(text, ExportMetadataTags.ForFile(Full, video: false), CancellationToken.None);
    Require(refused is { Success: false } && refused.Error!.StartsWith("Error:", StringComparison.Ordinal), $"A text file named x.jpg is refused with exiftool's error: {refused}.");

    using var library = new FaceTestLibrary();
    var item = library.AddItem("x");
    var writer = new ExportMetadataWriter(library.Path, tool, MediaFormatCatalog.CreateDefault(), () => null);
    var target = Path.Combine(folder, "staged");
    Directory.CreateDirectory(target);
    foreach (var (corpus, corpusPath) in new[] { ("extended-formats", Raw), ("video", Avi), ("extended-formats", CompactHeif) })
    {
      var name = Path.GetFileName(corpusPath);
      var staged = Path.Combine(target, $"{name}.{Guid.NewGuid():N}.staged");
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, corpus, corpusPath), staged);
      var message = writer.AfterCopy(staged, Row(item, name), new ExportWriteOptions(EmbedMetadataInFiles: true), CancellationToken.None);
      Require(message is null && ExportTestSupport.Sha256(staged) == ExportTestSupport.Manifest(repoRoot, corpus)[corpusPath].Sha256, $"{name} is left byte for byte: {message}.");
      File.Delete(staged);
    }

    var stagedTextDefault = Path.Combine(target, $"x.jpg.{Guid.NewGuid():N}.staged");
    File.Copy(text, stagedTextDefault);
    var defaultBytes = File.ReadAllBytes(stagedTextDefault);
    var defaultResult = writer.AfterCopy(stagedTextDefault, Row(item, "x.jpg"), default, CancellationToken.None);
    Require(defaultResult is null && File.ReadAllBytes(stagedTextDefault).SequenceEqual(defaultBytes), $"With embedMetadataInFiles off, AfterCopy leaves even a non-image file untouched: {defaultResult}.");
    File.Delete(stagedTextDefault);

    var stagedText = Path.Combine(target, $"x.jpg.{Guid.NewGuid():N}.staged");
    File.Copy(text, stagedText);
    var failed = writer.AfterCopy(stagedText, Row(item, "x.jpg"), new ExportWriteOptions(EmbedMetadataInFiles: true), CancellationToken.None);
    var left = Directory.EnumerateFiles(target).Select(Path.GetFileName).ToArray();
    Require(failed is not null && failed.StartsWith("Error:", StringComparison.Ordinal) && left.Length == 0, $"A file exiftool refuses fails with its error and leaves nothing: {failed}; left {string.Join(",", left)}.");
    Console.WriteLine("  Export of RAW, AVI and a HEIF exiftool reads as a video: left byte for byte; a refused file fails with exiftool's error and leaves no file.");
  }

  private static void KeepsMakerNotesAndPictureData(string repoRoot, string folder, ExiftoolWriteAdapter tool)
  {
    var raw = ExportTestSupport.CorpusFile(repoRoot, "extended-formats", Raw);
    var path = Path.Combine(folder, "makernotes.jpg");
    ExportTestSupport.Exiftool("-b", "-PreviewImage", "-w", Path.Combine(folder, "%f.preview.jpg"), raw);
    File.Move(Path.Combine(folder, "DSC04126.preview.jpg"), path);
    ExportTestSupport.Exiftool("-overwrite_original", "-q", "-tagsfromfile", raw, "-Make", "-Model", "-MakerNotes", path);
    var before = MakerNotes(path);
    var hash = ExportTestSupport.ImageDataHash(path);
    Require(before.Count > 50, $"The JPEG holds the maker notes of the ARW: {before.Count} keys.");
    var camera = ExportTestSupport.Exiftool("-s3", "-IFD0:Make", "-IFD0:Model", path).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    Require(tool.WriteTags(path, ExportMetadataTags.ForFile(Full with { CameraMake = camera[0], CameraModel = camera[1] }, video: false), CancellationToken.None) is { Success: true }, "The JPEG with maker notes is written.");
    var after = MakerNotes(path);
    var changed = before.Where(entry => !after.TryGetValue(entry.Key, out var value) || value != entry.Value).Select(entry => entry.Key).ToArray();
    Require(changed.Length == 0 && after.Count == before.Count && ExportTestSupport.ImageDataHash(path) == hash, $"Every maker note and the picture data are unchanged: {string.Join(",", changed)}.");
    Console.WriteLine($"  Export keeps {before.Count} maker notes and the picture data.");
  }

  /// <summary>
  /// A real write on a JPEG that already holds an MWG region (Old Name) and a Microsoft People region (Other Name)
  /// replaces them with the exported regions (Kari Nordmann and one unnamed Pet region) and leaves neither old name.
  /// </summary>
  private static void ReplacesSourceAndMicrosoftPeopleRegions(string repoRoot, string folder, ExiftoolWriteAdapter tool, ExiftoolStayOpenAdapter reader)
  {
    var path = CopyOf(repoRoot, Jpeg, folder, "regions-replace.jpg");
    ExportTestSupport.Exiftool(
        "-overwrite_original", "-q", "-struct",
        "-XMP-mwg-rs:RegionInfo={AppliedToDimensions={W=640,H=480,Unit=pixel},RegionList=[{Name=Old Name,Type=Face,Area={X=0.2,Y=0.2,W=0.1,H=0.1,Unit=normalized}}]}",
        "-XMP-MP:RegionInfoMP={Regions=[{PersonDisplayName=Other Name,Rectangle=0.1, 0.1, 0.2, 0.2}]}",
        path);
    var beforeNames = EmbeddedPersonNames.Of(EvidenceFrom(reader, path));
    Require(beforeNames.Any(n => n.Name == "Old Name") && beforeNames.Any(n => n.Name == "Other Name"),
        $"Source JPEG starts with both Old Name (MWG) and Other Name (Microsoft): {string.Join(", ", beforeNames.Select(n => n.Name))}");

    var people = new ExportFilePeople(
        [
          new ExportRegion("Kari Nordmann", ExportPeople.FaceType, 0.4, 0.35, 0.16, 0.22),
          new ExportRegion(null, ExportPeople.PetType, 0.72, 0.65, 0.18, 0.20),
        ],
        []);
    var written = tool.WriteTags(path, ExportMetadataTags.ForFile(Full, video: false, people, aiValues: true), CancellationToken.None);
    Require(written is { Success: true }, $"Writing replacement regions succeeds: {written.Error}");

    var after = EmbeddedPersonNames.Of(EvidenceFrom(reader, path));
    Require(after.Count == 2
        && after[0].Name == "Kari Nordmann" && after[0].Source == EmbeddedPersonNames.FileSource
        && after[0].Box is { } b0 && Math.Abs(b0.CenterX - 0.4) < 1e-6 && Math.Abs(b0.CenterY - 0.35) < 1e-6 && Math.Abs(b0.Width - 0.16) < 1e-6 && Math.Abs(b0.Height - 0.22) < 1e-6
        && after[1].Name is null && after[1].Source == EmbeddedPersonNames.FilePetSource
        && after[1].Box is { } b1 && Math.Abs(b1.CenterX - 0.72) < 1e-6 && Math.Abs(b1.CenterY - 0.65) < 1e-6 && Math.Abs(b1.Width - 0.18) < 1e-6 && Math.Abs(b1.Height - 0.20) < 1e-6,
        $"After write, only Kari Nordmann and the unnamed Pet region remain (no Old Name or Other Name): {string.Join("; ", after.Select(n => $"{n.Name ?? "<null>"}|{n.Source}|{n.Box}"))}");
    Console.WriteLine("  Export regions write: source MWG and Microsoft People regions removed; named Face and unnamed Pet regions read back.");
  }

  /// <summary>Every key of the MakerNotes family with its value as text.</summary>
  private static Dictionary<string, string> MakerNotes(string path)
  {
    var listed = JsonNode.Parse(ExportTestSupport.Exiftool("-j", "-G0:1", "-a", "-n", "-MakerNotes:All", path))!.AsArray().Single()!.AsObject();
    return listed.Where(entry => entry.Key.StartsWith("MakerNotes:", StringComparison.Ordinal)).ToDictionary(entry => entry.Key, entry => entry.Value!.ToJsonString(), StringComparer.Ordinal);
  }

  private static ExportFileRow Row(string minnexItemId, string fileName) => new("export_test", 0, 0, minnexItemId, "visual", "file_copy_test", string.Empty, fileName, 0);

  private static string CopyOf(string repoRoot, string corpusPath, string folder, string name)
  {
    var slash = corpusPath.IndexOf('/');
    var path = Path.Combine(folder, name);
    File.Copy(ExportTestSupport.CorpusFile(repoRoot, corpusPath[..slash], corpusPath[(slash + 1)..]), path, overwrite: true);
    return path;
  }

  internal static bool IsPlaceReadbackKey(string key) => key is
      "XMP-photoshop:Country" or "IPTC:Country-PrimaryLocationName" or "XMP-iptcCore:CountryCode" or "IPTC:Country-PrimaryLocationCode"
      or "XMP-photoshop:State" or "IPTC:Province-State" or "XMP-photoshop:City" or "IPTC:City"
      or "XMP-iptcCore:Location" or "IPTC:Sub-location" or "XMP-iptcExt:LocationCreated" or "XMP-iptcExt:LocationCreatedLocationName";

  private static string EvidenceFrom(ExiftoolStayOpenAdapter reader, string path)
  {
    var result = reader.ExtractBatch([path], CancellationToken.None).Single();
    Require(result.Outcome == MetadataToolInvocationOutcome.Success && result.Output is not null, $"exiftool reads {path}: {result.ErrorMessage}");
    return JsonSerializer.Serialize(new { media = new { exiftool = result.Output!.Value } });
  }

  /// <summary>The tags of a file as the import reads them, each key without its copy number.</summary>
  internal static Dictionary<string, JsonElement> Read(ExiftoolStayOpenAdapter reader, string path)
  {
    var result = reader.ExtractBatch([path], CancellationToken.None).Single();
    Require(result.Outcome == MetadataToolInvocationOutcome.Success, $"exiftool reads {path}: {result.ErrorMessage}");
    // The import reads a key without its copy number, the first copy first (ExiftoolKeys).
    var tags = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
    foreach (var property in result.Output!.Value.EnumerateObject().Select(property => (Key: ExiftoolKeys.WithoutCopy(property.Name, out var copy), Copy: copy, property.Value)).OrderBy(entry => entry.Copy))
    {
      tags.TryAdd(property.Key, property.Value.Clone());
    }

    return tags;
  }

  /// <summary>Whether a value read back is the value written: text exactly, numbers within 1e-7 (relative for large ones), lists in order.</summary>
  internal static bool Same(JsonElement actual, object expected) => expected switch
  {
    string text => actual.ValueKind == JsonValueKind.String ? actual.GetString() == text : actual.ValueKind == JsonValueKind.Number && actual.GetRawText() == text,
    double number => actual.ValueKind == JsonValueKind.Number && Math.Abs(actual.GetDouble() - number) <= 1e-7 * Math.Max(1, Math.Abs(number)),
    bool flag => actual.ValueKind == (flag ? JsonValueKind.True : JsonValueKind.False),
    string[] list => actual.ValueKind == JsonValueKind.Array ? actual.EnumerateArray().Select(entry => entry.GetString()).SequenceEqual(list) : list.Length == 1 && Same(actual, list[0]),
    _ => false,
  };

  private static string Describe(object value) => value is string[] list ? string.Join(", ", list) : Convert.ToString(value, CultureInfo.InvariantCulture)!;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>A launcher whose exiftool answers each batch from a script; the version probe answers 13.59.</summary>
  private sealed class ScriptedLauncher(Func<IReadOnlyList<string>, (string[]? Output, string StdErr)> answer) : IExternalProcessLauncher
  {
    public ScriptedProcess? Tool { get; private set; }

    /// <summary>Every exiftool process started, the first first.</summary>
    public List<ScriptedProcess> Tools { get; } = new();

    public ExternalToolProcessStartInfo? ToolStart { get; private set; }

    public IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo)
    {
      if (startInfo.Arguments is ["-ver"])
      {
        return new VersionProcess();
      }

      ToolStart = startInfo;
      Tool = new ScriptedProcess(answer);
      Tools.Add(Tool);
      return Tool;
    }
  }

  /// <summary>A stay-open exiftool: each <c>-execute</c> ends a batch, whose script gives its output and standard error; a null output never gets ready.</summary>
  private sealed class ScriptedProcess(Func<IReadOnlyList<string>, (string[]? Output, string StdErr)> answer) : IExternalToolProcess
  {
    private readonly List<string> batch = new();
    private readonly Queue<string> output = new();
    private string stdErr = string.Empty;

    public List<IReadOnlyList<string>> Batches { get; } = new();

    public bool HasExited { get; private set; }

    /// <summary>When set, every input line fails with a system error that names this path, and standard error stays empty.</summary>
    public string? BrokenInput { get; set; }

    public int ExitCode => 0;

    public void WriteInputLine(string line)
    {
      if (HasExited)
      {
        throw new IOException("The process has exited.");
      }

      if (BrokenInput is not null)
      {
        throw new IOException($"The pipe has been ended while writing {BrokenInput}.");
      }

      if (line != "-execute")
      {
        batch.Add(line);
        return;
      }

      var lines = batch.ToArray();
      batch.Clear();
      if (lines is ["-stay_open", "False"])
      {
        HasExited = true;
        return;
      }

      Batches.Add(lines);
      var (lines2, error) = answer(lines);
      stdErr += error;
      if (lines2 is null)
      {
        return;
      }

      foreach (var line2 in lines2)
      {
        output.Enqueue(line2);
      }

      output.Enqueue("{ready}");
    }

    public string? ReadOutputLine(TimeSpan timeout, out bool endOfOutput)
    {
      endOfOutput = HasExited && output.Count == 0;
      if (output.TryDequeue(out var line))
      {
        return line;
      }

      Thread.Sleep(5);
      return null;
    }

    public bool WaitForExit(TimeSpan timeout) => HasExited;

    public void Kill() => HasExited = true;

    public string DrainStandardError()
    {
      var text = stdErr;
      stdErr = string.Empty;
      return text;
    }

    public void Dispose() => HasExited = true;
  }

  private sealed class VersionProcess : IExternalToolProcess
  {
    private bool read;

    public bool HasExited => true;

    public int ExitCode => 0;

    public void WriteInputLine(string line) => throw new InvalidOperationException("The version probe takes no input.");

    public string? ReadOutputLine(TimeSpan timeout, out bool endOfOutput)
    {
      endOfOutput = read;
      if (read)
      {
        return null;
      }

      read = true;
      return "13.59";
    }

    public bool WaitForExit(TimeSpan timeout) => true;

    public void Kill()
    {
    }

    public string DrainStandardError() => string.Empty;

    public void Dispose()
    {
    }
  }
}

/// <summary>
/// The library the export tests export from: the first twenty photos of the regression list with their dates and
/// positions, camera values, a title, caption, keywords and flash on three, no GPS on the fifth, and the user's title,
/// cleared caption, added keyword and point on the first four. With <c>extras</c> the sixth photo has a name with a
/// decomposed å and Japanese, a HEIC, an MP4, a RAW file and an AVI are beside them, and the user wrote a title on the
/// MP4, a title and a keyword on the RAW file, and a title and a caption on the AVI.
/// </summary>
internal sealed class SourceLibrary : IAsyncDisposable
{
  private readonly string[][] rows;

  private SourceLibrary(EngineImportLibrary engine, string folder, string[][] rows, string[] photos, string[] extras)
  {
    Engine = engine;
    Folder = folder;
    this.rows = rows;
    Photos = photos;
    Extras = extras;
  }

  public EngineImportLibrary Engine { get; }

  public string Folder { get; }

  /// <summary>The minnex items of the twenty photos, in the order of the list.</summary>
  public string[] Photos { get; }

  /// <summary>The minnex items of the HEIC, the MP4, the RAW file and the AVI, when planted.</summary>
  public string[] Extras { get; }

  public IEnumerable<string> All => Photos.Concat(Extras);

  /// <summary>The signed position the list gives photo <paramref name="number"/>.</summary>
  public (double Latitude, double Longitude) PositionOf(int number)
  {
    var row = rows[number - 1];
    var latitude = double.Parse(row[3], CultureInfo.InvariantCulture) * (row[4] == "S" ? -1 : 1);
    var longitude = double.Parse(row[5], CultureInfo.InvariantCulture) * (row[6] == "W" ? -1 : 1);
    return (latitude, longitude);
  }

  public static async Task<SourceLibrary> PlantAsync(string repoRoot, string root, bool extras, Action<string, string[]>? beforeImport = null)
  {
    var rows = File.ReadAllLines(Path.Combine(repoRoot, "testdata", "regression", "trips-and-pets.csv")).Skip(1).Take(20).Select(line => line.Split(',')).ToArray();
    var folder = Path.Combine(EngineImportLibrary.PhotosOf(root), "Phone");
    Directory.CreateDirectory(folder);
    var names = rows.Select(row => Path.GetFileName(row[0])).ToArray();
    var csv = new System.Text.StringBuilder("SourceFile,DateTimeOriginal,CreateDate,GPSLatitude,GPSLatitudeRef,GPSLongitude,GPSLongitudeRef\n");
    foreach (var (row, name) in rows.Zip(names))
    {
      var target = Path.Combine(folder, name);
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, "import-10k", $"{ExportMetadataTests.Coco}/{name}"), target);
      csv.Append(string.Join(',', new[] { target.Replace('\\', '/') }.Concat(row.Skip(1)))).Append('\n');
    }

    var prepared = Path.Combine(root, "positions.csv");
    File.WriteAllText(prepared, csv.ToString());
    ExportTestSupport.Exiftool($"-csv={prepared}", "-overwrite_original", "-q", "-q", folder);
    ExportTestSupport.Exiftool("-overwrite_original", "-q", "-q", "-Make=Canon", "-Model=Canon EOS 5D Mark IV", "-LensModel=EF24-70mm f/2.8L II USM", "-FNumber=2.8", "-ExposureTime=0.004",
        "-ISO=400", "-FocalLength=35", "-GPSAltitude=12.5", "-GPSAltitudeRef=Above Sea Level", folder);
    ExportTestSupport.Exiftool(new[] { "-overwrite_original", "-q", "-q", "-XMP-dc:Title=File title", "-XMP-dc:Description=File caption", "-XMP-dc:Subject=harbour", "-XMP-dc:Subject=boats", "-XMP-exif:FlashFired=True" }
        .Concat(names.Take(3).Select(name => Path.Combine(folder, name))).ToArray());
    ExportTestSupport.Exiftool("-overwrite_original", "-q", "-q", "-GPS:All=", Path.Combine(folder, names[4]));
    if (extras)
    {
      var renamed = $"Fja\u030Ard_写真_{names[5]}";
      File.Move(Path.Combine(folder, names[5]), Path.Combine(folder, renamed));
      names[5] = renamed;
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, "extended-formats", ExportMetadataTests.Heic), Path.Combine(folder, Path.GetFileName(ExportMetadataTests.Heic)));
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, "extended-formats", ExportMetadataTests.Mp4), Path.Combine(folder, Path.GetFileName(ExportMetadataTests.Mp4)));
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, "extended-formats", ExportMetadataTests.Raw), Path.Combine(folder, Path.GetFileName(ExportMetadataTests.Raw)));
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, "video", ExportMetadataTests.Avi), Path.Combine(folder, Path.GetFileName(ExportMetadataTests.Avi)));
    }

    beforeImport?.Invoke(folder, names);
    var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    try
    {
      await engine.WatchAsync(await engine.ImportAsync(folder), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
      string ItemOf(string name) => engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path IN ($path, $composed);", ("$path", name), ("$composed", name.Normalize(System.Text.NormalizationForm.FormC)))
          ?? throw new InvalidOperationException($"{name} is imported. Engine output:\n{EngineImportLibrary.Tail(engine.Output)}");
      var photos = names.Select(ItemOf).ToArray();
      var extraIds = extras
          ? new[] { ExportMetadataTests.Heic, ExportMetadataTests.Mp4, ExportMetadataTests.Raw, ExportMetadataTests.Avi }.Select(path => ItemOf(Path.GetFileName(path))).ToArray()
          : [];
      Require(photos.Distinct().Count() == 20, "The twenty photos are twenty minnex items.");
      await IntentAsync(engine, "setTitle", photos[0], new { text = "Owner title" });
      await IntentAsync(engine, "setCaption", photos[1], new { text = "" });
      await IntentAsync(engine, "addKeyword", photos[2], new { word = "Hytta" });
      await IntentAsync(engine, "setPlace", photos[3], new { location = new { lat = 59.9, lon = 10.7 } });
      if (extras)
      {
        await IntentAsync(engine, "setTitle", extraIds[1], new { text = "Video title" });
        await IntentAsync(engine, "setTitle", extraIds[2], new { text = "RAW title" });
        await IntentAsync(engine, "addKeyword", extraIds[2], new { word = "Fjell" });
        await IntentAsync(engine, "setTitle", extraIds[3], new { text = "AVI title" });
        await IntentAsync(engine, "setCaption", extraIds[3], new { text = "AVI caption" });
      }

      return new SourceLibrary(engine, folder, rows, photos, extraIds);
    }
    catch
    {
      await engine.DisposeAsync();
      throw;
    }
  }

  public ValueTask DisposeAsync() => Engine.DisposeAsync();

  private static async Task IntentAsync(EngineImportLibrary engine, string command, string target, object payload)
  {
    using var response = await engine.Http.PostAsJsonAsync($"/api/app/intent/{command}", new { targets = new[] { target }, payload, surface = "photo_view" });
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{command} on {target} is done: {(int)response.StatusCode} {text}");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
