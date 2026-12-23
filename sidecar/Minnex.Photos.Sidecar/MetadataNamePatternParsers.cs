using System.Globalization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A date read from a file name by one catalog entry (<see cref="PathDateCatalog.Names"/>).
/// </summary>
/// <param name="Moment">The clock time the name gives; a UTC time when <paramref name="IsUtc"/>. Null for an entry that gives no date (a counter or an id).</param>
/// <param name="Precision"><c>datetime</c> or <c>date</c>.</param>
/// <param name="Text">The part of the name (and the folders) the date was read from.</param>
/// <param name="Marker">A millisecond marker of a rename template, such as <c>777</c> or <c>999</c>; null without one.</param>
/// <param name="Original">An original file name kept inside the name; null without one.</param>
public sealed record NameDate(PathDatePattern Pattern, DateTime? Moment, bool IsUtc, string Precision, string Text, string? Marker, string? Original)
{
  /// <summary>
  /// True for the day-only stand-in of a rename template: the marker <c>.777</c> at 16:00:00 says
  /// the tool knew only the day.
  /// </summary>
  public bool IsDayStandIn => Marker == "777" && Moment is { Hour: 16, Minute: 0, Second: 0 };

  /// <summary>The source a candidate of this date carries.</summary>
  public string Source => IsDayStandIn ? FilenameDateParser.MonthNameDateSource : Pattern.Source;

  /// <summary>The precision of the source: a day-only stand-in is a date.</summary>
  public string SourcePrecision => IsDayStandIn ? NameDatePrecision.Date : Precision;

  /// <summary>
  /// A variant of the layout that the library checks on its own: the millisecond marker of a
  /// rename template (<c>.999</c> is a time whose meaning is not known).
  /// </summary>
  public string? Variant => Marker is "999" or "777" ? Marker : null;
}

/// <summary>
/// Reads dates from file names with the path date catalog (<see cref="PathDateCatalog"/>). The
/// first entry that matches the name, and whose make, folder and fingerprint conditions hold,
/// decides; an entry of counters or ids gives no date and stops the search. A date a device or a
/// tool writes at capture is a capture candidate; a save, message, upload, import, conflict or scan
/// time is a bound (<see cref="CaptureBoundName"/>): the photo was taken on or before it.
/// </summary>
public static class FilenameDateParser
{
  public const string AdapterName = "filename_parser";
  private const string SourceCategory = "filename";

  /// <summary>The candidate name of an upper bound of the capture time.</summary>
  public const string CaptureBoundName = "capture_bound";

  /// <summary>The source of a rename template name whose time is the day-only stand-in.</summary>
  public const string MonthNameDateSource = "filename:month_name_date";

  /// <summary>The prefix of the sources of a date read from an original file name kept inside a name.</summary>
  public const string EmbeddedPrefix = "filename:embedded_";

  /// <summary>How far a clock in another zone can be ahead of the clock that wrote a bound.</summary>
  public static readonly TimeSpan ZoneMargin = TimeSpan.FromHours(14);

  private const int MaxFolderLevels = 8;

  /// <summary>Every source this parser can produce, with the precision of its date.</summary>
  public static IReadOnlyList<(string Source, string Precision)> Sources { get; } = BuildSources();

  /// <summary>
  /// The date the file name gives, or null when no catalog entry matches it. An entry of counters or
  /// ids returns a date without a moment.
  /// </summary>
  /// <param name="evidencePath">The path the parsers read (<see cref="PathKeys.EvidencePath"/>).</param>
  /// <param name="make">The camera make of the file's own evidence, when known.</param>
  /// <param name="sidecarTypes">The sidecar types that sit with the file.</param>
  public static NameDate? Read(string evidencePath, string? make = null, IReadOnlyCollection<string>? sidecarTypes = null)
  {
    ArgumentNullException.ThrowIfNull(evidencePath);
    var stem = Path.GetFileNameWithoutExtension(evidencePath);
    if (stem.Length == 0)
    {
      return null;
    }

    IReadOnlyList<string>? folders = null;
    foreach (var pattern in PathDateCatalog.Names)
    {
      if (pattern.Name is not { } regex || regex.Match(stem) is not { Success: true } match)
      {
        continue;
      }

      if (!MakeHolds(pattern, make)
          || (pattern.Fingerprint is { } fingerprint && sidecarTypes?.Contains(fingerprint) != true))
      {
        continue;
      }

      Match[]? parentMatches = null;
      if (pattern.Parents is { Count: > 0 } || pattern.Ancestor is not null)
      {
        folders ??= FolderDateParser.FolderNames(evidencePath, MaxFolderLevels);
        if (!ParentsHold(pattern, folders, out parentMatches))
        {
          continue;
        }
      }

      if (!pattern.GivesDate)
      {
        return new NameDate(pattern, null, false, pattern.Precision, match.Value, null, null);
      }

      if (Build(pattern, match, parentMatches) is not { } date)
      {
        // The digits matched but are no valid date: try later entries.
        continue;
      }

      return date;
    }

    return null;
  }

