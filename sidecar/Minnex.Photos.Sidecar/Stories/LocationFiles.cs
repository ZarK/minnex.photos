using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The kinds of location history a location import reads.</summary>
public enum LocationFormat
{
  GoogleRecords,
  GoogleSemantic,
  GoogleAndroidTimeline,
  GoogleIosTimeline,
  GoogleTimelineEdits,
  Kml,
  OwnTracks,
  ArcExport,
  ArcTimeline,
  GpsLoggerCsv,
  GeoJson,
  RondBackup,
  GpxLog,
  FitLog,
}

/// <summary>
/// One visit a location history holds: where someone was from when to when, under the name the app gave the
/// place. <see cref="RecordKey"/> is unique within the file and stable when the same file is read again.
/// </summary>
public sealed record LocationVisit(
    string Device,
    string RecordKey,
    DateTime ArrivalUtc,
    DateTime DepartureUtc,
    GeoPoint Position,
    int? AccuracyMetres,
    string? Name = null,
    string? Kind = null,
    int? OffsetMinutes = null,
    string? ZoneName = null,
    int? SourceAccuracyMetres = null,
    int? RadiusMetres = null,
    string? PlaceKey = null,
    string? SemanticType = null,
    bool UserConfirmed = false);

/// <summary>
/// One move a location history holds between two places, with the source's own mode, distance, the visits it
/// joins (by their record keys) and its path when the source has one.
/// </summary>
public sealed record LocationMove(
    string Device,
    string RecordKey,
    DateTime StartUtc,
    DateTime EndUtc,
    string? Mode,
    string? SourceMode,
    int? DistanceMetres,
    string? FromVisitKey = null,
    string? ToVisitKey = null,
    GeoPoint? Start = null,
    GeoPoint? End = null,
    IReadOnlyList<LocationPoint>? Path = null);

/// <summary>What a reader hands over while it reads: positions per device, the offsets from UTC the file states, visits and moves.</summary>
public interface ILocationRecords
{
  /// <summary>A position of a device; <paramref name="device"/> is empty for a file of one device.</summary>
  void Point(string device, LocationPoint point);

  /// <summary>From <paramref name="utc"/> (Unix seconds) on, the device's clock was <paramref name="minutes"/> from UTC, as the file states.</summary>
  void Offset(string device, long utc, int minutes);

  void Visit(LocationVisit visit);

  void Move(LocationMove move);
}

/// <summary>What reading one location file needs besides the records it gives: its path and a way to open it and the files read with it.</summary>
public sealed class LocationReadContext
{
  private readonly Func<string, Stream?> open;

  public LocationReadContext(string path, Func<string, Stream?> open, CancellationToken cancellation)
  {
    ArgumentException.ThrowIfNullOrEmpty(path);
    ArgumentNullException.ThrowIfNull(open);
    Path = path;
    this.open = open;
    Cancellation = cancellation;
  }

  public string Path { get; }

  public CancellationToken Cancellation { get; }

  public string FileName => System.IO.Path.GetFileName(Path);

  /// <summary>Opens the file itself; its bytes are what the file's identity is made of.</summary>
  public Stream OpenFile() => open(Path) ?? throw new FileNotFoundException("The location file went away.", Path);

  /// <summary>Opens another file the reading needs (a file of the same export); null when it does not exist.</summary>
  public Stream? Open(string path) => string.Equals(path, Path, StringComparison.Ordinal) ? OpenFile() : LocationFiles.OpenRead(path);
}

/// <summary>
/// One kind of location history: which files of a scan it reads (from their names and contents, never from an
/// English folder name alone), and how a file is read into positions, visits and moves, handed over as they
/// are read so a file of any size is never held whole.
/// </summary>
public interface ILocationSourceReader
{
  LocationFormat Format { get; }

  /// <summary>The app that wrote the files, as the library names the source.</summary>
  string App { get; }

  /// <summary>The file read for <paramref name="file"/>: the file itself, the file of its export it is read with, or null when it is not of this kind.</summary>
  string? ItemOf(LocationFileCandidate file);

  void Read(LocationReadContext context, ILocationRecords records);
}

/// <summary>
/// A file a scan found: its path, size, and the text at its start and end, read only when a reader asks for it.
/// The text of a gzip-compressed file is the text it holds.
/// </summary>
public sealed class LocationFileCandidate
{
  public const int HeadCharacters = 4_096;

  /// <summary>The longer start a GPX file's first track point is looked for in (its metadata may come first).</summary>
  public const int LongHeadCharacters = 16_384;
  public const int TailBytes = 8_192;

  private string? head;
  private bool headRead;
  private string? longHead;
  private bool longHeadRead;
  private string? tail;
  private bool tailRead;

