using System.Globalization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The precision of a capture time: a moment (<c>datetime</c>), a day (<c>date</c>), or a rough
/// date the user gave or a path gave (<c>month</c>, <c>season</c>, <c>year</c>, <c>range</c>,
/// <c>about</c>); <c>unknown</c> for no date.
/// </summary>
public static class CapturePrecision
{
  public const string Datetime = NameDatePrecision.Datetime;
  public const string Date = NameDatePrecision.Date;
  public const string Month = NameDatePrecision.Month;
  public const string Season = "season";
  public const string Year = NameDatePrecision.Year;
  public const string Range = "range";
  public const string About = "about";
  public const string Unknown = "unknown";

  public static IReadOnlyList<string> All { get; } = new[] { Datetime, Date, Month, Season, Year, Range, About, Unknown };

  /// <summary>True for a date known to a month or less precisely; its moment only orders it.</summary>
  public static bool IsRough(string precision) => precision is Month or Season or Year or Range or About;
}

/// <summary>Where a capture time came from.</summary>
public static class CaptureTimeSource
{
  /// <summary>A date recorded in the media file itself (or its camera THM thumbnail).</summary>
  public const string Camera = "camera";

  /// <summary>A date from a companion sidecar or exported library metadata (Apple Photos, XMP, Takeout, ExifTool JSON).</summary>
  public const string Sidecar = "sidecar";
  public const string FileName = "file_name";
  public const string Folder = "folder";

  /// <summary>The file's own modified or created time, which may be when it was copied.</summary>
  public const string FileDate = "file_date";
  public const string User = "user";

  /// <summary>The camera time of a look-alike copy that is a minnex item of its own.</summary>
  public const string Copy = "copy";
  public const string None = "none";

  /// <summary>The source of a resolved candidate, from its category.</summary>
  public static string OfCategory(string? sourceCategory) => sourceCategory?.ToLowerInvariant() switch
  {
    null => None,
    "filename" => FileName,
    "folder" => Folder,
    "filesystem" => FileDate,
    "osxphotos" or "xmp_sidecar" or "takeout" or "apple_plist" or "apple_aae" or "exiftool_json" or "aperture_library" => Sidecar,
    _ => Camera,
  };
}

/// <summary>
/// The capture time one file copy states, from its resolved <c>captured_at</c> decision.
/// </summary>
/// <param name="Local">
/// The clock time as the file wrote it: <c>yyyy-MM-ddTHH:mm:ss</c> with the real fraction of a
/// second when there is one for <c>datetime</c>; <c>yyyy-MM-dd</c> for <c>date</c>; the
/// representative moment of a month or year from a path, which only orders the file. Null without a
/// date.
/// </param>
/// <param name="OffsetMinutes">The offset from UTC that the value carries, when it carries one.</param>
/// <param name="IsUtc">
/// True when the value is a UTC time (QuickTime and other video dates, file times): its local
/// wall-clock time is not known until a time zone for the place is known.
/// </param>
/// <param name="StandIn">True when the file's own time of day was a stand-in time and only its day counts.</param>
/// <param name="Subsecond">The real fraction of a second as written ("034"), or null.</param>
/// <param name="FolderMonth">
/// The <c>yyyy-MM</c> of a year and month folder in the path (<c>2024/05/</c>) when it disagrees
/// with the chosen date; null when it agrees or there is none.
/// </param>
/// <param name="SourceKey">The exact source of the winning candidate, such as <c>ExifIFD:DateTimeOriginal</c>.</param>
public sealed record FileCaptureTime(
        string? Local,
        int? OffsetMinutes,
        bool IsUtc,
        string Precision,
        string Source,
        string? SourceKey,
        bool StandIn,
        string? Subsecond,
        string? FolderMonth)
{
  public static FileCaptureTime None { get; } = new(null, null, false, CapturePrecision.Unknown, CaptureTimeSource.None, null, false, null, null);

  /// <summary>The calendar day of a moment or a day; null for rough dates and no date.</summary>
  public string? LocalDate => Precision is CapturePrecision.Datetime or CapturePrecision.Date && Local is { Length: >= 10 } local ? local[..10] : null;

  /// <summary>A time recorded by the camera that is a real moment: not a stand-in, a name, a path or a file date.</summary>
  public bool IsCameraMoment => Source == CaptureTimeSource.Camera && Precision == CapturePrecision.Datetime && !StandIn;
}

