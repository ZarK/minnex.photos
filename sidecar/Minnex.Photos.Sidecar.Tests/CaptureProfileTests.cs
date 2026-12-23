using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// The capture profile from numeric exiftool evidence: recorded fixtures of real files, and
/// records shaped like numeric output for the modes and origins that the fixtures do not hold.
/// </summary>
internal static class CaptureProfileTests
{
  private static readonly DateTimeOffset TestNow = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

  public static void Run(string repoRoot)
  {
    ClassifiesRecordedFixtures(repoRoot);
    EveryFixtureClassifiesAndRoundTrips(repoRoot);
    FormatFamiliesFollowTheCatalog();
    TheStoredFormatDecidesTheKind();
    PixelsFollowOrientationAndVideoRotation();
    SideAndLensComeFromTheLensModelAndMakerNotes();
    TheLensRuleIsOneFunction();
    ModesReadNumericCodes();
    VideoModesReadFrameRateSidecarsAndSize();
    OriginsFollowNamesSoftwareCommentsAndScreens();
    SourcesNameTheDevice();
    FramingAndZoomSteps();
    ScannerHardwareSoftwareFileSourceAndCatalogueApps();
    NoFixtureIsCalledEditedBecauseOfItsSoftware(repoRoot);
  }

  /// <summary>
  /// The software tag that names an editor is a fact of the file, never an origin: a file that
  /// Lightroom or Photoshop wrote is from the camera when it has camera data, else of no origin.
  /// </summary>
  private static void NoFixtureIsCalledEditedBecauseOfItsSoftware(string repoRoot)
  {
    foreach (var prefix in new[] { "coco_2017_000000001296", "coco_2017_000000007108", "coco_2017_000000006213", "krita_psd_group_layers", "twelvemonkeys_tif_floatingpoint_16bit" })
    {
      var profile = Fixture(repoRoot, prefix);
      var expected = profile.CameraData ? CaptureOrigins.Camera : CaptureOrigins.None;
      Require(profile.OriginApp is null && profile.OriginKind == expected, $"The editor named in {prefix} gives no origin; expected {expected}, got {Describe(profile)}.");
    }

    Require(Fixture(repoRoot, "coco_2017_000000001296").OriginKind == CaptureOrigins.Camera, "The Lightroom file with a named lens is from the camera.");
    Require(Fixture(repoRoot, "krita_psd_group_layers").OriginKind == CaptureOrigins.None && Fixture(repoRoot, "twelvemonkeys_tif_floatingpoint_16bit").OriginKind == CaptureOrigins.None, "The Photoshop files without camera data have no origin.");

    var known = new[] { CaptureOrigins.Camera, CaptureOrigins.Screenshot, CaptureOrigins.Social, CaptureOrigins.Scan, CaptureOrigins.None };
    var editorNamed = 0;
    var editorPattern = new System.Text.RegularExpressions.Regex("photoshop|lightroom", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    foreach (var path in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), "*.json"))
    {
      if (Classify(repoRoot, path) is not { } profile)
      {
        continue;
      }

      Require(known.Contains(profile.OriginKind), $"{Path.GetFileName(path)} has a known origin; got {profile.OriginKind}.");
      using var fixture = JsonDocument.Parse(File.ReadAllText(path));
      var record = fixture.RootElement.GetProperty("parsed_json")[0];
      var software = new[] { "IFD0:Software", "XMP-xmp:CreatorTool" }
              .Select(tag => record.TryGetProperty(tag, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null);
      if (software.Any(text => text is not null && editorPattern.IsMatch(text)))
      {
        editorNamed++;
        Require(profile.OriginApp is null, $"{Path.GetFileName(path)} names an editor in its software and has no origin app; got {Describe(profile)}.");
      }
    }

    Require(editorNamed >= 19, $"At least 19 fixtures name Photoshop or Lightroom in their software; got {editorNamed}.");
    var labels = CaptureFacetSource.Origins.Select(origin => origin.Label).ToArray();
    Require(labels.SequenceEqual(new[] { "From a camera", "Screenshots", "Saved from apps", "Scanned", "No camera data" }), $"The Origin filter has no group for edited files; got {string.Join(", ", labels)}.");
  }

  private static void ClassifiesRecordedFixtures(string repoRoot)
  {
    var dng = Fixture(repoRoot, "raw_pixls_dng_iphone_12_pro");
    Require(dng is { Format: "dng", FormatKind: "raw", Make: "Apple", Model: "iPhone 12 Pro", Side: "back", LensClass: "main", Focal35mm: 26, OriginKind: "camera", SourceKey: "iPhone 12 Pro", SourceKind: "phone" }, $"The iPhone DNG reads as an Apple back main camera; got {Describe(dng)}.");
    Require(dng.Pixels!.SequenceEqual(new[] { 3024, 4032 }), "Orientation 6 turns the DNG's 4032 x 3024 to 3024 x 4032.");
    Require(dng.Modes.SequenceEqual(new[] { CaptureModes.ProRaw }), $"An Apple DNG is ProRAW and nothing else here; got {string.Join(",", dng.Modes)}.");
    Require(dng.Exposure is { FNumber: 1.6, Iso: 32 } && Math.Abs(dng.Exposure.ExposureSeconds!.Value - 0.0001799856012) < 1e-15, "The exposure is the resolved aperture, exposure time and ISO.");

    var nef = Fixture(repoRoot, "raw_pixls_nef_d2h");
    Require(nef is { FormatKind: "raw", Make: "NIKON CORPORATION", Model: "NIKON D2H", LensName: null, OriginKind: "camera", SourceKey: "NIKON D2H", SourceKind: "camera" } && nef.Modes.SequenceEqual(new[] { CaptureModes.Raw }), $"A NEF is RAW; its hex lens code is no lens name and 'Ver.2.01' is firmware; got {Describe(nef)}.");

    var pef = Fixture(repoRoot, "raw_pixls_pef_k10d");
    Require(pef is { Model: "PENTAX K10D", LensName: null, OriginKind: "camera" } && !pef.Has(CaptureModes.Macro), $"A Pentax lens code is no lens name, and subject distance 'Close' is not macro; got {Describe(pef)}.");

    var srw = Fixture(repoRoot, "raw_pixls_srw_nx500");
    Require(srw is { LensName: "NX 16-50mm F3.5-5.6 Power Zoom", Focal35mm: 77, SourceKey: "SAMSUNG NX500", SourceKind: "other" }, $"A camera that is not a phone keeps its lens name; a brand outside the camera list is another device; got {Describe(srw)}.");

    var cr2 = Fixture(repoRoot, "raw_pixls_cr2_eos_40d_sraw");
    Require(cr2 is { Model: "EOS 40D", SourceKey: "Canon EOS 40D", SourceKind: "camera", Exposure.ExposureSeconds: 1.3 } && cr2.Modes.SequenceEqual(new[] { CaptureModes.LongExposure, CaptureModes.Raw }), $"Canon's easy mode 'Manual' and macro mode 'Normal' give no modes, 1.3 s is a long exposure; got {Describe(cr2)}.");

    var rw2 = Fixture(repoRoot, "raw_pixls_rw2_dmc_lx7");
    Require(rw2 is { Model: "DMC-LX7", SourceKey: "Panasonic DMC-LX7" } && !rw2.Has(CaptureModes.Macro), $"Panasonic's macro mode Off (2) is not macro; got {Describe(rw2)}.");

    var gopro = FixtureByPath(repoRoot, "GPBK7066.GPR");
    Require(gopro is { Format: "gpr", FormatKind: "raw", SourceKey: "GoPro FUSION", SourceKind: "action", Focal35mm: 11 } && gopro.Has(CaptureModes.Raw), $"A GoPro RAW is an action camera's RAW; got {Describe(gopro)}.");

    var lightroom = FixtureByPath(repoRoot, "000000001296.jpg");
    Require(lightroom is { OriginKind: "camera", OriginApp: null, LensName: "28-300mm" }, $"CreatorTool Lightroom gives no origin and a named LensID is a lens; got {Describe(lightroom)}.");

    var psd = FixtureByPath(repoRoot, "100x100gray8.psd");
    Require(psd is { Format: "psd", FormatKind: "photo", OriginKind: "none", OriginApp: null, SourceKey: "No camera data", SourceKind: "other" }, $"Photoshop software gives no origin; got {Describe(psd)}.");

    var mov = FixtureByPath(repoRoot, "sintel_webm_extract.mov");
    Require(mov is { Format: "mov", FormatKind: "video", OriginKind: "none", Video: { FramesPerSecond: 24, Codec: "h264", DurationSeconds: 81.5 } } && mov.Modes.Count == 0, $"A plain video has its frame rate, ffprobe codec and duration and no modes; got {Describe(mov)}.");

    var avi = FixtureByPath(repoRoot, "sintel_webm_extract.avi");
    Require(avi is { Format: "avi", Video.FramesPerSecond: 24 }, $"An AVI without track frame rates takes ffprobe's average frame rate; got {Describe(avi)}.");

    var ryugu = FixtureByPath(repoRoot, "ryugu_touchdown_cam_h.webm");
    Require(ryugu is { Video.FramesPerSecond: 100 } && ryugu.Has(CaptureModes.SlowMotion) && !ryugu.Has(CaptureModes.HighFrameRate), $"100 fps is slow motion, not 60 fps; got {Describe(ryugu)}.");
  }

