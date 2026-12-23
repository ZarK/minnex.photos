using System.Globalization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>The clock a date in a path was written with.</summary>
public static class PathDateClocks
{
  /// <summary>The wall clock of the device or computer that wrote it, without a zone.</summary>
  public const string Local = "local";

  /// <summary>UTC, written as a date and a time.</summary>
  public const string Utc = "utc";

  /// <summary>Unix seconds.</summary>
  public const string UnixSeconds = "unix-s";

  /// <summary>Unix milliseconds.</summary>
  public const string UnixMilliseconds = "unix-ms";
}

/// <summary>What happened at the time a path records.</summary>
public static class PathDateEvents
{
  public const string Capture = "capture";
  public const string CaptureStart = "capture-start";
  public const string CaptureEnd = "capture-end";
  public const string Save = "save";
  public const string Message = "message";
  public const string Upload = "upload";
  public const string Import = "import";
  public const string Scan = "scan";
  public const string Conflict = "conflict";

  /// <summary>A number that counts files or names something: no time at all.</summary>
  public const string Counter = "counter";

  /// <summary>True for an event at or after which the photo already existed: its time bounds the capture from above.</summary>
  public static bool IsAfterCapture(string pathEvent) => pathEvent is Save or Message or Upload or Import or Scan or Conflict;
}

/// <summary>Who wrote the date into the path.</summary>
public static class PathDateOrigins
{
  public const string Device = "device";
  public const string App = "app";
  public const string Service = "service";
  public const string Tool = "tool";
  public const string Template = "template";
}

/// <summary>What a date from a path is worth before the library has checked it against camera times.</summary>
public static class PathDatePriors
{
  /// <summary>A device writes its capture clock: used as the capture time.</summary>
  public const string Trusted = "trusted";

  /// <summary>A tool, service or unknown writer: used as the capture time until the library's own camera times refute it.</summary>
  public const string Verify = "verify";

  /// <summary>A save, message, upload, import or conflict time: the photo was taken on or before it.</summary>
  public const string BoundOnly = "bound-only";

  /// <summary>Not a time: a counter or an id.</summary>
  public const string Never = "never";

  /// <summary>A scan time: the picture existed before it; never the capture time.</summary>
  public const string Scan = "scan";
}

/// <summary>
/// One layout of a date in a file name or a folder path. Name entries match the file name without
/// its extension; <paramref name="Parents"/> match the folders above the file, nearest first, and
/// may give date parts too. The named groups give the parts: <c>y</c> (four-digit year),
/// <c>yy</c> (two-digit year of 2000 or later), <c>mo</c> (month), <c>mon</c> (month name),
/// <c>d</c>, <c>h</c>, <c>mi</c>, <c>s</c>, <c>ampm</c>, <c>epoch</c> (Unix seconds or
/// milliseconds), <c>hexs</c> (Unix seconds in hexadecimal), <c>ms</c> (a millisecond marker)
/// and <c>orig</c> (an original file name kept inside the name). Entries are never edited in
/// place: a change is a new entry and a new <see cref="PathDateCatalog.Version"/>.
/// </summary>
/// <param name="Id">The entry's stable id; a changed layout gets a new id.</param>
/// <param name="Source">The candidate source it produces, such as <c>filename:compact_datetime</c>; empty for an entry that gives no date.</param>
/// <param name="Precision">What the layout knows: <c>datetime</c>, <c>date</c>, <c>month</c> or <c>year</c>.</param>
/// <param name="Make">A camera make the file's make must match when the make is known.</param>
/// <param name="MakeRequired">True when the entry applies only to a file whose make is known (and matches).</param>
/// <param name="Ancestor">A folder anywhere above the file that must match, such as the app's own folder.</param>
/// <param name="Fingerprint">A sidecar type that must sit with the file.</param>
/// <param name="NotBefore">The first day the layout existed; an earlier date is not read.</param>
/// <param name="ResidualMin">The expected name time minus camera time, lowest, in seconds.</param>
/// <param name="ResidualMax">The expected name time minus camera time, highest, in seconds.</param>
/// <param name="References">Where the layout is documented or measured.</param>
public sealed record PathDatePattern(
    string Id,
    string Source,
    string Clock,
    string Event,
    string Origin,
    string Prior,
    string Precision,
    Regex? Name,
    IReadOnlyList<Regex>? Parents = null,
    Regex? Ancestor = null,
    Regex? Make = null,
    bool MakeRequired = false,
    string? Fingerprint = null,
    DateOnly? NotBefore = null,
    int ResidualMin = -2,
    int ResidualMax = 2,
    IReadOnlyList<string>? References = null,
    int Since = 1)
{
  /// <summary>True when the entry gives a date the engine can use as a capture time or a bound.</summary>
  public bool GivesDate => Prior != PathDatePriors.Never && Source.Length > 0;

  /// <summary>True when the date is a capture time, not a bound.</summary>
  public bool IsCapture => GivesDate && Prior is PathDatePriors.Trusted or PathDatePriors.Verify && !PathDateEvents.IsAfterCapture(Event);
}

/// <summary>
/// The catalog of layouts that put a date or a time into a file name or a folder path: phones,
/// cameras, dashcams, lifelogging cameras, messaging apps, cloud services, import tools and rename
/// templates, and the counters and ids that only look like times. File-name entries are tried in
/// order and the first that matches decides; folder entries name the shapes the folder parser reads
/// (<see cref="FolderDateParser"/>). Every date read from a path records the entry id and the
/// catalog version it was read with.
/// </summary>
public static class PathDateCatalog
{
  /// <summary>The version of the catalog; raised whenever an entry is added, retired or replaced.</summary>
  public const int Version = 1;