/// <summary>
/// Turns the resolved capture date of one file copy into its capture time with precision, source,
/// stand-in flag, fraction of a second and folder-month disagreement.
/// </summary>
public static class FileCaptureTimes
{
  private static readonly Regex MonthFolder = new(@"(?:^|/)((?:19|20)\d{2})/(0[1-9]|1[0-2])/", RegexOptions.Compiled | RegexOptions.CultureInvariant);
  private static readonly Regex TrailingOffset = new(@"([+-])(\d{2}):(\d{2})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  /// <param name="decision">The file's resolved <c>captured_at</c> decision; null when it has none.</param>
  /// <param name="relativePath">The file's path relative to its source folder, used for the month-folder check.</param>
  public static FileCaptureTime From(ResolutionDecision? decision, string? relativePath)
  {
    if (decision?.Value is not { Length: >= 10 } value)
    {
      return FileCaptureTime.None;
    }

    var candidate = decision.SelectedCandidate;
    var precision = CaptureDatePrecision.Of(candidate);
    var source = CaptureTimeSource.OfCategory(candidate?.SourceCategory);
    var isUtc = value.EndsWith('Z') || value.EndsWith('z');
    int? offset = isUtc ? 0 : null;
    if (TrailingOffset.Match(value) is { Success: true } written)
    {
      var minutes = int.Parse(written.Groups[2].Value, CultureInfo.InvariantCulture) * 60 + int.Parse(written.Groups[3].Value, CultureInfo.InvariantCulture);
      offset = written.Groups[1].Value == "-" ? -minutes : minutes;
    }

    var subsecond = precision == CapturePrecision.Datetime ? StandInTimes.RealFraction(StandInTimes.FractionOf(candidate?.RawValue)) : null;
    var local = precision switch
    {
      CapturePrecision.Datetime => value.Length >= 19 ? value[..19] + (subsecond is null ? string.Empty : "." + subsecond) : value,
      CapturePrecision.Date => value[..10],
      CapturePrecision.Month => RoughDate.OfMonth(Year(value), int.Parse(value.AsSpan(5, 2), CultureInfo.InvariantCulture)).MomentText,
      _ => RoughDate.OfYear(Year(value)).MomentText,
    };

    return new FileCaptureTime(
            local,
            offset,
            isUtc,
            precision,
            source,
            candidate?.Source,
            CaptureDatePrecision.IsStandIn(candidate),
            subsecond,
            FolderMonthDisagreeing(relativePath, precision, value));
  }

  /// <summary>
  /// The year and month of a <c>yyyy/MM/</c> folder in the path when the chosen date falls in
  /// another month (or is only a year); null otherwise.
  /// </summary>
  public static string? FolderMonthDisagreeing(string? relativePath, string precision, string value)
  {
    if (string.IsNullOrEmpty(relativePath) || MonthFolder.Match(relativePath.Replace('\\', '/')) is not { Success: true } folder)
    {
      return null;
    }

    var month = $"{folder.Groups[1].Value}-{folder.Groups[2].Value}";
    var agrees = precision is CapturePrecision.Datetime or CapturePrecision.Date or CapturePrecision.Month
            && string.CompareOrdinal(value, 0, month, 0, 7) == 0;
    return agrees ? null : month;
  }

  private static int Year(string value) => int.Parse(value.AsSpan(0, 4), CultureInfo.InvariantCulture);
}

/// <summary>One file copy's capture time as the fusion of a minnex item sees it.</summary>
/// <param name="CameraOrigin">True when the file copy's origin is the camera (its capture profile's origin kind).</param>
/// <param name="SetAside">True when the user set the file copy aside.</param>
public sealed record CopyCaptureTime(string CopyId, FileCaptureTime Time, bool CameraOrigin, bool SetAside);

/// <summary>The capture time a minnex item takes from its file copies, and the file copy it came from.</summary>
public sealed record MergedCaptureTime(string CopyId, FileCaptureTime Time);

/// <summary>
/// The capture time a minnex item takes from its file copies: the oldest trustworthy time, whichever file holds it.
/// The pool is the file copies that are not set aside, or all of them when all are. A real moment is a time of day
/// that is no stand-in and no noise (<see cref="IsNoise"/>). Only the first source with real moments counts: the
/// files' embedded times, then their file names, then their folders and file dates. A source that gives only a day
/// keeps the moments of the weaker sources out: its oldest day wins, told at the oldest moment a weaker source gives
/// on that day when there is one; a source that gives only a rough date leaves the earliest time that is no stand-in. Times within 90 s of a whole number of hours of each other, at most a day and two
/// hours apart, are one instant: an export on the UTC clock or in another time zone, or a tool that rounded the
/// seconds. The instant of the oldest real moment wins, so one original with the oldest time is never outvoted by
/// later copies; it is told on the camera's own clock (a camera file with a fraction of a second), else a camera
/// file's, else a local clock, else its oldest. Without real moments the earliest time that is not a stand-in wins,
/// then the earliest stand-in. The file that shows the item has no say.
/// </summary>
public static class CopyCaptureTimes
{
  /// <summary>Two times this close to a whole number of hours apart are one instant.</summary>
  public const int InstantToleranceSeconds = 90;