  public LocationFileCandidate(string path)
  {
    ArgumentException.ThrowIfNullOrEmpty(path);
    Path = path;
  }

  public string Path { get; }

  public string Name => System.IO.Path.GetFileName(Path);

  /// <summary>The extension in lower case with its dot; for a <c>.gz</c> file the extension before it plus <c>.gz</c>.</summary>
  public string Extension
  {
    get
    {
      var extension = System.IO.Path.GetExtension(Path).ToLowerInvariant();
      return extension == ".gz" ? System.IO.Path.GetExtension(System.IO.Path.GetFileNameWithoutExtension(Path)).ToLowerInvariant() + ".gz" : extension;
    }
  }

  public bool Compressed => Path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);

  public string FolderName => System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path)) ?? string.Empty;

  public long Size
  {
    get
    {
      try
      {
        return new FileInfo(Path).Length;
      }
      catch (IOException)
      {
        return 0;
      }
    }
  }

  /// <summary>Up to the first 16,384 characters; null when the file cannot be read.</summary>
  public string? LongHead
  {
    get
    {
      if (!longHeadRead)
      {
        longHead = LocationFiles.ReadHead(Path, LongHeadCharacters);
        longHeadRead = true;
      }

      return longHead;
    }
  }

  /// <summary>Up to the first 4,096 characters; null when the file cannot be read.</summary>
  public string? Head
  {
    get
    {
      if (!headRead)
      {
        head = LocationFiles.ReadHead(Path, HeadCharacters);
        headRead = true;
      }

      return head;
    }
  }

  /// <summary>The first 4,096 characters without leading white space and byte order mark; empty when unreadable.</summary>
  public string TrimmedHead => Head?.TrimStart('﻿', ' ', '\t', '\r', '\n') ?? string.Empty;

  /// <summary>Up to the last 8,192 bytes as text (of a file that is not compressed); null when the file cannot be read.</summary>
  public string? Tail
  {
    get
    {
      if (!tailRead)
      {
        tail = Compressed ? null : LocationFiles.ReadTail(Path, TailBytes);
        tailRead = true;
      }

      return tail;
    }
  }

  public bool HeadContains(string text) => Head?.Contains(text, StringComparison.Ordinal) == true;
}

/// <summary>A file's reader and the location file read for it.</summary>
public sealed record LocationFileMatch(ILocationSourceReader Reader, string ItemPath);

/// <summary>
/// The location history readers, tried in order: an export whose files include files other readers would take
/// comes first. Also the stable key of a location file and the reading helpers the readers share.
/// </summary>
public static class LocationFiles
{
  public static IReadOnlyList<ILocationSourceReader> Readers { get; } =
  [
      new RondBackupReader(),
      new ArcExportReader(),
      new ArcTimelineReader(),
      new GoogleRecordsReader(),
      new GoogleSemanticReader(),
      new GoogleAndroidTimelineReader(),
      new GoogleIosTimelineReader(),
      new GoogleTimelineEditsReader(),
      new OwnTracksReader(),
      new GpsLoggerCsvReader(),
      new GeoJsonLogReader(),
      new KmlReader(),
      new GpxLogReader(),
      new FitLogReader(),
  ];

  /// <summary>The reader of a file and the location file read for it; null when no reader knows the file.</summary>
  public static LocationFileMatch? Match(LocationFileCandidate file)
  {
    ArgumentNullException.ThrowIfNull(file);
    foreach (var reader in Readers)
    {
      if (reader.ItemOf(file) is { } item)
      {
        return new LocationFileMatch(reader, item);
      }
    }

    return null;
  }

  public static ILocationSourceReader For(LocationFormat format) => Readers.First(reader => reader.Format == format);

  /// <summary>The name a format is stored under in <c>location_sources</c>.</summary>
  public static string NameOf(LocationFormat format) => format switch
  {
    LocationFormat.GoogleRecords => "google_records",
    LocationFormat.GoogleSemantic => "google_semantic",
    LocationFormat.GoogleAndroidTimeline => "google_android_timeline",
    LocationFormat.GoogleIosTimeline => "google_ios_timeline",
    LocationFormat.GoogleTimelineEdits => "google_timeline_edits",
    LocationFormat.Kml => "kml",
    LocationFormat.OwnTracks => "owntracks",
    LocationFormat.ArcExport => "arc_export",
    LocationFormat.ArcTimeline => "arc_timeline",
    LocationFormat.GpsLoggerCsv => "gpslogger_csv",
    LocationFormat.GeoJson => "geojson",
    LocationFormat.RondBackup => "rond_backup",
    LocationFormat.GpxLog => "gpx_log",
    LocationFormat.FitLog => "fit_log",
    _ => throw new ArgumentOutOfRangeException(nameof(format), format, "An unknown location format."),
  };