  private const RegexOptions Options = RegexOptions.Compiled | RegexOptions.CultureInvariant;
  private const string Y = @"(?<y>(?:19|20)\d\d)";
  private const string Mo = @"(?<mo>\d\d)";
  private const string D = @"(?<d>\d\d)";
  private const string H = @"(?<h>\d\d)";
  private const string Mi = @"(?<mi>\d\d)";
  private const string S = @"(?<s>\d\d)";

  /// <summary>
  /// Month names of en-US, nb-NO and nn-NO, full and abbreviated, lower case, without a trailing
  /// full stop, each with its month number.
  /// </summary>
  public static IReadOnlyDictionary<string, int> MonthNames { get; } = BuildMonthNames();

  /// <summary>An alternation of every month name, longest first, for a case-insensitive regex.</summary>
  public static string MonthPattern { get; } = string.Join('|', MonthNames.Keys.OrderByDescending(name => name.Length).ThenBy(name => name, StringComparer.Ordinal).Select(Regex.Escape));

  /// <summary>The file-name entries, in the order they are tried.</summary>
  public static IReadOnlyList<PathDatePattern> Names { get; } = BuildNames();

  /// <summary>The folder layouts the folder parser reads, by id.</summary>
  public static IReadOnlyList<PathDatePattern> Folders { get; } = BuildFolders();

  /// <summary>
  /// Layouts that write a bare time of day as the file name under a date folder. No camera firmware
  /// writes them; tools do, by default or by a template. They are read by the leading-time rule
  /// (<see cref="FileNameTimes"/>), which checks each folder context against its camera times.
  /// </summary>
  public static IReadOnlyList<PathDatePattern> LeadingTimes { get; } = BuildLeadingTimes();

  private static readonly Dictionary<string, PathDatePattern> ById = Names.Concat(Folders).Concat(LeadingTimes).ToDictionary(entry => entry.Id, StringComparer.Ordinal);

  /// <summary>The entry with the given id.</summary>
  public static PathDatePattern Get(string id) => ById.TryGetValue(id, out var entry) ? entry : throw new KeyNotFoundException($"No path date layout '{id}'.");

  /// <summary>The month of a month name in any catalogued language; null when it is none.</summary>
  public static int? MonthOf(string name)
  {
    var key = name.Trim().TrimEnd('.').ToLowerInvariant();
    return MonthNames.TryGetValue(key, out var month) ? month : null;
  }

  private static Regex R(string pattern, bool ignoreCase = false) => new(pattern, ignoreCase ? Options | RegexOptions.IgnoreCase : Options);

  private static PathDatePattern Name(
      string id, string source, string clock, string pathEvent, string origin, string prior, string precision, string pattern,
      bool ignoreCase = false, string[]? parents = null, string? ancestor = null, string? make = null, bool makeRequired = false,
      string? fingerprint = null, string? notBefore = null, int residualMin = -2, int residualMax = 2, string? reference = null) =>
      new(
          id,
          source,
          clock,
          pathEvent,
          origin,
          prior,
          precision,
          R(pattern, ignoreCase),
          parents?.Select(parent => R(parent, ignoreCase: true)).ToArray(),
          ancestor is null ? null : R(ancestor, ignoreCase: true),
          make is null ? null : R(make, ignoreCase: true),
          makeRequired,
          fingerprint,
          notBefore is null ? null : DateOnly.ParseExact(notBefore, "yyyy-MM-dd", CultureInfo.InvariantCulture),
          residualMin,
          residualMax,
          reference is null ? null : new[] { reference });

  private static PathDatePattern Never(string id, string pattern, string origin, string reference, bool ignoreCase = false) =>
      Name(id, string.Empty, PathDateClocks.Local, PathDateEvents.Counter, origin, PathDatePriors.Never, NameDatePrecision.Datetime, pattern, ignoreCase, reference: reference);