  /// <summary>The most two clocks of the world are apart, from UTC-12 to UTC+14, in hours.</summary>
  public const int ZoneSpanHours = 26;

  /// <summary>The first year with photographs; a time before it is noise.</summary>
  public const int FirstPhotoYear = 1839;

  /// <summary>
  /// The version of these rules. A minnex item's provenance records the version its time was chosen by
  /// (<c>timeRules</c>), so a library fused by older rules can tell which photos to fuse again (<see cref="CopyRules"/>).
  /// </summary>
  public const int RulesVersion = 2;

  /// <summary>The most hours a clock is behind UTC: an epoch read on such a clock falls on the evening before it.</summary>
  public const int EpochZoneHours = 14;

  /// <summary>Days a clock or a tool writes when it knows no date: the Unix, DOS and Mac epochs.</summary>
  private static readonly string[] DefaultDays = { "1970-01-01", "1980-01-01", "1904-01-01" };

  /// <summary>The days before the epochs, on which an epoch read on a clock behind UTC falls.</summary>
  private static readonly string[] DaysBeforeDefaultDays = { "1969-12-31", "1979-12-31", "1903-12-31" };

  /// <summary>
  /// Source tiers in priority order: explicit Apple Photos date edits, embedded camera dates,
  /// third-party sidecars, file names, unchanged Apple Photos fallbacks, then folders and file dates.
  /// </summary>
  private static readonly Func<FileCaptureTime, bool>[] SourceTiers =
  {
    time => time.Source == CaptureTimeSource.Sidecar && string.Equals(time.SourceKey, "osxphotos:date_changed", StringComparison.Ordinal),
    time => time.Source == CaptureTimeSource.Camera,
    time => time.Source == CaptureTimeSource.Sidecar && !IsOsxPhotosTime(time),
    time => time.Source == CaptureTimeSource.FileName,
    time => time.Source == CaptureTimeSource.Sidecar && IsUnchangedOsxPhotosTime(time),
    time => time.Source is CaptureTimeSource.Folder or CaptureTimeSource.FileDate,
  };

  private static bool IsOsxPhotosTime(FileCaptureTime time) =>
      time.SourceKey is not null && time.SourceKey.StartsWith("osxphotos:", StringComparison.Ordinal);

  private static bool IsUnchangedOsxPhotosTime(FileCaptureTime time) =>
      IsOsxPhotosTime(time) && !string.Equals(time.SourceKey, "osxphotos:date_changed", StringComparison.Ordinal);