  /// <summary>
  /// True when a catalog entry that needs nothing but the name itself matches it: the name carries
  /// a date of its own, or it is a counter or an id. <paramref name="negative"/> is true when that
  /// entry gives no capture time (an id, a counter, a bound).
  /// </summary>
  public static bool NameAloneMatches(string stem, out bool negative)
  {
    ArgumentNullException.ThrowIfNull(stem);
    foreach (var pattern in PathDateCatalog.Names)
    {
      if (pattern.Parents is { Count: > 0 } || pattern.Ancestor is not null || pattern.Fingerprint is not null || pattern.MakeRequired)
      {
        continue;
      }

      if (pattern.Name is { } regex && regex.Match(stem) is { Success: true } match
          && (!pattern.GivesDate || Build(pattern, match, null) is not null))
      {
        negative = !pattern.IsCapture;
        return true;
      }
    }

    negative = false;
    return false;
  }

  /// <summary>
  /// The candidates the file name gives: a capture candidate for a capture time, a bound for a
  /// save, message, upload, import, conflict or scan time, nothing for a counter or an id. A date
  /// read from an original file name kept inside the name is a second candidate.
  /// </summary>
  public static IReadOnlyList<RawMetadataFieldWrite> Parse(string mediaFilePath, string? make = null, IReadOnlyCollection<string>? sidecarTypes = null) =>
      Read(mediaFilePath, make, sidecarTypes) is { } date ? Candidates(date, mediaFilePath, sidecarTypes) : Array.Empty<RawMetadataFieldWrite>();

  /// <summary>The candidates of a date read from a file name (see <see cref="Parse"/>).</summary>
  public static IReadOnlyList<RawMetadataFieldWrite> Candidates(NameDate date, string mediaFilePath, IReadOnlyCollection<string>? sidecarTypes = null, bool asBound = false)
  {
    ArgumentNullException.ThrowIfNull(date);
    if (date.Moment is not { } moment || !date.Pattern.GivesDate)
    {
      return Array.Empty<RawMetadataFieldWrite>();
    }

    var fields = new List<RawMetadataFieldWrite>(2);
    if (date.Pattern.IsCapture && !asBound)
    {
      fields.Add(new RawMetadataFieldWrite(
          "timestamp",
          Format(moment, date.IsUtc),
          "datetime",
          date.Text,
          date.Source,
          SourceCategory,
          AdapterName,
          mediaFilePath,
          Confidence(date),
          "primary_file"));
    }
    else
    {
      fields.Add(Bound(moment, date.IsUtc, date.SourcePrecision, date.Text, date.Source, SourceCategory, AdapterName, mediaFilePath));
    }

    if (date.Original is { Length: > 0 } original
        && Read(Path.Combine(Path.GetDirectoryName(mediaFilePath) ?? string.Empty, original + Path.GetExtension(mediaFilePath)), null, sidecarTypes) is { Moment: { } embedded } inner
        && inner.Pattern.IsCapture)
    {
      fields.Add(new RawMetadataFieldWrite(
          "timestamp",
          Format(embedded, inner.IsUtc),
          "datetime",
          inner.Text,
          EmbeddedPrefix + inner.Source["filename:".Length..],
          SourceCategory,
          AdapterName,
          mediaFilePath,
          Confidence(inner) - 0.05,
          "primary_file"));
    }

    return fields;
  }

  /// <summary>
  /// An upper bound of the capture time as a candidate: the moment plus the zone margin, or the end
  /// of the day plus the margin for a day, as a clock time without a zone.
  /// </summary>
  public static RawMetadataFieldWrite Bound(DateTime moment, bool isUtc, string precision, string rawValue, string source, string category, string adapter, string mediaFilePath)
  {
    var end = precision switch
    {
      NameDatePrecision.Date => moment.Date.AddDays(1),
      NameDatePrecision.Month => new DateTime(moment.Year, moment.Month, 1).AddMonths(1),
      NameDatePrecision.Year => new DateTime(moment.Year + 1, 1, 1),
      _ => moment,
    };
    _ = isUtc;
    return new RawMetadataFieldWrite(
        CaptureBoundName,
        Format(end + ZoneMargin, false),
        "datetime",
        rawValue,
        source,
        category,
        adapter,
        mediaFilePath,
        0.5,
        "primary_file");
  }

  private static double Confidence(NameDate date) =>
      date.Marker == "999" ? 0.2 : date.SourcePrecision == NameDatePrecision.Datetime ? 0.3 : 0.2;

