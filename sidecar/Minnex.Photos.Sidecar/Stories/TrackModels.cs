namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The kinds of workout, route and visit exports the track reader understands.</summary>
public enum TrackFormat
{
  Gpx,
  Tcx,
  Fit,
  SummaryCsv,
  VisitsCsv,
  SuuntoLog,
  Health,
}

/// <summary>
/// Where a workout source comes from: the recording device's own file (a FIT file of a watch, a Suunto log), a
/// recording another app wrote from it (GPX, TCX, a FIT file of a converter), a workout record of Minnex Health with
/// the device's own numbers, or a summary without samples (a life-logging app's CSV).
/// </summary>
public enum SourceOrigin
{
  Device,
  Converted,
  Record,
  Summary,
}

/// <summary>How the UTC offset of a source was found, from the least to the most certain.</summary>
public enum OffsetSource
{
  /// <summary>The time zone the import works out for the route's first position, else the import's own zone.</summary>
  Estimated,

  /// <summary>The time zone the file names for the workout.</summary>
  Named,

  /// <summary>The local time the file records beside UTC (a FIT activity's local timestamp).</summary>
  Recorded,
}

/// <summary>
/// One recorded point of a track file. Any value the file did not give is null. <see cref="Segment"/> numbers the
/// file's track segments: the recording was paused between two segments, so no distance lies between them.
/// </summary>
public readonly record struct TrackPoint(
    DateTime? Utc,
    double? Latitude,
    double? Longitude,
    double? Elevation,
    int? HeartRate,
    double? RecordedDistance,
    int Segment = 0)
{
  /// <summary>A position that counts: both coordinates, and not exactly 0, 0.</summary>
  public bool HasPosition => Latitude is { } latitude && Longitude is { } longitude && !(latitude == 0 && longitude == 0);
}

/// <summary>
/// The totals a file states for its whole session; the first value of each field in the file wins. Distances and
/// heights are metres, energy kcal.
/// </summary>
public sealed record TrackSessionTotals(
    DateTime? StartUtc = null,
    double? TotalDistance = null,
    double? ElapsedSeconds = null,
    double? TotalAscent = null,
    int? AverageHeartRate = null,
    int? MaximumHeartRate = null,
    double? EnergyKcal = null,
    double? TotalDescent = null);

/// <summary>
/// What a track file says, before any numbers are worked out. <see cref="Name"/> is the export's own name
/// (never the file-name fallback); <see cref="SportText"/> is the file's sport or type field as free text, and
/// <see cref="Sport"/> the sport a structured field of the file names (<see cref="WorkoutSports"/>);
/// <see cref="Creator"/> is the writing app or device when the format records one. A file that states both
/// <see cref="StatedStartUtc"/> and <see cref="StatedEndUtc"/> (a workout record rather than a recording) gives
/// the workout's span itself. <see cref="Identity"/> carries what identifies the recording beyond its bytes.
/// </summary>
public sealed record ParsedTrack(
    TrackFormat Format,
    string? Name,
    string? SportText,
    IReadOnlyList<TrackPoint> Points,
    DateTime? StatedStartUtc = null,
    double? LapDistance = null,
    TrackSessionTotals? Session = null,
    string? Creator = null,
    DateTime? StatedEndUtc = null)
{
  /// <summary>The sport a structured field of the file names; null when it names none (or only "other").</summary>
  public string? Sport { get; init; }

  /// <summary>Whether the file says the workout was indoors (true), outdoors (false), or nothing (null).</summary>
  public bool? Indoor { get; init; }

  /// <summary>Where the file comes from, when the file itself says more than its format (a FIT file's maker).</summary>
  public SourceOrigin? Origin { get; init; }

  /// <summary>
  /// Whether the file records an activity; false for a file of a workout format that holds something else (a FIT
  /// file of a watch's daily monitoring, sleep or settings).
  /// </summary>
  public bool RecordsActivity { get; init; } = true;

  /// <summary>
  /// Whether the file's times are local wall-clock times without any UTC time beside them: the import converts them
  /// with the offset of its zone at the start.
  /// </summary>
  public bool LocalClock { get; init; }

  /// <summary>The same track with every time moved by <paramref name="shift"/>.</summary>
  public ParsedTrack Shifted(TimeSpan shift) => this with
  {
    Points = Points.Select(point => point with { Utc = point.Utc + shift }).ToArray(),
    StatedStartUtc = StatedStartUtc + shift,
    StatedEndUtc = StatedEndUtc + shift,
    Session = Session is null ? null : Session with { StartUtc = Session.StartUtc + shift },
  };

  public TrackIdentity Identity { get; init; } = TrackIdentity.None;
}

/// <summary>
/// What identifies a recording beyond its bytes: the ids other exports of the same workout carry
/// (<c>&lt;kind&gt;:&lt;id&gt;</c>, such as <c>health:&lt;workout id&gt;</c> or <c>garmin:&lt;activity id&gt;</c>), the
/// recording device (manufacturer and serial number) with its own id of the recording, the UTC offset of the local
/// time the file records, and whether the name is one the user wrote.
/// </summary>
public sealed record TrackIdentity(
    IReadOnlyList<string> ExternalIds,
    string? Device = null,
    string? Recording = null,
    int? RecordedOffsetMinutes = null,
    bool NameAuthored = false)
{
  public static TrackIdentity None { get; } = new([]);
}