  /// <summary>
  /// The stable key of a location file: its full path, letter case ignored where the file system ignores it
  /// (as track files are keyed).
  /// </summary>
  public static string FileKey(string path)
  {
    var full = System.IO.Path.GetFullPath(path);
    if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
    {
      full = full.ToUpperInvariant();
    }

    return "location_file_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)).AsSpan(0, 16));
  }

  /// <summary>The source of one device of a file.</summary>
  public static string SourceId(string fileKey, string device) =>
      "location_source_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fileKey + "\n" + device)).AsSpan(0, 16));

  /// <summary>Opens a file for one sequential read; null when it does not exist. A <c>.gz</c> file opens as the bytes it holds.</summary>
  public static Stream? OpenRead(string path)
  {
    if (!File.Exists(path))
    {
      return null;
    }

    Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
    return path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(stream, CompressionMode.Decompress) : stream;
  }

  /// <summary>Up to the first characters of a file's text (of the text a gzip file holds); null when it cannot be read.</summary>
  public static string? ReadHead(string path, int characters)
  {
    try
    {
      using var stream = OpenRead(path);
      if (stream is null)
      {
        return null;
      }

      using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
      var buffer = new char[characters];
      var count = reader.ReadBlock(buffer, 0, buffer.Length);
      return new string(buffer, 0, count);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
    {
      return null;
    }
  }

  /// <summary>Up to the last bytes of a file as UTF-8 text; null when it cannot be read.</summary>
  public static string? ReadTail(string path, int bytes)
  {
    try
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
      var length = (int)Math.Min(bytes, stream.Length);
      stream.Seek(-length, SeekOrigin.End);
      var buffer = new byte[length];
      stream.ReadExactly(buffer);
      return Encoding.UTF8.GetString(buffer);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  /// <summary>Unix seconds of a UTC time.</summary>
  public static long UnixSeconds(DateTime utc) => (long)Math.Floor((DateTime.SpecifyKind(utc, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds);

  /// <summary>A UTC time of Unix seconds.</summary>
  public static DateTime FromUnixSeconds(long seconds) => DateTime.UnixEpoch.AddSeconds(seconds);

  /// <summary>The UTC day of Unix seconds.</summary>
  public static DateOnly DayOf(long seconds) => DateOnly.FromDateTime(FromUnixSeconds(seconds));

  /// <summary>Unix seconds of the start of a UTC day.</summary>
  public static long StartOf(DateOnly day) => UnixSeconds(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

  /// <summary>The kind of a position from the source names the exports use (GPS, WIFI, CELL, network, fused), in any letter case.</summary>
  public static LocationPointKind KindOf(string? source) => source?.Trim().ToLowerInvariant() switch
  {
    "gps" or "gnss" => LocationPointKind.Gps,
    "wifi" or "network" => LocationPointKind.Wifi,
    "cell" => LocationPointKind.Cell,
    "fused" or "passive" => LocationPointKind.Fused,
    _ => LocationPointKind.Unknown,
  };

  /// <summary>
  /// A move's mode from the words the apps use: Google's activity types (IN_PASSENGER_VEHICLE, WALKING, ...) and
  /// travel modes, lower-case words with spaces, Arc's names, Overland's motions. Null for a word it does not know.
  /// </summary>
  public static string? ModeOf(string? word)
  {
    if (string.IsNullOrWhiteSpace(word))
    {
      return null;
    }

    var key = word.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
    key = key.StartsWith("in_", StringComparison.Ordinal) ? key[3..] : key;
    return key switch
    {
      "walking" or "walk" or "on_foot" or "hiking" => "walking",
      "running" or "run" => "running",
      "cycling" or "bicycle" or "on_bicycle" or "biking" or "bike" => "cycling",
      "passenger_vehicle" or "vehicle" or "car" or "driving" or "drive" or "automotive" or "road_vehicle" or "four_wheeler_vehicle" or "taxi" => "driving",
      "two_wheeler_vehicle" or "motorcycling" or "motorcycle" or "scooter" or "moped" => "motorcycle",
      "bus" => "bus",
      "train" or "rail_vehicle" or "lightrail" or "light_rail" => "train",
      "tram" or "streetcar" => "tram",
      "subway" or "metro" or "underground" => "subway",
      "ferry" or "boating" or "boat" or "sailing" or "sailboat" => "boat",
      "flying" or "airplane" or "plane" or "flight" => "flying",
      "skiing" or "ski" => "skiing",
      "cable_car" or "cablecar" or "funicular" or "gondola_lift" or "chairlift" or "ski_lift" => "cable_car",
      "still" or "stationary" => "still",
      _ => null,
    };
  }
}
