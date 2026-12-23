using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>What reading one track file gave: workout sources, visits, or nothing with the reason.</summary>
public sealed record TrackFileReading(
    TrackFormat Format,
    IReadOnlyList<WorkoutSource> Sources,
    IReadOnlyList<Visit> Visits,
    string? NoWorkoutReason);

/// <summary>
/// One kind of track file: which files of a scan are its own, and how one is read into workout sources and
/// visits. A format decides from a file's path and folder names, and for a few names from the text at its start;
/// a file is never opened for a format that its name already rules out. A file that is read together with another
/// one names that other file as its item, so each file is read once by <c>read_tracks</c>.
/// </summary>
public interface ITrackFileFormat
{
  TrackFormat Format { get; }

  /// <summary>
  /// The track file read for <paramref name="file"/>: the file itself, the file it is read with, or null when
  /// the file is not of this format.
  /// </summary>
  string? ItemOf(TrackFileCandidate file);

  /// <summary>
  /// The files a reading of <paramref name="itemPath"/> reads besides the item itself, whether they exist yet or
  /// not: when one of them appears or changes, the item is read again.
  /// </summary>
  IReadOnlyList<string> CompanionsOf(string itemPath) => [];

  /// <summary>
  /// Whether a scan can leave a folder out: it belongs to this format's export and never holds a track file.
  /// </summary>
  bool LeavesOut(string folderPath) => false;

  TrackFileReading Read(Stream stream, TrackFileContext context);
}

/// <summary>A file a scan found: its path, and the text at its start, read only when a format asks for it.</summary>
public sealed class TrackFileCandidate
{
  private readonly Func<string?> readHead;
  private string? head;
  private bool headRead;

  /// <param name="head">The text at the start of the file; by default up to its first 4,096 characters.</param>
  public TrackFileCandidate(string path, Func<string?>? head = null)
  {
    ArgumentException.ThrowIfNullOrEmpty(path);
    Path = path;
    readHead = head ?? (() => TrackFiles.ReadHead(path));
  }

  public string Path { get; }

  public string Name => System.IO.Path.GetFileName(Path);

  /// <summary>The extension in lower case, with its dot.</summary>
  public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();

  /// <summary>The name of the folder that holds the file; empty for a bare file name.</summary>
  public string FolderName => System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path)) ?? string.Empty;

  /// <summary>The text at the start of the file; null when it cannot be read.</summary>
  public string? Head
  {
    get
    {
      if (!headRead)
      {
        head = readHead();
        headRead = true;
      }

      return head;
    }
  }

  /// <summary>The first line of <see cref="Head"/>.</summary>
  public string? FirstLine => Head is { } text ? text.Split('\n', 2)[0].TrimEnd('\r') : null;

  public bool InFolder(string folderName) => string.Equals(FolderName, folderName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// What reading a track file needs besides its bytes: its stable key and path, the UTC offset at a place and time
/// (the time zone there) for a file that names no zone of its own, and whether a position is on land (in a zone's
/// area, territorial waters included) rather than at sea. A route takes the offset at its first position on land,
/// the land nearest its start in time, so a ferry trip keeps the clock of its port.
/// </summary>
public sealed record TrackFileContext(string FileKey, string Path, Func<GeoPoint?, DateTime, int> OffsetAt, Func<GeoPoint, bool>? OnLand = null)
{
  public string FileName => System.IO.Path.GetFileName(Path);

  public string FileStem => System.IO.Path.GetFileNameWithoutExtension(Path);

  public string? FolderName => System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path));
}

/// <summary>A file's format and the track file read for it.</summary>
public sealed record TrackFileMatch(ITrackFileFormat Format, string ItemPath);

/// <summary>
/// The track file formats, tried in order: an export whose files include recordings of other formats comes before
/// those formats, which would otherwise take its files as their own.
/// </summary>
public static class TrackFiles
{
  private const int HeadCharacters = 4_096;

  private static readonly Regex RunGapName = new(@"_hk_(\d+)$", RegexOptions.CultureInvariant);
  private static readonly Regex GarminActivityName = new(@"^activity_(\d+)$", RegexOptions.CultureInvariant);

