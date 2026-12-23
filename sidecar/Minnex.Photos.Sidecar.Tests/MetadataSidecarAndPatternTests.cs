using System.Text.Json;
using Minnex.Photos.Sidecar;

internal static class MetadataSidecarAndPatternTests
{
  public static void Run()
  {
    DetectsBothXmpFormsAndSupplementalTakeoutNames();
    DetectsAppleEditedAaeOriginalAndOStemForms();
    DoesNotAssociateStemMismatchesOrMissingSidecars();
    DetectsSidecarsForUnicodePaths();
    ParsesTakeoutFieldsWithProvenance();
    RejectsJsonWithoutTakeoutSignature();
    TreatsAllZeroTakeoutGeoAsAbsent();
    ParsesXmlPlistAndAaeFields();
    DetectsBinaryPlistWithoutFailing();
    FailsMalformedXmlPlist();
    ParsesFilenamePatterns();
    ParsesFolderPatternsWithDepthPrecedence();
    TreatsOutOfRangeUnixTimestampsAsWarnings();
    TreatsPlaceholderDateFoldersAsNoMatch();
    ReadsFolderDatesAboveTheRootWithFileNameTimes();
    ReportsThePrecisionOfNameAndFolderSources();
    MapsApplePlistKeysInLowerCase();
    CapturesSidecarPayloadsStatusesAndFatalErrors();
  }

  private static void ReadsFolderDatesAboveTheRootWithFileNameTimes()
  {
    var day = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "images", "italy", "2007", "08", "03");

    var lone = FolderDateParser.Parse(Path.Combine(day, "152300_img1234.png")).Single();
    Require(lone.Source == "folder:year_month_day_nested" && lone.NormalizedValue == "2007-08-03T00:00:00", "A leading number that has not passed the series check gives no time; the day folder stays a date.");