  private static string Format(DateTime value, bool isUtc) =>
      value.ToString(isUtc ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

  private static bool MakeHolds(PathDatePattern pattern, string? make)
  {
    if (pattern.Make is null)
    {
      return true;
    }

    return string.IsNullOrWhiteSpace(make) ? !pattern.MakeRequired : pattern.Make.IsMatch(make.Trim());
  }

  private static bool ParentsHold(PathDatePattern pattern, IReadOnlyList<string> folders, out Match[]? parentMatches)
  {
    parentMatches = null;
    if (pattern.Parents is { Count: > 0 } parents)
    {
      if (folders.Count < parents.Count)
      {
        return false;
      }

      parentMatches = new Match[parents.Count];
      for (var index = 0; index < parents.Count; index++)
      {
        var match = parents[index].Match(folders[index]);
        if (!match.Success)
        {
          return false;
        }

        parentMatches[index] = match;
      }
    }

    return pattern.Ancestor is not { } ancestor || folders.Any(ancestor.IsMatch);
  }

  /// <summary>The date of a match; null when its parts are no valid date.</summary>
  private static NameDate? Build(PathDatePattern pattern, Match match, Match[]? parents)
  {
    string? Group(string name)
    {
      if (match.Groups[name] is { Success: true } group)
      {
        return group.Value;
      }

      foreach (var parent in parents ?? Array.Empty<Match>())
      {
        if (parent.Groups[name] is { Success: true } parentGroup)
        {
          return parentGroup.Value;
        }
      }

      return null;
    }

    DateTime? moment;
    var isUtc = pattern.Clock != PathDateClocks.Local;
    if (Group("epoch") is { } epoch)
    {
      var number = long.Parse(epoch, CultureInfo.InvariantCulture);
      moment = pattern.Clock == PathDateClocks.UnixMilliseconds
          ? DateTimeOffset.FromUnixTimeMilliseconds(number).UtcDateTime
          : DateTimeOffset.FromUnixTimeSeconds(number).UtcDateTime;
    }
    else if (Group("hexs") is { } hex)
    {
      moment = DateTimeOffset.FromUnixTimeSeconds(long.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).UtcDateTime;
    }
    else
    {
      var year = Group("y") is { } fullYear ? int.Parse(fullYear, CultureInfo.InvariantCulture)
          : Group("yy") is { } shortYear ? 2000 + int.Parse(shortYear, CultureInfo.InvariantCulture)
          : -1;
      var month = Group("mo") is { } monthText ? int.Parse(monthText, CultureInfo.InvariantCulture)
          : Group("mon") is { } monthName && PathDateCatalog.MonthOf(monthName) is { } named ? named
          : -1;
      var day = Group("d") is { } dayText ? int.Parse(dayText, CultureInfo.InvariantCulture) : -1;
      var hour = Group("h") is { } hourText ? int.Parse(hourText, CultureInfo.InvariantCulture) : 0;
      var minute = Group("mi") is { } minuteText ? int.Parse(minuteText, CultureInfo.InvariantCulture) : 0;
      var second = Group("s") is { } secondText ? int.Parse(secondText, CultureInfo.InvariantCulture) : 0;
      if (Group("ampm") is { } ampm)
      {
        if (hour is < 1 or > 12)
        {
          return null;
        }

        hour = (hour % 12) + (ampm.Equals("PM", StringComparison.OrdinalIgnoreCase) ? 12 : 0);
      }

      if (year < 1826 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
      {
        return null;
      }

      moment = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
    }

    if (moment is not { } value || (pattern.NotBefore is { } notBefore && DateOnly.FromDateTime(value) < notBefore))
    {
      return null;
    }

    var text = parents is { Length: > 0 }
        ? string.Join('/', parents.Reverse().Select(parent => parent.Value).Append(match.Value))
        : match.Value;
    return new NameDate(pattern, DateTime.SpecifyKind(value, DateTimeKind.Unspecified), isUtc, pattern.Precision, text, Group("ms"), Group("orig"));
  }

  private static IReadOnlyList<(string Source, string Precision)> BuildSources()
  {
    var sources = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var pattern in PathDateCatalog.Names.Where(pattern => pattern.GivesDate))
    {
      sources[pattern.Source] = pattern.Precision;
      if (pattern.IsCapture)
      {
        sources[EmbeddedPrefix + pattern.Source["filename:".Length..]] = pattern.Precision;
      }
    }

    sources[MonthNameDateSource] = NameDatePrecision.Date;
    return sources.Select(entry => (entry.Key, entry.Value)).ToArray();
  }
}

/// <summary>
/// A date read from the folders above a file (<see cref="FolderDateParser"/>).
/// </summary>
/// <param name="Pattern">The catalog folder entry.</param>
/// <param name="Value">The start of the day, month or year; the session moment of an import session.</param>
/// <param name="Precision"><c>date</c>, <c>month</c>, <c>year</c>, or <c>datetime</c> for an import session.</param>
/// <param name="Raw">The folder names the date was read from, farthest first.</param>
/// <param name="Level">How many folders above the file the nearest date folder is (0 is the file's own folder).</param>
/// <param name="DirectlyAbove">True when only camera card and format folders lie between the day folder and the file.</param>
/// <param name="ContextPath">The folders above the date folders, farthest first: the date folders under it form one group.</param>
/// <param name="Bound">True when the folders record an import, not a capture day: the photo was taken on or before them.</param>
public sealed record FolderDate(PathDatePattern Pattern, DateTime Value, string Precision, string Raw, int Level, bool DirectlyAbove, string ContextPath, bool Bound = false)
{
  /// <summary>The candidate source of the folder date, such as <c>folder:iso_date</c>.</summary>
  public string Source => Pattern.Source;