  public static MergedCaptureTime Merge(IReadOnlyList<CopyCaptureTime> copies)
  {
    ArgumentNullException.ThrowIfNull(copies);
    if (copies.Count == 0)
    {
      throw new ArgumentException("A minnex item has at least one file copy.", nameof(copies));
    }

    var usable = copies.Where(copy => !copy.SetAside).ToArray();
    var pool = usable.Length > 0 ? usable : copies.ToArray();
    foreach (var inTier in SourceTiers)
    {
      var moments = pool
              .Where(copy => inTier(copy.Time) && IsRealMoment(copy.Time))
              .OrderBy(copy => copy.Time.Local, StringComparer.Ordinal)
              .ThenBy(copy => copy.CopyId, StringComparer.Ordinal)
              .ToArray();
      if (moments.Length == 0)
      {
        var day = pool
                .Where(copy => inTier(copy.Time) && copy.Time is { Local: not null, StandIn: false } && !IsNoise(copy.Time))
                .OrderBy(copy => copy.Time.Local, StringComparer.Ordinal)
                .ThenBy(copy => copy.CopyId, StringComparer.Ordinal)
                .FirstOrDefault();
        if (day is null)
        {
          continue;
        }

        if (day.Time.LocalDate is not { } date)
        {
          // A rough date this source recorded: the earliest time that is no stand-in wins.
          break;
        }

        // A day this source recorded counts before a moment a weaker source gives; a moment on that day tells its time.
        var onDay = pool
                .Where(copy => !inTier(copy.Time) && IsRealMoment(copy.Time) && copy.Time.Local!.StartsWith(date, StringComparison.Ordinal))
                .OrderBy(copy => copy.Time.Local, StringComparer.Ordinal)
                .ThenBy(copy => copy.CopyId, StringComparer.Ordinal)
                .FirstOrDefault();
        var told = onDay ?? day;
        return new MergedCaptureTime(told.CopyId, told.Time);
      }

      var oldest = moments[0];
      var chosen = moments
              .Where(copy => SameInstant(copy.Time, oldest.Time))
              .OrderBy(ClockRank)
              .ThenBy(copy => copy.Time.Local, StringComparer.Ordinal)
              .ThenBy(copy => copy.CopyId, StringComparer.Ordinal)
              .First();
      return new MergedCaptureTime(chosen.CopyId, chosen.Time);
    }

    var dated = pool
            .Where(copy => copy.Time.Local is not null && !IsNoise(copy.Time))
            .OrderBy(copy => copy.Time.StandIn ? 1 : 0)
            .ThenBy(copy => copy.Time.Local, StringComparer.Ordinal)
            .ThenBy(copy => copy.CopyId, StringComparer.Ordinal)
            .FirstOrDefault();
    return dated is null
        ? new MergedCaptureTime(pool[0].CopyId, FileCaptureTime.None)
        : new MergedCaptureTime(dated.CopyId, dated.Time);
  }

  /// <summary>
  /// A time no clock recorded: a day a clock or a tool writes when it knows no date (1970-01-01, 1980-01-01,
  /// 1904-01-01), the 14 hours before one, where such a day falls on a clock behind UTC (the day alone counts as
  /// the day before), or a year before photographs.
  /// </summary>
  public static bool IsNoise(FileCaptureTime time)
  {
    ArgumentNullException.ThrowIfNull(time);
    if (time.Local is not { Length: >= 10 } local)
    {
      return false;
    }

    var day = local[..10];
    if (DefaultDays.Contains(day, StringComparer.Ordinal))
    {
      return true;
    }

    if (DaysBeforeDefaultDays.Contains(day, StringComparer.Ordinal))
    {
      return local.Length < 13
          || (int.TryParse(local.AsSpan(11, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hour) && hour >= 24 - EpochZoneHours);
    }

    return int.TryParse(local.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year < FirstPhotoYear;
  }

  /// <summary>Whether two times of day are one instant: within 90 s of a whole number of hours apart, at most 26 hours.</summary>
  public static bool SameInstant(FileCaptureTime first, FileCaptureTime second)
  {
    ArgumentNullException.ThrowIfNull(first);
    ArgumentNullException.ThrowIfNull(second);
    if (Seconds(first) is not { } left || Seconds(second) is not { } right)
    {
      return false;
    }

    var apart = Math.Abs(left - right);
    var hours = (long)Math.Round(apart / 3600.0, MidpointRounding.AwayFromZero);
    return hours <= ZoneSpanHours && Math.Abs(apart - (hours * 3600)) <= InstantToleranceSeconds;
  }

  private static bool IsRealMoment(FileCaptureTime time) =>
          time is { Precision: CapturePrecision.Datetime, StandIn: false, Local: { Length: >= 19 } } && !IsNoise(time);

  /// <summary>The camera's own clock first, then a camera file's, then a local clock, then any.</summary>
  private static int ClockRank(CopyCaptureTime copy) => copy switch
  {
    { CameraOrigin: true, Time.Subsecond: not null } => 0,
    { CameraOrigin: true } => 1,
    { Time.IsUtc: false } => 2,
    _ => 3,
  };

  private static long? Seconds(FileCaptureTime time) =>
          time.Local is { Length: >= 19 } local
          && DateTime.TryParseExact(local[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
              ? parsed.Ticks / TimeSpan.TicksPerSecond
              : null;
}
