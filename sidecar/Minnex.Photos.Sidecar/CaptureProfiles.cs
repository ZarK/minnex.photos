using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>Where a file came from.</summary>
public static class CaptureOrigins
{
  public const string Camera = "camera";
  public const string Screenshot = "screenshot";

  /// <summary>Saved from a messaging or social app.</summary>
  public const string Social = "social";
  public const string Scan = "scan";

  /// <summary>No camera data and no other sign of where the file came from.</summary>
  public const string None = "none";
}

/// <summary>The capture modes a file's metadata records, by id.</summary>
public static class CaptureModes
{
  public const string Portrait = "portrait";
  public const string Panorama = "panorama";
  public const string Hdr = "hdr";
  public const string Night = "night";
  public const string Macro = "macro";
  public const string LongExposure = "long_exposure";
  public const string Flash = "flash";
  public const string ProRaw = "proraw";
  public const string Raw = "raw";
  public const string Motion = "motion";
  public const string Spatial = "spatial";
  public const string Cinematic = "cinematic";
  public const string SlowMotion = "slomo";
  public const string TimeLapse = "timelapse";
  public const string ScreenRecording = "screen_recording";
  public const string HighFrameRate = "hfr";
  public const string Uhd = "uhd";

  /// <summary>
  /// An HDR gain map or HDR rendition: the picture can be shown with extended range on an HDR
  /// screen. It says nothing about how the photo was taken; <see cref="Hdr"/> is the HDR-merged capture.
  /// </summary>
  public const string HdrDisplay = "hdr_display";

  /// <summary>Every mode in the order the capture profile lists them; the stored bit set follows this order, so new modes go last.</summary>
  public static IReadOnlyList<string> All { get; } = new[]
  {
    Portrait, Panorama, Hdr, Night, Macro, LongExposure, Flash, ProRaw, Raw, Motion, Spatial, Cinematic,
    SlowMotion, TimeLapse, ScreenRecording, HighFrameRate, Uhd, HdrDisplay,
  };
}

/// <summary>Aperture, exposure time in seconds and ISO as the camera wrote them.</summary>
public sealed record CaptureExposure(
        [property: JsonPropertyName("f_number")] double? FNumber,
        [property: JsonPropertyName("exposure_seconds")] double? ExposureSeconds,
        [property: JsonPropertyName("iso")] int? Iso);

/// <summary>A video's duration (to 0.1 s), whole frames per second and ffprobe codec name.</summary>
public sealed record CaptureVideo(
        [property: JsonPropertyName("duration")] double? DurationSeconds,
        [property: JsonPropertyName("fps")] int? FramesPerSecond,
        [property: JsonPropertyName("codec")] string? Codec);

/// <summary>
/// What the camera or app recorded about one file copy's capture, read from its evidence only.
/// </summary>
/// <param name="Format">The format family (<c>jpeg</c>, <c>heic</c>, <c>mov</c>, <c>cr2</c>...).</param>
/// <param name="FormatKind"><c>photo</c>, <c>raw</c> or <c>video</c>, from the format catalog.</param>
/// <param name="Pixels">Width and height after orientation, or null without a pixel size.</param>
/// <param name="Model">The camera model with a leading make removed.</param>
/// <param name="Side"><c>front</c> or <c>back</c>.</param>
/// <param name="LensClass"><c>ultra_wide</c>, <c>main</c>, <c>telephoto</c> or <c>front</c>.</param>
/// <param name="LensName">The lens of a camera that is not a phone, when no side or lens class is known.</param>
/// <param name="Focal35mm">The 35 mm equivalent focal length in whole mm.</param>
/// <param name="OriginApp">The app, scanner or screen that the origin names.</param>
/// <param name="CameraData">True when a make, model, lens model or exposure time is present.</param>
/// <param name="SourceKey">The device label: the camera model with its brand in front, else the app, else the origin.</param>
/// <param name="SourceKind"><c>phone</c>, <c>camera</c>, <c>action</c>, <c>scan</c>, <c>tablet</c> or <c>other</c>.</param>
public sealed record CaptureProfile(
        [property: JsonPropertyName("mapping_version")] int MappingVersion,
        [property: JsonPropertyName("format")] string Format,
        [property: JsonPropertyName("format_kind")] string FormatKind,
        [property: JsonPropertyName("pixels")] int[]? Pixels,
        [property: JsonPropertyName("make")] string? Make,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("side")] string? Side,
        [property: JsonPropertyName("lens_class")] string? LensClass,
        [property: JsonPropertyName("lens_name")] string? LensName,
        [property: JsonPropertyName("focal_35mm")] int? Focal35mm,
        [property: JsonPropertyName("modes")] IReadOnlyList<string> Modes,
        [property: JsonPropertyName("origin_kind")] string OriginKind,
        [property: JsonPropertyName("origin_app")] string? OriginApp,
        [property: JsonPropertyName("camera_data")] bool CameraData,
        [property: JsonPropertyName("exposure")] CaptureExposure? Exposure,
        [property: JsonPropertyName("video")] CaptureVideo? Video,
        [property: JsonPropertyName("source_key")] string SourceKey,
        [property: JsonPropertyName("source_kind")] string SourceKind)
{
  [JsonIgnore]
  public bool IsVideo => FormatKind == CaptureProfiles.VideoKind;

  public bool Has(string mode) => Modes.Contains(mode, StringComparer.Ordinal);
}

