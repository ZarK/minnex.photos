using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// Verifies <see cref="DerivationFacts.Of(string)"/> and original-name Takeout JSON sidecar capture against every
/// fixture listed in the Takeout and XMP <c>NOTICE.md</c> "What the files hold" tables, plus negative cases for
/// plain corpus JPEGs, non-Takeout JSON, malformed supplemental JSON, empty XMP values, and copy-numbered tags.
/// </summary>
internal static class DerivationFactsTests
{
  public static void Run(string repoRoot)
  {
    CompanionCorpus.Require(repoRoot);
    XmpFixturesYieldExactFacts(repoRoot);
    TakeoutFixturesYieldExactFactsAndEditedGetsNoCandidatesOrPeople(repoRoot);
    FixtureSnapshotsAndFileListsAreCompleteAndPortable(repoRoot);
    CorpusJpegWithoutXmpGivesNoFacts(repoRoot);
    NonTakeoutAndMalformedOriginalJsonAreNotCoercedIntoFacts();
    EmptyValuesAreIgnoredAndCopyNumberedTagsUsePrimary();
    Console.WriteLine("Derivation facts tests passed.");
  }

  private static void XmpFixturesYieldExactFacts(string repoRoot)
  {
    var xmpDir = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "xmp-derived");

    // Editor 1: Adobe Photoshop CS5 derived JPEG (OriginalDocumentID + structured DerivedFrom)
    var psCs5 = BuildMediaDocument("photoshop-cs5-derived.jpg", ReadFirstExiftoolObject(Path.Combine(xmpDir, "photoshop-cs5-derived.exiftool.json")));
    RequireFacts(
        DerivationFacts.Of(psCs5),
        new[]
        {
          new DerivationFact(DerivationFacts.DocumentId, "xmp.did:01801174072068118F62F5D4009E84F4", DerivationFacts.FileSource),
          new DerivationFact(DerivationFacts.InstanceId, "xmp.iid:02801174072068118F62F5D4009E84F4", DerivationFacts.FileSource),
          new DerivationFact(DerivationFacts.OriginalDocumentId, "xmp.did:01801174072068118F62F5D4009E84F4", DerivationFacts.FileSource),
          new DerivationFact(DerivationFacts.DerivedFromDocumentId, "xmp.did:01801174072068118F62F5D4009E84F4", DerivationFacts.FileSource),
          new DerivationFact(DerivationFacts.DerivedFromInstanceId, "xmp.iid:01801174072068118F62F5D4009E84F4", DerivationFacts.FileSource),
        },
        "photoshop-cs5-derived.jpg");

    // Editor 1: Adobe Photoshop CS6 derived JPEG without OriginalDocumentID
    var psCs6 = BuildMediaDocument("photoshop-cs6-derived-no-origid.jpg", ReadFirstExiftoolObject(Path.Combine(xmpDir, "photoshop-cs6-derived-no-origid.exiftool.json")));
    RequireFacts(
        DerivationFacts.Of(psCs6),
        new[]
        {
          new DerivationFact(DerivationFacts.DocumentId, "xmp.did:F5B4A8B41E8211E5A0FBC1C720F8BFA3", DerivationFacts.FileSource),
          new DerivationFact(DerivationFacts.InstanceId, "xmp.iid:F5B4A8B31E8211E5A0FBC1C720F8BFA3", DerivationFacts.FileSource),
          new DerivationFact(DerivationFacts.DerivedFromDocumentId, "xmp.did:F5B4A8B21E8211E5A0FBC1C720F8BFA3", DerivationFacts.FileSource),
          new DerivationFact(DerivationFacts.DerivedFromInstanceId, "xmp.iid:F5B4A8B11E8211E5A0FBC1C720F8BFA3", DerivationFacts.FileSource),
        },
        "photoshop-cs6-derived-no-origid.jpg");