    var timed = FolderDateParser.Parse(Path.Combine(day, "152300_img1234.png"), fileNameTimeTrusted: true).Single();
    Require(timed.Source == "folder:year_month_day_nested+filename_time" && timed.NormalizedValue == "2007-08-03T15:23:00", "A day folder takes a trusted time that starts the file name.");
    Require(timed.ConfidenceHint == 0.25 && timed.RawValue == "2007/08/03 152300", "A folder date with a time has confidence 0.25 and keeps both raw parts.");
    Require(FolderDateParser.Parse(Path.Combine(day, "15-23-00 party.jpg"), fileNameTimeTrusted: true).Single().NormalizedValue == "2007-08-03T15:23:00", "The time parts may be separated.");
    var isoTimed = FolderDateParser.Parse(Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "2007-08-03", "15.23.00_a.jpg"), fileNameTimeTrusted: true).Single();
    Require(isoTimed.Source == "folder:iso_date+filename_time" && isoTimed.NormalizedValue == "2007-08-03T15:23:00", "Date-named folders also take a file-name time.");

    foreach (var fileName in new[] { "256100_img.png", "236000_img.png", "1523001_img.jpg", "15-23_00 party.jpg", "img_152300.jpg" })
    {
      var plain = FolderDateParser.Parse(Path.Combine(day, fileName), fileNameTimeTrusted: true).Single();
      Require(plain.Source == "folder:year_month_day_nested" && plain.NormalizedValue == "2007-08-03T00:00:00" && plain.ConfidenceHint == 0.2, $"'{fileName}' does not start with a valid time and keeps the plain folder date.");
    }

    var dated = Path.Combine(day, "20070803_101010.jpg");
    Require(FilenameDateParser.Parse(dated).Single().NormalizedValue == "2007-08-03T10:10:10", "The file-name date is its own candidate.");
    Require(FolderDateParser.Parse(dated, fileNameTimeTrusted: true).Single().Source == "folder:year_month_day_nested", "A file-name date wins over a folder time.");

    // Importing the day folder itself as the root still dates the file from the folders above it.
    Require(FolderDateParser.Parse(Path.Combine(day, "IMG_0001.JPG")).Single().Source == "folder:year_month_day_nested", "Folders above the import root are read.");
    Require(FolderDateParser.Parse(Path.Combine(day, "2019", "152300_img.png"), fileNameTimeTrusted: true).Single().Source == "folder:year", "Only one folder candidate is emitted, from the folder closest to the file.");
  }

  private static void ReportsThePrecisionOfNameAndFolderSources()
  {
    Require(NameDatePrecision.ForSource("filename:compact_datetime") == "datetime" && NameDatePrecision.ForSource("filename:iso_8601") == "datetime", "File names with a time have datetime precision.");
    Require(NameDatePrecision.ForSource("filename:compact_date") == "date" && NameDatePrecision.ForSource("filename:whatsapp") == "date" && NameDatePrecision.ForSource("filename:iso_date_only") == "date", "Date-only file names have date precision.");
    Require(NameDatePrecision.ForSource("folder:year_month_day_nested") == "date" && NameDatePrecision.ForSource("folder:iso_date") == "date", "Day folders have date precision.");
    Require(NameDatePrecision.ForSource("folder:named_month") == "month" && NameDatePrecision.ForSource("folder:year_month_nested") == "month", "Month folders have month precision.");
    Require(NameDatePrecision.ForSource("folder:year") == "year" && NameDatePrecision.ForSource("folder:year_in_name") == "year", "Year folders have year precision.");
    Require(NameDatePrecision.ForSource("folder:iso_date+filename_time") == "datetime", "A folder day with a file-name time has datetime precision.");
    Require(NameDatePrecision.ForSource("ExifIFD:DateTimeOriginal") is null, "Other sources have no name precision.");
  }

  private static void MapsApplePlistKeysInLowerCase()
  {
    const string plist = """
                <?xml version="1.0" encoding="UTF-8"?>
                <plist version="1.0">
                <dict>
                  <key>CaptureDate</key><date>2019-06-15T14:32:00Z</date>
                  <key>LATITUDE</key><real>59.9127</real>
                  <key>Orientation</key><integer>6</integer>
                  <key>Unrelated</key><string>kept in evidence only</string>
                </dict>
                </plist>
                """;

    var read = ApplePlistParser.ReadEntries("IMG.aae", plist);
    Require(read.FatalError is null && read.Entries.Select(entry => entry.Key).SequenceEqual(new[] { "CaptureDate", "LATITUDE", "Orientation", "Unrelated" }), "Reading keeps every key and value pair as written.");
    var payload = ApplePlistParser.ToPayload(read.Entries);
    Require(ApplePlistParser.FromPayload(payload).SequenceEqual(read.Entries), "The stored pairs read back unchanged.");

    var mapped = ApplePlistParser.Map("IMG.aae", MetadataSidecarDetector.AppleAaeSidecarType, read.Entries);
    Require(mapped.Fields.Select(field => field.Source).SequenceEqual(new[] { "apple_aae:capturedate", "apple_aae:latitude", "apple_aae:orientation" }), "Sources are the category and the lower-case key.");
    Require(mapped.Fields[0].NormalizedValue == "2019-06-15T14:32:00+00:00" && mapped.Fields[1].NormalizedValue == "59.9127" && mapped.Fields[2].NormalizedValue == "6", "Values are unchanged.");
    Require(mapped.Fields.All(field => field.SourceFile == "IMG.aae" && field.RecordRelationship == "sidecar"), "Mapped fields name the sidecar label.");
    Require(ApplePlistParser.ReadEntries("C:/photos/IMG.plist", "<plist><dict><key>oops</key>").FatalError == ApplePlistParser.Parse("C:/photos/IMG.plist", MetadataSidecarDetector.ApplePlistSidecarType, "<plist><dict><key>oops</key>").FatalError, "Reading fails with the same message as parsing.");
    Require(ApplePlistParser.ReadEntries("C:/photos/IMG.plist", "<plist><array/></plist>").FatalError == "Apple plist sidecar 'C:/photos/IMG.plist' has no plist dictionary payload.", "A plist without a dictionary fails.");
  }

  private static void CapturesSidecarPayloadsStatusesAndFatalErrors()
  {
    using var root = TempRoot();
    var media = Write(root.Path, "IMG_4521.jpg");
    Write(root.Path, "IMG_4521.jpg.xmp");
    File.WriteAllText(Path.Combine(root.Path, "IMG_4521.json"), """{ "unrelated": true }""");
    File.WriteAllText(Path.Combine(root.Path, "IMG_4521.jpg.json"), """{ "title": "Beach", "photoTakenTime": { "timestamp": "1560609120" } }""");
    File.WriteAllText(Path.Combine(root.Path, "IMG_4521.plist"), "bplist00-binary");
    File.WriteAllText(Path.Combine(root.Path, "IMG_4521.aae"), """<?xml version="1.0"?><plist version="1.0"><dict><key>Orientation</key><integer>6</integer></dict></plist>""");
    using var xmpOutput = JsonDocument.Parse("""{ "SourceFile": "IMG_4521.jpg.xmp", "XMP-dc:Title": "Beach day", "ExifTool:Warning": "minor" }""");
    var xmp = new XmpAdapter(path => MetadataToolInvocationResult.Success(path, xmpOutput.RootElement.Clone()));

    var capture = new MetadataSidecarExtractor().Capture(media, xmp, CancellationToken.None);

    Require(capture.FatalError is null, "Readable and unrecognized sidecars do not fail the item.");
    Require(capture.Sidecars.Select(sidecar => (Path.GetFileName(sidecar.Candidate.SidecarPath), sidecar.Status, sidecar.Reader)).SequenceEqual(new (string, string, string?)[]
    {
      ("IMG_4521.jpg.xmp", "read", "exiftool"),
      ("IMG_4521.json", "warning", null),
      ("IMG_4521.jpg.json", "read", "takeout_parser"),
      ("IMG_4521.plist", "detected", null),
      ("IMG_4521.aae", "read", "plist_parser"),
    }), "Every detected sidecar is captured in detection order with its status and reader.");
    Require(capture.Sidecars[0].Payload!.Value.GetProperty("XMP-dc:Title").GetString() == "Beach day", "An XMP sidecar keeps the exiftool output.");
    Require(capture.Sidecars[2].Payload!.Value.GetProperty("title").GetString() == "Beach", "A Takeout sidecar keeps the parsed JSON.");
    Require(ApplePlistParser.FromPayload(capture.Sidecars[4].Payload!.Value).Single().Key == "Orientation", "An Apple XML plist keeps its key and value pairs.");
    Require(capture.Notes.Select(note => note.WarningType).SequenceEqual(new[] { "sidecar_signature_mismatch", "binary_plist_unsupported" }), "Unrecognized JSON and binary plists become notes.");

    File.WriteAllText(Path.Combine(root.Path, "IMG_4521.jpg.supplemental-metadata.json"), "{ not json");
    var fatal = new MetadataSidecarExtractor().Capture(media, xmp, CancellationToken.None);
    Require(fatal.FatalError?.StartsWith("Takeout sidecar '", StringComparison.Ordinal) == true, "A malformed supplemental Takeout sidecar fails the item.");
    var failedXmp = new MetadataSidecarExtractor().Capture(media, new XmpAdapter(path => MetadataToolInvocationResult.Failure(path, MetadataToolInvocationOutcome.ToolFailed, "boom")), CancellationToken.None);
    Require(failedXmp.FatalError == $"XMP sidecar '{Path.Combine(root.Path, "IMG_4521.jpg.xmp")}' could not be parsed: boom", "An unreadable XMP sidecar fails the item.");
  }

  private static void TreatsOutOfRangeUnixTimestampsAsWarnings()
  {
    using var document = JsonDocument.Parse("""
                { "photoTakenTime": { "timestamp": "999999999999999" }, "title": "Corrupted export" }
                """);

    var parsed = TakeoutJsonParser.Parse("C:/photos/IMG.json", document.RootElement);

    Require(parsed.FatalError is null, "Out-of-range Unix timestamps must not fail the item or the subtask.");
    Require(parsed.Warnings.Single().WarningType == "invalid_datetime_value", "Out-of-range Unix timestamps should warn as invalid datetimes.");
    var timestamp = parsed.Fields.Single(f => f.NormalizedName == "timestamp");
    Require(timestamp.NormalizedValue is null && timestamp.RawValue == "999999999999999" && timestamp.ConfidenceHint == 0.0, "The raw out-of-range value should persist with no normalized value and zero confidence.");
  }

  private static void TreatsPlaceholderDateFoldersAsNoMatch()
  {
    var root = LibraryRoot();
    Require(FolderDateParser.Parse(Path.Combine(root, "0000-01-01", "IMG.jpg")).Count == 0, "Placeholder zero-year folders must contribute nothing instead of failing extraction.");
    Require(FolderDateParser.Parse(Path.Combine(root, "9999-01-01", "IMG.jpg")).Count == 0, "Out-of-window folder years must contribute nothing.");
    var invalidMonth = FolderDateParser.Parse(Path.Combine(root, "2019-13-45", "IMG.jpg")).Single();
    Require(invalidMonth.Source == "folder:year_in_name", "Date-like folders with invalid calendar parts should fall back to the weakest year evidence.");
  }

  private static void DetectsBothXmpFormsAndSupplementalTakeoutNames()
  {
    using var root = TempRoot();
    var media = Write(root.Path, "IMG_4521.jpg");
    Write(root.Path, "IMG_4521.xmp");
    Write(root.Path, "IMG_4521.jpg.xmp");
    Write(root.Path, "IMG_4521.json");
    Write(root.Path, "IMG_4521.jpg.supplemental-metadata.json");
    Write(root.Path, "IMG_4521.plist");
    Write(root.Path, "IMG_4521.aae");

    var candidates = new MetadataSidecarDetector().Detect(media);

    Require(candidates.Count == 6, $"All adjacent sidecar forms should be detected, got {candidates.Count}.");
    Require(candidates.Count(c => c.SidecarType == "xmp") == 2, "Both XMP forms should be detected.");
    Require(candidates.Any(c => c.SidecarType == "xmp" && c.Form == SidecarForm.SameStem), "Stem-form XMP should be detected.");
    Require(candidates.Any(c => c.SidecarType == "xmp" && c.Form == SidecarForm.FullFilename), "Full-filename XMP should be detected.");
    Require(candidates.Any(c => c.SidecarType == "takeout_json" && c.Form == SidecarForm.Supplemental), "Supplemental Takeout naming should be detected.");
    Require(candidates.Any(c => c.SidecarType == "apple_plist"), "Apple plist sidecars should be detected.");
    Require(candidates.Any(c => c.SidecarType == "apple_aae"), "Apple AAE sidecars should be detected.");
  }

  private static void DetectsAppleEditedAaeOriginalAndOStemForms()
  {
    using var root = TempRoot();
    var editedHeic = Write(root.Path, "IMG_E3582.HEIC");
    var originalHeic = Write(root.Path, "IMG_3582.HEIC");
    var suffixEdited = Write(root.Path, "IMG_3582_edited.heic");
    Write(root.Path, "IMG_E3582.AAE");
    Write(root.Path, "IMG_3582.AAE");
    Write(root.Path, "IMG_O3582.AAE");

    var detector = new MetadataSidecarDetector();
    var editedCandidates = detector.Detect(editedHeic);
    Require(editedCandidates.Count == 3 && editedCandidates.All(c => c.SidecarType == MetadataSidecarDetector.AppleAaeSidecarType),
        $"IMG_E3582.HEIC must detect all three .AAE naming forms without duplicates; got {editedCandidates.Count}.");

    var suffixCandidates = detector.Detect(suffixEdited);
    Require(suffixCandidates.Count == 2 && suffixCandidates.All(c => c.SidecarType == MetadataSidecarDetector.AppleAaeSidecarType),
        $"IMG_3582_edited.heic must detect IMG_3582.AAE and IMG_O3582.AAE; got {suffixCandidates.Count}.");

    var originalCandidates = detector.Detect(originalHeic);
    Require(originalCandidates.Count == 1 && Path.GetFileName(originalCandidates[0].SidecarPath).Equals("IMG_3582.aae", StringComparison.OrdinalIgnoreCase),
        $"Plain IMG_3582.HEIC must detect only its own IMG_3582.AAE; got {string.Join(", ", originalCandidates.Select(c => Path.GetFileName(c.SidecarPath)))}.");

    // Simulate a case-sensitive filesystem (Linux) where only uppercase .AAE files exist on disk.
    var uppercaseDisk = new HashSet<string>(StringComparer.Ordinal)
    {
      Path.Combine(root.Path, "IMG_3582.AAE"),
      Path.Combine(root.Path, "IMG_O3582.AAE"),
      Path.Combine(root.Path, "IMG_E3582.AAE"),
    };
    var caseSensitiveDetector = new MetadataSidecarDetector(path => uppercaseDisk.Contains(path));
    var uppercaseCandidates = caseSensitiveDetector.Detect(editedHeic);
    Require(
        uppercaseCandidates.Select(c => Path.GetFileName(c.SidecarPath)).SequenceEqual(new[] { "IMG_E3582.AAE", "IMG_3582.AAE", "IMG_O3582.AAE" }, StringComparer.Ordinal),
        $"Case-sensitive volumes must match uppercase .AAE files for all three forms; got {string.Join(", ", uppercaseCandidates.Select(c => Path.GetFileName(c.SidecarPath)))}.");

    // Malformed XML in an original-stem .AAE beside IMG_E3582.HEIC fails loudly.
    File.WriteAllText(Path.Combine(root.Path, "IMG_3582.AAE"), "<plist><dict><key>broken</key>");
    var failed = new MetadataSidecarExtractor(caseSensitiveDetector).Capture(editedHeic, new XmpAdapter(_ => throw new InvalidOperationException()), CancellationToken.None);
    Require(failed.FatalError?.Contains("not valid XML", StringComparison.Ordinal) == true, "Malformed XML in an Apple .AAE sidecar must fail loudly.");
  }

  private static void DoesNotAssociateStemMismatchesOrMissingSidecars()
  {
    using var root = TempRoot();
    var media = Write(root.Path, "IMG_4521.jpg");
    Write(root.Path, "IMG_9999.xmp");
    Write(root.Path, "OTHER_FILE.json");
    Directory.CreateDirectory(Path.Combine(root.Path, "sidecars"));
    Write(Path.Combine(root.Path, "sidecars"), "IMG_4521.xmp");

    var candidates = new MetadataSidecarDetector().Detect(media);

    Require(candidates.Count == 0, "Sidecars with mismatched stems or in other directories must not associate.");
  }

  private static void DetectsSidecarsForUnicodePaths()
  {
    using var root = TempRoot();
    var media = Write(root.Path, "фото_2019 blåbær.jpg");
    Write(root.Path, "фото_2019 blåbær.xmp");

    var candidates = new MetadataSidecarDetector().Detect(media);

    Require(candidates.Count == 1 && candidates[0].SidecarType == "xmp", "Unicode media names should detect their sidecars.");
  }

  private static void ParsesTakeoutFieldsWithProvenance()
  {
    using var document = JsonDocument.Parse("""
                {
                  "title": "Beach day",
                  "description": "Family trip",
                  "photoTakenTime": { "timestamp": "1560609120", "formatted": "ignored" },
                  "creationTime": { "timestamp": "1560700000" },
                  "geoDataExif": { "latitude": 59.9127, "longitude": 10.7461 },
                  "geoData": { "latitude": 59.95, "longitude": 10.75 },
                  "people": [ { "name": "Kari" }, { "name": "Ola" } ],
                  "url": "https://photos.google.com/photo/xyz"
                }
                """);

    var parsed = TakeoutJsonParser.Parse("C:/photos/IMG.json", document.RootElement);

    Require(parsed.FatalError is null && parsed.Warnings.Count == 0, "Healthy Takeout JSON should parse cleanly.");
    var timestamp = parsed.Fields.Single(f => f.NormalizedName == "timestamp");
    Require(timestamp.NormalizedValue == "2019-06-15T14:32:00Z", "photoTakenTime should normalize from Unix seconds to UTC ISO-8601.");
    Require(timestamp.Source == "takeout:photoTakenTime.timestamp" && timestamp.SourceCategory == "takeout" && timestamp.ExtractedByAdapter == "takeout_parser", "Takeout fields should carry takeout provenance.");
    Require(parsed.Fields.Single(f => f.NormalizedName == "upload_timestamp").ConfidenceHint == 0.5, "Upload time should carry lower confidence than capture time.");
    Require(parsed.Fields.Count(f => f.NormalizedName == "latitude") == 2, "EXIF-copied and user-edited GPS should both be stored.");
    Require(parsed.Fields.Single(f => f.Source == "takeout:geoData.latitude").ConfidenceHint > parsed.Fields.Single(f => f.Source == "takeout:geoDataExif.latitude").ConfidenceHint, "User-edited GPS should rank above EXIF-copied GPS.");
    Require(parsed.Fields.Count(f => f.NormalizedName == "people_tags") == 2, "Every person tag should map to its own field.");
    Require(parsed.Fields.Single(f => f.NormalizedName == "takeout_url").NormalizedValue == "https://photos.google.com/photo/xyz", "The original URL should be preserved.");
    Require(parsed.Fields.All(f => f.SourceFile == "C:/photos/IMG.json"), "Takeout fields should record the sidecar as their source file.");
  }

  private static void RejectsJsonWithoutTakeoutSignature()
  {
    using var document = JsonDocument.Parse("""{ "unrelated": true, "items": [1, 2] }""");
    Require(!MetadataSidecarDetector.HasTakeoutSignature(document.RootElement), "JSON without Takeout keys must fail the signature check.");
    using var takeout = JsonDocument.Parse("""{ "photoTakenTime": { "timestamp": "1" } }""");
    Require(MetadataSidecarDetector.HasTakeoutSignature(takeout.RootElement), "JSON with Takeout keys must pass the signature check.");
  }

  private static void TreatsAllZeroTakeoutGeoAsAbsent()
  {
    using var document = JsonDocument.Parse("""
                { "photoTakenTime": { "timestamp": "1560609120" }, "geoData": { "latitude": 0.0, "longitude": 0.0 } }
                """);

    var parsed = TakeoutJsonParser.Parse("C:/photos/IMG.json", document.RootElement);

    Require(!parsed.Fields.Any(f => f.NormalizedName is "latitude" or "longitude"), "All-zero Takeout geo blocks mean no known location.");
  }

  private static void ParsesXmlPlistAndAaeFields()
  {
    const string plist = """
                <?xml version="1.0" encoding="UTF-8"?>
                <plist version="1.0">
                <dict>
                  <key>captureDate</key><date>2019-06-15T14:32:00Z</date>
                  <key>latitude</key><real>59.9127</real>
                  <key>longitude</key><real>10.7461</real>
                  <key>orientation</key><integer>6</integer>
                  <key>adjustmentData</key>
                  <dict>
                    <key>adjustmentTimestamp</key><date>2020-01-01T10:00:00Z</date>
                    <key>adjustmentEditorBundleID</key><string>com.apple.Photos</string>
                  </dict>
                </dict>
                </plist>
                """;

    var parsed = ApplePlistParser.Parse("C:/photos/IMG.aae", MetadataSidecarDetector.AppleAaeSidecarType, plist);

    Require(parsed.FatalError is null, "Valid XML plists should parse.");
    Require(parsed.Fields.Single(f => f.NormalizedName == "timestamp").NormalizedValue!.StartsWith("2019-06-15T14:32:00", StringComparison.Ordinal), "captureDate should map to timestamp.");
    Require(parsed.Fields.Single(f => f.NormalizedName == "latitude").ValueType == "coordinate", "Plist coordinates should use the coordinate value type.");
    Require(parsed.Fields.Single(f => f.NormalizedName == "edit_timestamp").SourceCategory == "apple_aae", "AAE fields should use the apple_aae source category.");
    Require(parsed.Fields.Single(f => f.NormalizedName == "edit_editor").NormalizedValue == "com.apple.Photos", "Nested adjustment metadata should map through.");
  }

  private static void DetectsBinaryPlistWithoutFailing()
  {
    Require(ApplePlistParser.IsBinaryPlist("bplist00"u8), "Binary plist magic should be detected.");
    Require(!ApplePlistParser.IsBinaryPlist("<?xml ve"u8), "XML plists must not be detected as binary.");
  }

  private static void FailsMalformedXmlPlist()
  {
    var parsed = ApplePlistParser.Parse("C:/photos/IMG.plist", MetadataSidecarDetector.ApplePlistSidecarType, "<plist><dict><key>oops</key>");
    Require(parsed.FatalError?.Contains("not valid XML", StringComparison.Ordinal) == true, "Malformed plist XML should fail with a parse error.");
  }

  private static void ParsesFilenamePatterns()
  {
    RequireTimestamp("2019-06-15T14.32.00.jpg", "filename:iso_8601", "2019-06-15T14:32:00");
    RequireTimestamp("2019-06-15.jpg", "filename:iso_date_only", "2019-06-15T00:00:00");
    RequireTimestamp("20190615_143200.jpg", "filename:compact_datetime", "2019-06-15T14:32:00");
    RequireTimestamp("20190615.jpg", "filename:compact_date", "2019-06-15T00:00:00");
    RequireTimestamp("Screenshot_20190615-143200.png", "filename:screenshot_android", "2019-06-15T14:32:00");
    var whatsapp = FilenameDateParser.Parse(Path.Combine("C:", "photos", "IMG-20190615-WA0001.jpg")).Single();
    Require(whatsapp is { NormalizedName: "capture_bound", Source: "filename:whatsapp", NormalizedValue: "2019-06-16T14:00:00" }, "A messaging app's day is a bound: taken on or before the end of that day.");
    Require(FilenameDateParser.Parse("IMG_4521.jpg").Count == 0, "Camera DCF counters carry no date.");
    Require(FilenameDateParser.Parse("DSC_0042.jpg").Count == 0, "DSC counters carry no date.");
    Require(FilenameDateParser.Parse("20190230.jpg").Count == 0, "Invalid calendar dates must not produce a timestamp.");
    Require(FilenameDateParser.Parse("family reunion.jpg").Count == 0, "Unmatched names contribute nothing.");
  }

  private static void RequireTimestamp(string fileName, string expectedSource, string expectedValue)
  {
    var fields = FilenameDateParser.Parse(Path.Combine("C:", "photos", fileName));
    Require(fields.Count == 1, $"'{fileName}' should produce exactly one filename timestamp.");
    Require(fields[0].Source == expectedSource, $"'{fileName}' should match {expectedSource}, got {fields[0].Source}.");
    Require(fields[0].NormalizedValue == expectedValue, $"'{fileName}' should normalize to {expectedValue}, got {fields[0].NormalizedValue}.");
  }

  private static void ParsesFolderPatternsWithDepthPrecedence()
  {
    var root = LibraryRoot();
    var nested = FolderDateParser.Parse(Path.Combine(root, "2019", "06", "15", "IMG.jpg")).Single();
    Require(nested.Source == "folder:year_month_day_nested" && nested.NormalizedValue == "2019-06-15T00:00:00", "Nested year/month/day folders should produce a day-granularity timestamp.");
    Require(nested.ConfidenceHint == 0.2, "Day-granularity folder dates should carry 0.2 confidence.");

    var iso = FolderDateParser.Parse(Path.Combine(root, "2019-06-15", "IMG.jpg")).Single();
    Require(iso.Source == "folder:iso_date", "Date-named folders should match the ISO pattern.");

    var monthNested = FolderDateParser.Parse(Path.Combine(root, "2019", "06", "IMG.jpg")).Single();
    Require(monthNested.Source == "folder:year_month_nested" && monthNested.ConfidenceHint == 0.15, "Year/month nesting should produce month granularity at 0.15 confidence.");

    var yearOnly = FolderDateParser.Parse(Path.Combine(root, "2019", "IMG.jpg")).Single();
    Require(yearOnly.Source == "folder:year" && yearOnly.ConfidenceHint == 0.1 && yearOnly.NormalizedValue == "2019-01-01T00:00:00", "Year folders should produce year granularity at 0.1 confidence.");

    var namedEnglish = FolderDateParser.Parse(Path.Combine(root, "April 2019", "IMG.jpg")).Single();
    Require(namedEnglish.Source == "folder:named_month" && namedEnglish.NormalizedValue == "2019-04-01T00:00:00", "English month names should parse.");

    var namedNorwegian = FolderDateParser.Parse(Path.Combine(root, "april 2019", "IMG.jpg")).Single();
    Require(namedNorwegian.NormalizedValue == "2019-04-01T00:00:00", "Norwegian month names should parse.");

    var ambiguous = FolderDateParser.Parse(Path.Combine(root, "Model 2019", "IMG.jpg")).Single();
    Require(ambiguous.Source == "folder:year_in_name" && ambiguous.ConfidenceHint == 0.1, "Ambiguous year-like folder names should record the weakest confidence.");

    var closest = FolderDateParser.Parse(Path.Combine(root, "2018", "2019-06-15", "IMG.jpg")).Single();
    Require(closest.Source == "folder:iso_date" && closest.NormalizedValue == "2019-06-15T00:00:00", "The folder closest to the file should win.");

    Require(FolderDateParser.Parse(Path.Combine(root, "holiday pictures", "IMG.jpg")).Count == 0, "Folders without date evidence contribute nothing.");
  }

  // A folder directly under the file-system root, so no folder above it carries a date.
  private static string LibraryRoot() => Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "library");

  private static string Write(string directory, string fileName)
  {
    var path = Path.Combine(directory, fileName);
    File.WriteAllBytes(path, new byte[] { 0x01 });
    return path;
  }

  private static TemporaryRoot TempRoot()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "sidecar-pattern-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return new TemporaryRoot(root);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class XmpAdapter : IImageMetadataToolAdapter
  {
    private readonly Func<string, MetadataToolInvocationResult> result;

    public XmpAdapter(Func<string, MetadataToolInvocationResult> result) => this.result = result;

    public string AdapterName => "exiftool";

    public MetadataToolAvailability ProbeAvailability() => new(true, "exiftool", "fake://exiftool", "test", null);

    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
            filePaths.Select(result).ToArray();

    public void Dispose()
    {
    }
  }

  private sealed record TemporaryRoot(string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Path);
  }
}