  /// <summary>The end of the period the folder names; the moment itself for an import session.</summary>
  public DateTime End => Precision switch
  {
    NameDatePrecision.Date => Value.AddDays(1),
    NameDatePrecision.Month => Value.AddMonths(1),
    NameDatePrecision.Year => Value.AddYears(1),
    _ => Value,
  };

  /// <summary>True when the folders name a day, the precision a file-name time of day can join.</summary>
  public bool IsDay => Precision == NameDatePrecision.Date && !Bound;
}

/// <summary>
/// Reads the date of the folders above a file. Camera card and format folders right above the file
/// (<c>DCIM</c>, <c>100_PANA</c>, <c>RAW</c>, the AVCHD tree) are skipped, at most four. Then, from
/// the nearest folder outwards, the first layout that gives a valid date wins: an Apple Photos
/// import session anywhere above the file; year/month/day levels whose day is the first folder after
/// the skipped ones; one-folder days in many shapes; months; years. A day beats a nearer month or
/// year of the same year. Up to three folders above the skipped ones are read, also above the import
/// root. Only one folder date is read per file.
/// </summary>
public static class FolderDateParser
{
  public const string AdapterName = "folder_parser";
  public const string FilenameTimeSuffix = "+filename_time";
  private const string SourceCategory = "folder";
  private const int MaxLevels = 8;
  private const int MaxSkipped = 4;
  private const int SearchedLevels = 3;
  private const double LegacyFilenameTimeConfidence = 0.25;