    // Editor 1: Adobe Lightroom 9.4 saved RAW sidecar (no DerivedFrom)
    var lrOriginalSidecar = new CapturedSidecar(
        new DetectedSidecarCandidate(Path.Combine(xmpDir, "lightroom-9.4-original.xmp"), MetadataSidecarDetector.XmpSidecarType, SidecarForm.SameStem),
        "read",
        MetadataEvidenceBuilder.ExiftoolTool,
        ReadFirstExiftoolObject(Path.Combine(xmpDir, "lightroom-9.4-original.xmp.exiftool.json")));
    var lrOriginalDoc = BuildDocument(Path.Combine(xmpDir, "DSC04126.ARW"), null, new[] { lrOriginalSidecar });
    RequireFacts(
        DerivationFacts.Of(lrOriginalDoc),
        new[]
        {
          new DerivationFact(DerivationFacts.DocumentId, "73605D6B60E984EF771391D98CE4DA0D", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.InstanceId, "xmp.iid:fe83ff6e-f7cf-064e-9a6f-e71bc32a6c39", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.OriginalDocumentId, "73605D6B60E984EF771391D98CE4DA0D", DerivationFacts.XmpSidecarSource),
        },
        "lightroom-9.4-original.xmp");

    // Editor 1: Adobe Lightroom Classic 9.1 derived XMP (DerivedFromDocumentID without DerivedFromInstanceID)
    var lr91Sidecar = new CapturedSidecar(
        new DetectedSidecarCandidate(Path.Combine(xmpDir, "lightroom-classic-9.1-derived.xmp"), MetadataSidecarDetector.XmpSidecarType, SidecarForm.SameStem),
        "read",
        MetadataEvidenceBuilder.ExiftoolTool,
        ReadFirstExiftoolObject(Path.Combine(xmpDir, "lightroom-classic-9.1-derived.xmp.exiftool.json")));
    var lr91Doc = BuildDocument(Path.Combine(xmpDir, "IMG_9499.jpg"), null, new[] { lr91Sidecar });
    RequireFacts(
        DerivationFacts.Of(lr91Doc),
        new[]
        {
          new DerivationFact(DerivationFacts.DocumentId, "xmp.did:61d558ea-ab7f-469a-8e30-064f02333d6c", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.InstanceId, "xmp.iid:61d558ea-ab7f-469a-8e30-064f02333d6c", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.OriginalDocumentId, "D749B1BD13ECB96B04E98B6E2C04E2ED", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.DerivedFromDocumentId, "D749B1BD13ECB96B04E98B6E2C04E2ED", DerivationFacts.XmpSidecarSource),
        },
        "lightroom-classic-9.1-derived.xmp");

    // Editor 1: Adobe Lightroom Classic 8.3.1 derived XMP (all structured stRef fields)
    var lr83Sidecar = new CapturedSidecar(
        new DetectedSidecarCandidate(Path.Combine(xmpDir, "lightroom-classic-8.3.1-derived.xmp"), MetadataSidecarDetector.XmpSidecarType, SidecarForm.SameStem),
        "read",
        MetadataEvidenceBuilder.ExiftoolTool,
        ReadFirstExiftoolObject(Path.Combine(xmpDir, "lightroom-classic-8.3.1-derived.xmp.exiftool.json")));
    var lr83Doc = BuildDocument(Path.Combine(xmpDir, "developed.jpg"), null, new[] { lr83Sidecar });
    RequireFacts(
        DerivationFacts.Of(lr83Doc),
        new[]
        {
          new DerivationFact(DerivationFacts.DocumentId, "xmp.did:ce2000f3-5b24-1346-bf4e-cd945cb900a8", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.InstanceId, "xmp.iid:ce2000f3-5b24-1346-bf4e-cd945cb900a8", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.OriginalDocumentId, "F44F7718D2EE77F231D30D6F8BD43643", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.DerivedFromDocumentId, "adobe:docid:photoshop:402c59b6-9b47-284c-bf69-c29ff9849814", DerivationFacts.XmpSidecarSource),
          new DerivationFact(DerivationFacts.DerivedFromInstanceId, "xmp.iid:5ed51343-dc41-7a4d-bbc9-d779a5a42cf5", DerivationFacts.XmpSidecarSource),
        },
        "lightroom-classic-8.3.1-derived.xmp");

    // Editor 2: darktable 2.6.0 exported JPEG (plain-text DerivedFrom without OriginalDocumentID)
    var dtDerived = BuildMediaDocument("darktable-2.6-derived.jpg", ReadFirstExiftoolObject(Path.Combine(xmpDir, "darktable-2.6-derived.exiftool.json")));
    RequireFacts(
        DerivationFacts.Of(dtDerived),
        new[]
        {
          new DerivationFact(DerivationFacts.DerivedFrom, "IMGP6628.DNG", DerivationFacts.FileSource),
        },
        "darktable-2.6-derived.jpg");