  private static IReadOnlyList<PathDatePattern> BuildNames()
  {
    const string L = PathDateClocks.Local;
    const string U = PathDateClocks.Utc;
    const string Cap = PathDateEvents.Capture;
    const string Dt = NameDatePrecision.Datetime;
    const string Day = NameDatePrecision.Date;
    const string Trusted = PathDatePriors.Trusted;
    const string Verify = PathDatePriors.Verify;
    const string Bound = PathDatePriors.BoundOnly;
    return new[]
    {
      // ---- Ids and counters that look like dates or times: never a time.
      Name("sync-utc-suffix", string.Empty, U, PathDateEvents.Upload, PathDateOrigins.Service, PathDatePriors.Never, Dt,
          @"^\d{6} \((?:19|20)\d\d_\d\d_\d\d \d\d_\d\d_\d\d UTC\)", reference: "A sync service's counter and upload stamp; one stamp covers up to 1,212 files in a measured archive."),
      Never("facebook-id", @"^\d{4,6}_\d{8,17}(?:_\d+)+_[nob]$", PathDateOrigins.Service, "Facebook downloads: photo and album ids with an _n, _o or _b suffix."),
      Never("uuid", @"^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-", PathDateOrigins.App, "UUID names of iOS saves, Photos and messaging apps."),
      Never("hex-id", @"^[0-9A-Fa-f]{16,}$", PathDateOrigins.App, "Hash and id names."),

      // ---- Upload, save and export times written as Unix time: bounds.
      Name("epoch-ms-upload", "filename:unix_upload", PathDateClocks.UnixMilliseconds, PathDateEvents.Upload, PathDateOrigins.Service, Bound, Dt,
          @"^\d{6}-\d{1,2}-(?<epoch>1\d{12})$", reference: "Account id, counter and upload time in Unix milliseconds."),
      Name("web-upload-id", "filename:unix_upload", PathDateClocks.UnixSeconds, PathDateEvents.Upload, PathDateOrigins.Service, Bound, Dt,
          @"^\d{6}-(?<hexs>[0-9a-f]{8})[0-9a-f]{5}$", reference: "A web server's upload id (PHP uniqid): Unix seconds in hexadecimal."),
      Name("facebook-save", "filename:unix_save", PathDateClocks.UnixMilliseconds, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^FB_IMG_(?<epoch>1\d{12})", reference: "Facebook app saves, FB_IMG_<Unix ms>."),
      Name("wechat-export", "filename:unix_save", PathDateClocks.UnixMilliseconds, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^mmexport(?<epoch>1\d{12})", reference: "WeChat export and save names, mmexport<Unix ms>."),
      Name("wechat-camera", "filename:unix_capture", PathDateClocks.UnixMilliseconds, Cap, PathDateOrigins.App, Trusted, Dt,
          @"^wx_camera_(?<epoch>1\d{12})", reference: "WeChat's own camera, wx_camera_<Unix ms>."),
      Name("xperia-export", "filename:unix_save", PathDateClocks.UnixMilliseconds, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"_exported_(?<epoch>1\d{12})$", reference: "Sony Xperia album exports, _exported_<Unix ms>."),
      Name("epoch-ms-save", "filename:unix_save", PathDateClocks.UnixMilliseconds, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^(?<epoch>1[2-7]\d{11})$", reference: "Files named by the Unix time in milliseconds alone, as many apps save them; read from 2008 to 2026 only."),
      Name("ios-screen-recording", "filename:unix_capture", PathDateClocks.UnixSeconds, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^RPReplay_Final(?<epoch>1\d{9})", reference: "iOS screen recordings up to iOS 17; 252 of 260 measured within 2 s of the recorded time."),
      Name("nothing-burst", "filename:unix_capture", PathDateClocks.UnixMilliseconds, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^[A-Za-z0-9_]*BURST(?<epoch>1\d{12})(?!\d)", reference: "Nothing phone bursts, BURST<Unix ms>."),

      // ---- A rename template with the month name: YYYY-Month-DD_HH-MM-SS.fff_WxH_<original>.
      // A .777 marker at 16:00:00 means the day alone; .999 marks a time whose meaning is not known.
      Name("month-name-datetime-template", "filename:month_name_datetime", L, Cap, PathDateOrigins.Template, Verify, Dt,
          @"^(?<y>(?:19|20)\d\d)-(?<mon>January|February|March|April|May|June|July|August|September|October|November|December)-(?<d>\d\d)_(?<h>\d\d)-(?<mi>\d\d)-(?<s>\d\d)(?:\.(?<ms>\d{3}))?(?:_(?<w>\d+)x(?<ht>\d+))?(?:_Geo-(?<geo>[^_]+))?(?:_(?<orig>.+))?$",
          reference: "Export and rename templates (osxphotos and others); measured within 2 s of the camera time for 88-96 % of files."),
      Name("month-name-date-index", "filename:month_name_date_index", L, Cap, PathDateOrigins.Template, Verify, Day,
          @"^(?<y>(?:19|20)\d\d)-(?<mon>January|February|March|April|May|June|July|August|September|October|November|December)-(?<d>\d\d) \d\d(?:_(?:thumb|vthumb|cover))?$",
          reference: "Exports named by the day and a number within it, YYYY-Month-DD NN, with _thumb, _vthumb and _cover companions."),

      // ---- Messaging and app saves: the time a message was sent or received or a file saved. Bounds.
      Name("whatsapp-android", "filename:whatsapp", L, PathDateEvents.Message, PathDateOrigins.App, Bound, Day,
          @"^(?:IMG|VID|AUD|PTT|DOC|STK)-" + Y + Mo + D + @"-WA\d{4}", reference: "WhatsApp Android: the day the phone wrote the file; EXIF stripped."),
      Name("whatsapp-desktop", "filename:whatsapp_time", L, PathDateEvents.Message, PathDateOrigins.App, Bound, Dt,
          @"^WhatsApp (?:Image|Video|Audio) " + Y + "-" + Mo + "-" + D + @" at (?<h>\d{1,2})\.(?<mi>\d\d)\.(?<s>\d\d)(?:\s?(?<ampm>[AP]M))?", reference: "WhatsApp Desktop and Web: receive time."),
      Name("whatsapp-ios-export", "filename:whatsapp_time", L, PathDateEvents.Message, PathDateOrigins.App, Bound, Dt,
          @"^\d{8}-(?:PHOTO|VIDEO|AUDIO|GIF|STICKER)-" + Y + "-" + Mo + "-" + D + "-" + H + "-" + Mi + "-" + S, reference: "WhatsApp iOS chat export: message time."),
      Name("telegram-desktop", "filename:telegram", L, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^(?:photo|video|audio|doc|file)_" + Y + "-" + Mo + "-" + D + "_" + H + "-" + Mi + "-" + S, reference: "Telegram Desktop: save or first upload time."),
      Name("telegram-export", "filename:telegram", L, PathDateEvents.Message, PathDateOrigins.App, Bound, Dt,
          @"^(?:photo|video|audio|file|sticker|round)_\d+@" + D + "-" + Mo + "-" + Y + "_" + H + "-" + Mi + "-" + S, reference: "Telegram Desktop export: message date, day first."),
      Name("telegram-android", "filename:telegram", L, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^IMG_" + Y + Mo + D + "_" + H + Mi + S + @"_\d{3}$", ancestor: @"^Telegram( Images| Video)?$", reference: "Telegram Android saves: save time plus a random millisecond."),
      Name("instagram-android", "filename:instagram", L, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^IMG_" + Y + Mo + D + "_" + H + Mi + S + @"_\d{3}$", ancestor: @"^Instagram$", reference: "Instagram Android saves."),
      Name("signal", "filename:signal", L, PathDateEvents.Message, PathDateOrigins.App, Bound, Dt,
          @"^signal-" + Y + "-" + Mo + "-" + D + "-" + H + "-?" + Mi + "-?" + S, reference: "Signal saves: the sender's send time."),
      Name("photoshop-express", "filename:edit_save", L, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^PSX_" + Y + Mo + D + "_" + H + Mi + S, reference: "Photoshop Express saves: measured 36 min and 11 h after capture."),
      Name("inshot", "filename:edit_save", L, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^InShot_" + Y + Mo + D + "_" + H + Mi + S + @"\d{3}", reference: "InShot saves."),
      Name("syncthing-conflict", "filename:sync_conflict", L, PathDateEvents.Conflict, PathDateOrigins.Tool, Bound, Dt,
          @"\.sync-conflict-" + Y + Mo + D + "-" + H + Mi + S + @"-[A-Z0-9]{7}$", reference: "Syncthing conflict copies: the conflict time."),
      Name("instag-save", "filename:app_save", L, PathDateEvents.Save, PathDateOrigins.App, Bound, Dt,
          @"^instaG_" + Y + "_" + Mo + "_" + D + "_" + H + @"\." + Mi + @"\." + S + "$", reference: "An app's saves named instaG_YYYY_MM_DD_HH.MM.SS: the save time."),

      // ---- Screen captures and recordings.
      Name("screen-recording-aosp", "filename:screen_recording_end", L, PathDateEvents.CaptureEnd, PathDateOrigins.Device, Trusted, Dt,
          @"^screen-" + Y + Mo + D + "-" + H + Mi + S, reference: "AOSP screen recorder: names the end of the recording."),
      Name("screen-recording-samsung", "filename:screen_recording", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^Screen_Recording_" + Y + Mo + D + "_" + H + Mi + S),
      Name("screen-recording-miui", "filename:screen_recording", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^Screenrecorder-" + Y + "-" + Mo + "-" + D + "-" + H + "-" + Mi + "-" + S + @"-\d{3}"),
      Name("screen-recording-ios", "filename:screen_recording", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^ScreenRecording_" + Mo + "-" + D + "-" + Y + " " + H + "-" + Mi + "-" + S, reference: "iOS 18 and later; the date order may follow the locale."),
      Name("screenshot-android-dashes", "filename:screenshot", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^Screenshot_" + Y + "-" + Mo + "-" + D + "-" + H + "-" + Mi + "-" + S, reference: "Android 4.0-5.1 and MIUI screenshots."),
      Name("screenshot-android", "filename:screenshot_android", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^Screenshot_" + Y + Mo + D + "[-_]" + H + Mi + S, reference: "Android 6 and later, Samsung, Huawei and KDE screenshots."),
      Name("screenshot-samsung-early", "filename:screenshot", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^SC" + Y + Mo + D + "-" + H + Mi + S),
      Name("screenshot-macos", "filename:screenshot", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^(?:Screen Shot|Screenshot|Skjermbilde|Bildschirmfoto|Schermafbeelding|Skärmavbild|Skærmbillede) " + Y + "-" + Mo + "-" + D + @"\s+\S+\.?\s+(?<h>\d{1,2})\.(?<mi>\d\d)\.(?<s>\d\d)(?:[\s ](?<ampm>[AP]M))?",
          reference: "macOS screenshots; the words follow the language."),
      Name("screenshot-windows", "filename:screenshot", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^(?:Screenshot|Annotation) " + Y + "-" + Mo + "-" + D + " " + H + Mi + S, reference: "Windows Snipping Tool."),
      Name("screenshot-dropbox", "filename:screenshot", L, Cap, PathDateOrigins.App, Trusted, Dt,
          @"^Screenshot " + Y + "-" + Mo + "-" + D + " " + H + @"\." + Mi + @"\." + S + @"(?: ?\(\d+\))?$", reference: "Dropbox screenshot sharing: Screenshot YYYY-MM-DD HH.MM.SS."),
      Name("screenshot-linux", "filename:screenshot", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^Screenshot from " + Y + "-" + Mo + "-" + D + " " + H + "-" + Mi + "-" + S, reference: "GNOME screenshots."),
      Name("screenshot-wow", "filename:screenshot", L, Cap, PathDateOrigins.App, Trusted, Dt,
          @"^WoWScrnShot_" + Mo + D + @"(?<yy>\d\d)_" + H + Mi + S, reference: "World of Warcraft: MMDDYY; 679 of 679 measured agree."),
      Name("screenshot-steam", "filename:screenshot", L, Cap, PathDateOrigins.App, Trusted, Dt,
          "^" + Y + Mo + D + H + Mi + S + @"_\d+$"),
      Name("screenshot-nvidia", "filename:screenshot", L, Cap, PathDateOrigins.App, Trusted, Dt,
          @"^.+ " + Y + @"\." + Mo + @"\." + D + " - " + H + @"\." + Mi + @"\." + S + @"\.\d\d"),
      Name("photo-booth", "filename:photo_booth", L, Cap, PathDateOrigins.App, Verify, Dt,
          @"^Photo on " + D + "-" + Mo + "-" + Y + " at " + H + @"\." + Mi, residualMin: -60, reference: "macOS Photo Booth: minutes; the date order may follow the region."),

      // ---- Phones and cameras that write their capture clock.
      Name("pixel-utc", "filename:pixel_utc", U, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^PXL_" + Y + Mo + D + "_" + H + Mi + S + @"(?<ms>\d{3})", make: "^google$", notBefore: "2020-08-01", residualMin: -3, residualMax: 1,
          reference: "Google Camera 7.5 and later on Pixel names in UTC, 0-2 s before DateTimeOriginal."),
      Name("pixel-name-local", "filename:pixel_local", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^PXL_" + Y + Mo + D + "_" + H + Mi + S + @"(?<ms>\d{3})", make: "^(?!google$).+", makeRequired: true, reference: "Google Camera ports on other makes write local time."),
      Name("onedrive-ios", "filename:onedrive_utc", U, Cap, PathDateOrigins.Service, Trusted, Dt,
          "^" + Y + Mo + D + "_" + H + Mi + S + @"(?<ms>\d{3})_iOS", reference: "OneDrive iOS camera upload: UTC."),
      Name("photoprism", "filename:photoprism_utc", U, Cap, PathDateOrigins.Service, Verify, Dt,
          "^" + Y + Mo + D + "_" + H + Mi + S + @"_[0-9A-F]{8}(?![0-9A-Za-z])", reference: "PhotoPrism import names: UTC."),
      Name("motorola-milliseconds", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^IMG_" + Y + Mo + D + "_" + H + Mi + S + @"\d{3}(?!\d)", reference: "Motorola and Lenovo cameras."),
      Name("insta360", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^(?:IMG|VID|LRV|PRO_VID)_" + Y + Mo + D + "_" + H + Mi + S + @"_\d\d_\d{3}", reference: "Insta360; the zone is not stated."),
      Name("android-panorama", "filename:compact_datetime", L, PathDateEvents.CaptureStart, PathDateOrigins.Device, Trusted, Dt,
          @"^PANO_" + Y + Mo + D + "_" + H + Mi + S + @"(?!\d)", residualMin: -200, reference: "Android panoramas name the start; EXIF is 30-160 s later."),
      Name("android-camera", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^(?:IMG|VID|MVIMG|BURST|PORTRAIT|PHOTO|TRIM|NIGHT)_" + Y + Mo + D + "_" + H + Mi + S + @"(?!\d)", reference: "AOSP Camera and most Android makers; Open Camera."),
      Name("coloros", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^(?:IMG|VID)" + Y + Mo + D + H + Mi + S + @"(?:\d{3})?(?!\d)", reference: "OPPO, realme and OnePlus (ColorOS)."),
      Name("asus", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^P_" + Y + Mo + D + "_" + H + Mi + S, reference: "Asus ZenUI."),
      Name("pixel-burst", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^\d{5}[a-z]?(?:IMG|PORTRAIT)_\d{5}_BURST" + Y + Mo + D + H + Mi + S),
      Name("xperia-burst", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^DSC_\d+_BURST" + Y + Mo + D + H + Mi + S + @"\d{3}"),
      Name("blackberry", "filename:minute_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^IMG\d{5}-" + Y + Mo + D + "-" + H + Mi, residualMin: -60, reference: "BlackBerry OS 5-7: minutes."),
      Name("palm-pre", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^PRE_" + Y + "-" + Mo + "-" + D + "-" + H + Mi + S),
      Name("windows-phone", "filename:windows_phone", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          @"^(?:WP|WIN)_" + Y + Mo + D + "_" + H + "_" + Mi + "_" + S, reference: "Windows Phone 8.1 and Windows Camera; 23 of 23 measured within 2 s."),
      Name("windows-phone-date", "filename:windows_phone_date", L, Cap, PathDateOrigins.Device, Trusted, Day,
          @"^WP_" + Y + Mo + D + @"_\d{3}(?!\d)", reference: "Windows Phone 8.0: the day and a counter."),
      Name("motorola-razr", "filename:minute_datetime", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + D + "-" + Mo + @"-(?<yy>\d\d)_" + H + Mi + @"(?!\d)", residualMin: -60, reference: "Motorola RAZR-era phones: day-first date and minutes."),
      Name("dji", "filename:drone", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^DJI_" + Y + Mo + D + H + Mi + S + @"_\d{4}_[A-Z]", reference: "DJI; the clock comes from the phone or the remote, sometimes Beijing time or UTC."),
      Name("autographer", "filename:lifelog", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^B\d{8}_[0-9A-Z]{6}_" + Y + Mo + D + "_" + H + Mi + S + "[A-Z]$", ignoreCase: true, reference: "Autographer: the camera clock set from a computer."),
      Name("narrative-clip-device", "filename:lifelog_utc", U, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^event_(?<yy>\d\d)" + Mo + D + "_" + H + Mi + S + "_[0-9a-f]{32}$", reference: "Narrative Clip storage: UTC camera clock that can reset."),
      Name("narrative-uploader-2016", "filename:lifelog_utc", U, Cap, PathDateOrigins.Tool, Trusted, Dt,
          "^" + Y + Mo + D + "_" + H + Mi + S + "_000$", parents: new[] { @"^\d\d$", @"^\d\d$", @"^(?:19|20)\d\d$" }, fingerprint: MetadataSidecarDetector.LifelogMetaSidecarType,
          reference: "Narrative uploader copies: YYYY/MM/DD folders with meta/<name>.json; UTC."),
      Name("narrative-uploader-2014", "filename:lifelog_utc", U, Cap, PathDateOrigins.Tool, Trusted, Dt,
          "^" + H + Mi + S + "[a-z]?$", parents: new[] { @"^(?<d>\d\d)$", @"^(?<mo>\d\d)$", @"^(?<y>(?:19|20)\d\d)$" }, fingerprint: MetadataSidecarDetector.LifelogMetaSidecarType,
          reference: "Narrative uploader copies of 2014: YYYY/MM/DD/HHMMSS.jpg with meta/<name>.json; UTC day and time."),

      // ---- Dashcams and IP cameras.
      Name("nextbase", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^(?<yy>\d\d)" + Mo + D + "_" + H + Mi + S + @"_\d{3}_[BFR][HL]", reference: "Nextbase 322GW-622GW: YYMMDD_HHMMSS; GMT until a zone is set."),
      Name("dashcam-year-underscore", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + Y + "_" + Mo + D + "_" + H + Mi + S + @"_\d+", reference: "Older Nextbase and Viofo."),
      Name("blackvue", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + Y + Mo + D + "_" + H + Mi + S + "_[NEPMI][FRI]", reference: "BlackVue: GMT-11 until a zone is set."),
      Name("vantrue", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + Y + Mo + D + "_" + H + Mi + S + @"_\d{4}_[NEP]"),
      Name("thinkware", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^(?:REC|EVT|PARK|MAN)_" + Y + "_" + Mo + "_" + D + "_" + H + "_" + Mi + "_" + S),
      Name("70mai", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^(?:NO|EV|PA)" + Y + Mo + D + "-" + H + Mi + S, reference: "70mai: reported 8 h off."),
      Name("mio", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^FILE(?<yy>\d\d)" + Mo + D + "-" + H + Mi + S),
      Name("reolink", "filename:ip_camera", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^Rec[MS][0-9A-F]{2}_(?:DST)?" + Y + Mo + D + "_" + H + Mi + S + @"_\d{6}_"),
      Name("ubia-dashcam", "filename:dashcam", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + H + Mi + S + @"_\d{3}_\d{3}_[A-Z]$", parents: new[] { @"^(?<yy>\d\d)(?<mo>\d\d)(?<d>\d\d)$" }, reference: "UBIA-made dashcams: the date in a YYMMDD folder."),
      Name("dahua-sd", "filename:ip_camera", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + H + @"\." + Mi + @"\." + S + @"-\d\d\.\d\d\.\d\d\[[A-Z]\]\[\d+@\d+\]\[\d+\]$", parents: new[] { @"^\d\d$", "^dav$", @"^\d{3}$", @"^(?<y>(?:19|20)\d\d)-(?<mo>\d\d)-(?<d>\d\d)$" },
          reference: "Dahua and Amcrest SD cards: start and end times under a YYYY-MM-DD folder."),
      Name("wyze-sd", "filename:ip_camera", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + Mi + "$", parents: new[] { @"^(?<h>\d\d)$", @"^(?<y>(?:19|20)\d\d)(?<mo>\d\d)(?<d>\d\d)$", "^record$" }, residualMin: -60, reference: "Wyze: record/yyyyMMdd/HH/MM."),
      Name("yi-sd", "filename:ip_camera", L, Cap, PathDateOrigins.Device, Verify, Dt,
          "^" + Mi + "M" + S + "S$", parents: new[] { @"^(?<y>(?:19|20)\d\d)Y(?<mo>\d\d)M(?<d>\d\d)D(?<h>\d\d)H$" }, reference: "Yi: record/2020Y12M31D00H/00M00S."),
      Name("blink-backup", "filename:ip_camera_utc", U, Cap, PathDateOrigins.Service, Verify, Dt,
          "^" + D + "-" + H + "-" + Mi + "-" + S + "_", parents: new[] { @"^(?<yy>\d\d)-(?<mo>\d\d)$" }, reference: "Blink clip backups: UTC, day first."),
      Name("sd-viewer-month", "filename:camera_software", L, Cap, PathDateOrigins.Tool, Verify, Dt,
          @"^(?<d>0[1-9]|[12]\d|3[01])(?<h>[01]\d|2[0-3])(?<mi>[0-5]\d)(?<s>[0-5]\d)$", parents: new[] { @"^(?<mo>0[1-9]|1[0-2])(?<y>(?:19|20)\d\d)$" },
          reference: "Panasonic SD Viewer 2.0 for DSC, sorting by month: MMYYYY\\DDHHMMSS."),

      // ---- Services and tools that copy the capture time into the name.
      Name("takeout-counter", "filename:counter_iso_datetime", L, Cap, PathDateOrigins.Service, Verify, Dt,
          @"^\d{1,4}-" + Y + "-" + Mo + "-" + D + "_" + H + "-" + Mi + "-" + S + @"(?:[-_ (.].*)?$", reference: "Google Photos copies in Takeout albums; 1,947 of 1,975 measured equal DateTimeOriginal."),
      Name("prefix-iso-datetime", "filename:prefix_iso_datetime", L, Cap, PathDateOrigins.Template, Verify, Dt,
          @"^[A-Za-z]{2,5}-" + Y + "-" + Mo + "-" + D + "-" + H + "-" + Mi + "-" + S + "$", reference: "Takeout videos named VID-YYYY-MM-DD-HH-MM-SS without a video time."),
      Name("dropbox", "filename:iso_8601", L, Cap, PathDateOrigins.Service, Verify, Dt,
          "^" + Y + "-" + Mo + "-" + D + " " + H + @"\." + Mi + @"\." + S + @"(?:-\d+)?$", reference: "Dropbox camera uploads; 812 of 815 measured within 2 s."),
      Name("nextcloud-ios", "filename:short_date_time", L, Cap, PathDateOrigins.Service, Verify, Dt,
          @"^(?:(?:Photo|Video|Audio|Foto|Bilde|Bild) )?(?<yy>\d\d)-" + Mo + "-" + D + " " + H + "-" + Mi + "-" + S + @"(?: \d+)?$", reference: "Nextcloud iOS auto upload: two-digit year."),
      Name("short-date-time", "filename:short_date_time", L, Cap, PathDateOrigins.Device, Verify, Dt,
          @"^(?<yy>\d\d)" + Mo + D + "[ _]" + H + Mi + S + @"(?!\d)", reference: "YYMMDD then HHMMSS (LG feature phones and others): the first six digits are the date."),
      Name("samsung", "filename:compact_datetime", L, Cap, PathDateOrigins.Device, Trusted, Dt,
          "^" + Y + Mo + D + "_" + H + Mi + S + @"(?!\d)", reference: "Samsung and LG; 1,691 of 1,741 measured exact."),
      Name("iso-datetime", "filename:iso_8601", L, Cap, PathDateOrigins.Template, Verify, Dt,
          "^" + Y + "-" + Mo + "-" + D + "[T _]" + H + "[:._-]?" + Mi + "[:._-]?" + S + @"(?!\d)"),
      Name("iso-datetime-dashes", "filename:iso_8601", L, Cap, PathDateOrigins.Template, Verify, Dt,
          "^" + Y + "-" + Mo + "-" + D + "-" + H + Mi + S + @"(?!\d)", reference: "Cheese and other tools."),
      Name("iso-date-only", "filename:iso_date_only", L, Cap, PathDateOrigins.Template, Verify, Day,
          "^" + Y + "-" + Mo + "-" + D + @"(?!\d)"),
      Name("compact-datetime", "filename:compact_datetime", L, Cap, PathDateOrigins.Template, Verify, Dt,
          @"^(?:[A-Za-z]{1,12}[ _-]?)?" + Y + Mo + D + "[ _-]?" + H + Mi + S + @"(?!\d)"),
      Name("compact-date", "filename:compact_date", L, Cap, PathDateOrigins.Template, Verify, Day,
          @"^(?:[A-Za-z]{1,12}[ _-]?)?" + Y + Mo + D + @"(?!\d)", reference: "Includes Lightroom's date-filename template."),

      // ---- Camera counters: no time.
      Never("ios-counter", @"^IMG_E?\d{4}$", PathDateOrigins.Device, "iPhone names and screenshots."),
      Never("olympus-month-day", @"^[P_](?:[1-9]|[A-C])(?:0[1-9]|[12]\d|3[01])\d{4}$", PathDateOrigins.Device, "Olympus: month and day without a year; used only to confirm."),
      Never("camera-counter", @"^(?:IMG|DSC|DSCN|DSCF|IMGP|_IGP|CIMG|SDIM|SAM|PICT|IMAG|MVI|_MG|_DSC|GOPR|GP|GH|GX|GRMN|MAH|MOV|RIMG|DCP|P\d{3})[_-]?\d{3,}", PathDateOrigins.Device, "DCF counters of cameras.", ignoreCase: true),
      Never("kodak-counter", @"^\d{3}_\d{4}$", PathDateOrigins.Device, "Kodak EasyShare counters."),
    };
  }

  private static IReadOnlyList<PathDatePattern> BuildFolders()
  {
    const string L = PathDateClocks.Local;
    const string Day = NameDatePrecision.Date;
    PathDatePattern Folder(string id, string source, string pathEvent, string prior, string precision, string? pattern, string reference, string clock = L) =>
        new(id, source, clock, pathEvent, PathDateOrigins.Tool, prior, precision, pattern is null ? null : R(pattern, ignoreCase: true), References: new[] { reference });
    return new[]
    {
      Folder("apple-photos-masters", "folder:import_session", PathDateEvents.Import, PathDatePriors.BoundOnly, NameDatePrecision.Datetime,
          @"^(?<y>(?:19|20)\d\d)(?<mo>\d\d)(?<d>\d\d)-(?<h>\d\d)(?<mi>\d\d)(?<s>\d\d)$",
          "iPhoto 9, Aperture 3 and Photos 1-4: Masters/YYYY/MM/DD/YYYYMMDD-HHMMSS is the import session in UTC; the day folders are the import day.", PathDateClocks.Utc),
      Folder("apple-photos-masters-year", "folder:import_year", PathDateEvents.Import, PathDatePriors.BoundOnly, NameDatePrecision.Year, null,
          "Upgraded Apple libraries: Masters/YYYY/<roll or event name>/ gives the import year."),
      Folder("nested-ymd", "folder:year_month_day_nested", PathDateEvents.Capture, PathDatePriors.Verify, Day, null,
          "YYYY/MM/DD levels, also with month names and text after the day (iPhoto 1-5, Shotwell, F-Spot, Lightroom, Mylio, PhotoSync, ACDSee, FastStone and others)."),
      Folder("iso-date", "folder:iso_date", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<y>(?:18|19|20)\d\d)(?<sep>[-_. ])(?<mo>0?[1-9]|1[0-2])\k<sep>(?<d>0?[1-9]|[12]\d|3[01])$", "One folder per day: Picasa, Windows import, Sony PMB, Kodak and many others."),
      Folder("iso-date-plus-text", "folder:date_text", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<y>(?:18|19|20)\d\d)(?<sep>[-_. ])(?<mo>0?[1-9]|1[0-2])\k<sep>(?<d>0?[1-9]|[12]\d|3[01])(?<rest>[ _,#(-].*)$", "A day and an album or event name; Takeout day albums; Windows import."),
      Folder("flat-yyyymmdd", "folder:yyyymmdd", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<y>(?:18|19|20)\d\d)(?<mo>0[1-9]|1[0-2])(?<d>0[1-9]|[12]\d|3[01])$", "One folder per day, YYYYMMDD (PHOTOfunSTUDIO, Casio Photo Loader, Rapid Photo Downloader, webcam tools)."),
      Folder("sd-viewer-date", "folder:mmddyyyy", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<mo>0[1-9]|1[0-2])(?<d>0[1-9]|[12]\d|3[01])(?<y>(?:19|20)\d\d)$", "Panasonic SD Viewer 2.0 for DSC: MMDDYYYY folders holding HHMMSS names; read only with such names."),
      Folder("clock-unset", string.Empty, PathDateEvents.Counter, PathDatePriors.Never, Day, @"^(?:0{6}|0{8})$",
          "Panasonic SD Viewer: files from a camera whose clock was never set."),
      Folder("dd-mon-yyyy", "folder:dd_mon_yyyy", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<d>0?[1-9]|[12]\d|3[01])\.?\s+(?<mon>" + MonthPattern + @")\.?,?\s+(?<y>(?:18|19|20)\d\d)(?:\s.*)?$", "Album exports named like 12 Jun 2012; measured as capture days."),
      Folder("mon-dd-yyyy", "folder:dd_mon_yyyy", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<mon>" + MonthPattern + @")\.?\s+(?<d>0?[1-9]|[12]\d|3[01]),?\s+(?<y>(?:18|19|20)\d\d)(?:\s.*)?$", "Mylio days, Jun 12, 2012."),
      Folder("dd.mm.yyyy", "folder:dmy", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<d>0?[1-9]|[12]\d|3[01])\.(?<mo>0?[1-9]|1[0-2])\.(?<y>(?:18|19|20)\d\d)(?:\s.*)?$", "Day-first dates with full stops."),
      Folder("text-dd.mm.yyyy", "folder:dmy", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^.+\s(?<d>0?[1-9]|[12]\d|3[01])\.(?<mo>0?[1-9]|1[0-2])\.(?<y>(?:18|19|20)\d\d)$", "A name and a day-first date."),
      Folder("text-plus-iso-date", "folder:date_text", PathDateEvents.Capture, PathDatePriors.Verify, Day,
          @"^(?<text>.+?)[ _-](?<y>(?:18|19|20)\d\d)-(?<mo>0[1-9]|1[0-2])-(?<d>0[1-9]|[12]\d|3[01])(?:\s.*)?$", "A name and a date: copies, backups and downloads when the name says so."),
      Folder("named-month", "folder:named_month", PathDateEvents.Capture, PathDatePriors.Verify, NameDatePrecision.Month,
          @"^(?<mon>" + MonthPattern + @")\.?\s+(?<y>(?:18|19|20)\d\d)$", "A month name and a year."),
      Folder("iso-month", "folder:year_month", PathDateEvents.Capture, PathDatePriors.Verify, NameDatePrecision.Month,
          @"^(?<y>(?:18|19|20)\d\d)[-_.](?<mo>0[1-9]|1[0-2])(?:[ _-].*)?$", "One folder per month (Windows Photos and others)."),
      Folder("nested-month", "folder:year_month_nested", PathDateEvents.Capture, PathDatePriors.Verify, NameDatePrecision.Month, null,
          "YYYY/MM levels, also with month names (Mylio, Hazel, Synology)."),
      Folder("year", "folder:year", PathDateEvents.Capture, PathDatePriors.Verify, NameDatePrecision.Year,
          @"^(?<y>18[2-9]\d|19\d\d|20\d\d)$", "A year folder."),
      Folder("year-in-name", "folder:year_in_name", PathDateEvents.Capture, PathDatePriors.Verify, NameDatePrecision.Year,
          @"(?<!\d)(?<y>(?:19|20)\d\d)(?!\d)", "A year inside a longer name."),
      Folder("ymd-two-digit", "folder:ymd_two_digit", PathDateEvents.Capture, PathDatePriors.Verify, Day, null,
          "YY/MM/DD levels (ZoneMinder deep storage); read only when the library's camera times prove the folders."),
    };
  }

  private static IReadOnlyList<PathDatePattern> BuildLeadingTimes()
  {
    PathDatePattern Leading(string id, string clock, string origin, string pattern, string reference) =>
        new(id, string.Empty, clock, PathDateEvents.Capture, origin, PathDatePriors.Verify, NameDatePrecision.Datetime, R(pattern), References: new[] { reference });
    return new[]
    {
      Leading("leading-time", PathDateClocks.Local, PathDateOrigins.Template, @"^(?<h>\d\d)([-_.]?)(?<mi>\d\d)\1(?<s>\d\d)(?!\d)",
          "A time of day at the start of the name under a day folder: rename templates (Photo Mechanic, Rapid Photo Downloader, digiKam, Mylio, Breeze, ExifTool)."),
      Leading("sd-viewer-time", PathDateClocks.Local, PathDateOrigins.Tool, @"^(?<h>[01]\d|2[0-3])(?<mi>[0-5]\d)(?<s>[0-5]\d)$",
          "Panasonic SD Viewer 2.0 for DSC, sorting by day: MMDDYYYY\\HHMMSS.JPG."),
      Leading("webcam-interval", PathDateClocks.Local, PathDateOrigins.Tool, @"^(?<h>\d\d)[.]?(?<mi>\d\d)[.]?(?<s>\d\d)$",
          "Dorgem (YYYYMMDD\\HHMMSS), Yawcam (HH.MM.SS) and Motion before 3.1.13 (YYYY/MM/DD/HHMMSS.mpg): the computer's clock."),
    };
  }

  private static IReadOnlyDictionary<string, int> BuildMonthNames()
  {
    var names = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var culture in new[] { "en-US", "nb-NO", "nn-NO" }.Select(CultureInfo.GetCultureInfo))
    {
      for (var month = 1; month <= 12; month++)
      {
        foreach (var name in new[] { culture.DateTimeFormat.GetMonthName(month), culture.DateTimeFormat.GetAbbreviatedMonthName(month) })
        {
          var key = name.ToLowerInvariant().TrimEnd('.');
          if (key.Length > 0)
          {
            names[key] = month;
          }
        }
      }
    }

    return names;
  }
}