/// <summary>
/// The resolved values of the file copy that the capture profile shares with the rest of the
/// library, so the profile, the Camera row and the 1x framing agree.
/// </summary>
public sealed record ResolvedCaptureValues(string? Make, string? Model, double? Aperture, double? ExposureTime, int? Iso, double? DurationSeconds)
{
  public static ResolvedCaptureValues From(MetadataResolutionResult resolution)
  {
    ArgumentNullException.ThrowIfNull(resolution);
    string? Value(string field) => resolution.Decisions.GetValueOrDefault(field)?.Value;
    double? Number(string field) => double.TryParse(Value(field), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number : null;
    return new ResolvedCaptureValues(
            Value("camera_make")?.Trim(),
            Value("camera_model")?.Trim(),
            Number("aperture"),
            Number("exposure_time"),
            Number("iso") is { } iso ? (int)Math.Round(iso) : null,
            Number("duration_seconds"));
  }
}

/// <summary>The evidence of one file copy that the capture profile reads.</summary>
/// <param name="FileName">The file's name with its extension.</param>
/// <param name="Exiftool">The primary occurrence of every exiftool key of the media file.</param>
public sealed record CaptureEvidence(string FileName, JsonElement Exiftool, JsonElement? Ffprobe, IReadOnlyList<EvidenceSidecar> Sidecars, ResolvedCaptureValues Resolved)
{
  /// <summary>The stored format of the file copy, which its content decides; without it the name's extension decides.</summary>
  public string? FileFormat { get; init; }

  /// <summary>Catalogue records associated with this file copy, when present in evidence.</summary>
  public IReadOnlyList<EvidenceCatalogueRecord>? Catalogues { get; init; }

  /// <summary>The capture evidence of a stored evidence document and the file copy's resolution.</summary>
  public static CaptureEvidence From(MetadataEvidenceDocument document, string fileName, MetadataResolutionResult resolution, string? fileFormat = null)
  {
    ArgumentNullException.ThrowIfNull(document);
    var exiftool = document.MediaOutput(MetadataEvidenceBuilder.ExiftoolTool) is { } output ? ExiftoolKeys.Primary(output) : default;
    return new CaptureEvidence(Path.GetFileName(fileName), exiftool, document.MediaOutput(MetadataEvidenceBuilder.FfprobeTool), document.Sidecars, ResolvedCaptureValues.From(resolution))
    {
      FileFormat = fileFormat,
      Catalogues = document.Catalogues,
    };
  }
}

/// <summary>
/// Classifies what a camera or app recorded about a capture from the file's evidence, read with
/// numeric exiftool values (<c>-n</c>): format, pixels after orientation, camera side and lens,
/// capture modes, video properties, origin and device. Nothing here reads pixels.
/// </summary>
public static class CaptureProfiles
{
  /// <summary>
  /// The version a stored profile carries: the version of these rules and their tables, the
  /// <see cref="CameraQuirks.Version"/>, and the <see cref="MetadataEvidenceMapper.Version"/> whose candidates
  /// give the profile's capture time, so a change of any classifies stored profiles again.
  /// </summary>
  public static int MappingVersion { get; } = (MetadataEvidenceMapper.Version * 1_000_000) + (RulesVersion * 1000) + CameraQuirks.Version;

  /// <summary>Changes whenever the rules here or their tables change what a profile says.</summary>
  private const int RulesVersion = 7;

  public const string PhotoKind = "photo";
  public const string RawKind = "raw";
  public const string VideoKind = "video";

  public const string Front = "front";
  public const string Back = "back";
  public const string UltraWide = "ultra_wide";
  public const string Main = "main";
  public const string Telephoto = "telephoto";