  // Camera card and format folders: DCIM; DCF folders (three digits and five characters with a
  // letter or an underscore: 100CANON, 100_PANA, 100_0101, 100___07); the AVCHD and camcorder tree;
  // RAW, JPEG and edit folders. All-digit names are dates (20070803), and names that start with a
  // year (2007_Aug, 2012Oslo, 2007_08) are dated folders, never card folders.
  private static readonly Regex CardFolder = new(
      @"^(?:DCIM|(?!(?:18|19|20)\d\d)\d{3}(?=\d*[A-Z_])[A-Z0-9_]{4,5}|PRIVATE|AVCHD|BDMV|STREAM|M4ROOT|CLIP|MP_ROOT|SD_VIDEO|PRG\d{3}|RAW|RAWS|JPG|JPEG|JPGS|NEF|CR2|CR3|RW2|ORF|ARW|DNG|HEIC|Originals?|Modified|Edited|Exports?|Thumbs|Videos?|Movies)$",
      RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

  /// <summary>True when <paramref name="name"/> is a camera card or tool-named folder.</summary>
  internal static bool IsCardFolder(string name) => CardFolder.IsMatch(name);

  internal static readonly Regex YearLevel = new(@"^(?<y>18[2-9]\d|19\d\d|20\d\d)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
  private static readonly Regex TwoDigitLevel = new(@"^\d\d$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
  internal static readonly Regex MonthLevel = new(
      @"^(?:(?<mo>0?[1-9]|1[0-2])(?:[ ._-]*\(?(?<mon>" + PathDateCatalog.MonthPattern + @")\)?)?|\((?<mo>0?[1-9]|1[0-2])\)\s*(?<mon>" + PathDateCatalog.MonthPattern + @")|(?<mon>" + PathDateCatalog.MonthPattern + @")|(?<y2>(?:18|19|20)\d\d)[-_.](?<mo>0[1-9]|1[0-2])(?:\s.*)?)$",
      RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
  internal static readonly Regex DayLevel = new(@"^(?<d>0?[1-9]|[12]\d|3[01])(?:[ ._-].*)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
  internal static readonly Regex MastersLevel = new(@"^Masters$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
  private static readonly Regex SixDigitName = new(@"^\d{6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  /// <summary>
  /// The words in a folder name that make it a copy, backup, download, import or upload folder: its
  /// date is when files arrived there, so the photos were taken on or before it. A word stands
  /// between anything but letters, so <c>2012-06-01_Import</c> counts as well as <c>Import 2012-06-01</c>.
  /// </summary>
  public static readonly Regex ArrivalWords = new(
      @"(?<!\p{L})(?:import(?:s|ed)?|backups?|bakcup|previous libraries|jottacloud|downloads?|downloaded|snapshots?|exports?|exported|contacts|uploads?|uploaded|dropbox|cleanup|moved|transfers?|transferred|sync|synced)(?!\p{L})",
      RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

  private static PathDatePattern Entry(string id) => PathDateCatalog.Get(id);

  /// <summary>Every source this parser can produce, with the precision of its date.</summary>
  public static IReadOnlyList<(string Source, string Precision)> Sources { get; } = BuildSources();

  /// <summary>The names of the folders above a file, nearest first, at most <paramref name="limit"/>.</summary>
  public static IReadOnlyList<string> FolderNames(string mediaFilePath, int limit = int.MaxValue)
  {
    var folderNames = new List<string>();
    var current = Path.GetDirectoryName(Path.GetFullPath(mediaFilePath));
    while (current is not null && folderNames.Count < limit)
    {
      var trimmed = Path.TrimEndingDirectorySeparator(current);
      var name = Path.GetFileName(trimmed);
      if (string.IsNullOrEmpty(name))
      {
        break;
      }

      folderNames.Add(name);
      current = Path.GetDirectoryName(trimmed);
    }

    return folderNames;
  }

  /// <summary>The folder date of a file, or null when its folders give none.</summary>
  public static FolderDate? Find(string mediaFilePath)
  {
    ArgumentNullException.ThrowIfNull(mediaFilePath);
    var names = FolderNames(mediaFilePath);
    if (names.Count == 0)
    {
      return null;
    }

    if (Masters(names) is { } masters)
    {
      return masters;
    }

    var skipped = 0;
    while (skipped < MaxSkipped && skipped < names.Count && CardFolder.IsMatch(names[skipped]))
    {
      skipped++;
    }

    if (skipped < names.Count && Entry("clock-unset").Name!.IsMatch(names[skipped]))
    {
      return null;
    }

    var stem = Path.GetFileNameWithoutExtension(mediaFilePath);
    FolderDate? fallback = null;
    var last = Math.Min(names.Count, Math.Min(MaxLevels, skipped + SearchedLevels));
    for (var index = skipped; index < last; index++)
    {
      var directly = index == skipped;
      FolderDate? day = null;
      if (directly)
      {
        day = NestedDay(names, index) ?? TwoDigitNestedDay(names, index);
      }

      day ??= SingleLevelDay(names, index, directly, stem);
      if (day is not null)
      {
        // A day of the same year (and month) as a nearer month or year folder is more precise.
        if (fallback is null || (day.Value.Year == fallback.Value.Year && (fallback.Precision != NameDatePrecision.Month || day.Value.Month == fallback.Value.Month)))
        {
          return day;
        }

        return fallback;
      }

      fallback ??= Month(names, index) ?? Year(names, index);
    }

    return fallback;
  }

  /// <summary>
  /// The folder candidate as an unchecked path gives it: the day, month or year, or a bound for an
  /// import folder. With <paramref name="fileNameTimeTrusted"/>, a day folder right above the file
  /// takes a leading time of the file name as the time of day.
  /// </summary>
  public static IReadOnlyList<RawMetadataFieldWrite> Parse(string mediaFilePath, bool fileNameTimeTrusted = false)
  {
    if (Find(mediaFilePath) is not { } folder)
    {
      return Array.Empty<RawMetadataFieldWrite>();
    }

    LeadingTimeUse? time = null;
    if (fileNameTimeTrusted
        && folder.IsDay
        && folder.DirectlyAbove
        && FileNameTimes.LeadingTime(Path.GetFileName(mediaFilePath)) is { } leading
        && FilenameDateParser.Read(mediaFilePath) is null)
    {
      time = new LeadingTimeUse(leading.Time, leading.Text, LegacyFilenameTimeConfidence, "series", 0);
    }

    return Candidates(folder, mediaFilePath, folder.Bound ? FolderUse.Bound : FolderUse.Day, time);
  }

  /// <summary>
  /// The folder candidates of a file: the folder date as a capture date (with a qualifier that keeps
  /// an album or mixed group out of conflicts), as a bound for an import folder, or nothing; with a
  /// time of day from the file name when <paramref name="time"/> gives one.
  /// </summary>
  public static IReadOnlyList<RawMetadataFieldWrite> Candidates(FolderDate folder, string mediaFilePath, FolderUse use, LeadingTimeUse? time)
  {
    ArgumentNullException.ThrowIfNull(folder);
    switch (use)
    {
      case FolderUse.None:
        return Array.Empty<RawMetadataFieldWrite>();
      case FolderUse.Bound:
        return new[] { FilenameDateParser.Bound(folder.Value, folder.Pattern.Clock != PathDateClocks.Local, folder.Precision, folder.Raw, folder.Source, SourceCategory, AdapterName, mediaFilePath) };
    }

    var qualifier = use switch
    {
      FolderUse.DayAlbum => NameDatePrecision.AlbumQualifier,
      FolderUse.DayMixed => NameDatePrecision.MixedQualifier,
      _ => string.Empty,
    };
    if (time is { } leading && folder.IsDay)
    {
      var moment = folder.Value.Date + leading.Time - TimeSpan.FromHours(leading.OffsetHours);
      return new[]
      {
        Field(mediaFilePath, moment.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), $"{folder.Raw} {leading.Text}", folder.Source + FilenameTimeSuffix + qualifier, leading.Certainty),
      };
    }

    var confidence = folder.Precision switch
    {
      NameDatePrecision.Date => use == FolderUse.DayCapture ? 0.25 : use == FolderUse.Day ? 0.2 : 0.15,
      NameDatePrecision.Month => 0.15,
      _ => 0.1,
    };
    return new[] { Field(mediaFilePath, folder.Value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), folder.Raw, folder.Source + qualifier, confidence) };
  }

  private static RawMetadataFieldWrite Field(string mediaFilePath, string value, string rawValue, string source, double confidence) =>
      new("timestamp", value, "datetime", rawValue, source, SourceCategory, AdapterName, mediaFilePath, confidence, "primary_file");

  /// <summary>
  /// True when <paramref name="levels"/> (outermost to innermost) ends at an Apple Photos import-session folder
  /// (<c>Masters/YYYY/MM/DD/YYYYMMDD-HHMMSS</c>).
  /// </summary>
  internal static bool IsMastersSession(IReadOnlyList<string> levels) =>
      levels.Count >= 5 && TryMastersSession(levels[^5], levels[^4], levels[^3], levels[^2], levels[^1], out _);

  private static bool TryMastersSession(string mastersLevel, string yearLevel, string monthLevel, string dayLevel, string sessionLevel, out DateTime moment)
  {
    moment = default;
    return MastersLevel.IsMatch(mastersLevel)
        && Entry("apple-photos-masters").Name!.Match(sessionLevel) is { Success: true } match
        && int.TryParse(dayLevel, NumberStyles.None, CultureInfo.InvariantCulture, out var day)
        && int.TryParse(monthLevel, NumberStyles.None, CultureInfo.InvariantCulture, out var month)
        && int.TryParse(yearLevel, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
        && year == Number(match, "y") && month == Number(match, "mo") && day == Number(match, "d")
        && TryMoment(year, month, day, Number(match, "h"), Number(match, "mi"), Number(match, "s"), out moment);
  }

  /// <summary>An Apple Photos import session (Masters/YYYY/MM/DD/YYYYMMDD-HHMMSS) or year (Masters/YYYY/name) above the file.</summary>
  private static FolderDate? Masters(IReadOnlyList<string> names)
  {
    var session = Entry("apple-photos-masters");
    for (var index = 0; index < Math.Min(names.Count, MaxLevels); index++)
    {
      if (index + 4 < names.Count
          && TryMastersSession(names[index + 4], names[index + 3], names[index + 2], names[index + 1], names[index], out var moment))
      {
        return new FolderDate(session, moment, NameDatePrecision.Datetime, $"{names[index + 3]}/{names[index + 2]}/{names[index + 1]}/{names[index]}", index, index == 0, ContextOf(names, index + 4), Bound: true);
      }

      if (index >= 1 && MastersLevel.IsMatch(names[index]) && YearLevel.Match(names[index - 1]) is { Success: true } yearMatch)
      {
        var yearValue = int.Parse(yearMatch.Groups["y"].Value, CultureInfo.InvariantCulture);
        if (index >= 3
            && int.TryParse(names[index - 2], NumberStyles.None, CultureInfo.InvariantCulture, out var monthValue)
            && int.TryParse(names[index - 3], NumberStyles.None, CultureInfo.InvariantCulture, out var dayValue)
            && TryMoment(yearValue, monthValue, dayValue, 0, 0, 0, out var importDay))
        {
          // The import day folders of a library copied without its session folders.
          return new FolderDate(session, importDay, NameDatePrecision.Date, $"{names[index - 1]}/{names[index - 2]}/{names[index - 3]}", index - 3, index == 3, ContextOf(names, index), Bound: true);
        }

        if (index == 1 || !TwoDigitLevel.IsMatch(names[index - 2]))
        {
          return new FolderDate(Entry("apple-photos-masters-year"), new DateTime(yearValue, 1, 1), NameDatePrecision.Year, names[index - 1], index - 1, false, ContextOf(names, index), Bound: true);
        }
      }
    }

    return null;
  }

  /// <summary>Year, month and day levels with the day at <paramref name="index"/>.</summary>
  private static FolderDate? NestedDay(IReadOnlyList<string> names, int index)
  {
    if (index + 2 >= names.Count
        || YearLevel.Match(names[index + 2]) is not { Success: true } yearMatch
        || MonthLevel.Match(names[index + 1]) is not { Success: true } monthMatch)
    {
      return null;
    }

    var year = int.Parse(yearMatch.Groups["y"].Value, CultureInfo.InvariantCulture);
    if (MonthOf(monthMatch, year) is not { } month)
    {
      return null;
    }

    int day;
    if (DayLevel.Match(names[index]) is { Success: true } dayMatch)
    {
      day = int.Parse(dayMatch.Groups["d"].Value, CultureInfo.InvariantCulture);
    }
    else if (SingleLevelDay(names, index, true, string.Empty) is { Precision: NameDatePrecision.Date } leaf && leaf.Value.Year == year && leaf.Value.Month == month)
    {
      day = leaf.Value.Day;
    }
    else
    {
      return null;
    }

    if (!TryMoment(year, month, day, 0, 0, 0, out var value))
    {
      return null;
    }

    return new FolderDate(Entry("nested-ymd"), value, NameDatePrecision.Date, $"{names[index + 2]}/{names[index + 1]}/{names[index]}", index, true, ContextOf(names, index + 2));
  }

  /// <summary>Two-digit year, month and day levels (<c>07/08/03</c>): read only when the library proves them.</summary>
  private static FolderDate? TwoDigitNestedDay(IReadOnlyList<string> names, int index)
  {
    if (index + 2 >= names.Count
        || !TwoDigitLevel.IsMatch(names[index]) || !TwoDigitLevel.IsMatch(names[index + 1]) || !TwoDigitLevel.IsMatch(names[index + 2])
        || !TryMoment(2000 + int.Parse(names[index + 2], CultureInfo.InvariantCulture), int.Parse(names[index + 1], CultureInfo.InvariantCulture), int.Parse(names[index], CultureInfo.InvariantCulture), 0, 0, 0, out var value))
    {
      return null;
    }

    return new FolderDate(Entry("ymd-two-digit"), value, NameDatePrecision.Date, $"{names[index + 2]}/{names[index + 1]}/{names[index]}", index, true, ContextOf(names, index + 2));
  }

  /// <summary>One folder that names a day.</summary>
  private static FolderDate? SingleLevelDay(IReadOnlyList<string> names, int index, bool directly, string stem)
  {
    var name = names[index];
    foreach (var id in new[] { "iso-date", "iso-date-plus-text", "flat-yyyymmdd", "sd-viewer-date", "dd-mon-yyyy", "mon-dd-yyyy", "dd.mm.yyyy", "text-dd.mm.yyyy", "text-plus-iso-date" })
    {
      var entry = Entry(id);
      if (id == "sd-viewer-date" && !SixDigitName.IsMatch(stem))
      {
        // A US month-first date folder only with the six-digit time names of the tool that writes it.
        continue;
      }

      if (entry.Name!.Match(name) is not { Success: true } match)
      {
        continue;
      }

      var year = Number(match, "y");
      var month = match.Groups["mo"].Success ? Number(match, "mo") : PathDateCatalog.MonthOf(match.Groups["mon"].Value) ?? -1;
      if (!TryMoment(year, month, Number(match, "d"), 0, 0, 0, out var value))
      {
        continue;
      }

      var bound = id is "iso-date-plus-text" or "text-plus-iso-date" && ArrivalWords.IsMatch(name);
      return new FolderDate(entry, value, NameDatePrecision.Date, name, index, directly, ContextOf(names, index), bound);
    }

    return null;
  }

  private static FolderDate? Month(IReadOnlyList<string> names, int index)
  {
    var name = names[index];
    foreach (var id in new[] { "named-month", "iso-month" })
    {
      var entry = Entry(id);
      if (entry.Name!.Match(name) is { Success: true } match)
      {
        var month = match.Groups["mo"].Success ? Number(match, "mo") : PathDateCatalog.MonthOf(match.Groups["mon"].Value) ?? -1;
        if (TryMoment(Number(match, "y"), month, 1, 0, 0, 0, out var value))
        {
          return new FolderDate(entry, value, NameDatePrecision.Month, name, index, false, ContextOf(names, index), ArrivalWords.IsMatch(name));
        }
      }
    }

    if (index + 1 < names.Count
        && YearLevel.Match(names[index + 1]) is { Success: true } yearMatch
        && MonthLevel.Match(name) is { Success: true } monthMatch)
    {
      var year = int.Parse(yearMatch.Groups["y"].Value, CultureInfo.InvariantCulture);
      if (MonthOf(monthMatch, year) is { } month && TryMoment(year, month, 1, 0, 0, 0, out var value))
      {
        return new FolderDate(Entry("nested-month"), value, NameDatePrecision.Month, $"{names[index + 1]}/{name}", index, false, ContextOf(names, index + 1));
      }
    }

    return null;
  }

  private static FolderDate? Year(IReadOnlyList<string> names, int index)
  {
    var name = names[index];
    if (Entry("year").Name!.Match(name) is { Success: true } whole)
    {
      return new FolderDate(Entry("year"), new DateTime(Number(whole, "y"), 1, 1), NameDatePrecision.Year, name, index, false, ContextOf(names, index));
    }

    if (Entry("year-in-name").Name!.Match(name) is { Success: true } inName)
    {
      return new FolderDate(Entry("year-in-name"), new DateTime(Number(inName, "y"), 1, 1), NameDatePrecision.Year, name, index, false, ContextOf(names, index), ArrivalWords.IsMatch(name));
    }

    return null;
  }

  /// <summary>The month a month level names; a <c>YYYY-MM</c> level must repeat the year above it.</summary>
  internal static int? MonthOf(Match monthMatch, int year)
  {
    if (monthMatch.Groups["y2"].Success && int.Parse(monthMatch.Groups["y2"].Value, CultureInfo.InvariantCulture) != year)
    {
      return null;
    }

    int? number = monthMatch.Groups["mo"].Success ? int.Parse(monthMatch.Groups["mo"].Value, CultureInfo.InvariantCulture) : null;
    int? named = monthMatch.Groups["mon"].Success ? PathDateCatalog.MonthOf(monthMatch.Groups["mon"].Value) : null;
    if (number is { } value && named is { } fromName && value != fromName)
    {
      return null;
    }

    return number ?? named;
  }

  /// <summary>The folders above <paramref name="topLevel"/>, farthest first, joined with '/'.</summary>
  private static string ContextOf(IReadOnlyList<string> names, int topLevel)
  {
    var parts = new List<string>();
    for (var index = names.Count - 1; index > topLevel; index--)
    {
      parts.Add(names[index]);
    }

    return string.Join('/', parts);
  }

  private static int Number(Match match, string group) =>
      match.Groups[group] is { Success: true } value ? int.Parse(value.Value, CultureInfo.InvariantCulture) : -1;

  internal static bool TryMoment(int year, int month, int day, int hour, int minute, int second, out DateTime value)
  {
    value = default;
    if (year is < 1826 or > 2099 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
    {
      return false;
    }

    value = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
    return true;
  }

  private static IReadOnlyList<(string Source, string Precision)> BuildSources()
  {
    var sources = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var entry in PathDateCatalog.Folders.Where(entry => entry.Source.Length > 0))
    {
      var precision = entry.Precision == NameDatePrecision.Datetime ? NameDatePrecision.Date : entry.Precision;
      sources[entry.Source] = precision;
      if (entry.Precision == NameDatePrecision.Date)
      {
        sources[entry.Source + FilenameTimeSuffix] = NameDatePrecision.Datetime;
      }
    }

    return sources.Select(entry => (entry.Key, entry.Value)).ToArray();
  }
}

/// <summary>How a folder date enters a file's candidates.</summary>
public enum FolderUse
{
  /// <summary>Nothing from the folder.</summary>
  None,

  /// <summary>A capture date the library has not checked: the folders are used as today, with low certainty.</summary>
  Day,

  /// <summary>A capture date of a group of folders the library's camera times confirm.</summary>
  DayCapture,

  /// <summary>A date of a group whose folders are mostly dated before their photos: kept, but never a conflict.</summary>
  DayAlbum,

  /// <summary>A date of a group whose folders only sometimes are the capture day: kept, but never a conflict.</summary>
  DayMixed,

  /// <summary>An import, upload or copy date: the photo was taken on or before it.</summary>
  Bound,
}

/// <summary>A time of day from the file name that a day folder takes, with its certainty and how it was trusted.</summary>
/// <param name="Basis">Why the time is trusted: <c>series</c>, <c>context</c>, <c>context_offset</c> or <c>camera</c>.</param>
/// <param name="OffsetHours">A whole-hour offset the folder group's camera times prove between the names and the camera clock.</param>
public readonly record struct LeadingTimeUse(TimeSpan Time, string Text, double Certainty, string Basis, int OffsetHours);

/// <summary>
/// The precision of a date read from a file name or a folder path: <c>datetime</c>, <c>date</c>,
/// <c>month</c> or <c>year</c>. A folder source may carry a qualifier after <c>@</c>: <c>@album</c>
/// and <c>@mixed</c> name a folder group whose dates are kept but never raise a conflict.
/// </summary>
public static class NameDatePrecision
{
  public const string Datetime = "datetime";
  public const string Date = "date";
  public const string Month = "month";
  public const string Year = "year";

  /// <summary>The qualifier of a folder date from a group mostly dated before its photos.</summary>
  public const string AlbumQualifier = "@album";

  /// <summary>The qualifier of a folder date from a group only sometimes dated on the capture day.</summary>
  public const string MixedQualifier = "@mixed";

  /// <summary>The qualifier of a file-name date whose group's camera times refute the layout: kept, never chosen.</summary>
  public const string RefutedQualifier = "@refuted";

  private static readonly IReadOnlyDictionary<string, string> BySource = FilenameDateParser.Sources
          .Concat(FolderDateParser.Sources)
          .ToDictionary(entry => entry.Source, entry => entry.Precision, StringComparer.Ordinal);

  /// <summary>The precision of a file-name or folder source, with or without a qualifier; null for any other source.</summary>
  public static string? ForSource(string source) => BySource.TryGetValue(Unqualified(source), out var precision) ? precision : null;

  /// <summary>The source without its qualifier.</summary>
  public static string Unqualified(string source)
  {
    ArgumentNullException.ThrowIfNull(source);
    var at = source.IndexOf('@', StringComparison.Ordinal);
    return at < 0 ? source : source[..at];
  }

  /// <summary>True for a source with a qualifier: a path date that never raises a conflict.</summary>
  public static bool IsQualified(string source) => source.Contains('@', StringComparison.Ordinal);

  /// <summary>True for a file-name date the group's camera times refute.</summary>
  public static bool IsRefuted(string source) => source.EndsWith(RefutedQualifier, StringComparison.Ordinal);
}