    // Editor 2: darktable .xmp sidecar (plain-text DerivedFrom without OriginalDocumentID)
    var dtSidecar = new CapturedSidecar(
        new DetectedSidecarCandidate(Path.Combine(xmpDir, "darktable-sidecar.xmp"), MetadataSidecarDetector.XmpSidecarType, SidecarForm.FullFilename),
        "read",
        MetadataEvidenceBuilder.ExiftoolTool,
        ReadFirstExiftoolObject(Path.Combine(xmpDir, "darktable-sidecar.xmp.exiftool.json")));
    var dtSidecarDoc = BuildDocument(Path.Combine(xmpDir, "sqrl_php_logo_draft.png"), null, new[] { dtSidecar });
    RequireFacts(
        DerivationFacts.Of(dtSidecarDoc),
        new[]
        {
          new DerivationFact(DerivationFacts.DerivedFrom, "sqrl_php_logo_draft.png", DerivationFacts.XmpSidecarSource),
        },
        "darktable-sidecar.xmp");
  }

  private static void TakeoutFixturesYieldExactFactsAndEditedGetsNoCandidatesOrPeople(string repoRoot)
  {
    var takeoutDir = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "takeout-edited");
    var tempRoot = Path.Combine(Path.GetTempPath(), "minnex.photos", "derivation-facts-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempRoot);
    try
    {
      // Stage the full Takeout folder (corpus originals + fixture edited files + real Takeout JSONs)
      File.Copy(CompanionCorpus.JpegA(repoRoot), Path.Combine(tempRoot, "IMG_4547.jpg"));
      File.Copy(CompanionCorpus.JpegB(repoRoot), Path.Combine(tempRoot, "IMG_3984.jpeg"));
      var burkardt = Path.Combine(repoRoot, "testdata", "corpora", "extended-formats", "photos", "burkardt_data", "jpg", "underwater_bmx.jpg");
      File.Copy(burkardt, Path.Combine(tempRoot, "wedding.jpg"));
      File.Copy(burkardt, Path.Combine(tempRoot, "Tulips.jpg"));
      foreach (var file in new[]
      {
        "IMG_4547-edited.jpg",
        "IMG_4547.jpg.supplemental-metadata.json",
        "IMG_3984-edited.jpeg",
        "IMG_3984.jpeg.json",
        "wedding-edited.jpg",
        "wedding.jpg.json",
        "Tulips.jpg.json",
      })
      {
        File.Copy(Path.Combine(takeoutDir, file), Path.Combine(tempRoot, file));
      }

      var extractor = new MetadataSidecarExtractor();
      var unusedXmp = new FailingXmpAdapter();

      // 1. Original IMG_4547.jpg gets its supplemental Takeout JSON fact and UTF-8 description candidate.
      var (origDoc1, origJson1) = CaptureAndBuild(extractor, unusedXmp, Path.Combine(tempRoot, "IMG_4547.jpg"));
      RequireFacts(
          DerivationFacts.Of(origJson1),
          new[] { new DerivationFact(DerivationFacts.TakeoutJson, "IMG_4547.jpg.supplemental-metadata.json", DerivationFacts.TakeoutJsonSource) },
          "IMG_4547.jpg");
      var origCandidates1 = MapSidecarCandidates(origDoc1, tempRoot, "IMG_4547.jpg");
      Require(
          origCandidates1.Any(candidate => candidate.NormalizedName == "description" && candidate.NormalizedValue?.Contains("Elder Park", StringComparison.Ordinal) == true),
          "The original's supplemental Takeout JSON preserves UTF-8 description text.");

      // 2. Edited IMG_4547-edited.jpg beside ONLY the original's supplemental JSON gets takeout_json fact and ZERO candidates.
      var (editedDoc1, editedJson1) = CaptureAndBuild(extractor, unusedXmp, Path.Combine(tempRoot, "IMG_4547-edited.jpg"));
      RequireFacts(
          DerivationFacts.Of(editedJson1),
          new[] { new DerivationFact(DerivationFacts.TakeoutJson, "IMG_4547.jpg.supplemental-metadata.json", DerivationFacts.TakeoutJsonSource) },
          "IMG_4547-edited.jpg");
      Require(MapSidecarCandidates(editedDoc1, tempRoot, "IMG_4547-edited.jpg").Count == 0, "The original's Takeout supplemental JSON must give the -edited file zero sidecar candidates.");

      // 3. Classic <file>.json form on IMG_3984.jpeg and IMG_3984-edited.jpeg (with real U+202F timestamp spacing)
      var (_, origJson2) = CaptureAndBuild(extractor, unusedXmp, Path.Combine(tempRoot, "IMG_3984.jpeg"));
      RequireFacts(
          DerivationFacts.Of(origJson2),
          new[] { new DerivationFact(DerivationFacts.TakeoutJson, "IMG_3984.jpeg.json", DerivationFacts.TakeoutJsonSource) },
          "IMG_3984.jpeg");

      var (editedDoc2, editedJson2) = CaptureAndBuild(extractor, unusedXmp, Path.Combine(tempRoot, "IMG_3984-edited.jpeg"));
      RequireFacts(
          DerivationFacts.Of(editedJson2),
          new[] { new DerivationFact(DerivationFacts.TakeoutJson, "IMG_3984.jpeg.json", DerivationFacts.TakeoutJsonSource) },
          "IMG_3984-edited.jpeg");
      Require(MapSidecarCandidates(editedDoc2, tempRoot, "IMG_3984-edited.jpeg").Count == 0, "Classic original Takeout JSON must give the -edited file zero sidecar candidates.");

      // 4. Real Takeout JSON with people tag: wedding.jpg reads Maria, while wedding-edited.jpg gets zero candidates and zero person names.
      var (weddingOrigDoc, weddingOrigJson) = CaptureAndBuild(extractor, unusedXmp, Path.Combine(tempRoot, "wedding.jpg"));
      RequireFacts(
          DerivationFacts.Of(weddingOrigJson),
          new[] { new DerivationFact(DerivationFacts.TakeoutJson, "wedding.jpg.json", DerivationFacts.TakeoutJsonSource) },
          "wedding.jpg");
      Require(EmbeddedPersonNames.Of(weddingOrigJson).Any(name => name.Name == "Maria"), "The original's Takeout JSON gives the original its person name Maria.");
      Require(MapSidecarCandidates(weddingOrigDoc, tempRoot, "wedding.jpg").Count > 0, "The original's Takeout JSON gives the original its sidecar candidates.");

      var (weddingEditedDoc, weddingEditedJson) = CaptureAndBuild(extractor, unusedXmp, Path.Combine(tempRoot, "wedding-edited.jpg"));
      RequireFacts(
          DerivationFacts.Of(weddingEditedJson),
          new[] { new DerivationFact(DerivationFacts.TakeoutJson, "wedding.jpg.json", DerivationFacts.TakeoutJsonSource) },
          "wedding-edited.jpg");
      Require(MapSidecarCandidates(weddingEditedDoc, tempRoot, "wedding-edited.jpg").Count == 0, "The original's Takeout JSON must give wedding-edited.jpg zero sidecar candidates.");
      Require(EmbeddedPersonNames.Of(weddingEditedJson).Count == 0, "The original's Takeout JSON must give wedding-edited.jpg zero person names.");

      // 5. Unedited photo Tulips.jpg gives one takeout_json fact and no other.
      var (_, uneditedJson) = CaptureAndBuild(extractor, unusedXmp, Path.Combine(tempRoot, "Tulips.jpg"));
      RequireFacts(
          DerivationFacts.Of(uneditedJson),
          new[] { new DerivationFact(DerivationFacts.TakeoutJson, "Tulips.jpg.json", DerivationFacts.TakeoutJsonSource) },
          "Tulips.jpg");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(tempRoot);
    }
  }

  private static void FixtureSnapshotsAndFileListsAreCompleteAndPortable(string repoRoot)
  {
    var fixturesRoot = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures");
    var xmpDir = Path.Combine(fixturesRoot, "xmp-derived");
    var takeoutDir = Path.Combine(fixturesRoot, "takeout-edited");
    var aaeDir = Path.Combine(fixturesRoot, "apple-aae");

    var xmpFixtures = new[]
    {
      ("photoshop-cs5-derived.jpg", "photoshop-cs5-derived.exiftool.json"),
      ("photoshop-cs6-derived-no-origid.jpg", "photoshop-cs6-derived-no-origid.exiftool.json"),
      ("lightroom-9.4-original.xmp", "lightroom-9.4-original.xmp.exiftool.json"),
      ("lightroom-classic-9.1-derived.xmp", "lightroom-classic-9.1-derived.xmp.exiftool.json"),
      ("lightroom-classic-8.3.1-derived.xmp", "lightroom-classic-8.3.1-derived.xmp.exiftool.json"),
      ("darktable-2.6-derived.jpg", "darktable-2.6-derived.exiftool.json"),
      ("darktable-sidecar.xmp", "darktable-sidecar.xmp.exiftool.json"),
    };
    foreach (var (asset, snapshot) in xmpFixtures)
    {
      Require(File.Exists(Path.Combine(xmpDir, asset)), $"Missing XMP fixture asset: {asset}");
      var snapshotPath = Path.Combine(xmpDir, snapshot);
      Require(File.Exists(snapshotPath), $"Missing ExifTool snapshot: {snapshot}");
      var obj = ReadFirstExiftoolObject(snapshotPath);
      Require(obj.GetProperty("SourceFile").GetString() == asset, $"Snapshot {snapshot} must record relative SourceFile '{asset}'.");
      Require(obj.GetProperty("System:Directory").GetString() == ".", $"Snapshot {snapshot} must not record a local machine path.");
    }

    var fileList = File.ReadAllLines(Path.Combine(takeoutDir, "file-list.txt"))
        .Where(line => !string.IsNullOrWhiteSpace(line))
        .ToArray();
    Require(fileList.Length == 11, $"Expected 11 entries in takeout-edited/file-list.txt, got {fileList.Length}.");
    foreach (var jsonFile in fileList.Where(name => name.EndsWith(".json", StringComparison.Ordinal)))
    {
      Require(File.Exists(Path.Combine(takeoutDir, jsonFile)), $"Missing Takeout JSON fixture listed in file-list.txt: {jsonFile}");
    }

    foreach (var (aae, expectedEditor) in new[]
    {
      ("IMG_3582.AAE", "com.apple.Photos"),
      ("IMG_O3582.AAE", "com.apple.camera"),
      ("IMG_1853.AAE", "com.apple.Photos"),
    })
    {
      var aaePath = Path.Combine(aaeDir, aae);
      Require(File.Exists(aaePath), $"Missing Apple .AAE fixture: {aae}");
      var parsed = ApplePlistParser.Parse(aaePath, MetadataSidecarDetector.AppleAaeSidecarType, File.ReadAllText(aaePath));
      Require(parsed.FatalError is null, $"Real Apple .AAE fixture {aae} must parse cleanly: {parsed.FatalError}");
      Require(
          parsed.Fields.Any(field => field.NormalizedName == "edit_editor" && field.NormalizedValue == expectedEditor),
          $"Real Apple .AAE fixture {aae} must map edit_editor={expectedEditor}.");
      Require(
          parsed.Fields.Any(field => field.NormalizedName == "edit_timestamp" && !string.IsNullOrEmpty(field.NormalizedValue)),
          $"Real Apple .AAE fixture {aae} must map edit_timestamp.");
    }
  }

  private static void CorpusJpegWithoutXmpGivesNoFacts(string repoRoot)
  {
    var tempRoot = Path.Combine(Path.GetTempPath(), "minnex.photos", "derivation-facts-plain", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempRoot);
    try
    {
      var photo = Path.Combine(tempRoot, "000000540502.jpg");
      File.Copy(CompanionCorpus.JpegA(repoRoot), photo);
      var extractor = new MetadataSidecarExtractor();
      var outcome = extractor.Capture(photo, new FailingXmpAdapter(), CancellationToken.None);
      Require(outcome.Sidecars.Count == 0, "A plain corpus JPEG has no companion sidecars.");
      var exiftool = Parse("""{"File:FileType":"JPEG","File:ImageWidth":640,"File:ImageHeight":427,"JFIF:JFIFVersion":"1 1"}""");
      var doc = BuildDocument(photo, exiftool, outcome.Sidecars);
      Require(DerivationFacts.Of(doc).Count == 0, "A corpus JPEG without xmpMM tags or Takeout sidecars yields zero derivation facts.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(tempRoot);
    }
  }

  private static void NonTakeoutAndMalformedOriginalJsonAreNotCoercedIntoFacts()
  {
    var tempRoot = Path.Combine(Path.GetTempPath(), "minnex.photos", "derivation-facts-negative", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempRoot);
    try
    {
      var extractor = new MetadataSidecarExtractor();
      var unusedXmp = new FailingXmpAdapter();

      // Non-Takeout JSON beside photo-edited.jpg -> warning status, zero facts
      var editedA = Path.Combine(tempRoot, "alpha-edited.jpg");
      File.WriteAllBytes(editedA, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.WriteAllText(Path.Combine(tempRoot, "alpha.jpg.json"), """{"title":"not takeout","unrelated":true}""");
      var outcomeA = extractor.Capture(editedA, unusedXmp, CancellationToken.None);
      Require(outcomeA.FatalError is null, "A non-Takeout adjacent JSON warns instead of failing.");
      Require(outcomeA.Sidecars.Count == 1 && outcomeA.Sidecars[0].Status == "warning", "A non-Takeout adjacent JSON records status warning.");
      var docA = BuildDocument(editedA, null, outcomeA.Sidecars);
      Require(DerivationFacts.Of(docA).Count == 0, "A non-Takeout adjacent JSON must not emit a takeout_json fact.");

      // Malformed non-supplemental JSON -> warning status, zero facts
      var editedB = Path.Combine(tempRoot, "beta-edited.jpg");
      File.WriteAllBytes(editedB, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.WriteAllText(Path.Combine(tempRoot, "beta.json"), "{not-valid-json");
      var outcomeB = extractor.Capture(editedB, unusedXmp, CancellationToken.None);
      Require(outcomeB.FatalError is null && outcomeB.Sidecars.Count == 1 && outcomeB.Sidecars[0].Status == "warning", "Malformed non-supplemental JSON records status warning.");
      Require(DerivationFacts.Of(BuildDocument(editedB, null, outcomeB.Sidecars)).Count == 0, "Malformed non-supplemental JSON yields zero facts.");

      // Malformed original-name supplemental-metadata.json beside -edited -> warning status, zero facts, no fatal error
      var editedC = Path.Combine(tempRoot, "gamma-edited.jpg");
      File.WriteAllBytes(editedC, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.WriteAllText(Path.Combine(tempRoot, "gamma.jpg.supplemental-metadata.json"), "{not-valid-json");
      var outcomeC = extractor.Capture(editedC, unusedXmp, CancellationToken.None);
      Require(outcomeC.FatalError is null, "Malformed original-name supplemental-metadata.json beside -edited must warn without failing.");
      Require(outcomeC.Sidecars.Count == 1 && outcomeC.Sidecars[0].Status == "warning", "Malformed original-name supplemental-metadata.json records status warning.");
      Require(
          outcomeC.Notes.Count == 1
          && outcomeC.Notes[0].WarningType == "sidecar_signature_mismatch"
          && outcomeC.Notes[0].Severity == "warning",
          "Malformed original-name supplemental-metadata.json records a sidecar_signature_mismatch warning note.");
      Require(DerivationFacts.Of(BuildDocument(editedC, null, outcomeC.Sidecars)).Count == 0, "Malformed original-name supplemental-metadata.json yields zero facts.");

      // Malformed own supplemental-metadata.json beside a media file -> still fails loudly
      var ownSupplemental = Path.Combine(tempRoot, "delta.jpg");
      File.WriteAllBytes(ownSupplemental, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.WriteAllText(Path.Combine(tempRoot, "delta.jpg.supplemental-metadata.json"), "{not-valid-json");
      var outcomeD = extractor.Capture(ownSupplemental, unusedXmp, CancellationToken.None);
      Require(outcomeD.FatalError is not null, "A file's own malformed supplemental-metadata.json must still fail loudly.");

      // Malformed own supplemental-metadata.json beside -edited -> still fails loudly
      var editedOwnSupplemental = Path.Combine(tempRoot, "epsilon-edited.jpg");
      File.WriteAllBytes(editedOwnSupplemental, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
      File.WriteAllText(Path.Combine(tempRoot, "epsilon-edited.jpg.supplemental-metadata.json"), "{not-valid-json");
      var outcomeE = extractor.Capture(editedOwnSupplemental, unusedXmp, CancellationToken.None);
      Require(outcomeE.FatalError is not null, "An -edited file's own malformed supplemental-metadata.json must still fail loudly.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(tempRoot);
    }
  }

  private static void EmptyValuesAreIgnoredAndCopyNumberedTagsUsePrimary()
  {
    var exiftool = Parse("""
        {
          "XMP-xmpMM:Copy2:DocumentID": "xmp.did:secondary",
          "XMP-xmpMM:Copy1:DocumentID": "  xmp.did:primary  ",
          "XMP-xmpMM:DerivedFrom": "   ",
          "XMP-xmpMM:OriginalDocumentID": ""
        }
        """);
    var json = BuildMediaDocument("copy-numbers.jpg", exiftool);
    RequireFacts(
        DerivationFacts.Of(json),
        new[] { new DerivationFact(DerivationFacts.DocumentId, "xmp.did:primary", DerivationFacts.FileSource) },
        "copy-numbered and empty XMP tags");
  }

  private static (MetadataEvidenceDocument Document, string Json) CaptureAndBuild(
      MetadataSidecarExtractor extractor,
      IImageMetadataToolAdapter xmpAdapter,
      string mediaFilePath)
  {
    var outcome = extractor.Capture(mediaFilePath, xmpAdapter, CancellationToken.None);
    Require(outcome.FatalError is null, $"Unexpected fatal error capturing sidecars for {mediaFilePath}: {outcome.FatalError}");
    var document = MetadataEvidenceBuilder.Build(
        mediaFilePath,
        new Dictionary<string, string>(StringComparer.Ordinal),
        null,
        null,
        outcome.Sidecars,
        null,
        Array.Empty<EvidenceNote>());
    return (document, Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document)));
  }

  private static IReadOnlyList<RawMetadataFieldRow> MapSidecarCandidates(MetadataEvidenceDocument document, string root, string fileName)
  {
    var path = Path.Combine(root, fileName);
    var file = new DiscoveredFileRow(
        "fixture-file",
        "fixture-job",
        null,
        "file_copy_fixture",
        "file_copy_revision_fixture",
        "minnex_item_fixture",
        "new",
        path,
        fileName,
        root,
        1,
        "2026-01-01T00:00:00.000Z",
        "jpg",
        "2026-01-01T00:00:00.000Z",
        path,
        FileCopyRevisions.Active,
        "file_copy_revision_fixture");
    return MetadataEvidenceMapper.Map(document, 1, file).Candidates
        .Where(candidate => candidate.SourceCategory != "filesystem")
        .ToArray();
  }

  private static string BuildMediaDocument(string fileName, JsonElement exiftool) =>
      BuildDocument(Path.Combine(Path.GetTempPath(), fileName), exiftool, Array.Empty<CapturedSidecar>());

  private static string BuildDocument(string mediaPath, JsonElement? exiftool, IReadOnlyList<CapturedSidecar> sidecars)
  {
    var tools = new Dictionary<string, string>(StringComparer.Ordinal);
    if (exiftool is not null || sidecars.Any(sidecar => sidecar.Reader == MetadataEvidenceBuilder.ExiftoolTool))
    {
      tools[MetadataEvidenceBuilder.ExiftoolTool] = "13.59";
    }

    var document = MetadataEvidenceBuilder.Build(mediaPath, tools, exiftool, null, sidecars, null, Array.Empty<EvidenceNote>());
    return Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document));
  }

  private static JsonElement ReadFirstExiftoolObject(string path)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(path));
    return document.RootElement[0].Clone();
  }

  private static JsonElement Parse(string text)
  {
    using var document = JsonDocument.Parse(text);
    return document.RootElement.Clone();
  }

  private static void RequireFacts(IReadOnlyList<DerivationFact> actual, IReadOnlyList<DerivationFact> expected, string label)
  {
    var actualFormatted = actual.Select(Format).OrderBy(text => text, StringComparer.Ordinal).ToArray();
    var expectedFormatted = expected.Select(Format).OrderBy(text => text, StringComparer.Ordinal).ToArray();
    Require(
        actualFormatted.SequenceEqual(expectedFormatted, StringComparer.Ordinal),
        $"{label}: expected [{string.Join(", ", expectedFormatted)}], got [{string.Join(", ", actualFormatted)}].");
  }

  private static string Format(DerivationFact fact) => $"{fact.Fact}|{fact.Value}|{fact.Source}";

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class FailingXmpAdapter : IImageMetadataToolAdapter
  {
    public string AdapterName => "unused";

    public MetadataToolAvailability ProbeAvailability() =>
        throw new InvalidOperationException("Unexpected exiftool probe in Takeout fixture test.");

    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Unexpected exiftool invocation in Takeout fixture test.");

    public void Dispose()
    {
    }
  }
}