  private static readonly MediaFormatCatalog Catalog = MediaFormatCatalog.CreateDefault();
  private static readonly Regex FirstNumber = new(@"[-+]?\d*\.?\d+(?:e[-+]?\d+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex LensMillimetres = new(@"(\d+(?:\.\d+)?)\s?mm", RegexOptions.CultureInvariant);
  private static readonly Regex OnlyMillimetresOrUnknown = new(@"^\d+(\.\d+)?\s?mm$|^Unknown", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex LensCode = new(@"^[0-9A-Fa-f]{1,4}( [0-9A-Fa-f]{1,4})*$", RegexOptions.CultureInvariant);
  private static readonly Regex Phone = new("phone|galaxy|pixel|lumia|nokia|sm-|gt-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex AppleDevice = new("iphone|ipad|ipod", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex Size = new(@"(\d+)\D+(\d+)", RegexOptions.CultureInvariant);
  private static readonly Regex FromFirstNumber = new(@"\s+[\d.]+.*$", RegexOptions.CultureInvariant);
  private static readonly Regex NoneModel = new(@"^\[?none\]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex Spatial = new("StereoPair|Stereoscopic|StereoCameraSystemBaseline|HeroEye|HorizontalDisparity|SpatialFormat|SpatialVideo|SpatialPhoto|ViewPackingKind", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex TimeLapse = new("time.?lapse", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex Tablet = new("ipad|ipod|tablet|surface", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex ActionCamera = new(@"gopro|hero\d|insta360|dji", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex PhoneBrand = new("iphone|android|galaxy|pixel|nokia|lumia|ericsson|htc|motorola|oneplus|huawei|xiaomi|sm-|gt-i", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
  private static readonly Regex CameraBrand = new("canon|nikon|fuji|sony|olympus|panasonic|pentax|leica|kodak|ricoh|hasselblad|sigma", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

  private static readonly JsonSerializerOptions DocumentOptions = new()
  {
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  /// <summary>The profile as the stored JSON document.</summary>
  public static string Serialize(CaptureProfile profile) => JsonSerializer.Serialize(profile, DocumentOptions);

  /// <summary>Reads a stored profile document.</summary>
  public static CaptureProfile Deserialize(string json) =>
          JsonSerializer.Deserialize<CaptureProfile>(json, DocumentOptions) ?? throw new JsonException("The capture profile document is empty.");

  /// <summary>The format family and its kind for a file name or extension.</summary>
  public static (string Family, string Kind) FormatOf(string fileNameOrExtension)
  {
    var extension = MediaFormatCatalog.NormalizeExtension(fileNameOrExtension);
    var family = CaptureProfileTables.Families.GetValueOrDefault(extension, extension);
    var kind = Catalog.Classify(extension)?.Entry switch
    {
      { Family: "images_raw" } => RawKind,
      { Kind: MediaFormatKind.Video } => VideoKind,
      null when CaptureProfileTables.VideoFamilies.Contains(family) => VideoKind,
      _ => PhotoKind,
    };
    return (family, kind);
  }

  /// <summary>
  /// The camera model without a leading make when the model begins with the make followed by whitespace.
  /// </summary>
  public static string? ModelWithoutMake(string? make, string? fullModel)
  {
    var cleanMake = Clean(make);
    var cleanFull = Clean(fullModel);
    return cleanFull is not null && cleanMake is not null && cleanFull.StartsWith(cleanMake, StringComparison.OrdinalIgnoreCase)
            && cleanFull.Length > cleanMake.Length && char.IsWhiteSpace(cleanFull[cleanMake.Length])
        ? Clean(cleanFull[cleanMake.Length..])
        : cleanFull;
  }

  /// <summary>
  /// The lens class and lens name of a camera: the class from the side and the millimetres in the lens model, the name
  /// for a camera that is not a phone and has no class.
  /// </summary>
  public static (string? LensClass, string? LensName) LensOf(string? fullModel, string? model, string? lensModel, string? side)
  {
    fullModel = Clean(fullModel);
    model = Clean(model);
    lensModel = Clean(lensModel);
    side = Clean(side);
    var isPhone = (fullModel is not null && AppleDevice.IsMatch(fullModel)) || Phone.IsMatch($"{fullModel} {lensModel}");
    var millimetres = lensModel is not null && LensMillimetres.Match(lensModel) is { Success: true } mm
        ? double.Parse(mm.Groups[1].Value, CultureInfo.InvariantCulture)
        : (double?)null;
    string? lensClass = null;
    string? lensName = null;
    if (side == Front)
    {
      lensClass = Front;
    }
    else if (side == Back && millimetres is { } focal and not 0)
    {
      var telephoto = model is not null && CaptureProfileTables.IphoneTelephotoMm.TryGetValue(model, out var tele) ? tele : (double?)null;
      lensClass = focal < 2.6 ? UltraWide : telephoto is { } teleMm && focal >= teleMm - 0.05 ? Telephoto : Main;
    }
    else if (lensModel is not null && !isPhone && !OnlyMillimetresOrUnknown.IsMatch(lensModel))
    {
      lensName = lensModel;
    }

    return (lensClass, lensName);
  }

  public static CaptureProfile Classify(CaptureEvidence evidence)
  {
    ArgumentNullException.ThrowIfNull(evidence);
    var tags = new Tags(evidence.Exiftool);
    var (format, formatKind) = FormatOf(evidence.FileFormat ?? evidence.FileName);
    var isVideo = formatKind == VideoKind;
    var make = Clean(evidence.Resolved.Make);
    var fullModel = Clean(evidence.Resolved.Model);
    var model = ModelWithoutMake(make, fullModel);
    var software = tags.FirstText("IFD0:Software", "XMP-xmp:CreatorTool", "Keys:Software", "PNG:Software") is { } written ? Clean(CameraQuirks.CleanSoftware(written)) : null;
    var lensModel = LensModel(tags);
    var focal35 = tags.FirstNumber("ExifIFD:FocalLengthIn35mmFormat", "VideoKeys:FocalLengthIn35mmFormat", "XMP-exif:FocalLengthIn35mmFormat", "XMP-exif:FocalLenIn35mmFilm") is { } f35 and not 0 ? f35 : (double?)null;
    var exposureTime = tags.Number("ExifIFD:ExposureTime");
    var pixels = PixelsOf(tags, isVideo);
    var cameraData = make is not null || model is not null || lensModel is not null || exposureTime is not null;

    // Camera side and lens. Phones name their cameras in the lens model; the side also shows in Apple's maker notes.
    var side = SideOf(tags, lensModel);
    var (lensClass, lensName) = LensOf(fullModel, model, lensModel, side);

    var focal35mm = focal35 is { } value ? (int)JsRound(value) : (int?)null;
    var r = evidence.Resolved;
    var exposure = r.Aperture is not null || r.ExposureTime is not null || r.Iso is not null ? new CaptureExposure(r.Aperture, r.ExposureTime, r.Iso) : null;

    var modes = new HashSet<string>(StringComparer.Ordinal);
    var customRendered = tags.FirstNumber("ExifIFD:CustomRendered", "IFD0:CustomRendered", "XMP-exif:CustomRendered");
    var scene = tags.FirstNumber("ExifIFD:SceneCaptureType", "IFD0:SceneCaptureType");
    var shooting = ShootingModeWords(tags);
    var auxiliary = string.Join(' ', new[] { tags.Text("QuickTime:AuxiliaryImageType"), tags.Text("XMP-apdi:AuxiliaryImageType") }.Where(text => text is not null));
    var creator = tags.Text("XMP-xmp:CreatorTool") ?? string.Empty;

    if (tags.Is("Apple:ImageCaptureType", 2, "Portrait") || customRendered is 7 or 8
            || auxiliary.Contains("depth", StringComparison.OrdinalIgnoreCase) || auxiliary.Contains("portraiteffectsmatte", StringComparison.OrdinalIgnoreCase)
            || scene == 2 || shooting.Contains(CaptureModes.Portrait) || tags.Number("ExifIFD:ExposureProgram") == 7)
    {
      modes.Add(CaptureModes.Portrait);
    }

    if (customRendered == 6 || shooting.Contains(CaptureModes.Panorama) || IsOn(tags, "Panasonic:SweepPanoramaDirection")
            || tags.AnyKey(key => key.StartsWith("XMP-GPano:", StringComparison.Ordinal))
            || (cameraData && pixels is { } size && !isVideo && (double)Math.Max(size[0], size[1]) / Math.Min(size[0], size[1]) >= 2.4))
    {
      modes.Add(CaptureModes.Panorama);
    }

    // HDR is an HDR-merged capture: CustomRendered 2 and 3 (HDR with or without the original kept)
    // and 7 (portrait HDR), never 4 (the original kept next to an HDR photo); Apple's HDR image
    // type; a shooting mode; the camera's own HDR processing; a maker tag of a merged frame.
    if (customRendered is 2 or 3 or 7 || tags.Is("Apple:HDRImageType", 3, "HDR Image") || shooting.Contains(CaptureModes.Hdr)
            || creator.Contains("Hydra (HDR)", StringComparison.Ordinal)
            || CameraQuirks.HdrCaptureTags.Any(entry => tags.Value(entry.Tag) is { } value && CameraQuirks.HdrCaptureTagMerged(entry.Tag, value)))
    {
      modes.Add(CaptureModes.Hdr);
    }

    if (CameraQuirks.IsHdrGainMapAuxiliary(auxiliary) || tags.AnyKey(CameraQuirks.IsHdrDisplayKey))
    {
      modes.Add(CaptureModes.HdrDisplay);
    }

    if (scene == 3 || shooting.Contains(CaptureModes.Night) || creator.Contains("LoLight", StringComparison.Ordinal)
            || (tags.Is("ExifIFD:CompositeImage", 3, "Composite Image Captured While Shooting") && exposureTime >= 0.08))
    {
      modes.Add(CaptureModes.Night);
    }

    if ((lensClass == UltraWide && focal35 >= 20) || FocusFarBound(tags) < 0.15
            || MatchesCode(tags, "Panasonic:MacroMode", CaptureProfileTables.PanasonicMacroModes, text => text.StartsWith("On", StringComparison.Ordinal) || text.StartsWith("Macro", StringComparison.Ordinal))
            || tags.Is("Canon:MacroMode", 1, "Macro") || tags.Is("FujiFilm:Macro", 1, "On")
            || shooting.Contains(CaptureModes.Macro) || tags.Is("ExifIFD:SubjectDistanceRange", 1, "Macro"))
    {
      modes.Add(CaptureModes.Macro);
    }

    if (exposureTime >= 1 && !modes.Contains(CaptureModes.Night))
    {
      modes.Add(CaptureModes.LongExposure);
    }

    if (FlashFired(tags))
    {
      modes.Add(CaptureModes.Flash);
    }

    if (formatKind == RawKind)
    {
      modes.Add(make is not null && make.Contains("apple", StringComparison.OrdinalIgnoreCase) ? CaptureModes.ProRaw : CaptureModes.Raw);
    }

    if (tags.Text("XMP-microsoft:ItemSubType") == "Lumia.LivingImage" || tags.Is("XMP-GCamera:MotionPhoto", 1, "1")
            || tags.Has("XMP-GCamera:MicroVideo")
            || tags.AnyKey(key => key.StartsWith("Samsung:MotionPhoto", StringComparison.Ordinal) || key.Contains("EmbeddedVideo", StringComparison.Ordinal)))
    {
      modes.Add(CaptureModes.Motion);
    }

    // Spatial photos and videos carry a stereo pair: a hero eye, a camera baseline and a disparity adjustment.
    if (tags.AnyKey(Spatial.IsMatch) || (tags.Text("Track1:CompressorName")?.Contains("MV-HEVC", StringComparison.OrdinalIgnoreCase) ?? false))
    {
      modes.Add(CaptureModes.Spatial);
    }

    if (tags.Has("Keys:Cinematic-video") || tags.AnyKey(key => key.Contains("cinematic", StringComparison.OrdinalIgnoreCase)))
    {
      modes.Add(CaptureModes.Cinematic);
    }

    CaptureVideo? video = null;
    if (isVideo)
    {
      var fps = tags.FirstNumber("Track1:VideoFrameRate", "Track2:VideoFrameRate", "Panasonic:VideoFrameRate") is { } rate and not 0 ? rate : FfprobeFrameRate(evidence.Ffprobe);
      var duration = r.DurationSeconds is { } seconds ? JsRound(seconds * 10) / 10 : (double?)null;
      video = new CaptureVideo(duration, fps is { } whole ? (int)JsRound(whole) : null, FfprobeVideoStream(evidence.Ffprobe)?.Codec);
      if (fps >= 100 || SlowMotionSidecar(evidence.Sidecars))
      {
        modes.Add(CaptureModes.SlowMotion);
      }

      if (tags.AnyKey(TimeLapse.IsMatch) || fps is <= 5)
      {
        modes.Add(CaptureModes.TimeLapse);
      }

      if (fps >= 50 && !modes.Contains(CaptureModes.SlowMotion))
      {
        modes.Add(CaptureModes.HighFrameRate);
      }

      if (pixels is { } videoSize && Math.Max(videoSize[0], videoSize[1]) >= 3800)
      {
        modes.Add(CaptureModes.Uhd);
      }
    }

    var (originKind, originApp) = OriginOf(evidence.FileName, format, isVideo, tags, software, make, model, cameraData, pixels, evidence.Sidecars, evidence.Catalogues);
    if (originKind == CaptureOrigins.Screenshot && isVideo)
    {
      modes.Add(CaptureModes.ScreenRecording);
    }

    var sourceKey = SourceKeyOf(make, model, originKind, originApp);
    return new CaptureProfile(
            MappingVersion,
            format,
            formatKind,
            pixels,
            make,
            model,
            side,
            lensClass,
            lensName,
            focal35mm,
            CaptureModes.All.Where(modes.Contains).ToArray(),
            originKind,
            originApp,
            cameraData,
            exposure,
            video,
            sourceKey,
            SourceKindOf(make, model, sourceKey, originKind));
  }

  /// <summary>
  /// Width and height as seen: the first of the Exif, File, PNG, IFD0 and track sizes (for a video,
  /// the first video track with a size), else Composite:ImageSize; swapped for a quarter turn:
  /// IFD0:Orientation (else XMP-tiff:Orientation) 5 to 8 for stills, Composite:Rotation 90 or 270
  /// for videos.
  /// </summary>
  private static int[]? PixelsOf(Tags tags, bool isVideo)
  {
    (double Width, double Height)? size = null;
    foreach (var (widthKey, heightKey) in new[]
    {
      ("ExifIFD:ExifImageWidth", "ExifIFD:ExifImageHeight"), ("File:ImageWidth", "File:ImageHeight"), ("PNG:ImageWidth", "PNG:ImageHeight"),
      ("IFD0:ImageWidth", "IFD0:ImageHeight"), ("Track1:ImageWidth", "Track1:ImageHeight"), ("Track2:ImageWidth", "Track2:ImageHeight"),
    })
    {
      if (tags.Number(widthKey) is { } w and > 0 && tags.Number(heightKey) is { } h and > 0)
      {
        size = (w, h);
        break;
      }
    }

    if (isVideo)
    {
      if (tags.Number("Track1:ImageWidth") is { } trackWidth and > 1 && tags.Number("Track1:ImageHeight") is { } trackHeight and > 1)
      {
        size = (trackWidth, trackHeight);
      }
      else if (tags.Number("Track2:ImageWidth") is { } secondWidth and > 0 && tags.Number("Track2:ImageHeight") is { } secondHeight and > 0)
      {
        size = (secondWidth, secondHeight);
      }
    }

    if (size is null && tags.Text("Composite:ImageSize") is { } composite && Size.Match(composite) is { Success: true } parsed)
    {
      size = (double.Parse(parsed.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(parsed.Groups[2].Value, CultureInfo.InvariantCulture));
    }

    if (size is not { } found || found.Width <= 0 || found.Height <= 0)
    {
      return null;
    }

    var turned = isVideo
        ? Math.Abs(tags.Number("Composite:Rotation") ?? 0) is 90 or 270
        : tags.FirstNumber("IFD0:Orientation", "XMP-tiff:Orientation") is >= 5 and <= 8;
    var width = (int)found.Width;
    var height = (int)found.Height;
    return turned ? new[] { height, width } : new[] { width, height };
  }

  /// <summary>
  /// The lens model: the first of the Exif, video and XMP lens models, Composite:LensID and
  /// XMP-aux:Lens. A LensID that is a lens-type code (a number, or hex bytes) is not a name.
  /// </summary>
  private static string? LensModel(Tags tags)
  {
    foreach (var key in new[] { "ExifIFD:LensModel", "VideoKeys:LensModel", "XMP-exifEX:LensModel", "Composite:LensID", "XMP-aux:Lens" })
    {
      if (key == "Composite:LensID" && (tags.IsNumber(key) || (tags.Text(key) is { } code && LensCode.IsMatch(code))))
      {
        continue;
      }

      if (tags.Text(key) is { } text && text.Any(char.IsLetterOrDigit))
      {
        return text;
      }
    }

    return null;
  }

  private static string? SideOf(Tags tags, string? lensModel)
  {
    var cameraType = tags.Value("Apple:CameraType");
    var identifier = tags.Text("VideoKeys:CameraIdentifier");
    var front = (lensModel?.Contains("front", StringComparison.OrdinalIgnoreCase) ?? false)
            || cameraType is { ValueKind: JsonValueKind.Number } frontCode && frontCode.GetDouble() == 6
            || cameraType is { ValueKind: JsonValueKind.String } frontText && frontText.GetString() == "Front"
            || identifier == "Front";
    if (front)
    {
      return Front;
    }

    var back = (lensModel?.Contains("back", StringComparison.OrdinalIgnoreCase) ?? false)
            || cameraType is { ValueKind: JsonValueKind.Number } backCode && backCode.GetDouble() is 0 or 1
            || cameraType is { ValueKind: JsonValueKind.String } backText && (backText.GetString()?.StartsWith("Back", StringComparison.Ordinal) ?? false)
            || identifier == "Back";
    return back ? Back : null;
  }

  /// <summary>
  /// The capture words (portrait, night, HDR, panorama, macro) of the camera's shooting mode: the
  /// first present of Panasonic:ShootingMode, Composite:AdvancedSceneMode, Canon:EasyMode and
  /// Composite:ShootingMode, read through the codes of exiftool's tables.
  /// </summary>
  private static IReadOnlySet<string> ShootingModeWords(Tags tags)
  {
    string[] Words(IReadOnlyDictionary<string, int[]> table, int code) =>
            table.Where(entry => entry.Value.Contains(code)).Select(entry => entry.Key).ToArray();

    foreach (var key in new[] { "Panasonic:ShootingMode", "Composite:AdvancedSceneMode", "Canon:EasyMode", "Composite:ShootingMode" })
    {
      if (tags.Value(key) is not { } value)
      {
        continue;
      }

      if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var code))
      {
        return key switch
        {
          "Panasonic:ShootingMode" => Words(CaptureProfileTables.PanasonicShootingModes, code).ToHashSet(),
          "Canon:EasyMode" => Words(CaptureProfileTables.CanonEasyModes, code).ToHashSet(),
          // Canon's composite is the exposure mode (1 to 8), or the easy mode plus 10 when that is 0.
          "Composite:ShootingMode" when code >= 10 => Words(CaptureProfileTables.CanonEasyModes, code - 10).ToHashSet(),
          _ => new HashSet<string>(),
        };
      }

      var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText();
      if (key == "Composite:AdvancedSceneMode" && text.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } parts
              && int.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out var sceneMode))
      {
        var entry = $"{parts[^2]} {parts[^1]}";
        return Words(CaptureProfileTables.PanasonicShootingModes, sceneMode)
                .Where(word => !CaptureProfileTables.PanasonicAdvancedSceneExceptions.GetValueOrDefault(word, Array.Empty<string>()).Contains(entry))
                .ToHashSet();
      }

      return PrintedWords(text);
    }

    return new HashSet<string>();
  }

  /// <summary>The capture words of a shooting mode given as its printed text.</summary>
  private static HashSet<string> PrintedWords(string text)
  {
    var words = new HashSet<string>(StringComparer.Ordinal);
    if (text.Contains("Portrait", StringComparison.Ordinal) || text.Contains("Soft Skin", StringComparison.Ordinal))
    {
      words.Add(CaptureModes.Portrait);
    }

    foreach (var (word, mode) in new[] { ("Night", CaptureModes.Night), ("HDR", CaptureModes.Hdr), ("Panorama", CaptureModes.Panorama), ("Macro", CaptureModes.Macro) })
    {
      if (text.Contains(word, StringComparison.Ordinal))
      {
        words.Add(mode);
      }
    }

    return words;
  }

  /// <summary>
  /// The far bound in metres of Apple:FocusDistanceRange: numeric output holds the two bounds
  /// ("0.30 0.17"), printed output "near - far m"; the far bound is the larger.
  /// </summary>
  private static double? FocusFarBound(Tags tags)
  {
    if (tags.Text("Apple:FocusDistanceRange") is not { } text)
    {
      return null;
    }

    var bounds = FirstNumber.Matches(text).Select(match => double.Parse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
    return bounds.Length == 2 ? bounds.Max() : null;
  }

  private static bool FlashFired(Tags tags)
  {
    if (tags.Value("ExifIFD:Flash") is not { } value)
    {
      return false;
    }

    if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var code))
    {
      return (code & 1) == 1;
    }

    var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
    return text.Contains("Fired", StringComparison.Ordinal)
            && !text.Contains("Did not fire", StringComparison.OrdinalIgnoreCase)
            && !text.Contains("No flash", StringComparison.OrdinalIgnoreCase);
  }

  private static bool IsOn(Tags tags, string key) => tags.Value(key) switch
  {
    { ValueKind: JsonValueKind.Number } number => number.GetDouble() != 0,
    { ValueKind: JsonValueKind.String } text => text.GetString() is { Length: > 0 } value && value != "Off",
    _ => false,
  };

  private static bool MatchesCode(Tags tags, string key, IReadOnlySet<int> codes, Func<string, bool> printed) => tags.Value(key) switch
  {
    { ValueKind: JsonValueKind.Number } number => number.TryGetInt32(out var code) && codes.Contains(code),
    { ValueKind: JsonValueKind.String } text => printed(text.GetString() ?? string.Empty),
    _ => false,
  };

  /// <summary>An Apple adjustment sidecar with the same file name stem that marks a slow-motion video.</summary>
  private static bool SlowMotionSidecar(IReadOnlyList<EvidenceSidecar> sidecars) =>
          sidecars.Any(sidecar => sidecar.Type == MetadataSidecarDetector.AppleAaeSidecarType
                  && sidecar.Form == MetadataEvidenceBuilder.FormName(SidecarForm.SameStem)
                  && sidecar.Output is { } output
                  && ApplePlistParser.FromPayload(output).Any(entry =>
                          string.Equals(entry.Key, "adjustmentFormatIdentifier", StringComparison.OrdinalIgnoreCase)
                          && string.Equals(entry.Value?.Trim(), "com.apple.video.slomo", StringComparison.Ordinal)));

  /// <summary>The frame rate of the first video stream from ffprobe's <c>avg_frame_rate</c> ("30000/1001"); null for a zero denominator.</summary>
  private static double? FfprobeFrameRate(JsonElement? ffprobe)
  {
    if (FfprobeVideoStream(ffprobe)?.AverageFrameRate is not { } rate)
    {
      return null;
    }

    var parts = rate.Split('/');
    if (parts.Length != 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
            || denominator == 0)
    {
      return null;
    }

    var fps = numerator / denominator;
    return fps > 0 && double.IsFinite(fps) ? fps : null;
  }

  private static (string? Codec, string? AverageFrameRate)? FfprobeVideoStream(JsonElement? ffprobe)
  {
    if (ffprobe is not { ValueKind: JsonValueKind.Object } output || !output.TryGetProperty("streams", out var streams) || streams.ValueKind != JsonValueKind.Array)
    {
      return null;
    }

    foreach (var stream in streams.EnumerateArray())
    {
      if (stream.ValueKind == JsonValueKind.Object && stream.TryGetProperty("codec_type", out var type) && type.GetString() == "video")
      {
        return (
                stream.TryGetProperty("codec_name", out var codec) ? codec.GetString() : null,
                stream.TryGetProperty("avg_frame_rate", out var rate) ? rate.GetString() : null);
      }
    }

    return null;
  }

  /// <summary>
  /// Where the file came from, the first rule that matches: a file name pattern of an app or a
  /// screenshot; scanner hardware or scanner software; software of a known messaging or social app,
  /// unless it is the camera's own (<see cref="CameraQuirks.IsCameraSoftware"/>) or a conversion tool;
  /// EXIF <c>FileSource</c> values 1 or 2 (film or reflection print scanner); a scanner app recorded in
  /// Apple Photos or catalogue metadata; a screenshot user comment; a screen-sized PNG or video without
  /// camera data; camera data; else none. No other software name gives an origin.
  /// </summary>
  private static (string Kind, string? App) OriginOf(
      string fileName,
      string format,
      bool isVideo,
      Tags tags,
      string? software,
      string? make,
      string? model,
      bool cameraData,
      int[]? pixels,
      IReadOnlyList<EvidenceSidecar> sidecars,
      IReadOnlyList<EvidenceCatalogueRecord>? catalogues)
  {
    foreach (var (pattern, kind, app) in CaptureProfileTables.FileNames)
    {
      if (pattern.IsMatch(fileName))
      {
        return (kind, app);
      }
    }

    string? scannerSoftwareApp = null;
    var hasScannerSoftware = false;
    if (software is not null && !CameraQuirks.IsConverter(software))
    {
      foreach (var (pattern, kind, app) in CaptureProfileTables.Apps)
      {
        if (kind == CaptureOrigins.Scan && pattern.IsMatch(software))
        {
          hasScannerSoftware = true;
          scannerSoftwareApp = app ?? FromFirstNumber.Replace(software, string.Empty);
          break;
        }
      }
    }

    if (CaptureProfileTables.IsScannerHardware(make, model))
    {
      return (CaptureOrigins.Scan, scannerSoftwareApp);
    }

    if (hasScannerSoftware)
    {
      return (CaptureOrigins.Scan, scannerSoftwareApp);
    }

    if (software is not null && !CameraQuirks.IsCameraSoftware(software, make, model) && !CameraQuirks.IsConverter(software))
    {
      foreach (var (pattern, kind, app) in CaptureProfileTables.Apps)
      {
        if (kind != CaptureOrigins.Scan && pattern.IsMatch(software))
        {
          return (kind, app ?? FromFirstNumber.Replace(software, string.Empty));
        }
      }
    }

    if (IsScannerFileSource(tags))
    {
      return (CaptureOrigins.Scan, null);
    }

    if (ScannerCatalogueAppOf(sidecars, catalogues) is { } catalogueApp)
    {
      return (CaptureOrigins.Scan, catalogueApp);
    }

    if (tags.Text("ExifIFD:UserComment")?.Contains("screenshot", StringComparison.OrdinalIgnoreCase) ?? false)
    {
      return (CaptureOrigins.Screenshot, null);
    }

    // A screen-sized picture with no camera data at all is a screenshot or a screen recording;
    // standard video frame sizes are camera sizes too.
    if (!cameraData && pixels is { } size)
    {
      var key = $"{Math.Max(size[0], size[1])}x{Math.Min(size[0], size[1])}";
      if (CaptureProfileTables.Screens.TryGetValue(key, out var screen)
              && (format == "png" || (isVideo && !CaptureProfileTables.CameraVideoSizes.Contains(key))))
      {
        return (CaptureOrigins.Screenshot, screen);
      }
    }

    return cameraData ? (CaptureOrigins.Camera, null) : (CaptureOrigins.None, null);
  }

  /// <summary>True when EXIF FileSource is 1 (Film Scanner) or 2 (Reflection Print Scanner), never 3 (Digital Camera).</summary>
  private static bool IsScannerFileSource(Tags tags)
  {
    foreach (var key in new[] { "ExifIFD:FileSource", "IFD0:FileSource", "XMP-exif:FileSource" })
    {
      if (tags.Value(key) is not { } value)
      {
        continue;
      }

      if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var code))
      {
        if (code is 1 or 2)
        {
          return true;
        }

        continue;
      }

      if (value.ValueKind == JsonValueKind.String && Clean(value.GetString()) is { } text)
      {
        if (text is "1" or "2"
            || text.Equals("Film Scanner", StringComparison.OrdinalIgnoreCase)
            || text.Equals("Reflection Print Scanner", StringComparison.OrdinalIgnoreCase))
        {
          return true;
        }
      }
    }

    return false;
  }

