using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// The osxphotos file beside a photo, read from the osxphotos project's own test records (Fixtures/osxphotos/real-*: real output,
/// see NOTICE.md) and from records generated for what those do not hold (bursts, a named pet, a caption).
/// </summary>
internal static class OsxPhotosTests
{
  public static void Run(string repoRoot)
  {
    var fixtures = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos");
    EveryRealRecordIsRecognisedBySchemaAndNotByName(fixtures);
    TheDateTitleKeywordsAndPlaceComeAsCandidates(fixtures);
    ApplesLabelsAreNotThePersonsKeywords(fixtures);
    TheFacesOfARealPhotoComeWithTheirBoxes(fixtures);
    ADateThePersonChangedBeatsTheFileAndOtherwiseTheFileWins(fixtures);
    TheRecordIsKeptWithoutTheExportersPaths(fixtures);
    BurstsFavouritesAndHiddenAreStoredInColumns(fixtures);
    AnExiftoolListingIsReadWithoutWarningAndRanksLast(fixtures);
    AFileThatIsNotOsxphotosOnlyWarns(fixtures);
    TheFacetsThatTheRecordFeedsAreRefreshedWhenAPhotoIsFusedAgain();
    ADateMovedByDaysIsAnEditAndAZoneIsNot(fixtures);
    TheEvidenceHoldsNoPathOfTheExportersComputer(fixtures);
  }

