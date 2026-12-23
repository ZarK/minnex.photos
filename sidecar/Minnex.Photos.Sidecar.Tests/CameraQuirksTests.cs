using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The camera quirks: camera firmware and camera operating systems are never edits; HDR means an
/// HDR-merged capture and an HDR gain map is its own mode; a leading six-digit number in a file
/// name is a time only in a series of three or more, or for a camera whose own files prove it
/// writes its capture time there, and files dated before such proof are dated again.
/// </summary>
internal static class CameraQuirksTests
{
  private const string JobId = "job_quirks";
  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();
  private static readonly DateTimeOffset Now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);

  public static void Run(string repoRoot)
  {
    CameraSoftwareInTheFixturesIsNoEdit(repoRoot);
    CameraSoftwareRulesBelongToTheirFamily();
    HdrIsAMergedCaptureAndAGainMapIsHdrDisplay();
    HdrInTheFixtures(repoRoot);
    ALeadingNumberNeedsASeriesOfThree();
    NameTimesAgreeWithinASecond();
    AProvenCameraDatesItsFilesAndEarlierFilesAreDatedAgain();
    ACameraWhoseNumbersAreNotItsTimesIsNotProven();
    AVersionWithoutItsCameraWaitsForNoCamera();
    AFolderThatBecomesASeriesDatesItsEarlierFilesAgain();
    OlderRulesAreDerivedAgain();
    EveryCopyOfAnItemIsDerivedAgain();
    SidecarUpgradeSweepCatchesExiftoolJsonXmpColonKeys();
    TheDerivationsHaveTheirStages();
  }

  // ------------------------------------------------------------ camera software

  private static void CameraSoftwareInTheFixturesIsNoEdit(string repoRoot)
  {
    var byPath = new Dictionary<string, CaptureProfile>(StringComparer.Ordinal);
    foreach (var path in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), "*.json"))
    {
      using var fixture = JsonDocument.Parse(File.ReadAllText(path));
      var relativePath = fixture.RootElement.GetProperty("source").GetProperty("relative_path").GetString()!;
      if (CaptureProfileTests.Classify(repoRoot, path) is not { } profile)
      {
        continue;
      }

      byPath[relativePath] = profile;
    }

    CaptureProfile Of(string suffix) => byPath.Single(entry => entry.Key.EndsWith(suffix, StringComparison.Ordinal)).Value;
    foreach (var (suffix, software) in new[]
    {
      ("/Sony/ILCE-7S/DSC04126.ARW", "ILCE-7S v3.20"),
      ("/Fusion/GPBK7066.GPR", "FS1.04.01.00.00"),
      ("/Hasselblad/H3D/A9391120.3FR", "270:71:274:52:0:3:1:20:0.0.0"),
      ("/Hasselblad/H5D-40/20151114_CCSG_on_Hasselblad_H5D40-0726.fff", "2.6.5R/8727"),
      ("/Minolta Co., Ltd./DiMAGE 5/20250104_0010.MRW", "A2v055e"),
      ("/Leaf/Aptus 22/L_003172.mos", "Camera Library"),
    })
    {
      var profile = Of(suffix);
      Require(profile.OriginKind == CaptureOrigins.Camera && profile.OriginApp is null, $"'{software}' is the camera's own software; got {profile.OriginKind} {profile.OriginApp}.");
    }

    var magick = Of("imagemagick/PerlMagick/t/png/input.mng");
    Require(magick.OriginKind == CaptureOrigins.None, $"A file ImageMagick converted has no origin; got {magick.OriginKind} {magick.OriginApp}.");
  }

  private static void CameraSoftwareRulesBelongToTheirFamily()
  {
    (string, string?) Origin(string software, string? make, string? model, string file = "a.jpg")
    {
      var profile = Classify(file, new() { ["IFD0:Software"] = software }, make, model);
      return (profile.OriginKind, profile.OriginApp);
    }

    Require(Origin("Version 15.1 (Build 19B74)", "Apple", "iPhone 12 mini") == ("camera", null), "The phone's operating system version is the camera's own software.");
    Require(Origin("Mac OS X 10.9.3 (13D65)", "Apple", "MacBookPro10,1") == ("camera", null), "A Mac's camera writes the Mac's operating system.");
    Require(Origin("Mac OS X 10.9.3 (13D65)", "Apple", "iPhone 5s") == ("camera", null), "The Mac's operating system on a phone's photo gives no origin.");
    Require(Origin("FS1.04.01.00.00", "Canon", "Canon EOS 5D") == ("camera", null), "An unknown software text gives no origin.");
    Require(Origin("ILCE-7S v3.20", "SONY", "ILCE-7S") == ("camera", null), "Software naming the model is the camera's own.");
    Require(Origin("Adobe Photoshop Lightroom 6.0 (Windows)", "SONY", "ILCE-7S") == ("camera", null) && Origin("Apple Photos 5.0", "Apple", "iPhone 12") == ("camera", null), "Known editors give no origin.");
    Require(Origin("@(#)ImageMagick 4.2.4 99/06/01 cristy@mystic.es.dupont.com", null, null, "a.png") == ("none", null), "A converter's name gives no origin.");
    Require(Classify("a.jpg", new() { ["IFD0:Software"] = "ImageMagick 7.1.1-20", ["ExifIFD:ExposureTime"] = 0.01 }, "Canon", "Canon EOS 5D").OriginKind == CaptureOrigins.Camera, "A converted camera photo keeps the camera origin.");
    Require(CameraQuirks.CleanSoftware("@(#) ImageMagick 4.2.4 ") == "ImageMagick 4.2.4", "The what marker is taken off.");
  }

  // ------------------------------------------------------------ HDR

  private static void HdrIsAMergedCaptureAndAGainMapIsHdrDisplay()
  {
    string[] Modes(Dictionary<string, object> tags) => Classify("a.jpg", tags, "Apple", "iPhone 13").Modes.ToArray();

    foreach (var merged in new[] { 2, 3 })
    {
      Require(Modes(new() { ["ExifIFD:CustomRendered"] = merged }).SequenceEqual(new[] { CaptureModes.Hdr }), $"CustomRendered {merged} is an HDR capture.");
    }

    Require(Modes(new() { ["ExifIFD:CustomRendered"] = 7 }).SequenceEqual(new[] { CaptureModes.Portrait, CaptureModes.Hdr }), "CustomRendered 7 is portrait HDR.");
    Require(Modes(new() { ["ExifIFD:CustomRendered"] = 4 }).Length == 0 && Modes(new() { ["XMP-exif:CustomRendered"] = 4 }).Length == 0, "CustomRendered 4, the original kept next to an HDR photo, is no HDR.");
    Require(Modes(new() { ["Apple:HDRImageType"] = 3 }).SequenceEqual(new[] { CaptureModes.Hdr }) && Modes(new() { ["Apple:HDRImageType"] = 4 }).Length == 0, "Apple's HDR image is HDR; its original is not.");
    foreach (var gainMap in new Dictionary<string, object>[]
    {
      new() { ["QuickTime:AuxiliaryImageType"] = "urn:com:apple:photo:2020:aux:hdrgainmap" },
      new() { ["XMP-apdi:AuxiliaryImageType"] = "urn:com:apple:photo:2020:aux:hdrgainmap" },
      new() { ["XMP-HDRGainMap:HDRGainMapVersion"] = 65536 },
      new() { ["XMP-hdrgm:Version"] = "1.0", ["XMP-hdrgm:GainMapMax"] = 2.3 },
      new() { ["XMP-hdr:SceneReferred"] = true },
    })
    {
      Require(Modes(gainMap).SequenceEqual(new[] { CaptureModes.HdrDisplay }), $"An HDR gain map or rendition is HDR display, not HDR: {string.Join(", ", gainMap.Keys)}.");
    }

    Require(Modes(new() { ["ExifIFD:CustomRendered"] = 2, ["QuickTime:AuxiliaryImageType"] = "urn:com:apple:photo:2020:aux:hdrgainmap" }).SequenceEqual(new[] { CaptureModes.Hdr, CaptureModes.HdrDisplay }), "A merged capture with a gain map is both.");
    Require(Modes(new() { ["Apple:HDRHeadroom"] = 1.68, ["Apple:HDRGain"] = 0 }).Length == 0, "Headroom tags without a gain map image are no HDR display.");
    Require(Modes(new() { ["XMP-apdi:AuxiliaryImageType"] = "urn:com:apple:photo:2020:aux:semanticskymatte" }).Length == 0, "A sky matte is neither.");

    // Maker tags of the merged frame, in exiftool's numeric form.
    foreach (var (tag, value, hdr) in new (string, object, bool)[]
    {
      ("Canon:HDR", 0, false), ("Canon:HDR", 1, true), ("Canon:HDR", 2, true),
      ("Nikon:HDR", 0, false), ("Nikon:HDR", 1, true), ("Nikon:HDR", 48, true),
      ("Panasonic:HDR", 0, false), ("Panasonic:HDR", 100, true), ("Panasonic:HDR", 32868, true),
      ("Pentax:HDR", "0 0 0 0", false), ("Pentax:HDR", "1 1 4 0", true),
      ("Sony:HDR", "0 0", false), ("Sony:HDR", "16 0", false), ("Sony:HDR", "16 1", true), ("Sony:HDR", "1 2", true), ("Sony:HDR", "16", false),
      ("Sony:HDR", "Off", false),
    })
    {
      Require(Modes(new() { [tag] = value }).Contains(CaptureModes.Hdr) == hdr, $"{tag} {value} is {(hdr ? string.Empty : "not ")}an HDR capture.");
    }

    Require(Modes(new() { ["Sony:HDRSetting"] = 16 }).Length == 0, "A setting alone says nothing about the frame.");
    Require(CaptureProfileStore.ModeBit(CaptureModes.HdrDisplay) == 17 && CaptureProfileStore.ModesOf(CaptureProfileStore.ModeBits(new[] { CaptureModes.Hdr, CaptureModes.HdrDisplay })).SequenceEqual(new[] { CaptureModes.Hdr, CaptureModes.HdrDisplay }), "HDR display takes the next free bit and keeps the stored bits of the other modes.");
    var group = CaptureFacetSource.CaptureGroups.Single(entry => entry.Group == "photo_modes").Modes;
    Require(group.Select(entry => entry.Mode).SkipWhile(mode => mode != CaptureModes.Hdr).Take(2).SequenceEqual(new[] { CaptureModes.Hdr, CaptureModes.HdrDisplay }) && group.Single(entry => entry.Mode == CaptureModes.HdrDisplay).Label == "HDR display", "HDR display is its own photo mode filter next to HDR.");
  }

  private static void HdrInTheFixtures(string repoRoot)
  {
    var withHdrTags = 0;
    foreach (var path in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), "*.json"))
    {
      var text = File.ReadAllText(path);
      if (!text.Contains("\"Sony:HDR\"", StringComparison.Ordinal) && !text.Contains("\"Canon:HDR\"", StringComparison.Ordinal))
      {
        continue;
      }

      withHdrTags++;
      var profile = CaptureProfileTests.Classify(repoRoot, path)!;
      Require(!profile.Has(CaptureModes.Hdr) && !profile.Has(CaptureModes.HdrDisplay), $"{Path.GetFileName(path)} records HDR off; got {string.Join(", ", profile.Modes)}.");
    }

    Require(withHdrTags == 4, $"The Sony and Canon fixtures record their HDR maker tag; got {withHdrTags}.");
  }

  // ------------------------------------------------------------ file-name times

  private static void ALeadingNumberNeedsASeriesOfThree()
  {
    Require(FileNameTimes.MinimumSeries == 3, "A series is three names or more.");
    Require(!FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.jpg", "153012_b.jpg", "IMG_0001.JPG" }), "Two names that read as times are no series.");
    Require(FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.jpg", "153012_b.jpg", "160000_c.jpg" }), "Three names that read as times are a series.");
    Require(!FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.JPG", "152300_a.CR2", "153012_b.HEIC", "153012_b.MOV" }), "Two shots, each in two files, are no series.");
    Require(FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.JPG", "152300_a.CR2", "153012_b.HEIC", "153012_b.MOV", "160000_c.jpg" }), "Three shots are a series, whatever files they are in.");
    Require(!FileNameTimes.SeriesReadsAsTimes(new[] { "152300_a.jpg", "153012_b.jpg", "160000_c.jpg", "236000_d.jpg" }), "One number that cannot be a time makes the series counters.");
    Require(FileNameTimes.JoinsDayFolder("x/2019/06/15/152300_a.jpg") && !FileNameTimes.JoinsDayFolder("x/2019/06/152300_a.jpg") && !FileNameTimes.JoinsDayFolder("x/2019/06/15/190615_152300.jpg"), "A leading time joins a day folder, not a month folder, and not a name with its own date.");
  }

  private static void NameTimesAgreeWithinASecond()
  {
    Require(CameraQuirks.NameTimeAgrees(new TimeSpan(15, 23, 0), new TimeSpan(15, 23, 1)) && !CameraQuirks.NameTimeAgrees(new TimeSpan(15, 23, 0), new TimeSpan(15, 23, 2)), "Within a second agrees; two seconds apart does not.");
    Require(CameraQuirks.NameTimeAgrees(new TimeSpan(23, 59, 59), TimeSpan.Zero), "Agreement holds across midnight.");
    Require(CameraQuirks.NameTimeProven(2, 2) && !CameraQuirks.NameTimeProven(1, 1) && CameraQuirks.NameTimeProven(9, 10) && !CameraQuirks.NameTimeProven(8, 10), "Two agreeing files prove a camera when nine in ten agree.");
    Require(CameraQuirks.CameraKey(" Acme ", "Snap 1") == "acme|snap 1" && CameraQuirks.CameraKey("Acme", null) is null, "A camera key is make and model in lower case; no model, no key.");
  }

  private static void AProvenCameraDatesItsFilesAndEarlierFilesAreDatedAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();

    // A lone file of the camera without a camera time, resolved before any proof: its day only.
    var lone = AddFile(database.Path, root, "trip/2019/06/16/101500_c.jpg", "lone", Camera("Acme", "Snap 1"));
    Resolve(database.Path, derivations, lone);
    Require(CapturedAt(database.Path, lone) == "2019-06-16T00:00:00" && derivations.Take(_ => false).Count == 0, "A lone file of an unproven camera gets its folder's day and no time.");

    // Two files of the same camera whose leading numbers equal their camera times prove it.
    var first = AddFile(database.Path, root, "home/2019/06/15/152300_a.jpg", "first", Camera("Acme", "Snap 1", "2019:06:15 15:23:00"));
    Resolve(database.Path, derivations, first);
    Require(derivations.Take(_ => false).Count == 0, "One agreeing file proves nothing yet.");
    var second = AddFile(database.Path, root, "home/2019/06/15/153012_b.jpg", "second", Camera("Acme", "Snap 1", "2019:06:15 15:30:13"));
    Resolve(database.Path, derivations, second);
    var requested = derivations.Take(_ => false);
    Require(requested.Count == 1 && requested[0].Derivation == EngineDerivationRequests.FileNameTimes && requested[0].MinnexItemIds.SequenceEqual(new[] { lone.MinnexItemId }), $"The second agreeing file proves the camera and asks for the lone file to be dated again; got {Describe(requested)}.");
    Require(CapturedAt(database.Path, first) == "2019-06-15T15:23:00" && CapturedAt(database.Path, second) == "2019-06-15T15:30:13", "The camera times win on the files that have them.");

    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(FileNameTimeStore.Proven(connection, "acme|snap 1") && !FileNameTimeStore.Proven(connection, "acme|snap 2"), "The camera is proven; another model is not.");
    }

    // Dated again as the derivation job does, seeded with the minnex item, the lone file takes its leading number as the time of day.
    ResolveRequested(database.Path, derivations, requested[0].MinnexItemIds);
    Require(CapturedAt(database.Path, lone) == "2019-06-16T10:15:00" && derivations.Take(_ => false).Count == 0, "The lone file of a proven camera gets its time, and nothing is asked again.");
    Require(Scalar<string>(database.Path, $"SELECT source || '/' || precision FROM file_copy_capture_times WHERE revision_id = '{lone.RevisionId}';") == "folder/datetime", "The time comes from the day folder and the file name.");

    // A new lone file of the proven camera takes its time at once; another model's does not.
    var later = AddFile(database.Path, root, "trip/2019/06/17/081500_d.jpg", "later", Camera("Acme", "Snap 1"));
    var other = AddFile(database.Path, root, "trip/2019/06/17/081600_e.jpg", "other", Camera("Acme", "Snap 2"));
    Resolve(database.Path, derivations, later, other);
    Require(CapturedAt(database.Path, later) == "2019-06-17T08:15:00" && CapturedAt(database.Path, other) == "2019-06-17T00:00:00", "A proven camera's file gets its time at once; another model's lone file only the day.");

    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var record = new MetadataEvidenceQueries(database.Path).GetRawMetadataRecord(later.FileCopyId, null, new RawMetadataCollectionPage(500, 0));
      Require(record.Fields.Any(field => field.Source == "folder:year_month_day_nested+filename_time" && field.NormalizedValue == "2019-06-17T08:15:00"), "The metadata record shows the file-name time the camera's proof gives.");
    }
  }

  private static void ACameraWhoseNumbersAreNotItsTimesIsNotProven()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var files = new[]
    {
      AddFile(database.Path, root, "a/2019/06/15/152300_a.jpg", "a", Camera("Acme", "Count 1", "2019:06:15 15:23:00")),
      AddFile(database.Path, root, "a/2019/06/15/153012_b.jpg", "b", Camera("Acme", "Count 1", "2019:06:15 15:30:12")),
      AddFile(database.Path, root, "b/2019/06/15/120000_c.jpg", "c", Camera("Acme", "Count 1", "2019:06:15 09:00:00")),
      // A video's UTC time is not the wall clock the name would show: it proves nothing either way.
      AddFile(database.Path, root, "b/2019/06/15/100000_v.mov", "v", new Dictionary<string, object> { ["Keys:Make"] = "Acme", ["Keys:Model"] = "Count 1", ["QuickTime:CreateDate"] = "2019:06:15 08:00:00" }),
      AddFile(database.Path, root, "c/2019/06/16/101500_d.jpg", "d", Camera("Acme", "Count 1")),
    };
    Resolve(database.Path, derivations, files);
    Require(CapturedAt(database.Path, files[4]) == "2019-06-16T00:00:00", "Two of three agreeing files do not prove a camera; the lone file keeps only its day.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM file_name_times WHERE camera_agrees IS NOT NULL;") == 3 && Scalar<long>(database.Path, "SELECT COUNT(*) FROM file_name_times WHERE camera_agrees IS NULL;") == 1, "Three files compare their numbers with their camera times; the video and the lone file do not.");
  }

  private static void AVersionWithoutItsCameraWaitsForNoCamera()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    Resolve(
        database.Path,
        derivations,
        AddFile(database.Path, root, "home/2019/06/15/152300_a.jpg", "first", Camera("Acme", "Snap 1", "2019:06:15 15:23:00")),
        AddFile(database.Path, root, "home/2019/06/15/153012_b.jpg", "second", Camera("Acme", "Snap 1", "2019:06:15 15:30:12")));
    var file = AddFile(database.Path, root, "trip/2019/06/16/101500_c.jpg", "lone", Camera("Acme", "Snap 1"));
    Resolve(database.Path, derivations, file);
    Require(CapturedAt(database.Path, file) == "2019-06-16T10:15:00", "A file of the proven camera takes its time.");

    // An edited version in place whose own evidence names no camera: the earlier version still
    // lends its make and model, but the proof is read under the camera of the version's own evidence.
    var edited = LibraryTestRecords.AddPendingRevision(database.Path, "job_quirks_edit", file.FileCopyId, "lone_edited", 43_000, Now);
    EvidenceTestSupport.StoreEvidence(database.Path, edited, new Dictionary<string, object> { ["File:FileType"] = "JPEG" });
    using (var connection = ThumbnailTestSupport.OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      const string checkedAt = "2026-09-29T10:00:00.000Z";
      RevisionChecks.CheckBytes(command, edited.RevisionId, "jpg", 43_000, partial: false, trailingZeroBytes: 0, contentHashHex: new string('e', 64), checkedAt);
      Require(RevisionChecks.CheckPicture(command, edited.RevisionId, SamePhotoVerdict.SamePhoto, checkedAt).Result == RevisionCheckResult.Activated, "The edited version becomes active.");
      transaction.Commit();
    }

    Resolve(database.Path, derivations, edited);
    Require(CapturedAt(database.Path, edited) == "2019-06-16T00:00:00", "A version whose own evidence names no camera gets only its day.");
    Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM file_name_times WHERE revision_id = '{edited.RevisionId}' AND camera_key IS NULL AND name_time_used = 0;") == 1, "Its evidence waits under no camera, as its resolution read it.");

    // Another agreeing file of the proven camera asks for nothing: the edited version is not outdated.
    Resolve(database.Path, derivations, AddFile(database.Path, root, "home/2019/06/15/161205_d.jpg", "third", Camera("Acme", "Snap 1", "2019:06:15 16:12:05")));
    var requested = derivations.Take(_ => false);
    Require(requested.Count == 0, $"A file its camera's proof cannot date is not asked for again; got {Describe(requested)}.");
  }

  private static void AFolderThatBecomesASeriesDatesItsEarlierFilesAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var a = AddFile(database.Path, root, "day/2007/08/04/091500_a.jpg", "a", new Dictionary<string, object>());
    var b = AddFile(database.Path, root, "day/2007/08/04/101010_b.jpg", "b", new Dictionary<string, object>());
    Resolve(database.Path, derivations, a, b);
    Require(CapturedAt(database.Path, a) == "2007-08-04T00:00:00" && derivations.Take(_ => false).Count == 0, "Two names are no series yet.");

    // A third file arrives in the folder: the series gives all three their times.
    var c = AddFile(database.Path, root, "day/2007/08/04/173059_c.jpg", "c", new Dictionary<string, object>());
    Resolve(database.Path, derivations, c);
    var requested = derivations.Take(_ => false);
    Require(CapturedAt(database.Path, c) == "2007-08-04T17:30:59" && requested.Count == 1 && requested[0].MinnexItemIds.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(new[] { a.MinnexItemId, b.MinnexItemId }.OrderBy(id => id, StringComparer.Ordinal)), $"The third file takes its time and asks for the first two again; got {Describe(requested)}.");
    ResolveRequested(database.Path, derivations, requested[0].MinnexItemIds);
    Require(CapturedAt(database.Path, a) == "2007-08-04T09:15:00" && CapturedAt(database.Path, b) == "2007-08-04T10:10:10" && derivations.Take(_ => false).Count == 0, "Dated again, the first two take their times.");

    // A number that cannot be a time turns the series into counters again.
    var d = AddFile(database.Path, root, "day/2007/08/04/236000_d.jpg", "d", new Dictionary<string, object>());
    Resolve(database.Path, derivations, d);
    requested = derivations.Take(_ => false);
    Require(requested.Count == 1 && requested[0].MinnexItemIds.Count == 3, $"A counter in the folder asks for the three dated files again; got {Describe(requested)}.");
    ResolveRequested(database.Path, derivations, requested[0].MinnexItemIds);
    Require(new[] { a, b, c }.All(file => CapturedAt(database.Path, file) == "2007-08-04T00:00:00"), "Counters give no time.");
  }

  private static void OlderRulesAreDerivedAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var files = new[]
    {
      AddFile(database.Path, root, "day/2007/08/04/091500_a.jpg", "a", new Dictionary<string, object>()),
      AddFile(database.Path, root, "day/2007/08/04/101010_b.jpg", "b", new Dictionary<string, object>()),
      AddFile(database.Path, root, "day/2007/08/04/173059_c.jpg", "c", new Dictionary<string, object>()),
      AddFile(database.Path, root, "plain/IMG_0001.JPG", "plain", Camera("Acme", "Snap 1", "2019:06:15 15:23:00")),
    };
    Resolve(database.Path, derivations, files);
    var classify = new ClassifyCaptureStageExecutor(database.Path, null, () => Now);
    PipelineEngineTestSupport.RunLaneBatch(classify, database.Path, JobId, "subtask_classify", CaptureStageContracts.ClassifyCaptureStageId, Items(files), NoJobParams);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CameraQuirkVersions.RequestStale(connection, derivations) == (0, 0) && !derivations.AnyPending, "A library derived by the current rules asks for nothing.");
    }

    // Evidence of an older quirks version, a file-name time taken before the evidence was kept, and a profile of an older mapping.
    ThumbnailTestSupport.Execute(database.Path, $"UPDATE file_name_times SET quirks_version = 0 WHERE revision_id = '{files[0].RevisionId}';");
    ThumbnailTestSupport.Execute(database.Path, $"DELETE FROM file_name_times WHERE revision_id = '{files[1].RevisionId}';");
    ThumbnailTestSupport.Execute(database.Path, $"UPDATE capture_profiles SET mapping_version = 1 WHERE revision_id = '{files[3].RevisionId}';");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CameraQuirkVersions.RequestStale(connection, derivations) == (1, 2), "One profile and two capture times follow older rules.");
    }

    var requested = derivations.Take(_ => false).ToDictionary(entry => entry.Derivation, entry => entry.MinnexItemIds);
    Require(requested[EngineDerivationRequests.CaptureProfile].SequenceEqual(new[] { files[3].MinnexItemId })
            && requested[EngineDerivationRequests.FileNameTimes].SequenceEqual(new[] { files[0].MinnexItemId, files[1].MinnexItemId }.OrderBy(id => id, StringComparer.Ordinal)), "The derivations name those minnex items.");

    Resolve(database.Path, derivations, files[0], files[1]);
    PipelineEngineTestSupport.RunLaneBatch(classify, database.Path, JobId, "subtask_classify", CaptureStageContracts.ClassifyCaptureStageId, Items(files[3]), NoJobParams);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CameraQuirkVersions.RequestStale(connection, derivations) == (0, 0), "Derived again, nothing follows older rules.");
    }

    // A minnex item whose copies are all missing keeps showing its revision: older rules are found there too.
    ThumbnailTestSupport.Execute(database.Path, $"""
        UPDATE file_copies SET state = 'missing' WHERE id IN ('{files[0].FileCopyId}', '{files[3].FileCopyId}');
        UPDATE file_name_times SET quirks_version = 0 WHERE revision_id = '{files[0].RevisionId}';
        UPDATE capture_profiles SET mapping_version = 1 WHERE revision_id = '{files[3].RevisionId}';
        """);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CameraQuirkVersions.RequestStale(connection, derivations) == (1, 1), "The shown revisions of items without a present copy follow older rules.");
    }

    var missing = derivations.Take(_ => false).ToDictionary(entry => entry.Derivation, entry => entry.MinnexItemIds);
    Require(missing[EngineDerivationRequests.CaptureProfile].SequenceEqual(new[] { files[3].MinnexItemId })
            && missing[EngineDerivationRequests.FileNameTimes].SequenceEqual(new[] { files[0].MinnexItemId }), "The derivations name the items whose copies are missing.");
  }

  /// <summary>
  /// A copy that the minnex item does not show is found by the version checks and derived again by
  /// the derivation of its minnex item, beside the shown copy, with one result for the item.
  /// </summary>
  private static void EveryCopyOfAnItemIsDerivedAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var shown = AddFile(database.Path, root, "day/2007/08/04/091500_a.jpg", "shown", Camera("Acme", "Snap 1"));
    var copy = AddFile(database.Path, root, "backup/2007/08/04/091500_a.jpg", "copy", Camera("Acme", "Snap 1"));
    ThumbnailTestSupport.Execute(database.Path, $"""
        UPDATE file_copies SET minnex_item_id = '{shown.MinnexItemId}' WHERE id = '{copy.FileCopyId}';
        DELETE FROM minnex_items WHERE id = '{copy.MinnexItemId}';
        UPDATE minnex_items SET shown_revision_id = '{shown.RevisionId}' WHERE id = '{shown.MinnexItemId}';
        """);
    copy = copy with { MinnexItemId = shown.MinnexItemId };
    Resolve(database.Path, derivations, shown, copy);
    var classify = new ClassifyCaptureStageExecutor(database.Path, null, () => Now);
    PipelineEngineTestSupport.RunLaneBatch(classify, database.Path, JobId, "subtask_classify", CaptureStageContracts.ClassifyCaptureStageId, Items(shown, copy), NoJobParams);
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM file_name_times;") == 2, "Both copies have file-name time evidence.");

    // Only the copy the item does not show follows older rules.
    ThumbnailTestSupport.Execute(database.Path, $"""
        UPDATE capture_profiles SET mapping_version = 1 WHERE revision_id = '{copy.RevisionId}';
        UPDATE file_name_times SET quirks_version = 0 WHERE revision_id = '{copy.RevisionId}';
        """);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CameraQuirkVersions.RequestStale(connection, derivations) == (1, 1), "The copy's profile and file-name time evidence follow older rules.");
    }

    var taken = derivations.Take(_ => false);
    var requested = taken.ToDictionary(entry => entry.Derivation, entry => entry.MinnexItemIds);
    Require(
        requested[EngineDerivationRequests.CaptureProfile].SequenceEqual(new[] { shown.MinnexItemId })
        && requested[EngineDerivationRequests.FileNameTimes].SequenceEqual(new[] { shown.MinnexItemId }),
        $"Both derivations name the minnex item of the copy; got {Describe(taken)}.");
    Require(
        taken.Single(entry => entry.Derivation == EngineDerivationRequests.CaptureProfile).Reason is { Kind: EngineReason.RulesKind, RulesName: "camera_rules" }
        && taken.Single(entry => entry.Derivation == EngineDerivationRequests.FileNameTimes).Reason is { Kind: EngineReason.RulesKind, RulesName: "file_name_dates", RulesVersion: CameraQuirks.Version },
        "Each asks for the rules that changed.");

    // Seeded by minnex item, as the derivation jobs seed them.
    var seeded = new List<PipelineWorkItem> { new($"seed_{shown.MinnexItemId}", 0, null, null, shown.MinnexItemId) };
    var classified = PipelineEngineTestSupport.RunLaneBatch(classify, database.Path, JobId, "subtask_classify", CaptureStageContracts.ClassifyCaptureStageId, seeded, NoJobParams);
    Require(classified.Count == 1 && classified[0].Result.Success, "Classifying the minnex item gives one result.");
    Require(Scalar<long>(database.Path, $"SELECT mapping_version FROM capture_profiles WHERE revision_id = '{copy.RevisionId}';") == CaptureProfiles.MappingVersion, "The copy the item does not show is classified again.");
    ResolveRequested(database.Path, derivations, new[] { shown.MinnexItemId! });
    Require(Scalar<long>(database.Path, $"SELECT quirks_version FROM file_name_times WHERE revision_id = '{copy.RevisionId}';") == CameraQuirks.Version, "The copy the item does not show is resolved again.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(CameraQuirkVersions.RequestStale(connection, derivations) == (0, 0), "Derived again, no copy follows older rules.");
    }
  }

  private static void SidecarUpgradeSweepCatchesExiftoolJsonXmpColonKeys()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var root = Path.Combine(database.Root, "sources");
    var derivations = new EngineDerivationRequests();
    var exiftoolJsonCopy = AddFile(database.Path, root, "exports/photo.jpg", "json_xmp", new Dictionary<string, object> { ["File:FileType"] = "JPEG" });
    var pureCameraCopy = AddFile(database.Path, root, "dcim/IMG_1000.JPG", "cam", Camera("Canon", "EOS R5", "2022:07:10 14:00:00"));
    Resolve(database.Path, derivations, exiftoolJsonCopy, pureCameraCopy);
    var classify = new ClassifyCaptureStageExecutor(database.Path, null, () => Now);
    PipelineEngineTestSupport.RunLaneBatch(classify, database.Path, JobId, "subtask_classify", CaptureStageContracts.ClassifyCaptureStageId, Items(exiftoolJsonCopy, pureCameraCopy), NoJobParams);

    // Simulate a pre-v10 library where an ExifTool JSON XMP:DateCreated winner was stored as source='camera'
    // and capture_profiles still carry mapping_version from MetadataEvidenceMapper.Version 9.
    var oldMappingVersion = CaptureProfiles.MappingVersion - 1_000_000;
    ThumbnailTestSupport.Execute(database.Path, $"""
        UPDATE capture_profiles SET mapping_version = {oldMappingVersion};
        INSERT OR REPLACE INTO file_copy_capture_times (revision_id, local_time, is_utc, precision, source, source_key, stand_in, resolved_at)
        VALUES ('{exiftoolJsonCopy.RevisionId}', '2021-05-05T12:00:00', 0, 'datetime', 'camera', 'XMP:DateCreated', 0, '2026-09-29T10:00:00.000Z');
        """);
    CameraQuirkVersions.WriteRuleVersion(database.Path, CameraQuirkVersions.CameraMappingRuleKey, oldMappingVersion);
    CameraQuirkVersions.WriteRuleVersion(database.Path, CameraQuirkVersions.FileNameDatesRuleKey, CameraQuirks.Version);
    CameraQuirkVersions.WriteRuleVersion(database.Path, CameraQuirkVersions.FolderDatesRuleKey, PathTimes.RulesVersion);

    derivations.Take(_ => false);
    CameraQuirkVersions.RequestStaleIfVersionChanged(database.Path, derivations);
    var taken = derivations.Take(_ => false);
    var reResolved = taken.Where(entry => entry.Derivation == EngineDerivationRequests.FileNameTimes).SelectMany(entry => entry.MinnexItemIds).ToHashSet(StringComparer.Ordinal);
    var profileOnly = taken.Where(entry => entry.Derivation == EngineDerivationRequests.CaptureProfile).SelectMany(entry => entry.MinnexItemIds).ToHashSet(StringComparer.Ordinal);
    Require(reResolved.Contains(exiftoolJsonCopy.MinnexItemId!), $"Stale XMP:DateCreated sidecar item must be routed to FileNameTimes for full re-resolution; got {Describe(taken)}.");
    Require(!reResolved.Contains(pureCameraCopy.MinnexItemId!) && profileOnly.Contains(pureCameraCopy.MinnexItemId!), $"Pure camera EXIF item should stay on CaptureProfile-only reclassification; got {Describe(taken)}.");
  }

  private static void TheDerivationsHaveTheirStages()
  {
    var nameTimes = IntentDerivationRoutes.For(EngineDerivationRequests.FileNameTimes)!;
    Require(nameTimes.Kind == DerivationRouteKind.Stages && nameTimes.StageIds.Take(3).Select(stage => stage.Value).SequenceEqual(new[] { "resolve_metadata", "classify_capture", "fuse_metadata" }) && nameTimes.StageIds.Any(stage => stage.Value == "summarize_days"), "Dating again resolves, classifies and fuses, then what follows the item's time.");
    var profile = IntentDerivationRoutes.For(EngineDerivationRequests.CaptureProfile)!;
    Require(profile.StageIds.Select(stage => stage.Value).SequenceEqual(new[] { "classify_capture" }), "Classifying again runs classify_capture.");
  }

  // ------------------------------------------------------------ support

  private static CaptureProfile Classify(string file, Dictionary<string, object> tags, string? make, string? model) =>
      CaptureProfiles.Classify(new CaptureEvidence(file, JsonDocument.Parse(JsonSerializer.Serialize(tags)).RootElement.Clone(), null, Array.Empty<EvidenceSidecar>(), new ResolvedCaptureValues(make, model, null, null, null, null)));

  private static Dictionary<string, object> Camera(string make, string model, string? taken = null)
  {
    var tags = new Dictionary<string, object> { ["File:FileType"] = "JPEG", ["IFD0:Make"] = make, ["IFD0:Model"] = model };
    if (taken is not null)
    {
      tags["ExifIFD:DateTimeOriginal"] = taken;
    }

    return tags;
  }

  private static DiscoveredFileRow AddFile(string databasePath, string root, string relativePath, string key, Dictionary<string, object> exiftool)
  {
    var file = LibraryTestRecords.AddFile(databasePath, JobId, root, relativePath, key);
    EvidenceTestSupport.StoreEvidence(databasePath, file, exiftool);
    return file;
  }

  private static void Resolve(string databasePath, EngineDerivationRequests derivations, params DiscoveredFileRow[] files)
  {
    ThumbnailTestSupport.Execute(databasePath, $"INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_resolve', '{JobId}', 'resolve_metadata', 'Resolve Metadata', '2026-09-29T09:00:00.000Z');");
    var executor = new ResolveMetadataStageExecutor(databasePath, () => Now) { Derivations = derivations };
    PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, JobId, "subtask_resolve", PipelineReferenceStages.ResolveMetadataStageId, Items(files), NoJobParams);
  }

  /// <summary>Resolves the minnex items a derivation asked for, seeded by minnex item as the derivation job seeds them.</summary>
  private static void ResolveRequested(string databasePath, EngineDerivationRequests derivations, IReadOnlyList<string> minnexItemIds)
  {
    ThumbnailTestSupport.Execute(databasePath, $"INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_resolve', '{JobId}', 'resolve_metadata', 'Resolve Metadata', '2026-09-29T09:00:00.000Z');");
    var executor = new ResolveMetadataStageExecutor(databasePath, () => Now) { Derivations = derivations };
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"seed_{id}", index, null, null, id)).ToList();
    PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, JobId, "subtask_resolve", PipelineReferenceStages.ResolveMetadataStageId, items, NoJobParams);
  }

  private static List<PipelineWorkItem> Items(params DiscoveredFileRow[] files) =>
      files.Select((file, index) => new PipelineWorkItem(file.DiscoveredFileId, index, null, file.DiscoveredFileId, file.MinnexItemId)).ToList();

  private static string? CapturedAt(string databasePath, DiscoveredFileRow file) =>
      Scalar<string>(databasePath, $"SELECT captured_at FROM file_copy_resolutions WHERE revision_id = '{file.RevisionId}';");

  private static T Scalar<T>(string databasePath, string sql) => ThumbnailTestSupport.Scalar<T>(databasePath, sql);

  private static string Describe(IReadOnlyList<EngineRequestBatch> requested) =>
      string.Join("; ", requested.Select(entry => $"{entry.Derivation}: {string.Join(", ", entry.MinnexItemIds)}"));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