  public static IReadOnlyList<ITrackFileFormat> Formats { get; } =
  [
      new RecordingFormat(TrackFormat.Gpx, ".gpx", TrackXmlReaders.ReadGpx),
      new RecordingFormat(TrackFormat.Tcx, ".tcx", TrackXmlReaders.ReadTcx),
      new RecordingFormat(TrackFormat.Fit, ".fit", FitReader.Read),
      new RecordingFormat(TrackFormat.SuuntoLog, ".sml", SuuntoLogReader.Read),
      new CsvFormat(TrackFormat.SummaryCsv),
      new CsvFormat(TrackFormat.VisitsCsv),
  ];

  /// <summary>The format of a file and the track file read for it; null when no format knows the file.</summary>
  public static TrackFileMatch? Match(TrackFileCandidate file)
  {
    ArgumentNullException.ThrowIfNull(file);
    foreach (var format in Formats)
    {
      if (format.ItemOf(file) is { } item)
      {
        return new TrackFileMatch(format, item);
      }
    }

    return null;
  }

  public static ITrackFileFormat For(TrackFormat format) => Formats.First(candidate => candidate.Format == format);

  /// <summary>Whether a scan can leave a folder out because a format knows it holds no track file.</summary>
  public static bool LeavesOut(string folderPath) => Formats.Any(format => format.LeavesOut(folderPath));

  /// <summary>
  /// The format of a file from its name, and its first line for a CSV. Null for any other file. A format that needs
  /// the file's folders or companions (an export layout) is not recognised from a bare name.
  /// </summary>
  public static TrackFormat? Recognise(string fileName, Func<string?> firstLine)
  {
    ArgumentNullException.ThrowIfNull(fileName);
    ArgumentNullException.ThrowIfNull(firstLine);
    return Match(new TrackFileCandidate(fileName, firstLine))?.Format.Format;
  }

  /// <summary>Reads one file of a known format. The offset of a source comes from <paramref name="offsetAt"/>.</summary>
  public static TrackFileReading Read(
      Stream stream,
      TrackFormat format,
      string fileKey,
      string fileName,
      string? folderName,
      Func<GeoPoint?, DateTime, int> offsetAt)
  {
    ArgumentNullException.ThrowIfNull(stream);
    ArgumentNullException.ThrowIfNull(fileKey);
    ArgumentNullException.ThrowIfNull(fileName);
    ArgumentNullException.ThrowIfNull(offsetAt);
    var path = string.IsNullOrEmpty(folderName) ? fileName : Path.Combine(folderName, fileName);
    return For(format).Read(stream, new TrackFileContext(fileKey, path, offsetAt));
  }

  /// <summary>The name a format is stored under in <c>track_files</c> and <c>activity_sources</c>.</summary>
  public static string NameOf(TrackFormat format) => format switch
  {
    TrackFormat.Gpx => "gpx",
    TrackFormat.Tcx => "tcx",
    TrackFormat.Fit => "fit",
    TrackFormat.SummaryCsv => "csv_summary",
    TrackFormat.VisitsCsv => "csv_visits",
    TrackFormat.SuuntoLog => "suunto_sml",
    TrackFormat.Health => "health",
    _ => throw new ArgumentOutOfRangeException(nameof(format), format, "An unknown track format."),
  };

  public static TrackFormat FormatNamed(string name)
  {
    foreach (var format in Enum.GetValues<TrackFormat>())
    {
      if (NameOf(format) == name)
      {
        return format;
      }
    }

    throw new ArgumentOutOfRangeException(nameof(name), name, "An unknown track format name.");
  }

  /// <summary>
  /// Whether the totals a format states are the recorder's own: a FIT session, a device's log or session file, a
  /// health store's workout record. Other stated totals (TCX laps, a service's list) count after the route.
  /// </summary>
  public static bool StatesRecorderTotals(TrackFormat format) =>
      format is TrackFormat.Fit or TrackFormat.SuuntoLog or TrackFormat.Health;