  private static void ADateMovedByDaysIsAnEditAndAZoneIsNot(string fixtures)
  {
    var record = Load(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json")).GetRawText();
    var original = Load(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json")).GetProperty("date_original").GetString()!;
    string SourceWhen(string date, string dateOriginal) =>
        OsxPhotosJson.Parse("x", JsonDocument.Parse(record.Replace(original, dateOriginal, StringComparison.Ordinal).Replace(Load(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json")).GetProperty("date").GetString()!, date, StringComparison.Ordinal)).RootElement)
            .Fields.Single(field => field.NormalizedName == "timestamp").Source;
    Require(SourceWhen("2019-04-16T14:40:24-07:00", "2019-04-15T14:40:24-07:00") == "osxphotos:date_changed", "A date a whole day later is an edit.");
    Require(SourceWhen("2019-04-15T14:40:24-07:00", "2019-04-15T14:40:24-04:00") == "osxphotos:date", "A gap of three hours is a time zone.");
    Require(SourceWhen("2020-04-15T10:25:51.100000-07:00", "2020-04-15T10:25:50.900000-04:00") == "osxphotos:date", "A time zone and a fraction of a second across a second boundary is still a zone.");
  }

  private static void TheEvidenceHoldsNoPathOfTheExportersComputer(string fixtures)
  {
    var folder = Path.Combine(Path.GetTempPath(), "osx-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var media = Path.Combine(folder, "p.jpg");
      File.WriteAllBytes(media, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      var text = File.ReadAllText(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json")).TrimEnd().TrimEnd('}') + ",\"path\":\"/Users/someone/wedding.jpg\",\"library\":\"/Users/someone/Photos.photoslibrary\"}";
      File.WriteAllText(media + ".osxphotos.json", text);
      var capture = new MetadataSidecarExtractor().Capture(media, new NoToolAdapter(), CancellationToken.None);
      var document = MetadataEvidenceBuilder.Build(media, new Dictionary<string, string>(), null, null, capture.Sidecars, null, Array.Empty<EvidenceNote>());
      var stored = Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document));
      Require(!stored.Contains("someone", StringComparison.Ordinal) && stored.Contains("\"face_info\"", StringComparison.Ordinal), "The stored evidence has no trace of the exporter's paths, and the rest of the record.");
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  /// <summary>
  /// A photo that runs again with a newer record changes its keywords, labels, favourite and hidden flag; fusion tells the library
  /// view which dimensions to ask again, so each facet the record feeds must be among them (found on the real app: a changed
  /// keyword stayed out of the Keywords filter).
  /// </summary>
  private static void TheFacetsThatTheRecordFeedsAreRefreshedWhenAPhotoIsFusedAgain()
  {
    foreach (var key in new[] { ApplePhotosFacetSource.KeywordsKey, ApplePhotosFacetSource.AppleKey, AppleHiddenFacetSource.DimensionKey, AiDimensions.Ai })
    {
      Require(FuseMetadataStageExecutor.Dimensions.Contains(key), $"Fusion refreshes the {key} facet of a photo it changed.");
    }
  }

  private static JsonElement Load(string path) => JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();

  private static IEnumerable<string> Records(string fixtures, string set) => Directory.EnumerateFiles(Path.Combine(fixtures, set), "*.osxphotos.json").Order(StringComparer.Ordinal);

  private static void EveryRealRecordIsRecognisedBySchemaAndNotByName(string fixtures)
  {
    var count = 0;
    foreach (var set in new[] { "real-26.1", "real-27.0", "generated" })
    {
      foreach (var path in Records(fixtures, set))
      {
        var root = Load(path);
        Require(OsxPhotosJson.HasSignature(root), $"{Path.GetFileName(path)} names its schema.");
        Require(!MetadataSidecarDetector.HasTakeoutSignature(root), $"{Path.GetFileName(path)} is no Takeout file.");
        count++;
      }
    }

    Require(count >= 28, $"The fixtures hold the real records of two libraries and the generated ones: {count}.");
    Require(!OsxPhotosJson.HasSignature(JsonDocument.Parse("""{"schema":"something-else/v1","uuid":"x"}""").RootElement), "A schema of another tool is not osxphotos.");
    Require(!OsxPhotosJson.HasSignature(JsonDocument.Parse("""{"uuid":"x"}""").RootElement), "A file without a schema is not recognised by its name alone.");
  }

  private static void TheDateTitleKeywordsAndPlaceComeAsCandidates(string fixtures)
  {
    var wedding = Load(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json"));
    var result = OsxPhotosJson.Parse("wedding.jpg.osxphotos.json", wedding);
    var by = result.Fields.ToLookup(field => field.NormalizedName);
    Require(by["timestamp"].Count() == 1 && by["timestamp"].Single().Source == "osxphotos:date", "One date, as Apple Photos holds it unchanged: a fraction of a second apart from the original date is no change.");
    Require(by["timestamp"].Single().NormalizedValue == "2019-04-15T14:40:24-04:00", $"With the offset of the photo: {by["timestamp"].Single().NormalizedValue}.");

    var changes = Records(fixtures, "real-26.1").Concat(Records(fixtures, "real-27.0")).Select(path => OsxPhotosJson.Parse("x", Load(path)).Fields.Where(field => field.NormalizedName == "timestamp").ToArray()).ToArray();
    Require(changes.All(fields => fields.Length == 1 && fields[0].Source == "osxphotos:date"), "No photo of the real libraries has a date the person changed: time zones of whole hours and fractions of seconds do not count.");
    var noDate = OsxPhotosJson.Parse("x", Load(Path.Combine(fixtures, "real-26.1", "IMG_1693.tif.osxphotos.json"))).Fields.Single(field => field.NormalizedName == "timestamp");
    Require(noDate.NormalizedValue!.StartsWith("2020-05-12T18:47:13", StringComparison.Ordinal), $"A record Apple Photos wrote the year 1970 for gives its original date: {noDate.NormalizedValue}.");
    Require(by["keywords"].Select(field => field.NormalizedValue).SequenceEqual(new[] { "wedding" }), "The person's own keyword.");
    Require(result.Fields.All(field => field.SourceCategory == "osxphotos" && field.ExtractedByAdapter == "osxphotos_parser"), "Each value says it comes from Apple Photos through osxphotos.");

    var london = Load(Path.Combine(fixtures, "real-26.1", "St_James_Park.jpg.osxphotos.json"));
    var located = OsxPhotosJson.Parse("St James Park.jpg.osxphotos.json", london);
    Require(located.Fields.Any(field => field.NormalizedName == "latitude") && located.Fields.Any(field => field.NormalizedName == "longitude"), "The place of a photo with a position gives a latitude and a longitude.");
    Require(!OsxPhotosJson.Parse("w", wedding).Fields.Any(field => field.NormalizedName == "latitude"), "A photo without a position gives none.");
  }

  private static void ApplesLabelsAreNotThePersonsKeywords(string fixtures)
  {
    var labelled = Records(fixtures, "real-27.0").Select(Load).Where(root => root.GetProperty("labels").GetArrayLength() > 0).ToArray();
    Require(labelled.Length >= 10, "The 27.0 library has Apple's own labels on most photos.");
    foreach (var root in labelled)
    {
      var labels = root.GetProperty("labels").EnumerateArray().Select(label => label.GetString()!).ToHashSet(StringComparer.Ordinal);
      var keywords = OsxPhotosJson.Parse("x", root).Fields.Where(field => field.NormalizedName == "keywords").Select(field => field.NormalizedValue!).ToArray();
      var set = root.GetProperty("keywords").EnumerateArray().Select(keyword => keyword.GetString()!).ToArray();
      Require(keywords.SequenceEqual(set), $"Only the keywords the person set count as keywords: {string.Join(",", keywords)}.");
      Require(!keywords.Any(labels.Contains) || set.Any(labels.Contains), "None of Apple's labels is a keyword unless the person set it too.");
    }
  }

  private static void TheFacesOfARealPhotoComeWithTheirBoxes(string fixtures)
  {
    var wedding = Load(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json"));
    var names = OsxPhotosJson.Names(wedding);
    Require(names.Count == 1 && names[0].Name == "Maria" && names[0].Source == "osxphotos" && names[0].Box is { } box
        && Math.Abs(box.CenterX - 0.4115) < 0.001 && Math.Abs(box.CenterY - 0.4230) < 0.001 && Math.Abs(box.Width - 0.3324) < 0.001 && Math.Abs(box.Height - 0.3829) < 0.001,
        $"A named face keeps its box (centre and size, top down): {string.Join(";", names.Select(name => $"{name.Name}|{name.Source}|{name.Box}"))}.");

    var pumpkins = Records(fixtures, "real-26.1").Select(Load).First(root => root.GetProperty("persons").GetArrayLength() == 2);
    var two = OsxPhotosJson.Names(pumpkins);
    Require(two.Select(name => name.Name).Order(StringComparer.Ordinal).SequenceEqual(new[] { "Katie", "Suzy" }) && two.All(name => name.Box is not null), "Two named faces, two boxes.");

    foreach (var unknown in Records(fixtures, "real-27.0").Select(Load).Where(root => root.GetProperty("persons").EnumerateArray().Any(person => person.GetString() == "_UNKNOWN_")))
    {
      Require(OsxPhotosJson.Names(unknown).Count == 0, "An unnamed face is no name.");
    }

    var pet = OsxPhotosJson.Names(Load(Path.Combine(fixtures, "generated", "pet-face.osxphotos.json")));
    Require(pet.Count == 1 && pet[0].Name == "King" && pet[0].Box is not null, "A pet named in Apple Photos comes in like a named face.");

    var evidence = EvidenceOf(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json"), "wedding.jpg");
    var fromEvidence = EmbeddedPersonNames.Of(evidence);
    Require(fromEvidence.Count == 1 && fromEvidence[0].Name == "Maria" && fromEvidence[0].Source == "osxphotos", "The names of an evidence document include Apple Photos' faces.");
  }

  private static void ADateThePersonChangedBeatsTheFileAndOtherwiseTheFileWins(string fixtures)
  {
    var record = Load(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json"));
    var unchanged = OsxPhotosJson.Parse("w", record).Fields.Single(field => field.NormalizedName == "timestamp");
    var changedJson = JsonDocument.Parse(record.GetRawText().Replace(record.GetProperty("date_original").GetString()!, "2001-02-03T04:05:06-07:00", StringComparison.Ordinal)).RootElement;
    var changed = OsxPhotosJson.Parse("w", changedJson).Fields.Single(field => field.NormalizedName == "timestamp");
    Require(unchanged.Source == "osxphotos:date" && changed.Source == "osxphotos:date_changed", "A date that differs from the original date is the person's change.");

    RawMetadataFieldRow Row(string value, string source, string category) =>
        new(Guid.NewGuid().ToString("N"), "timestamp", value, "datetime", value, source, category, "test", "photo.jpg", 0.9, "primary_file", 0);
    string Winner(params RawMetadataFieldRow[] rows) => new MetadataResolutionEngine(() => DateTimeOffset.Parse("2026-11-02T12:00:00Z")).Resolve(rows, DefaultResolutionRules.All).Decisions["captured_at"].SelectedBy;
    var exif = Row("2019-04-15T14:40:24", "ExifIFD:DateTimeOriginal", "exif");
    Require(Winner(exif, Row("2019-04-15T14:40:24-07:00", "osxphotos:date", "osxphotos")) == "rule:captured_at:exif:ExifIFD:DateTimeOriginal", "The photo's own metadata wins over Apple Photos' date.");
    Require(Winner(exif, Row("2001-02-03T04:05:06-07:00", "osxphotos:date_changed", "osxphotos")) == "rule:captured_at:osxphotos:osxphotos:date_changed", "A date the person changed in Apple Photos wins over the photo's own.");
    Require(Winner(Row("2023-04-15T14:40:24-07:00", "osxphotos:date", "osxphotos"), Row("2019-04-15T14:40:24", "filename:compact_datetime", "filename")) == "rule:captured_at:filename:*", "A filename datetime beats unchanged osxphotos:date.");
    Require(Winner(Row("2023-04-15T14:40:24-07:00", "osxphotos:date", "osxphotos"), new RawMetadataFieldRow(Guid.NewGuid().ToString("N"), "timestamp", "2019-04-15T00:00:00", "datetime", "2019-04-15", "filename:iso_date", "filename", "test", "2019-04-15.jpg", 0.8, "primary_file", 1)) == "rule:captured_at:filename:*", "A date-only filename beats unchanged osxphotos:date from another day.");
    Require(Winner(Row("2023-04-15T14:40:24-07:00", "osxphotos:date", "osxphotos"), new RawMetadataFieldRow(Guid.NewGuid().ToString("N"), "timestamp", "2019-04-15T00:00:00", "datetime", "2019:04:15", "IPTC:DateCreated", "iptc", "test", "photo.jpg", 0.8, "primary_file", 1)) == "rule:captured_at:iptc:IPTC:DateCreated", "IPTC:DateCreated beats unchanged osxphotos:date.");
    Require(Winner(Row("2023-04-15T14:40:24-07:00", "osxphotos:date", "osxphotos"), Row("2019-04-15T14:40:24", "XMP-xmp:CreateDate", "xmp")) == "rule:captured_at:xmp:XMP-xmp:CreateDate", "Embedded XMP-xmp:CreateDate beats unchanged osxphotos:date.");
    Require(Winner(Row("2019-04-15T14:40:24-07:00", "osxphotos:date", "osxphotos"), Row("2019-04-01T00:00:00", "folder:year_month", "folder"), Row("2024-01-01T00:00:00Z", "filesystem:modified", "filesystem")) == "rule:captured_at:osxphotos:osxphotos:date", "Unchanged osxphotos:date ranks above folder and filesystem dates.");
    Require(Winner(Row("2019-04-15T14:40:24", "EXIF:DateTimeOriginal", "exiftool_json"), Row("2019-04-15T14:40:25", "filename:compact_datetime", "filename")) == "rule:captured_at:exiftool_json:*", "An ExifTool listing ranks above a name and below the photo's own.");
  }

  private static void TheRecordIsKeptWithoutTheExportersPaths(string fixtures)
  {
    var raw = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json"))).RootElement;
    var withPaths = JsonDocument.Parse(raw.GetRawText().TrimEnd().TrimEnd('}') + ",\"path\":\"/Users/someone/Photos/wedding.jpg\",\"library\":\"/Users/someone/Photos.photoslibrary\",\"path_edited\":null}").RootElement;
    var kept = OsxPhotosJson.Kept(withPaths);
    Require(!kept.ContainsKey("path") && !kept.ContainsKey("library") && !kept.ContainsKey("path_edited"), "The paths of the exporter's computer are not kept.");
    Require(kept.ContainsKey("face_info") && kept.ContainsKey("score") && kept.ContainsKey("album_info") && kept.ContainsKey("exif_info") && kept.ContainsKey("uuid"), "Everything else is.");
    Require(!kept.ToJsonString().Contains("someone", StringComparison.Ordinal), "No trace of the paths.");
  }

  private static void BurstsFavouritesAndHiddenAreStoredInColumns(string fixtures)
  {
    var frames = Enumerable.Range(1, 3).Select(index => ApplePhotosRecords.Of(Load(Path.Combine(fixtures, "generated", $"burst-frame-{index}.osxphotos.json")))!).ToArray();
    Require(frames.Select(frame => frame.BurstId).Distinct().Single() == "B1111111-0000-4000-8000-000000000001", "Every frame of a burst names the same burst: the lowest uuid.");
    Require(frames.Select(frame => frame.BurstPicked).SequenceEqual(new[] { false, true, false }) && frames.Select(frame => frame.BurstDefaultPick).SequenceEqual(new[] { false, true, false }), "The picked frame and Apple's own pick.");
    Require(frames.All(frame => !frame.Hidden), "A frame that was not picked is not a hidden photo.");
    Require(frames[0].Record.Contains("\"burst_photos\"", StringComparison.Ordinal) && !frames[0].Record.Contains("exif_info\":{\"aperture\":null,\"bit_rate\":null,\"burst", StringComparison.Ordinal), "The burst's frames are kept as who they are.");

    var favourite = ApplePhotosRecords.Of(Load(Path.Combine(fixtures, "generated", "caption-favorite.osxphotos.json")))!;
    Require(favourite.Favorite && favourite.BurstId is null && favourite.OriginalFilename == "IMG_CAP.JPG", "Favourite and the original file name.");

    var hidden = ApplePhotosRecords.Of(Load(Path.Combine(fixtures, "real-26.1", "Pumpkins4.jpg.osxphotos.json")))!;
    Require(hidden.Hidden && hidden.AppleUuid.Length == 36, "A photo hidden in Apple Photos says so, with Apple's id.");
    Require(Records(fixtures, "real-26.1").Select(Load).Count(root => OsxPhotosJson.Flag(root, "hidden")) == 1, "Only that one is hidden in the real library.");
  }

  private static void AnExiftoolListingIsReadWithoutWarningAndRanksLast(string fixtures)
  {
    var folder = Path.Combine(Path.GetTempPath(), "osx-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var media = Path.Combine(folder, "a.jpg");
      File.WriteAllBytes(media, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.WriteAllText(media + ".json", """[{"SourceFile":"a.jpg","EXIF:DateTimeOriginal":"2019:04:15 14:40:24","XMP:Subject":["a","b"],"XMP:Title":"T"}]""");
      // Standalone ExifTool listing (without .osxphotos.json) emits its own timestamp and keywords.
      var standaloneCapture = new MetadataSidecarExtractor().Capture(media, new NoToolAdapter(), CancellationToken.None);
      var standaloneDoc = MetadataEvidenceBuilder.Build(media, new Dictionary<string, string>(), null, null, standaloneCapture.Sidecars, null, Array.Empty<EvidenceNote>());
      var standaloneMapped = MetadataEvidenceMapper.Map(standaloneDoc, 0, new DiscoveredFileRow("f", "j", null, "c", "r", "m", "new", media, "a.jpg", folder, 4, "2026-01-01T00:00:00.000Z", "jpg", "2026-01-01T00:00:00.000Z", media, FileCopyRevisions.Active, "r"));
      Require(standaloneMapped.Candidates.Any(field => field.SourceCategory == "exiftool_json" && field.NormalizedName == "timestamp"), "A standalone ExifTool listing keeps its timestamp candidate.");

      // With an osxphotos record beside it, redundant exiftool_json timestamps and keywords are suppressed while title remains.
      File.Copy(Path.Combine(fixtures, "real-26.1", "wedding.jpg.osxphotos.json"), media + ".osxphotos.json");
      var capture = new MetadataSidecarExtractor().Capture(media, new NoToolAdapter(), CancellationToken.None);
      Require(capture.FatalError is null && capture.Notes.Count == 0, $"An ExifTool listing causes no warning: {string.Join("; ", capture.Notes.Select(note => note.Message))}.");
      Require(capture.Sidecars.Select(sidecar => $"{sidecar.Candidate.SidecarType}={sidecar.Status}").Order(StringComparer.Ordinal).SequenceEqual(new[] { "exiftool_json=read", "osxphotos_json=read" }), "Both are read.");

      var document = MetadataEvidenceBuilder.Build(media, new Dictionary<string, string>(), null, null, capture.Sidecars, null, Array.Empty<EvidenceNote>());
      var mapped = MetadataEvidenceMapper.Map(document, 0, new DiscoveredFileRow("f", "j", null, "c", "r", "m", "new", media, "a.jpg", folder, 4, "2026-01-01T00:00:00.000Z", "jpg", "2026-01-01T00:00:00.000Z", media, FileCopyRevisions.Active, "r"));
      Require(!mapped.Candidates.Any(field => field.SourceCategory == "exiftool_json" && field.NormalizedName == "timestamp"), "With an osxphotos record beside it, redundant timestamps from the ExifTool listing are suppressed.");
      Require(mapped.Candidates.Any(field => field.SourceCategory == "exiftool_json" && field.NormalizedName == "title"), "Non-redundant fields from the ExifTool listing stay available.");
      Require(mapped.Candidates.Any(field => field.Source == "osxphotos:date") && mapped.Sidecars.Any(sidecar => sidecar.SidecarType == "osxphotos_json" && sidecar.Status == "read"), "The osxphotos file is a candidate source and a detected sidecar.");
      Require(mapped.Warnings.All(warning => warning.WarningType != "sidecar_signature_mismatch"), "No signature warning.");
      Require(!mapped.Candidates.Any(field => field.SourceCategory == "exiftool_json" && field.NormalizedName == "keywords"),
          "With an osxphotos record beside it, the keywords of the ExifTool listing (Apple's labels are among them) are not the person's keywords.");
      Require(mapped.Candidates.Any(field => field.Source == "osxphotos:keywords" && field.NormalizedValue == "wedding"), "The record's own keyword is.");
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  private static void AFileThatIsNotOsxphotosOnlyWarns(string fixtures)
  {
    var folder = Path.Combine(Path.GetTempPath(), "osx-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var media = Path.Combine(folder, "b.jpg");
      File.WriteAllBytes(media, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.WriteAllText(media + ".osxphotos.json", """{"uuid":"x"}""");
      var capture = new MetadataSidecarExtractor().Capture(media, new NoToolAdapter(), CancellationToken.None);
      Require(capture.FatalError is null && capture.Notes.Single().WarningType == "sidecar_signature_mismatch" && capture.Sidecars.Single().Status == "warning", "A file that names no schema is a warning, and the photo still imports.");
      File.WriteAllText(media + ".osxphotos.json", "{not json");
      capture = new MetadataSidecarExtractor().Capture(media, new NoToolAdapter(), CancellationToken.None);
      Require(capture.FatalError is null && capture.Notes.Single().WarningType == "sidecar_unreadable", "A file that is not JSON is a warning too.");
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  internal static JsonElement EvidenceOf(string recordPath, string mediaName)
  {
    var folder = Path.Combine(Path.GetTempPath(), "osx-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var media = Path.Combine(folder, mediaName);
      File.WriteAllBytes(media, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.Copy(recordPath, media + ".osxphotos.json");
      var capture = new MetadataSidecarExtractor().Capture(media, new NoToolAdapter(), CancellationToken.None);
      var document = MetadataEvidenceBuilder.Build(media, new Dictionary<string, string>(), null, null, capture.Sidecars, null, Array.Empty<EvidenceNote>());
      return JsonDocument.Parse(Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document))).RootElement.Clone();
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  private sealed class NoToolAdapter : IImageMetadataToolAdapter
  {
    public string AdapterName => "none";

    public MetadataToolAvailability ProbeAvailability() => throw new InvalidOperationException("No tool is probed here.");

    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No XMP file is read here.");

    public void Dispose()
    {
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
