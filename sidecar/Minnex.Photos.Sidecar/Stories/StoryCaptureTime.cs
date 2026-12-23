namespace Minnex.Photos.Sidecar.Stories;

/// <summary>How exactly an effective capture time is known.</summary>
public enum CapturePrecision
{
  Unknown,
  Datetime,
  Date,
  Month,
  Season,
  Year,
  Range,
  About,
}

/// <summary>Where an effective capture time came from.</summary>
public enum CaptureSource
{
  None,
  User,
  Camera,
  Copy,
  FileName,
  Folder,
  FileDate,
}

/// <summary>
/// The effective capture time of a minnex item as the time and place stories read it: the local wall-clock
/// time (no zone; for a rough date the representative moment, never shown), its precision, its source, and
/// the offset from UTC in minutes when the files recorded one or the time zone of its place gives it.
/// <see cref="UtcClock"/> marks a moment written in UTC whose place has no known zone: its clock is the UTC
/// clock (offset 0) until a zone for a place it is given (such as its weather location) turns it local.
/// </summary>
public readonly record struct StoryCaptureTime(DateTime? Local, CapturePrecision Precision, CaptureSource Source, int? OffsetMinutes = null, bool UtcClock = false)
{
  private const long StandInFractionTicks = 7_770_000;

  public static StoryCaptureTime None => new(null, CapturePrecision.Unknown, CaptureSource.None);

  /// <summary>
  /// A moment read in the time zone of its place: on the UTC clock it becomes the zone's wall-clock time
  /// (<see cref="InZone"/>); a wall clock without an offset takes the zone's offset at it. A day, a rough date,
  /// a written offset and no zone leave it as it is.
  /// </summary>
  public StoryCaptureTime WithZone(string? zone)
  {
    if (zone is null || Precision != CapturePrecision.Datetime || Local is not { } local)
    {
      return this;
    }

    return UtcClock ? InZone(zone) : OffsetMinutes is null ? this with { OffsetMinutes = CaptureTimeZones.OffsetOfLocal(zone, local) } : this;
  }

  /// <summary>A moment on the UTC clock read in a time zone: its wall-clock time there, with the zone's offset; unchanged otherwise.</summary>
  public StoryCaptureTime InZone(string? zone)
  {
    if (!UtcClock || Local is not { } utc || StoryTimeZones.OffsetMinutes(zone, utc) is not { } offset)
    {
      return this;
    }

    return this with { Local = DateTime.SpecifyKind(utc.AddMinutes(offset), DateTimeKind.Unspecified), OffsetMinutes = offset, UtcClock = false };
  }

  public static StoryCaptureTime At(DateTime local, CaptureSource source = CaptureSource.Camera, int? offsetMinutes = null) =>
      new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), CapturePrecision.Datetime, source, offsetMinutes);

  public static StoryCaptureTime OnDate(DateOnly date, CaptureSource source = CaptureSource.User) =>
      new(date.ToDateTime(TimeOnly.MinValue), CapturePrecision.Date, source);

  /// <summary>
  /// A capture time with a real hour: precision <c>datetime</c>, not from file-system times, and not a stand-in
  /// time. A time the user set, or one taken from a look-alike copy, is always real, even at midnight.
  /// </summary>
  public bool IsReal =>
      Local is { } local
      && Precision == CapturePrecision.Datetime
      && Source != CaptureSource.FileDate
      && (Source is CaptureSource.User or CaptureSource.Copy || !IsStandIn(local));

  /// <summary>
  /// A time of day that orders the item within its day: precision <c>datetime</c> and not a stand-in time (a time the
  /// user set or a copy's camera time always counts). Unlike <see cref="IsReal"/>, a file-system time counts.
  /// </summary>
  public bool HasTimeOfDay =>
      Local is { } local
      && Precision == CapturePrecision.Datetime
      && (Source is CaptureSource.User or CaptureSource.Copy || !IsStandIn(local));

  /// <summary>An exact or date-only time: it has a calendar day of its own.</summary>
  public bool HasDay => Local is not null && Precision is CapturePrecision.Datetime or CapturePrecision.Date;

  /// <summary>Only a month, season, year, span of years or "around" a year is known.</summary>
  public bool IsRough => Local is not null && Precision is CapturePrecision.Month or CapturePrecision.Season
      or CapturePrecision.Year or CapturePrecision.Range or CapturePrecision.About;

  /// <summary>The calendar day of an exact or date-only time; null for rough and undated items.</summary>
  public DateOnly? Day => HasDay ? DateOnly.FromDateTime(Local!.Value) : null;

  /// <summary>
  /// Exports write 16:00:00 (also 16:00:00.777 from an old cleaning tool) and midnight to the second, with no
  /// real fraction, when they had no time: such a time is date-only evidence.
  /// </summary>
  public static bool IsStandIn(DateTime local)
  {
    var fraction = local.TimeOfDay.Ticks % TimeSpan.TicksPerSecond;
    var second = local.TimeOfDay.Ticks - fraction;
    if (second == TimeSpan.FromHours(16).Ticks)
    {
      return fraction is 0 or StandInFractionTicks;
    }

    return second == 0 && fraction == 0;
  }
}