  /// <summary>Returns the scanner app name when an Apple Photos sidecar or catalogue record names a known scanner app bundle id.</summary>
  private static string? ScannerCatalogueAppOf(IReadOnlyList<EvidenceSidecar> sidecars, IReadOnlyList<EvidenceCatalogueRecord>? catalogues)
  {
    foreach (var sidecar in sidecars)
    {
      if (sidecar.Status == "read" && sidecar.Type == OsxPhotosJson.SidecarType && sidecar.Output is { ValueKind: JsonValueKind.Object } output)
      {
        var (bundleId, _) = ApplePhotosDetails.SourceAppOf(output);
        if (CaptureProfileTables.ScannerCatalogueApp(bundleId) is { } app)
        {
          return app;
        }
      }
    }

    if (catalogues is not null)
    {
      foreach (var catalogue in catalogues)
      {
        if (catalogue.Status != "read" || catalogue.Values is not { ValueKind: JsonValueKind.Object } values)
        {
          continue;
        }

        var (importedBundle, _) = ApplePhotosDetails.SourceAppOf(values);
        if (CaptureProfileTables.ScannerCatalogueApp(importedBundle) is { } importedApp)
        {
          return importedApp;
        }

        foreach (var property in new[] { "source_app", "importedByBundleIdentifier" })
        {
          if (OsxPhotosJson.Text(values, property) is { } bundleId
              && CaptureProfileTables.ScannerCatalogueApp(bundleId) is { } app)
          {
            return app;
          }
        }
      }
    }

    return null;
  }

