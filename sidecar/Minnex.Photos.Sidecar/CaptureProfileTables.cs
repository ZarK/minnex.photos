using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The versioned mapping data of the capture profile: format families, phone lens tables, camera
/// firmware and app names, file name patterns, screen sizes and the numeric codes of maker tags.
/// Every change to these tables changes what the capture profile says and must raise the rules
/// version of <see cref="CaptureProfiles.MappingVersion"/>. What particular camera families write
/// is in <see cref="CameraQuirks"/>.
/// </summary>
internal static class CaptureProfileTables
{
  /// <summary>Format families by extension; any other extension is its own family.</summary>
  public static readonly IReadOnlyDictionary<string, string> Families = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["jpg"] = "jpeg",
    ["jpeg"] = "jpeg",
    ["jpe"] = "jpeg",
    ["jfif"] = "jpeg",
    ["heic"] = "heic",
    ["heif"] = "heic",
    ["hif"] = "heic",
    ["avif"] = "avif",
    ["png"] = "png",
    ["webp"] = "webp",
    ["gif"] = "gif",
    ["bmp"] = "bmp",
    ["tif"] = "tiff",
    ["tiff"] = "tiff",
    ["jxl"] = "jxl",
    ["psd"] = "psd",
    ["mov"] = "mov",
    ["qt"] = "mov",
    ["mp4"] = "mp4",
    ["m4v"] = "mp4",
    ["mp4v"] = "mp4",
    ["ismv"] = "mp4",
    ["3gp"] = "3gp",
    ["3g2"] = "3gp",
    ["avi"] = "avi",
    ["mkv"] = "mkv",
    ["webm"] = "webm",
    ["mts"] = "mts",
    ["m2ts"] = "mts",
    ["wmv"] = "wmv",
    ["dvr-ms"] = "wmv",
    ["ogv"] = "ogv",
    ["ogm"] = "ogv",
    ["mpg"] = "mpg",
    ["mpeg"] = "mpg",
    ["dv"] = "dv",
    ["dif"] = "dv",
    ["orf"] = "orf",
    ["ori"] = "orf",
    ["farbfeld"] = "farbfeld",
    ["ff"] = "farbfeld",
    ["j2c"] = "jp2",
  };

  /// <summary>Video families that the format catalog does not know.</summary>
  public static readonly IReadOnlySet<string> VideoFamilies = new HashSet<string>(StringComparer.Ordinal)
  {
    "mov", "mp4", "3gp", "avi", "mkv", "webm", "mts", "wmv", "mpg",
  };

  /// <summary>The telephoto focal length in mm of the iPhone models that have one, by exact model name.</summary>
  public static readonly IReadOnlyDictionary<string, double> IphoneTelephotoMm = new Dictionary<string, double>(StringComparer.Ordinal)
  {
    ["iPhone 7 Plus"] = 6.6,
    ["iPhone 8 Plus"] = 6.6,
    ["iPhone X"] = 6,
    ["iPhone XS"] = 6,
    ["iPhone XS Max"] = 6,
    ["iPhone 11 Pro"] = 6,
    ["iPhone 11 Pro Max"] = 6,
    ["iPhone 12 Pro"] = 6,
    ["iPhone 12 Pro Max"] = 7.5,
    ["iPhone 13 Pro"] = 9,
    ["iPhone 13 Pro Max"] = 9,
    ["iPhone 14 Pro"] = 9,
    ["iPhone 14 Pro Max"] = 9,
    ["iPhone 15 Pro"] = 9,
    ["iPhone 15 Pro Max"] = 15.66,
    ["iPhone 16 Pro"] = 15.66,
    ["iPhone 16 Pro Max"] = 15.66,
  };

  /// <summary>
  /// The 1x framing (35 mm equivalent) of phone models known to the mapping, tested in order: the
  /// first pattern found in the model wins.
  /// </summary>
  public static readonly IReadOnlyList<(Regex Model, int Framing)> KnownMainFraming = new (Regex, int)[]
  {
    (new Regex("iPhone 1[4-9] Pro", RegexOptions.CultureInvariant), 24),
    (new Regex("iPhone 1[1-9]", RegexOptions.CultureInvariant), 26),
    (new Regex(@"iPhone (X|XS|XR|8|7)|iPhone SE \(2nd", RegexOptions.CultureInvariant), 28),
    (new Regex("iPhone (6|SE)", RegexOptions.CultureInvariant), 29),
    (new Regex("iPhone 5", RegexOptions.CultureInvariant), 30),
    (new Regex("iPhone 4", RegexOptions.CultureInvariant), 35),
  };

  /// <summary>Software that is a camera's own firmware or operating system, not an app that changed the file. It must match the whole text.</summary>
  public static readonly Regex Firmware = new(
          @"^(\d+(\.\d+)*( \(\w+\))?|\d+(\.\d+)*[-_.][\w.-]*|Ver\.?\s?\d.*|HD\d[\d.]+|V\d[\d.]+|Firmware.*|.* Ver\.?\s?\d.*|[A-Z]{1,4}\d{2,}.*|Digital Camera .*|COOLPIX.*|KODAK.*|Nokia.*|Windows Phone.*|MediaTek.*|I9300.*|CanonMVI\d+|Hydra.*|Microsoft Pix.*|Exif Software.*|Version\s?[\d.]*)$",
          RegexOptions.ECMAScript | RegexOptions.IgnoreCase | RegexOptions.Compiled);

  /// <summary>Known apps, tested in order: the origin kind and the app's name; a scanner is named by its software unless normalised.</summary>
  public static readonly IReadOnlyList<(Regex Software, string Kind, string? App)> Apps = new (Regex, string, string?)[]
  {
    (Ci("instagram"), CaptureOrigins.Social, "Instagram"),
    (Ci("whatsapp"), CaptureOrigins.Social, "WhatsApp"),
    (Ci("messenger"), CaptureOrigins.Social, "Messenger"),
    (Ci("facebook"), CaptureOrigins.Social, "Facebook"),
    (Ci("snapchat"), CaptureOrigins.Social, "Snapchat"),
    (Ci("telegram"), CaptureOrigins.Social, "Telegram"),
    (Ci("signal"), CaptureOrigins.Social, "Signal"),
    (Ci("discord"), CaptureOrigins.Social, "Discord"),
    (Ci("tiktok"), CaptureOrigins.Social, "TikTok"),
    (Ci(@"google\s*photoscan"), CaptureOrigins.Scan, "Google PhotoScan"),
    (Ci(@"\bphotomyne\b"), CaptureOrigins.Scan, "Photomyne"),
    (Ci(@"\bpic\s*scanner\b"), CaptureOrigins.Scan, "Pic Scanner"),
    (Ci(@"microsoft\s*(office\s*)?lens"), CaptureOrigins.Scan, "Microsoft Lens"),
    (Ci(@"adobe\s*scan"), CaptureOrigins.Scan, "Adobe Scan"),
    (Ci(@"genius\s*scan"), CaptureOrigins.Scan, "Genius Scan"),
    (Ci(@"\bcamscanner\b"), CaptureOrigins.Scan, "CamScanner"),
    (Ci(@"apple\s+image\s+capture"), CaptureOrigins.Scan, "Apple Image Capture"),
    (Ci(@"epson\s*fastfoto"), CaptureOrigins.Scan, "Epson FastFoto"),
    (Ci(@"mp\s*navigator|ij\s*scan\s*utility|scangear|epson\s*scan|vuescan|silverfast|lasersoft|nikon\s*scan|cyberview|dimage\s*scan|flexcolor|\bxsane\b|simple[\s-]scan|\bskanlite\b|\bgscan2pdf\b|\bnaps2\b|paperstream|scansnap|captureon"), CaptureOrigins.Scan, null),
  };

  // Dedicated film, flatbed, archival, and multifunction hardware scanners. Brand-scoped model patterns
  // avoid false positives on digital cameras and phones (for example COOLPIX, EOS, FinePix, DiMAGE A2,
  // Kodak DC/DX, Samsung GT-S/GT-I).
  private static readonly Regex ScannerAlways = Ci(
      @"\b(super\s*)?coolscan\b"
      + @"|\b(canoscan|imageformula)\b"
      + @"|\b(perfection|fastfoto|workforce\s*(ES|DS)-\d+|stylus\s*(photo\s*)?(RX|CX|PX|TX|SX|DX)\d+)\b"
      + @"|(^|\b)plustek\b|\b(opticfilm|opticpro|opticslim|ephoto\s*z\d+)\b"
      + @"|\bdimage\s+scan\b"
      + @"|(^|\b)(reflecta|pacific\s*image)\b|\b(digitdia|proscan\s*\d+|crystalscan|RPS\s*\d+|primefilm|PF\d{4}\w*|PFXE|PFXA|multimag\s*slidescan)\b"
      + @"|(^|\b)noritsu\b|\b(QSS-\d+|HS-1800|LS-600|LS-1100|S-1800)\b"
      + @"|(^|\b)pakon\b|\bF[123]35(\s*plus)?\b"
      + @"|\b(flextight|imacon|sprintscan|scanmaker|artixscan|scanwit|scanjet|officejet|deskjet|laserjet\s*mfp|scansnap)\b"
      + @"|(^|\b)(microtek|umax|mustek|visioneer|ambir|czur)\b"
      + @"|(^|\b)(WIA|TWAIN|SANE)\b|\b(WSD\s*Scan\s*Device|scanner)\b");

  private static readonly Regex NikonBrand = Ci(@"\bnikon\b");
  private static readonly Regex NikonScannerModel = Ci(@"\bLS-(10|20|30|40|50|1000|2000|4000|5000|8000|9000)\b");

  private static readonly Regex CanonBrand = Ci(@"\bcanon\b");
  private static readonly Regex CanonScannerModel = Ci(@"\b(pixma\s*)?(MG\d{4}|MP\d{3,4}|MX\d{3,4}|TS\d{4}|TR\d{4}|G\d{4}|E\d{3,4}|LiDE\s*\d+|FS2710|FS4000\w*|DR-[A-Z]?\d+)\b");

  private static readonly Regex EpsonBrand = Ci(@"\b(epson|seiko)\b");
  private static readonly Regex EpsonScannerModel = Ci(@"\b(expression\s*(1\d{3}|1\d{4}|home|photo|premium)|FF-\d{3}W?|ES-\d{2,4}W?|DS-\d{3,5}W?|GT-[XSF]?\d{3,4}|ET-\d{4}|XP-\d{3,4}|WF-\d{4}|artisan\s*\d{3,4}|V[1-8]\d0)\b");

  private static readonly Regex MinoltaBrand = Ci(@"\bminolta\b");
  private static readonly Regex MinoltaScannerModel = Ci(@"\b(scan\s*(dual|elite|multi|speed)|quickscan)\b");

  private static readonly Regex FujiBrand = Ci(@"\bfuji");
  private static readonly Regex FujiScannerModel = Ci(@"\b(frontier|SP-(500|1500|2000|2500|3000))\b");

  private static readonly Regex KodakBrand = Ci(@"\bkodak\b");
  private static readonly Regex KodakScannerModel = Ci(@"\b(RFS\s*\d+|HR-?500|picture\s*saver|PS[58]0|i\d{4}\s*scanner|scanmate|alaris\s*[es]\d+)\b");

  private static readonly Regex FujitsuPfuRicohBrand = Ci(@"\b(fujitsu|pfu|ricoh)\b");
  private static readonly Regex FujitsuScannerModel = Ci(@"\bfi-\d{4}[a-z]*\b");

  private static readonly Regex BrotherBrand = Ci(@"\bbrother\b");
  private static readonly Regex BrotherScannerModel = Ci(@"\b(ADS|DCP|MFC)-[\w-]+\b");

  private static readonly Regex AgfaBrand = Ci(@"\bagfa\b");
  private static readonly Regex AgfaScannerModel = Ci(@"\b(snapscan|duoscan|arcus)\b");

  /// <summary>True when the make and model identify dedicated scanner or multifunction scanner hardware.</summary>
  public static bool IsScannerHardware(string? make, string? model)
  {
    var combined = $"{make?.Trim()} {model?.Trim()}".Trim();
    if (combined.Length == 0)
    {
      return false;
    }

    if (ScannerAlways.IsMatch(combined))
    {
      return true;
    }

    if (NikonBrand.IsMatch(combined) && NikonScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (CanonBrand.IsMatch(combined) && CanonScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (EpsonBrand.IsMatch(combined) && EpsonScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (MinoltaBrand.IsMatch(combined) && MinoltaScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (FujiBrand.IsMatch(combined) && FujiScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (KodakBrand.IsMatch(combined) && KodakScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (FujitsuPfuRicohBrand.IsMatch(combined) && FujitsuScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (BrotherBrand.IsMatch(combined) && BrotherScannerModel.IsMatch(combined))
    {
      return true;
    }

    if (AgfaBrand.IsMatch(combined) && AgfaScannerModel.IsMatch(combined))
    {
      return true;
    }

    return false;
  }

  /// <summary>Returns the clean scanner app name when an Apple Photos or catalogue bundle id belongs to a photo-scanning app.</summary>
  public static string? ScannerCatalogueApp(string? bundleId)
  {
    if (string.IsNullOrWhiteSpace(bundleId))
    {
      return null;
    }

    var id = bundleId.Trim();
    if (id.Equals("com.google.photosscanner", StringComparison.OrdinalIgnoreCase))
    {
      return "Google PhotoScan";
    }

    if (id.Equals("com.photomyne", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("com.photomyne.", StringComparison.OrdinalIgnoreCase))
    {
      return "Photomyne";
    }

    if (id.Equals("com.microsoft.officelens", StringComparison.OrdinalIgnoreCase))
    {
      return "Microsoft Lens";
    }

    if (id.Equals("com.adobe.scan", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("com.adobe.scan.", StringComparison.OrdinalIgnoreCase))
    {
      return "Adobe Scan";
    }

    if (id.Equals("com.grizzlylabs.geniusscan", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("com.grizzlylabs.geniusscan.", StringComparison.OrdinalIgnoreCase))
    {
      return "Genius Scan";
    }

    return null;
  }

  /// <summary>File name patterns of messaging and social apps and of screenshots, tested on the file name.</summary>
  public static readonly IReadOnlyList<(Regex Name, string Kind, string? App)> FileNames = new (Regex, string, string?)[]
  {
    (Ci(@"(^|_)IMG-\d{8}-WA\d+"), CaptureOrigins.Social, "WhatsApp"),
    (Ci(@"(^|_)VID-\d{8}-WA\d+"), CaptureOrigins.Social, "WhatsApp"),
    (Ci(@"(^|_)WhatsApp (Image|Video) "), CaptureOrigins.Social, "WhatsApp"),
    (Ci(@"(^|_)Snapchat-\d+"), CaptureOrigins.Social, "Snapchat"),
    (Ci(@"(^|_)photo_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}"), CaptureOrigins.Social, "Telegram"),
    (Ci(@"(^|_)signal-\d{4}-\d{2}-\d{2}"), CaptureOrigins.Social, "Signal"),
    (Ci(@"(^|_)\d{5,}_\d{5,}_\d+_[no]\.jpg$"), CaptureOrigins.Social, "Facebook"),
    (Ci(@"(^|_)FB_IMG_\d+"), CaptureOrigins.Social, "Facebook"),
    (Ci(@"(^|_)received_\d+"), CaptureOrigins.Social, "Messenger"),
    (Ci("(^|_)(screenshot|screen shot|skjermbilde|bildschirmfoto|capture d.écran|スクリーンショット)"), CaptureOrigins.Screenshot, null),
  };

  /// <summary>Screen sizes that screenshots and screen recordings come in, as long side x short side, with the screen's name.</summary>
  public static readonly IReadOnlyDictionary<string, string> Screens = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    ["2796x1290"] = "iPhone Pro Max",
    ["2556x1179"] = "iPhone Pro",
    ["2532x1170"] = "iPhone",
    ["2778x1284"] = "iPhone Pro Max",
    ["2688x1242"] = "iPhone Max",
    ["2436x1125"] = "iPhone X",
    ["2340x1080"] = "iPhone mini",
    ["1792x828"] = "iPhone XR",
    ["2208x1242"] = "iPhone Plus",
    ["1920x1080"] = "Full HD screen",
    ["1334x750"] = "iPhone",
    ["1136x640"] = "iPhone 5",
    ["960x640"] = "iPhone 4",
    ["2732x2048"] = "iPad Pro",
    ["2388x1668"] = "iPad Pro",
    ["2360x1640"] = "iPad Air",
    ["2048x1536"] = "iPad",
    ["2560x1600"] = "MacBook",
    ["2880x1800"] = "MacBook Pro",
    ["3024x1964"] = "MacBook Pro",
    ["3456x2234"] = "MacBook Pro",
    ["2560x1440"] = "QHD screen",
    ["3840x2160"] = "4K screen",
    ["1366x768"] = "Laptop screen",
    ["1440x900"] = "MacBook Air",
    ["1280x800"] = "Laptop screen",
    ["2400x1080"] = "Android phone",
    ["3200x1440"] = "Android phone",
    ["3088x1440"] = "Android phone",
  };

  /// <summary>Standard video frame sizes: camera sizes too, so they never mark a screen recording.</summary>
  public static readonly IReadOnlySet<string> CameraVideoSizes = new HashSet<string>(StringComparer.Ordinal) { "1920x1080", "1280x720", "3840x2160", "2560x1440" };

  /// <summary>Source names for files without a camera model, by origin kind.</summary>
  public static readonly IReadOnlyDictionary<string, string> OriginSourceNames = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    [CaptureOrigins.Screenshot] = "Screenshots",
    [CaptureOrigins.Social] = "Saved from apps",
    [CaptureOrigins.Scan] = "Scans",
    [CaptureOrigins.None] = "No camera data",
  };

  // Shooting-mode codes whose exiftool print form contains Portrait (or Soft Skin), Night, HDR,
  // Panorama or Macro, per tag. Panasonic:ShootingMode and the scene of Composite:AdvancedSceneMode
  // share one table; Canon:EasyMode is also the value of Composite:ShootingMode minus 10.
  public static readonly IReadOnlyDictionary<string, int[]> PanasonicShootingModes = new Dictionary<string, int[]>(StringComparer.Ordinal)
  {
    [CaptureModes.Portrait] = new[] { 2, 5, 16, 24, 67, 83 },
    [CaptureModes.Night] = new[] { 5, 21, 26, 55, 78, 79, 80, 81, 83, 92 },
    [CaptureModes.Hdr] = new[] { 51, 64 },
    [CaptureModes.Panorama] = new[] { 28, 62 },
    [CaptureModes.Macro] = new[] { 9 },
  };

  /// <summary>
  /// Composite:AdvancedSceneMode entries ("scene type") whose print form loses the word its scene
  /// has: Illuminations and a burst shot are not Night, Flower and Objects are not Macro.
  /// </summary>
  public static readonly IReadOnlyDictionary<string, string[]> PanasonicAdvancedSceneExceptions = new Dictionary<string, string[]>(StringComparer.Ordinal)
  {
    [CaptureModes.Night] = new[] { "21 2", "26 1" },
    [CaptureModes.Macro] = new[] { "9 2", "9 3" },
  };

  public static readonly IReadOnlyDictionary<string, int[]> CanonEasyModes = new Dictionary<string, int[]>(StringComparer.Ordinal)
  {
    [CaptureModes.Portrait] = new[] { 8 },
    [CaptureModes.Night] = new[] { 5, 25, 52, 258, 259, 260, 263 },
    [CaptureModes.Hdr] = new[] { 84, 85, 93 },
    [CaptureModes.Panorama] = Array.Empty<int>(),
    [CaptureModes.Macro] = new[] { 10, 17, 26, 29 },
  };

  /// <summary>Panasonic:MacroMode codes whose print form starts with On or Macro.</summary>
  public static readonly IReadOnlySet<int> PanasonicMacroModes = new HashSet<int> { 1, 513 };

  private static Regex Ci(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