  private static void EveryFixtureClassifiesAndRoundTrips(string repoRoot)
  {
    var count = 0;
    foreach (var path in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), "*.json"))
    {
      var profile = Classify(repoRoot, path);
      if (profile is null)
      {
        continue;
      }

      count++;
      var json = CaptureProfiles.Serialize(profile);
      var back = CaptureProfiles.Deserialize(json);
      Require(CaptureProfiles.Serialize(back) == json, $"The profile of {Path.GetFileName(path)} should survive a round trip: {json}.");
      Require(profile.Pixels is null || profile.Pixels.All(value => value > 0), $"{Path.GetFileName(path)} has positive pixels.");
      Require(CaptureModes.All.Where(profile.Modes.Contains).SequenceEqual(profile.Modes), "Modes are listed in their fixed order without repeats.");
      Require(profile.OriginKind == CaptureOrigins.None || profile.OriginKind != CaptureOrigins.Camera || profile.CameraData, "Only a file with camera data has the camera origin.");
    }

    Require(count > 400, $"Every recorded fixture should classify; got {count}.");
  }

  private static void FormatFamiliesFollowTheCatalog()
  {
    Require(CaptureProfiles.FormatOf("IMG_1.JPE") == ("jpeg", "photo") && CaptureProfiles.FormatOf("a.HEIF") == ("heic", "photo"), "Photo extensions map to their family.");
    Require(CaptureProfiles.FormatOf("x.JFIF") == ("jpeg", "photo") && CaptureProfiles.FormatOf("x.hif") == ("heic", "photo"), "JFIF and HIF map to JPEG and HEIC.");
    Require(CaptureProfiles.FormatOf("clip.qt") == ("mov", "video") && CaptureProfiles.FormatOf("clip.m2ts") == ("mts", "video"), "Video extensions map to their family.");
    Require(CaptureProfiles.FormatOf("x.mpeg") == ("mpg", "video") && CaptureProfiles.FormatOf("x.mp4v") == ("mp4", "video") && CaptureProfiles.FormatOf("x.dif") == ("dv", "video") && CaptureProfiles.FormatOf("x.dv") == ("dv", "video"), "MPEG, MP4V and DIF/DV map to their video families.");
    Require(CaptureProfiles.FormatOf("x.erf") == ("erf", "raw") && CaptureProfiles.FormatOf("x.dng") == ("dng", "raw") && CaptureProfiles.FormatOf("x.crm") == ("crm", "raw") && CaptureProfiles.FormatOf("x.mef") == ("mef", "raw") && CaptureProfiles.FormatOf("x.arq") == ("arq", "raw"), "Every catalog RAW extension is a RAW family of its own.");
    Require(CaptureProfiles.FormatOf("x.insv") == ("insv", "video") && CaptureProfiles.FormatOf("x.mpo") == ("mpo", "photo") && CaptureProfiles.FormatOf("x.jps") == ("jps", "photo") && CaptureProfiles.FormatOf("x.pspimage") == ("pspimage", "photo"), "Distinct container extensions stay in their own families.");
    Require(CaptureProfiles.FormatOf("x.jp2").Family == "jp2", "An extension without a family is its own family.");
    Require(CaptureProfiles.FormatOf("x.ori") == ("orf", "raw") && CaptureProfiles.FormatOf("x.ari") == ("ari", "raw") && CaptureProfiles.FormatOf("x.eip") == ("eip", "raw") && CaptureProfiles.FormatOf("x.iiq") == ("iiq", "raw") && CaptureProfiles.FormatOf("x.x3f") == ("x3f", "raw"), "New RAW extensions classify as raw with ORI aliased to ORF.");
    Require(CaptureProfiles.FormatOf("x.ff") == ("farbfeld", "photo") && CaptureProfiles.FormatOf("x.j2c") == ("jp2", "photo") && CaptureProfiles.FormatOf("x.exr") == ("exr", "photo") && CaptureProfiles.FormatOf("x.ora") == ("ora", "photo"), "New still and authoring extensions map cleanly to photo families.");
    Require(CaptureProfiles.FormatOf("x.dvr-ms") == ("wmv", "video") && CaptureProfiles.FormatOf("x.ismv") == ("mp4", "video") && CaptureProfiles.FormatOf("x.ogm") == ("ogv", "video") && CaptureProfiles.FormatOf("x.wtv") == ("wtv", "video"), "New video extensions map cleanly to their video families.");
  }

  /// <summary>A file's stored format, which its content decides, gives its format and kind; without it the name does.</summary>
  private static void TheStoredFormatDecidesTheKind()
  {
    var typed = CaptureProfiles.Classify(new CaptureEvidence("x.dng", Json(new()), null, Array.Empty<EvidenceSidecar>(), Values(null, null)) { FileFormat = "jpg" });
    Require(typed.Format == "jpeg" && typed.FormatKind == "photo", $"A JPEG named .dng is a JPEG photo, not RAW; got {typed.Format} {typed.FormatKind}.");
    var named = CaptureProfiles.Classify(new CaptureEvidence("x.dng", Json(new()), null, Array.Empty<EvidenceSidecar>(), Values(null, null)));
    Require(named.Format == "dng" && named.FormatKind == "raw", $"Without a stored format the name gives the format; got {named.Format} {named.FormatKind}.");
  }

  private static void PixelsFollowOrientationAndVideoRotation()
  {
    var portraitVideo = Profile("clip.mov", new() { ["Track1:ImageWidth"] = 1920, ["Track1:ImageHeight"] = 1080, ["Composite:Rotation"] = 90 });
    Require(portraitVideo.Pixels!.SequenceEqual(new[] { 1080, 1920 }), "A video with rotation 90 stored as 1920 x 1080 is 1080 x 1920.");
    var turned = Profile("a.jpg", new() { ["ExifIFD:ExifImageWidth"] = 4032, ["ExifIFD:ExifImageHeight"] = 3024, ["IFD0:Orientation"] = 8 });
    Require(turned.Pixels!.SequenceEqual(new[] { 3024, 4032 }), "Orientation 8 swaps a still.");
    var stillRotation = Profile("a.heic", new() { ["File:ImageWidth"] = 4032, ["File:ImageHeight"] = 3024, ["IFD0:Orientation"] = 1, ["Composite:Rotation"] = 90 });
    Require(stillRotation.Pixels!.SequenceEqual(new[] { 4032, 3024 }), "A still's orientation is its orientation tag, not a video rotation.");
    var xmpOnly = Profile("a.jpg", new() { ["File:ImageWidth"] = 4032, ["File:ImageHeight"] = 3024, ["XMP-tiff:Orientation"] = 6 });
    Require(xmpOnly.Pixels!.SequenceEqual(new[] { 3024, 4032 }), "Without IFD0:Orientation, XMP-tiff:Orientation turns a still.");
    var exifFirst = Profile("a.jpg", new() { ["File:ImageWidth"] = 4032, ["File:ImageHeight"] = 3024, ["IFD0:Orientation"] = 1, ["XMP-tiff:Orientation"] = 6 });
    Require(exifFirst.Pixels!.SequenceEqual(new[] { 4032, 3024 }), "IFD0:Orientation comes before XMP-tiff:Orientation.");
    var composite = Profile("a.gif", new() { ["Composite:ImageSize"] = "640 480" });
    Require(composite.Pixels!.SequenceEqual(new[] { 640, 480 }), "Composite:ImageSize is the last resort.");
    Require(Profile("a.jpg", new()).Pixels is null, "Without a size there are no pixels.");
  }

  private static void SideAndLensComeFromTheLensModelAndMakerNotes()
  {
    var tele = Profile("a.heic", new() { ["ExifIFD:LensModel"] = "iPhone 14 Pro Max back triple camera 9mm f/2.8", ["ExifIFD:FocalLengthIn35mmFormat"] = 77 }, Values("Apple", "iPhone 14 Pro Max"));
    Require(tele is { Side: "back", LensClass: "telephoto", Focal35mm: 77 }, $"9 mm on an iPhone 14 Pro Max is the telephoto; got {Describe(tele)}.");
    var ultra = Profile("a.heic", new() { ["ExifIFD:LensModel"] = "iPhone 14 Pro Max back triple camera 2.22mm f/2.2" }, Values("Apple", "iPhone 14 Pro Max"));
    Require(ultra.LensClass == "ultra_wide", "Under 2.6 mm is the ultra wide.");
    var main = Profile("a.heic", new() { ["ExifIFD:LensModel"] = "iPhone 14 Pro Max back triple camera 6.86mm f/1.78" }, Values("Apple", "iPhone 14 Pro Max"));
    Require(main.LensClass == "main", "Between is the main camera.");
    var noTable = Profile("a.jpg", new() { ["ExifIFD:LensModel"] = "iPhone 11 back dual wide camera 4.25mm f/1.8" }, Values("Apple", "iPhone 11"));
    Require(noTable.LensClass == "main", "A model without a telephoto has no telephoto class.");
    var front = Profile("a.jpg", new() { ["Apple:CameraType"] = 6, ["ExifIFD:LensModel"] = "iPhone 11 front camera 2.71mm f/2.2" }, Values("Apple", "iPhone 11"));
    Require(front is { Side: "front", LensClass: "front" }, "Apple:CameraType 6 and a front lens model are the front camera.");
    var backCode = Profile("a.jpg", new() { ["Apple:CameraType"] = 0 }, Values("Apple", "iPhone 11"));
    Require(backCode is { Side: "back", LensClass: null }, "Apple:CameraType 0 is the back; without a mm value there is no lens class.");
    var videoLens = Profile("a.mov", new() { ["VideoKeys:LensModel"] = "iPhone 14 Pro Max back camera 6.86mm f/1.78", ["VideoKeys:FocalLengthIn35mmFormat"] = 24 }, Values("Apple", "iPhone 14 Pro Max"));
    Require(videoLens is { Side: "back", LensClass: "main", Focal35mm: 24 }, $"A phone video's lens model and 35 mm value can exist only as video keys; got {Describe(videoLens)}.");
    var identifier = Profile("a.mov", new() { ["VideoKeys:CameraIdentifier"] = "Front" }, Values("Apple", "iPhone 14 Pro Max"));
    Require(identifier.Side == "front", "VideoKeys:CameraIdentifier names the side.");
    var named = Profile("a.cr3", new() { ["ExifIFD:LensModel"] = "RF70-200mm F2.8 L IS USM" }, Values("Canon", "Canon EOS R6"));
    Require(named is { LensName: "RF70-200mm F2.8 L IS USM", Model: "EOS R6" }, $"A camera keeps its lens name, and the model loses a leading make; got {Describe(named)}.");
    var nokia = Profile("a.jpg", new() { ["ExifIFD:LensModel"] = "Carl Zeiss Tessar" }, Values("Nokia", "Nokia 808 PureView"));
    Require(nokia is { Model: "808 PureView", LensName: null }, $"A phone keeps no lens name; the make in its model still marks it a phone; got {Describe(nokia)}.");
    var bare = Profile("a.jpg", new() { ["XMP-aux:Lens"] = "50.0 mm" }, Values("Canon", "Canon EOS 5D"));
    Require(bare.LensName is null, "A lens model that is only a focal length is no lens name.");
  }

  private static void TheLensRuleIsOneFunction()
  {
    var tele = CaptureProfiles.LensOf("iPhone 14 Pro", "iPhone 14 Pro", "iPhone 14 Pro back triple camera 9mm f/2.8", CaptureProfiles.Back);
    Require(tele == (CaptureProfiles.Telephoto, null), $"iPhone 14 Pro 9 mm back is telephoto; got {tele}.");

    var front = CaptureProfiles.LensOf("iPhone 14 Pro", "iPhone 14 Pro", "iPhone 14 Pro front camera 2.69mm f/1.9", CaptureProfiles.Front);
    Require(front == (CaptureProfiles.Front, null), $"Side front gives front; got {front}.");

    var named = CaptureProfiles.LensOf("Canon EOS 40D", CaptureProfiles.ModelWithoutMake("Canon", "Canon EOS 40D"), "EF 70-300mm", null);
    Require(named == (null, "EF 70-300mm"), $"A camera that is not a phone keeps its lens name; got {named}.");

    var bareFocal = CaptureProfiles.LensOf("Canon EOS 40D", "EOS 40D", "35 mm", null);
    Require(bareFocal == (null, null), $"A bare focal length gives no lens; got {bareFocal}.");

    var unknown = CaptureProfiles.LensOf("Canon EOS 40D", "EOS 40D", "Unknown (0)", null);
    Require(unknown == (null, null), $"Unknown (0) gives no lens; got {unknown}.");
  }

  private static void ModesReadNumericCodes()
  {
    string[] Modes(Dictionary<string, object> tags, ResolvedCaptureValues? values = null, string file = "a.jpg") => Profile(file, tags, values ?? Values("Apple", "iPhone 13")).Modes.ToArray();

    Require(!Modes(new() { ["Apple:ImageCaptureType"] = 1 }).Contains(CaptureModes.ProRaw), "Apple:ImageCaptureType 1 on a JPEG is not ProRAW.");
    Require(Modes(new(), Values("Apple", "iPhone 13"), "a.dng").SequenceEqual(new[] { CaptureModes.ProRaw }) && Modes(new(), Values("NIKON CORPORATION", "NIKON D90"), "a.nef").SequenceEqual(new[] { CaptureModes.Raw }), "An Apple DNG is ProRAW, a NEF is RAW.");
    Require(Modes(new() { ["ExifIFD:CompositeImage"] = 3, ["ExifIFD:ExposureTime"] = 0.1 }).Contains(CaptureModes.Night), "A composite captured while shooting at 1/10 s is night.");
    Require(!Modes(new() { ["ExifIFD:CompositeImage"] = 3, ["ExifIFD:ExposureTime"] = 1 / 15d }).Contains(CaptureModes.Night), "At 1/15 s it is not.");
    Require(!Modes(new() { ["ExifIFD:CompositeImage"] = 2, ["ExifIFD:ExposureTime"] = 0.2 }).Contains(CaptureModes.Night), "A general composite is not night.");
    var longExposure = Modes(new() { ["ExifIFD:ExposureTime"] = 2 });
    Require(longExposure.Contains(CaptureModes.LongExposure) && !longExposure.Contains(CaptureModes.Night), "2 s without night is a long exposure.");
    Require(!Modes(new() { ["ExifIFD:ExposureTime"] = 2, ["ExifIFD:SceneCaptureType"] = 3 }).Contains(CaptureModes.LongExposure), "A night scene is not a long exposure.");
    Require(Modes(new() { ["XMP-xmp:CreatorTool"] = "Hydra (HDR/LoLight)" }) is var hydra && hydra.Contains(CaptureModes.Night) && !hydra.Contains(CaptureModes.Hdr), "Hydra LoLight is night; the HDR test wants 'Hydra (HDR)'.");
    Require(Modes(new() { ["ExifIFD:SceneCaptureType"] = 2 }).Contains(CaptureModes.Portrait) && Modes(new() { ["ExifIFD:ExposureProgram"] = 7 }).Contains(CaptureModes.Portrait) && Modes(new() { ["Apple:ImageCaptureType"] = 2 }).Contains(CaptureModes.Portrait), "Scene 2, program 7 and Apple capture type 2 are portrait.");
    Require(Modes(new() { ["XMP-apdi:AuxiliaryImageType"] = "urn:com:apple:photo:2018:aux:portraiteffectsmatte" }).Contains(CaptureModes.Portrait), "A portrait effects matte is portrait.");
    Require(!Modes(new() { ["XMP-apdi:AuxiliaryImageType"] = "urn:com:apple:photo:2020:aux:semanticskymatte" }).Contains(CaptureModes.Portrait), "A sky matte is not portrait.");
    Require(Modes(new() { ["ExifIFD:CustomRendered"] = 8 }).SequenceEqual(new[] { CaptureModes.Portrait }) && Modes(new() { ["ExifIFD:CustomRendered"] = 7 }).SequenceEqual(new[] { CaptureModes.Portrait, CaptureModes.Hdr }), "CustomRendered 8 is portrait, 7 portrait HDR.");
    Require(Modes(new() { ["ExifIFD:CustomRendered"] = 6 }).Contains(CaptureModes.Panorama) && Modes(new() { ["ExifIFD:CustomRendered"] = 3 }).Contains(CaptureModes.Hdr) && Modes(new() { ["ExifIFD:CustomRendered"] = 0 }).Length == 0, "CustomRendered 6 is panorama, 3 HDR, 0 nothing.");
    Require(Modes(new() { ["Apple:HDRImageType"] = 3 }).Contains(CaptureModes.Hdr) && !Modes(new() { ["Apple:HDRImageType"] = 4 }).Contains(CaptureModes.Hdr), "Apple HDR image type 3 is HDR, 4 (original) is not.");
    Require(Modes(new() { ["XMP-HDRGainMap:HDRGainMapVersion"] = 65536 }).SequenceEqual(new[] { CaptureModes.HdrDisplay }) && Modes(new() { ["QuickTime:AuxiliaryImageType"] = "urn:com:apple:photo:2020:aux:hdrgainmap" }).SequenceEqual(new[] { CaptureModes.HdrDisplay }), "A gain map is HDR display, not an HDR capture.");
    Require(Modes(new() { ["ExifIFD:ExifImageWidth"] = 8000, ["ExifIFD:ExifImageHeight"] = 3000 }).Contains(CaptureModes.Panorama), "A camera still 2.67:1 is a panorama.");
    Require(!Profile("pano.png", new() { ["PNG:ImageWidth"] = 8000, ["PNG:ImageHeight"] = 3000 }, Values(null, null)).Has(CaptureModes.Panorama), "Without camera data the shape is no panorama.");
    Require(Modes(new() { ["ExifIFD:LensModel"] = "iPhone 13 Pro back triple camera 1.57mm f/1.8", ["ExifIFD:FocalLengthIn35mmFormat"] = 20 }, Values("Apple", "iPhone 13 Pro")).Contains(CaptureModes.Macro), "The ultra wide at 20 mm equivalent is macro.");
    Require(!Modes(new() { ["ExifIFD:LensModel"] = "iPhone 13 Pro back triple camera 1.57mm f/1.8", ["ExifIFD:FocalLengthIn35mmFormat"] = 13 }, Values("Apple", "iPhone 13 Pro")).Contains(CaptureModes.Macro), "The ultra wide at 13 mm is not.");
    Require(Modes(new() { ["Apple:FocusDistanceRange"] = "0.109375 0.10546875" }).Contains(CaptureModes.Macro) && !Modes(new() { ["Apple:FocusDistanceRange"] = "0.3046875 0.171875" }).Contains(CaptureModes.Macro), "A far focus bound under 0.15 m is macro.");
    Require(Modes(new() { ["Canon:MacroMode"] = 1 }).Contains(CaptureModes.Macro) && !Modes(new() { ["Canon:MacroMode"] = 2 }).Contains(CaptureModes.Macro), "Canon macro mode 1 is macro, 2 normal.");
    Require(Modes(new() { ["Panasonic:MacroMode"] = 513 }).Contains(CaptureModes.Macro) && !Modes(new() { ["Panasonic:MacroMode"] = 257 }).Contains(CaptureModes.Macro), "Panasonic 'Macro Zoom' is macro, 'Tele-Macro' does not start with On or Macro.");
    Require(Modes(new() { ["FujiFilm:Macro"] = 1 }).Contains(CaptureModes.Macro) && Modes(new() { ["ExifIFD:SubjectDistanceRange"] = 1 }).Contains(CaptureModes.Macro), "Fujifilm macro On and subject distance Macro are macro.");
    Require(Modes(new() { ["Panasonic:ShootingMode"] = 24 }).Contains(CaptureModes.Portrait) && Modes(new() { ["Panasonic:ShootingMode"] = 62 }).Contains(CaptureModes.Panorama) && Modes(new() { ["Panasonic:ShootingMode"] = 6 }).Length == 0, "Panasonic Soft Skin is portrait, Panorama is panorama, Program nothing.");
    Require(Modes(new() { ["Composite:AdvancedSceneMode"] = "DMC-FZ28 21 4" }).Contains(CaptureModes.Night) && !Modes(new() { ["Composite:AdvancedSceneMode"] = "DMC-FZ28 21 2" }).Contains(CaptureModes.Night), "Creative Night Scenery is night; Illuminations is not.");
    Require(Modes(new() { ["Canon:EasyMode"] = 52 }).Contains(CaptureModes.Night) && Modes(new() { ["Composite:ShootingMode"] = 18 }).Contains(CaptureModes.Portrait) && Modes(new() { ["Composite:ShootingMode"] = 3 }).Length == 0, "Canon Handheld Night Scene is night; the composite shooting mode is the easy mode plus 10.");
    Require(Modes(new() { ["Panasonic:SweepPanoramaDirection"] = 1 }).Contains(CaptureModes.Panorama) && !Modes(new() { ["Panasonic:SweepPanoramaDirection"] = 0 }).Contains(CaptureModes.Panorama), "A sweep direction other than Off is panorama.");
    Require(Modes(new() { ["ExifIFD:Flash"] = 25 }).Contains(CaptureModes.Flash) && !Modes(new() { ["ExifIFD:Flash"] = 16 }).Contains(CaptureModes.Flash) && !Modes(new() { ["ExifIFD:Flash"] = 24 }).Contains(CaptureModes.Flash), "Flash bit 0 fired; 16 and 24 did not fire.");
    Require(Modes(new() { ["XMP-GCamera:MotionPhoto"] = 1 }).Contains(CaptureModes.Motion) && Modes(new() { ["XMP-microsoft:ItemSubType"] = "Lumia.LivingImage" }).Contains(CaptureModes.Motion) && Modes(new() { ["Samsung:EmbeddedVideoType"] = "MotionPhoto_Data" }).Contains(CaptureModes.Motion), "Motion photos of Google, Lumia and Samsung.");
    Require(Modes(new() { ["QuickTime:HeroEye"] = 1 }).Contains(CaptureModes.Spatial) && Modes(new() { ["Keys:Cinematic-video"] = 1 }).Contains(CaptureModes.Cinematic), "Stereo keys are spatial; cinematic keys are cinematic.");
  }

  private static void VideoModesReadFrameRateSidecarsAndSize()
  {
    var slow = Profile("a.mov", new() { ["Track1:VideoFrameRate"] = 240, ["Track1:ImageWidth"] = 1920, ["Track1:ImageHeight"] = 1080 }, Values("Apple", "iPhone 13"));
    Require(slow.Has(CaptureModes.SlowMotion) && !slow.Has(CaptureModes.HighFrameRate), "240 fps is slow motion.");
    var sixty = Profile("a.mov", new() { ["Track1:VideoFrameRate"] = 59.94, ["Track1:ImageWidth"] = 3840, ["Track1:ImageHeight"] = 2160 }, Values("Apple", "iPhone 13"));
    Require(sixty.Has(CaptureModes.HighFrameRate) && sixty.Has(CaptureModes.Uhd) && sixty.Video!.FramesPerSecond == 60, "59.94 fps is 60 fps; 3840 wide is 4K.");
    var lapse = Profile("a.mov", new() { ["Track1:VideoFrameRate"] = 30, ["Keys:Time-lapse"] = 1 }, Values("Apple", "iPhone 13"));
    Require(lapse.Has(CaptureModes.TimeLapse), "A time-lapse key is a time-lapse.");
    Require(Profile("a.mp4", new() { ["Track1:VideoFrameRate"] = 2 }).Has(CaptureModes.TimeLapse), "Five frames per second or fewer is a time-lapse.");
    var ffprobe = Parse("""{"streams":[{"codec_type":"audio","codec_name":"aac"},{"codec_type":"video","codec_name":"hevc","avg_frame_rate":"30000/1001"}]}""");
    var fromProbe = CaptureProfiles.Classify(new CaptureEvidence("a.mov", Json(new()), ffprobe, Array.Empty<EvidenceSidecar>(), Values("Apple", "iPhone 13", duration: 3725.04)));
    Require(fromProbe.Video is { FramesPerSecond: 30, Codec: "hevc", DurationSeconds: 3725 }, $"ffprobe's first video stream gives 30 fps and hevc; got {Describe(fromProbe)}.");
    var zeroRate = CaptureProfiles.Classify(new CaptureEvidence("a.mov", Json(new()), Parse("""{"streams":[{"codec_type":"video","codec_name":"h264","avg_frame_rate":"0/0"}]}"""), Array.Empty<EvidenceSidecar>(), Values(null, null)));
    Require(zeroRate.Video is { FramesPerSecond: null } && !zeroRate.Has(CaptureModes.HighFrameRate) && !zeroRate.Has(CaptureModes.TimeLapse), "0/0 is no frame rate and gives no rate modes.");
    var aae = new EvidenceSidecar("IMG_0001.AAE", MetadataSidecarDetector.AppleAaeSidecarType, "same_stem", "read", ApplePlistParser.AdapterName,
            ApplePlistParser.ToPayload(new[] { KeyValuePair.Create("adjustmentFormatIdentifier", "com.apple.video.slomo"), KeyValuePair.Create("adjustmentFormatVersion", "1.1") }));
    var slomoSidecar = CaptureProfiles.Classify(new CaptureEvidence("IMG_0001.MOV", Json(new() { ["Track1:VideoFrameRate"] = 30 }), null, new[] { aae }, Values("Apple", "iPhone 13")));
    Require(slomoSidecar.Has(CaptureModes.SlowMotion), "A 30 fps MOV with a same-stem slow-motion AAE is slow motion.");
    var stillWithRate = Profile("a.jpg", new() { ["Track1:VideoFrameRate"] = 240 });
    Require(stillWithRate.Video is null && !stillWithRate.Has(CaptureModes.SlowMotion), "Video modes apply to videos only.");
  }

  private static void OriginsFollowNamesSoftwareCommentsAndScreens()
  {
    (string, string?) Origin(string file, Dictionary<string, object> tags, ResolvedCaptureValues? values = null)
    {
      var profile = Profile(file, tags, values ?? Values(null, null));
      return (profile.OriginKind, profile.OriginApp);
    }

    Require(Origin("IMG_0001.png", new() { ["PNG:ImageWidth"] = 1179, ["PNG:ImageHeight"] = 2556 }) == ("screenshot", "iPhone Pro"), "A 2556 x 1179 PNG without camera data is an iPhone Pro screenshot.");
    Require(Origin("IMG_0001.jpg", new() { ["File:ImageWidth"] = 1179, ["File:ImageHeight"] = 2556 }) == ("none", null), "A JPEG at a screen size is not a screenshot.");
    Require(Origin("clip.mov", new() { ["Track1:ImageWidth"] = 1920, ["Track1:ImageHeight"] = 1080 }) == ("none", null), "A 1920 x 1080 MOV without camera data is not a screen recording.");
    var recording = Profile("clip.mp4", new() { ["Track1:ImageWidth"] = 886, ["Track1:ImageHeight"] = 1920 }, Values(null, null));
    Require(recording.OriginKind == "none", "An unknown video size is no screen.");
    var screenVideo = Profile("clip.mp4", new() { ["Track1:ImageWidth"] = 1179, ["Track1:ImageHeight"] = 2556 }, Values(null, null));
    Require(screenVideo is { OriginKind: "screenshot", OriginApp: "iPhone Pro" } && screenVideo.Has(CaptureModes.ScreenRecording), "A phone-screen-sized video is a screen recording.");
    Require(Origin("Screenshot 2020-01-01.png", new()) == ("screenshot", null) && Origin("Skjermbilde 2020-01-01 kl. 10.00.00.png", new()) == ("screenshot", null), "A screenshot word names a screenshot without a screen.");
    Require(Origin("IMG-20190615-WA0001.jpg", new()) == ("social", "WhatsApp")
        && Origin("WhatsApp Image 2020-01-01 at 10.00.00.jpeg", new()) == ("social", "WhatsApp")
        && Origin("12345678_123456789_1234_n.jpg", new()) == ("social", "Facebook")
        && Origin("FB_IMG_1600000000000.jpg", new()) == ("social", "Facebook")
        && Origin("received_1234567890.jpeg", new()) == ("social", "Messenger")
        && Origin("Snapchat-123456789.jpg", new()) == ("social", "Snapchat")
        && Origin("photo_2020-05-01_12-00-00.jpg", new()) == ("social", "Telegram")
        && Origin("signal-2020-05-01-120000.jpg", new()) == ("social", "Signal"),
        "Messaging app file names resolve to each specific social app, keeping Messenger separate from Facebook.");
    Require(Origin("IMG_0412.JPG", new() { ["IFD0:Software"] = "Instagram" }, Values("Apple", "iPhone 8")) == ("social", "Instagram")
        && Origin("IMG_0413.JPG", new() { ["IFD0:Software"] = "Facebook Messenger" }) == ("social", "Messenger")
        && Origin("IMG_0414.JPG", new() { ["IFD0:Software"] = "Discord" }) == ("social", "Discord")
        && Origin("IMG_0415.JPG", new() { ["IFD0:Software"] = "TikTok" }) == ("social", "TikTok"),
        "Social app software tags recognize Instagram, Messenger, Discord, and TikTok.");
    Require(Origin("a.jpg", new() { ["IFD0:Software"] = "Adobe Photoshop Lightroom Classic 12.0 (Windows)" }, Values("Canon", "Canon EOS 5D")) == ("camera", null), "Lightroom on a camera file gives no origin.");
    Require(Origin("a.jpg", new() { ["XMP-xmp:CreatorTool"] = "Hydra (HDR/LoLight)" }, Values("Apple", "iPhone 8")) == ("camera", null), "Hydra is camera processing.");
    Require(Origin("a.jpg", new() { ["IFD0:Software"] = 14.3 }, Values("Apple", "iPhone 12")) == ("camera", null) && Origin("a.jpg", new() { ["IFD0:Software"] = "Ver.1.00" }, Values("OLYMPUS", "E-M5")) == ("camera", null), "Firmware versions give no origin.");
    Require(Origin("a.jpg", new() { ["IFD0:Software"] = "Snapseed 2.0" }, Values("Apple", "iPhone 8")) == ("camera", null) && Origin("a.jpg", new() { ["IFD0:Software"] = "Pixelmator Pro 3.2 (Photon)" }, Values("Apple", "iPhone 8")) == ("camera", null) && Origin("a.jpg", new() { ["IFD0:Software"] = "Adobe Photoshop 7.0" }) == ("none", null), "An editor's name gives no origin: camera data decides.");
    Require(Origin("a.jpg", new() { ["IFD0:Software"] = "Canon Digital Photo Professional" }, Values("Canon", "Canon EOS 5D")) == ("camera", null), "Software that names the make gives no origin.");
    Require(Origin("scan.tif", new() { ["IFD0:Software"] = "EPSON Scan 3.9.3.4" }) == ("scan", "EPSON Scan"), "A scanner is named by its software up to the first number.");
    Require(Origin("a.jpg", new() { ["ExifIFD:UserComment"] = "Screenshot" }) == ("screenshot", null), "A screenshot user comment is a screenshot.");
    Require(Origin("a.jpg", new() { ["ExifIFD:ExposureTime"] = 0.01 }) == ("camera", null) && Origin("a.jpg", new()) == ("none", null), "Camera data alone is the camera; nothing is none.");
  }

  private static void SourcesNameTheDevice()
  {
    Require(CaptureProfiles.SourceKeyOf("Canon", "EOS 5D", "camera", null) == "Canon EOS 5D", "The brand goes in front of a model that lacks it.");
    Require(CaptureProfiles.SourceKeyOf("Apple", "iPhone 12 mini", "camera", null) == "iPhone 12 mini" && CaptureProfiles.SourceKeyOf("NIKON CORPORATION", "NIKON D90", "camera", null) == "NIKON D90", "Apple models and models that name their brand stand alone.");
    Require(CaptureProfiles.SourceKeyOf(null, null, "social", "WhatsApp") == "WhatsApp" && CaptureProfiles.SourceKeyOf(null, "[None]", "screenshot", null) == "Screenshots" && CaptureProfiles.SourceKeyOf(null, null, "none", null) == "No camera data", "Without a model the app, else the origin names the source.");
    Require(CaptureProfiles.SourceKindOf("Apple", "iPad Air", "iPad Air", "camera") == "tablet" && CaptureProfiles.SourceKindOf("GoPro", "HERO9 Black", "GoPro HERO9 Black", "camera") == "action", "Tablets and action cameras first.");
    Require(CaptureProfiles.SourceKindOf("Sony", "D5503", "Sony D5503", "camera") == "camera" && CaptureProfiles.SourceKindOf(null, null, "EPSON Scan", "scan") == "scan" && CaptureProfiles.SourceKindOf(null, null, "WhatsApp", "social") == "other", "Brands give cameras, scanners are scans, the rest is other.");
  }

  private static void FramingAndZoomSteps()
  {
    Require(new[] { 13, 24, 48, 77, 120 }.Select(focal => CameraFramings.ZoomStep(focal, 24)).SequenceEqual(new[] { 0.5, 1, 2, 3, 5 }), "With a 24 mm framing, 13, 24, 48, 77 and 120 mm are 0.5x, 1x, 2x, 3x and 5x.");
    Require(CameraFramings.ZoomStep(240, 24) == 10, "Beyond the 7x break is 10x and closer.");
    Require(CameraFramings.KnownFraming("iPhone 14 Pro Max") == 24 && CameraFramings.KnownFraming("iPhone 11") == 26 && CameraFramings.KnownFraming("iPhone SE (2nd generation)") == 28 && CameraFramings.KnownFraming("iPhone 6s") == 29 && CameraFramings.KnownFraming("Pixel 7") is null, "Known framings are tested in order.");
    var few = CameraFramings.Framing("iPhone 14 Pro", new Dictionary<int, int> { [26] = 3 });
    Require(few is { Framing: 24, Source: "known", SampleCount: 3 }, "Fewer than five main-lens photos take the known framing.");
    var measured = CameraFramings.Framing("iPhone 14 Pro", new Dictionary<int, int> { [24] = 40, [26] = 50, [48] = 30 });
    Require(measured is { Framing: 24, Source: "measured" }, "The smallest value with at least half the top count is the framing.");
    var unknownFew = CameraFramings.Framing("Pixel 7", new Dictionary<int, int> { [25] = 2 });
    Require(unknownFew is { Framing: 25, Source: "measured" }, "A model without a known framing measures even a few photos.");
    Require(CameraFramings.Framing("iPhone 14 Pro", new Dictionary<int, int>()) is null, "No main-lens photo gives no framing.");

    var profiles = new[]
    {
      Profile("a.heic", new() { ["ExifIFD:LensModel"] = "iPhone 14 Pro back triple camera 6.86mm f/1.78", ["ExifIFD:FocalLengthIn35mmFormat"] = 24 }, Values("Apple", "iPhone 14 Pro")),
      Profile("b.heic", new() { ["ExifIFD:LensModel"] = "iPhone 14 Pro back triple camera 9mm f/2.8", ["ExifIFD:FocalLengthIn35mmFormat"] = 77 }, Values("Apple", "iPhone 14 Pro")),
      Profile("c.heic", new() { ["ExifIFD:LensModel"] = "iPhone 15 Pro back triple camera 9mm f/2.8", ["ExifIFD:FocalLengthIn35mmFormat"] = 77 }, Values("Apple", "iPhone 15 Pro")),
    };
    var framings = CameraFramings.Measure(profiles);
    Require(framings.Count == 1 && framings["iPhone 14 Pro"].Framing == 24, "Only models with main-lens photos have a framing.");
    Require(CameraFramings.ZoomStep(profiles[1], framings) == 3 && CameraFramings.ZoomStep(profiles[2], framings) is null, "A telephoto photo gets its step from its model's framing; a model with only telephoto photos gets none.");
  }

  private static void ScannerHardwareSoftwareFileSourceAndCatalogueApps()
  {
    // Hardware scanners: always classified as scan even when edited in Lightroom/Photoshop/Google.
    var ls5000 = Profile("scan01.jpg", new() { ["IFD0:Software"] = "Adobe Lightroom 4.1 (Windows)" }, Values("Nikon", "LS-5000"));
    Require(ls5000 is { OriginKind: "scan", OriginApp: null, SourceKind: "scan", SourceKey: "Nikon LS-5000" }, $"Nikon LS-5000 with Lightroom must be a scan; got {Describe(ls5000)}.");

    var coolscanIv = Profile("scan02.jpg", new() { ["IFD0:Software"] = "Adobe Photoshop Elements 6.0 Macintosh" }, Values("Nikon", "Nikon COOLSCAN IV ED"));
    Require(coolscanIv is { OriginKind: "scan", OriginApp: null, SourceKind: "scan" }, $"Nikon COOLSCAN IV ED with Photoshop Elements must be a scan; got {Describe(coolscanIv)}.");

    var canonImageCapture = Profile("scan03.jpg", new() { ["IFD0:Software"] = "Apple Image Capture" }, Values("Canon", "MG8200 series"));
    Require(canonImageCapture is { OriginKind: "scan", OriginApp: "Apple Image Capture", SourceKind: "scan" }, $"Canon MG8200 with Apple Image Capture must be a scan with app; got {Describe(canonImageCapture)}.");

    var canonGoogle = Profile("scan04.jpg", new() { ["IFD0:Software"] = "Google" }, Values("Canon", "MG8200 series"));
    Require(canonGoogle is { OriginKind: "scan", OriginApp: null, SourceKind: "scan" }, $"Canon MG8200 with Google software must be a scan; got {Describe(canonGoogle)}.");

    foreach (var (make, model) in new[]
    {
      ("EPSON", "Perfection V600"),
      ("Plustek", "OpticFilm 8200i"),
      ("Minolta", "DiMAGE Scan Elite 5400"),
      ("NORITSU KOKI", "HS-1800"),
      ("FUJIFILM", "SP-3000"),
      ("Pakon", "F135 Plus"),
      ("Hasselblad", "Flextight X5"),
      ("Canon", "CanoScan 9000F Mark II"),
      ("EPSON", "FastFoto FF-680W"),
      ("EPSON", "GT-X970"),
      ("EPSON", "V850"),
      ("Reflecta", "DigitDia 7000"),
      ("Pacific Image", "PrimeFilm XAs"),
      ("Kodak", "RFS 3600"),
      ("Brother", "ADS-2700W"),
      ("Fujitsu", "fi-7160"),
      ("HP", "ScanJet Pro 2500 f1"),
      ("Polaroid", "SprintScan 4000"),
      ("Agfa", "SnapScan e50"),
    })
    {
      var scan = Profile("scan.jpg", new(), Values(make, model));
      Require(scan is { OriginKind: "scan", SourceKind: "scan" }, $"Scanner hardware '{make}' / '{model}' must be origin=scan & sourceKind=scan; got {Describe(scan)}.");
    }

    // Scanner software (including strings containing "Ver." that must not be swallowed by Firmware).
    var photoScan = Profile("ps.jpg", new() { ["IFD0:Software"] = "GooglePhotoScan" });
    Require(photoScan is { OriginKind: "scan", OriginApp: "Google PhotoScan", SourceKind: "scan" }, $"GooglePhotoScan software must be a scan; got {Describe(photoScan)}.");
    var epsonVer = Profile("ep.tif", new() { ["IFD0:Software"] = "Epson Scan Ver. 3.9.2" });
    Require(epsonVer is { OriginKind: "scan" }, $"Epson Scan with Ver. must not be swallowed by Firmware; got {Describe(epsonVer)}.");
    var nikonScan = Profile("ns.tif", new() { ["IFD0:Software"] = "Nikon Scan 4.0.2 W" });
    Require(nikonScan is { OriginKind: "scan", OriginApp: "Nikon Scan" }, $"Nikon Scan software must be a scan; got {Describe(nikonScan)}.");
    foreach (var (software, expectedApp) in new[]
    {
      ("Photomyne 5.1", "Photomyne"),
      ("Microsoft Office Lens", "Microsoft Lens"),
      ("Adobe Scan 24.0", "Adobe Scan"),
      ("Genius Scan 7.0", "Genius Scan"),
      ("CamScanner", "CamScanner"),
      ("NAPS2 7.5.1", "NAPS2"),
    })
    {
      var appProfile = Profile("doc.jpg", new() { ["IFD0:Software"] = software });
      Require(appProfile is { OriginKind: "scan" } && appProfile.OriginApp == expectedApp, $"Scanner software '{software}' should give ('scan', '{expectedApp}'); got {Describe(appProfile)}.");
    }

    // EXIF FileSource: 1 (Film Scanner) and 2 (Reflection Print Scanner) are scans; 3 (Digital Camera) is NOT.
    Require(Profile("fs1.jpg", new() { ["ExifIFD:FileSource"] = 1 }).OriginKind == "scan", "ExifIFD:FileSource=1 (Film Scanner) is a scan.");
    Require(Profile("fs2.jpg", new() { ["ExifIFD:FileSource"] = 2 }).OriginKind == "scan", "ExifIFD:FileSource=2 (Reflection Print Scanner) is a scan.");
    Require(Profile("fsText.jpg", new() { ["XMP-exif:FileSource"] = "Reflection Print Scanner" }).OriginKind == "scan", "XMP-exif:FileSource text is a scan.");
    Require(Profile("fs3.jpg", new() { ["ExifIFD:FileSource"] = 3 }, Values("Apple", "iPhone 14 Pro")).OriginKind == "camera", "ExifIFD:FileSource=3 (Digital Camera) is never a scan.");

    // Apple Photos osxphotos sidecar and catalogue source_app bundle IDs.
    var osxSidecar = new EvidenceSidecar(
        "IMG_0001.JPG.osxphotos.json",
        OsxPhotosJson.SidecarType,
        "full_filename",
        "read",
        OsxPhotosJson.AdapterName,
        Parse("""{"schema":"osxphotos-runner/full-sidecar/v1","uuid":"u1","imported_by":["PhotoScan","com.google.photosscanner"]}"""));
    var fromOsx = CaptureProfiles.Classify(new CaptureEvidence("IMG_0001.JPG", Json(new()), null, new[] { osxSidecar }, Values(null, null)));
    Require(fromOsx is { OriginKind: "scan", OriginApp: "Google PhotoScan", SourceKind: "scan" }, $"Apple Photos osxphotos source_app com.google.photosscanner must classify as scan; got {Describe(fromOsx)}.");

    var catalogue = new EvidenceCatalogueRecord(
        "Photos Library.photoslibrary",
        "apple_photos",
        "read",
        "u2",
        Parse("""{"source_app":"com.google.photosscanner"}"""));
    var fromCatalogue = CaptureProfiles.Classify(new CaptureEvidence("IMG_0002.JPG", Json(new()), null, Array.Empty<EvidenceSidecar>(), Values(null, null)) { Catalogues = new[] { catalogue } });
    Require(fromCatalogue is { OriginKind: "scan", OriginApp: "Google PhotoScan", SourceKind: "scan" }, $"Catalogue source_app com.google.photosscanner must classify as scan; got {Describe(fromCatalogue)}.");

    // Negative tests: digital cameras and phones must NEVER be classified as scans.
    foreach (var (make, model) in new[]
    {
      ("NIKON CORPORATION", "NIKON D200"),
      ("NIKON", "NIKON COOLPIX S560"),
      ("NIKON CORPORATION", "NIKON Z 6"),
      ("Canon", "Canon EOS R"),
      ("Canon", "Canon PowerShot S80"),
      ("Canon", "Canon DIGITAL IXUS 700"),
      ("Canon", "Canon PowerShot G12"),
      ("FUJIFILM", "GFX 50R"),
      ("FUJIFILM", "FinePix F30"),
      ("Minolta Co., Ltd.", "DiMAGE A2"),
      ("EASTMAN KODAK COMPANY", "KODAK DC3200 DIGITAL CAMERA"),
      ("EASTMAN KODAK COMPANY", "KODAK DX6490 ZOOM DIGITAL CAMERA"),
      ("EPSON", "PhotoPC 3000Z"),
      ("SAMSUNG", "GT-S5830"),
      ("SAMSUNG", "GT-I9300"),
      ("RICOH IMAGING COMPANY, LTD.", "RICOH GR III"),
    })
    {
      var cam = Profile("IMG_0001.JPG", new() { ["ExifIFD:FileSource"] = 3 }, Values(make, model));
      Require(cam.OriginKind != "scan" && cam.SourceKind != "scan", $"Digital camera/phone '{make}' / '{model}' must NEVER be classified as a scan; got {Describe(cam)}.");
    }
  }

  private static CaptureProfile Profile(string file, Dictionary<string, object> tags, ResolvedCaptureValues? values = null) =>
          CaptureProfiles.Classify(new CaptureEvidence(file, Json(tags), null, Array.Empty<EvidenceSidecar>(), values ?? Values(null, null)));

  private static ResolvedCaptureValues Values(string? make, string? model, double? duration = null) => new(make, model, null, null, null, duration);

  private static CaptureProfile Fixture(string repoRoot, string itemPrefix)
  {
    var path = Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), itemPrefix + ".*.json").SingleOrDefault()
            ?? throw new InvalidOperationException($"No exiftool fixture '{itemPrefix}'.");
    return Classify(repoRoot, path) ?? throw new InvalidOperationException($"The fixture '{itemPrefix}' holds no record.");
  }

  private static CaptureProfile FixtureByPath(string repoRoot, string fileName)
  {
    foreach (var path in Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "exiftool"), "*.json"))
    {
      using var fixture = JsonDocument.Parse(File.ReadAllText(path));
      if (fixture.RootElement.GetProperty("source").GetProperty("relative_path").GetString()!.EndsWith("/" + fileName, StringComparison.Ordinal))
      {
        return Classify(repoRoot, path)!;
      }
    }

    throw new InvalidOperationException($"No exiftool fixture for '{fileName}'.");
  }

  /// <summary>
  /// The profile of a recorded fixture: its exiftool record, the ffprobe record of the same file
  /// when one is recorded, mapped and resolved as resolve does.
  /// </summary>
  internal static CaptureProfile? Classify(string repoRoot, string exiftoolFixture)
  {
    using var fixture = JsonDocument.Parse(File.ReadAllText(exiftoolFixture));
    if (fixture.RootElement.GetProperty("parsed_json") is not { ValueKind: JsonValueKind.Array } records || records.GetArrayLength() == 0)
    {
      return null;
    }

    var source = fixture.RootElement.GetProperty("source");
    var relativePath = source.GetProperty("relative_path").GetString()!;
    var ffprobe = FfprobeFor(repoRoot, source.GetProperty("sha256").GetString()!);
    var mediaPath = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "fixture-media", relativePath);
    var tools = new Dictionary<string, string>(StringComparer.Ordinal) { [MetadataEvidenceBuilder.ExiftoolTool] = "13.59" };
    if (ffprobe is not null)
    {
      tools[MetadataEvidenceBuilder.FfprobeTool] = "8.1.2";
    }

    var document = MetadataEvidenceBuilder.Build(mediaPath, tools, records[0].Clone(), ffprobe, Array.Empty<CapturedSidecar>(), null, Array.Empty<EvidenceNote>());
    var file = new DiscoveredFileRow(
            "fixture-file",
            "fixture-job",
            null,
            "fixture-file-copy",
            "fixture-revision",
            "fixture-minnex-item",
            "new",
            mediaPath,
            relativePath,
            Path.GetPathRoot(mediaPath)!,
            1,
            "2026-01-01T00:00:00.000Z",
            Path.GetExtension(mediaPath).TrimStart('.').ToLowerInvariant(),
            "2026-01-01T00:00:00.000Z",
            mediaPath,
            FileCopyRevisions.Active,
            "fixture-revision");
    var resolution = new MetadataResolutionEngine(() => TestNow).Resolve(MetadataEvidenceMapper.Map(document, 1, file).Candidates, DefaultResolutionRules.All);
    return CaptureProfiles.Classify(CaptureEvidence.From(document, relativePath, resolution));
  }

  private static JsonElement? FfprobeFor(string repoRoot, string sha256)
  {
    var path = Directory.EnumerateFiles(Path.Combine(repoRoot, "testdata", "fixtures", "ffprobe"), $"*.{sha256}.json").FirstOrDefault();
    if (path is null)
    {
      return null;
    }

    using var fixture = JsonDocument.Parse(File.ReadAllText(path));
    return fixture.RootElement.TryGetProperty("parsed_json", out var parsed) && parsed.ValueKind == JsonValueKind.Object ? parsed.Clone() : null;
  }

  private static JsonElement Json(Dictionary<string, object> tags) => Parse(JsonSerializer.Serialize(tags));

  private static JsonElement Parse(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }

  private static string Describe(CaptureProfile? profile) => profile is null ? "null" : CaptureProfiles.Serialize(profile);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