  /// <summary>
  /// The device label: the camera model with the make's first word in front, unless the make is
  /// Apple or the model already names it; without a model, the app, else the origin's name.
  /// </summary>
  public static string SourceKeyOf(string? make, string? model, string originKind, string? originApp)
  {
    if (model is not null && !NoneModel.IsMatch(model))
    {
      var brand = make?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
      return brand is not null && !brand.Equals("apple", StringComparison.OrdinalIgnoreCase) && !model.Contains(brand, StringComparison.OrdinalIgnoreCase)
          ? $"{brand} {model}"
          : model;
    }

    return originApp ?? CaptureProfileTables.OriginSourceNames.GetValueOrDefault(originKind, "No camera data");
  }

  /// <summary>The device kind from the make, the model and the label, tested in order.</summary>
  public static string SourceKindOf(string? make, string? model, string sourceKey, string originKind)
  {
    if (CaptureProfileTables.IsScannerHardware(make, model))
    {
      return "scan";
    }

    var text = $"{make} {model} {sourceKey}";
    return Tablet.IsMatch(text) ? "tablet"
        : ActionCamera.IsMatch(text) ? "action"
        : PhoneBrand.IsMatch(text) ? "phone"
        : originKind == CaptureOrigins.Scan ? "scan"
        : CameraBrand.IsMatch(text) ? "camera"
        : "other";
  }