  /// <summary>
  /// What decides whether the files an item is read with changed: each one's path, whether it exists, its size and
  /// its modified time. Empty for an item read alone.
  /// </summary>
  public static string CompanionSignature(IReadOnlyList<string> companions)
  {
    ArgumentNullException.ThrowIfNull(companions);
    if (companions.Count == 0)
    {
      return string.Empty;
    }

    var text = new StringBuilder();
    foreach (var path in companions)
    {
      var info = new FileInfo(path);
      text.Append(path).Append('|');
      text.Append(info.Exists ? FormattableString.Invariant($"{info.Length}|{info.LastWriteTimeUtc.Ticks}") : "none").Append('\n');
    }

    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 16));
  }

  /// <summary>Up to the first 4,096 characters of a file; null when it cannot be read.</summary>
  public static string? ReadHead(string path)
  {
    try
    {
      using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
      var buffer = new char[HeadCharacters];
      var count = reader.ReadBlock(buffer, 0, buffer.Length);
      return new string(buffer, 0, count);
    }
    catch (IOException)
    {
      return null;
    }
    catch (UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <summary>
  /// A source of a recording (a route of timed points) or of a workout record: its numbers, name and app label, and
  /// its offset: the local time the file records, else the zone the file names, else the offset at its first
  /// position. Returns null for a file without any time.
  /// </summary>
  internal static WorkoutSource? Source(
      ParsedTrack parsed,
      TrackFileContext context,
      string sourceKey,
      string name,
      NameKind nameKind,
      string appLabel,
      string fileStem,
      string? zoneId = null,
      int? energyKcal = null,
      SourceOrigin? origin = null,
      IEnumerable<string>? externalIds = null)
  {
    int? localOffset = null;
    if (parsed.LocalClock && WorkoutSummarizer.Summarize(parsed, fileStem) is { } local)
    {
      // Local wall-clock times: the offset of the import's zone at the start turns them into UTC.
      localOffset = context.OffsetAt(OffsetPosition(local.FullRoute, context.OnLand), local.StartUtc);
      parsed = parsed.Shifted(TimeSpan.FromMinutes(-localOffset.Value));
    }

    if (WorkoutSummarizer.Summarize(parsed, fileStem) is not { } numbers)
    {
      return null;
    }

    var (offset, offsetSource) = parsed.Identity.RecordedOffsetMinutes is { } recorded
        ? (recorded, OffsetSource.Recorded)
        : StoryTimeZones.OffsetMinutes(zoneId, numbers.StartUtc) is { } named
            ? (named, OffsetSource.Named)
            : (localOffset ?? context.OffsetAt(OffsetPosition(numbers.FullRoute, context.OnLand), numbers.StartUtc), OffsetSource.Estimated);
    var session = parsed.Session;
    var recordedDistance = parsed.Points.Where(point => point.RecordedDistance is not null).Select(point => point.RecordedDistance!.Value).DefaultIfEmpty(0).Max();
    var statedDistance = session?.TotalDistance is > 0 and { } total ? total : Math.Max(recordedDistance, parsed.LapDistance ?? 0);
    var stated = new StatedNumbers(
        statedDistance > 0 ? (int)Math.Round(statedDistance) : null,
        session?.TotalAscent is > 0 and { } ascent ? (int)Math.Round(ascent) : null,
        session?.AverageHeartRate is > 0 ? session.AverageHeartRate : null,
        session?.MaximumHeartRate is > 0 ? session.MaximumHeartRate : null);
    var energy = energyKcal ?? (session?.EnergyKcal is > 0 and { } kcal ? (int)Math.Round(kcal) : null);
    var traits = new SourceTraits(context.FileKey, origin ?? parsed.Origin ?? WorkoutSource.OriginOf(parsed.Format))
    {
      ExternalIds = parsed.Identity.ExternalIds.Concat(externalIds ?? []).Distinct(StringComparer.Ordinal).ToArray(),
      Device = parsed.Identity.Device,
      Recording = parsed.Identity.Recording,
      OffsetSource = offsetSource,
      SportStructured = WorkoutSummarizer.SportOf(parsed, fileStem).Structured,
      NameKind = parsed.Identity.NameAuthored ? NameKind.Authored : nameKind,
      Indoor = parsed.Indoor,
      Stated = stated,
    };
    return new WorkoutSource(sourceKey, parsed.Format, name, appLabel, numbers, offset, energy) { Traits = traits };
  }

  /// <summary>
  /// The ids a recording's file name and place carry: RunGap's HealthKit number (<c>..._hk_&lt;n&gt;</c>), Garmin
  /// Connect's activity number (<c>activity_&lt;n&gt;</c>).
  /// </summary>
  internal static IEnumerable<string> ExternalIdsOf(TrackFileContext context, string stem, string? creator)
  {
    if (RunGapName.Match(stem) is { Success: true } runGap)
    {
      yield return "rungap_hk:" + runGap.Groups[1].Value;
    }

    if (GarminActivityName.Match(stem) is { Success: true } garmin
        && (creator?.Contains("Garmin", StringComparison.OrdinalIgnoreCase) == true || context.FolderName?.Contains("garmin", StringComparison.OrdinalIgnoreCase) == true))
    {
      yield return "garmin:" + garmin.Groups[1].Value;
    }
  }

  /// <summary>The position whose time zone a route takes: its first position on land, else its first position; null without a route.</summary>
  internal static GeoPoint? OffsetPosition(IReadOnlyList<RoutePoint> route, Func<GeoPoint, bool>? onLand)
  {
    if (route.Count == 0)
    {
      return null;
    }

    if (onLand is not null)
    {
      foreach (var point in route)
      {
        var position = new GeoPoint(point.Latitude, point.Longitude);
        if (onLand(position))
        {
          return position;
        }
      }
    }

    return new GeoPoint(route[0].Latitude, route[0].Longitude);
  }
}

/// <summary>
/// GPX, TCX, FIT and Suunto log recordings, one workout source per file, recognised by extension; a
/// gzip-compressed copy (<c>.gpx.gz</c>, <c>.tcx.gz</c>, <c>.fit.gz</c>, as services write them) is read
/// the same way. A GPX file keeps its own name; the others take the file name. A FIT file that records no
/// activity (a watch's daily monitoring, sleep, settings) gives no workout.
/// </summary>
internal sealed class RecordingFormat(TrackFormat format, string extension, Func<Stream, ParsedTrack> parse) : ITrackFileFormat
{
  private const string Gzip = ".gz";

  public TrackFormat Format => format;

  public string? ItemOf(TrackFileCandidate file) =>
      file.Extension == extension || file.Name.EndsWith(extension + Gzip, StringComparison.OrdinalIgnoreCase) ? file.Path : null;

  public TrackFileReading Read(Stream stream, TrackFileContext context)
  {
    var compressed = context.FileName.EndsWith(Gzip, StringComparison.OrdinalIgnoreCase);
    ParsedTrack parsed;
    if (compressed)
    {
      using var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress, leaveOpen: true);
      parsed = parse(gzip);
    }
    else
    {
      parsed = parse(stream);
    }

    if (!parsed.RecordsActivity)
    {
      return new TrackFileReading(format, [], [], "The file records no activity.");
    }

    var stem = compressed ? Path.GetFileNameWithoutExtension(context.FileStem) : context.FileStem;
    var named = format is TrackFormat.Gpx && parsed.Name is not null;
    var source = TrackFiles.Source(
        parsed,
        context,
        context.FileKey,
        named ? parsed.Name! : stem,
        named ? NameKind.Generated : NameKind.FileName,
        WorkoutAppLabels.For(parsed.Creator, context.FolderName),
        stem,
        externalIds: TrackFiles.ExternalIdsOf(context, stem, parsed.Creator));
    return source is null
        ? new TrackFileReading(format, [], [], "The file has no time.")
        : new TrackFileReading(format, [source], [], null);
  }
}

/// <summary>Workout summary CSVs and visit timeline CSVs, told apart by name or first line.</summary>
internal sealed class CsvFormat(TrackFormat format) : ITrackFileFormat
{
  public TrackFormat Format => format;

  public string? ItemOf(TrackFileCandidate file) =>
      file.Extension == ".csv" && TrackCsvReaders.Recognise(file.Name, file.FirstLine) == format ? file.Path : null;

  public TrackFileReading Read(Stream stream, TrackFileContext context)
  {
    using var text = new StreamReader(stream, leaveOpen: true);
    if (format == TrackFormat.VisitsCsv)
    {
      return new TrackFileReading(format, [], TrackCsvReaders.ReadVisits(text, context.FileKey), null);
    }

    var rows = TrackCsvReaders.ReadSummaries(text, context.FileName);
    return new TrackFileReading(
        format,
        rows.Select(row => row.ToSource(context.FileKey, context.OffsetAt(null, row.StartUtc))).ToArray(),
        [],
        rows.Count == 0 ? "No row with a readable start and end." : null);
  }
}