  /// <summary>The device kind without scanner classification, used when the user rejects an automatic scan detection.</summary>
  internal static string SourceKindWithoutScan(string? make, string? model, string sourceKey)
  {
    var text = $"{make} {model} {sourceKey}";
    return Tablet.IsMatch(text) ? "tablet"
        : ActionCamera.IsMatch(text) ? "action"
        : PhoneBrand.IsMatch(text) ? "phone"
        : CameraBrand.IsMatch(text) ? "camera"
        : "other";
  }

  /// <summary>Rounds half up, as the reference rounding does.</summary>
  internal static double JsRound(double value) => ColorSpaces.Round(value);

  private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

  /// <summary>Reads the primary occurrence of exiftool keys as numeric output gives them.</summary>
  private readonly struct Tags
  {
    private readonly Dictionary<string, JsonElement> values;

    public Tags(JsonElement output)
    {
      values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
      if (output.ValueKind == JsonValueKind.Object)
      {
        foreach (var property in output.EnumerateObject())
        {
          var name = property.Name.Contains(":Copy", StringComparison.Ordinal) ? ExiftoolKeys.WithoutCopy(property.Name, out _) : property.Name;
          values.TryAdd(name, property.Value);
        }
      }
    }

    public JsonElement? Value(string key) =>
            values.TryGetValue(key, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && !(value.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(value.GetString()))
                ? value
                : null;

    public bool Has(string key) => Value(key) is not null;

    public bool IsNumber(string key) => Value(key) is { ValueKind: JsonValueKind.Number };

    /// <summary>A text value trimmed; a number as exiftool wrote it; null when empty.</summary>
    public string? Text(string key) => Value(key) switch
    {
      { ValueKind: JsonValueKind.String } text => Clean(text.GetString()),
      { ValueKind: JsonValueKind.Number } number => number.GetRawText(),
      _ => null,
    };

    /// <summary>A number, or the first number in a text.</summary>
    public double? Number(string key)
    {
      switch (Value(key))
      {
        case { ValueKind: JsonValueKind.Number } number when number.TryGetDouble(out var parsed):
          return parsed;
        case { ValueKind: JsonValueKind.String } text when CaptureProfiles.FirstNumber.Match(text.GetString() ?? string.Empty) is { Success: true } match:
          return double.Parse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        default:
          return null;
      }
    }

    public string? FirstText(params string[] keys) => keys.Select(Text).FirstOrDefault(text => text is not null);

    public double? FirstNumber(params string[] keys)
    {
      foreach (var key in keys)
      {
        if (Has(key))
        {
          return Number(key);
        }
      }

      return null;
    }

    /// <summary>True when the key holds the numeric code, or the printed text of older evidence.</summary>
    public bool Is(string key, double code, string printed) => Value(key) switch
    {
      { ValueKind: JsonValueKind.Number } number => number.GetDouble() == code,
      { ValueKind: JsonValueKind.String } text => text.GetString() == printed,
      _ => false,
    };

    public bool AnyKey(Func<string, bool> test)
    {
      foreach (var key in values.Keys)
      {
        if (test(key))
        {
          return true;
        }
      }

      return false;
    }
  }
}
