namespace Minnex.Photos.Sidecar.Stories;

/// <summary>A position the location history gives a moment, how far off it may be, and the minutes to the nearest position it came from.</summary>
public readonly record struct TimelinePlacement(GeoPoint Position, int ErrorMetres, int MinutesApart);

/// <summary>
/// The merged location history around the moments of a place inference: positions in time order and the offsets
/// from UTC in effect (Unix seconds).
/// <list type="bullet">
/// <item><see cref="Place"/>: the positions just before and after the moment, at most 10 minutes and 2 km apart,
/// give a position between them; it may be off by the accuracy plus the speed between them times the time to the
/// nearer one, which must be 250 m or less.</item>
/// <item><see cref="PlaceCoarse"/>: the nearest position within 30 minutes where the history shows the person
/// staying: its accuracy plus the speed on the way toward the moment times the time to it must be 1 km or less.</item>
/// <item><see cref="SolveOffset"/>: a wall-clock time without an offset is read at the offset of the day's zones
/// that agrees with itself: the offset the history was in at the UTC time that offset gives.</item>
/// </list>
/// </summary>
public sealed class TimelineWindow
{
  public const int BracketSeconds = 600;
  public const int BracketMetres = 2_000;
  public const int ErrorLimitMetres = 250;
  public const int CoarseSeconds = 1_800;
  public const int CoarseErrorLimitMetres = 1_000;

  /// <summary>How far on either side of a wall-clock time an offset can lie.</summary>
  private const long OffsetReachSeconds = 15 * 3600;

  private readonly LocationPoint[] points;
  private readonly long[] times;
  private readonly UtcOffsetChange[] offsets;

  public TimelineWindow(IEnumerable<LocationPoint> points, IEnumerable<UtcOffsetChange> offsets)
  {
    ArgumentNullException.ThrowIfNull(points);
    ArgumentNullException.ThrowIfNull(offsets);
    this.points = points.OrderBy(point => point.Utc).ToArray();
    times = this.points.Select(point => point.Utc).ToArray();
    this.offsets = offsets.OrderBy(change => change.Utc).ToArray();
  }

  public static TimelineWindow Empty { get; } = new([], []);

  public int Count => points.Length;

  /// <summary>The offset in effect at a UTC time: the last change at or before it; null before the first or without any.</summary>
  public int? OffsetAt(long utc)
  {
    int? found = null;
    var low = 0;
    var high = offsets.Length - 1;
    while (low <= high)
    {
      var middle = (low + high) >> 1;
      if (offsets[middle].Utc <= utc)
      {
        found = offsets[middle].Minutes;
        low = middle + 1;
      }
      else
      {
        high = middle - 1;
      }
    }

    return found;
  }

  /// <summary>
  /// The offset to read a wall-clock time (as seconds since 1970 on that clock) at: of the offsets the history holds
  /// within 15 hours of it, the one that is also the offset at the UTC time it gives. Null when none or more than
  /// one agree (the hour a clock repeats or skips when the history crossed zones).
  /// </summary>
  public int? SolveOffset(long localSeconds)
  {
    if (offsets.Length == 0)
    {
      return null;
    }

    int? solved = null;
    var candidates = new HashSet<int>();
    for (var index = 0; index < offsets.Length; index++)
    {
      var next = index + 1 < offsets.Length ? offsets[index + 1].Utc : long.MaxValue;
      if (offsets[index].Utc <= localSeconds + OffsetReachSeconds && next > localSeconds - OffsetReachSeconds)
      {
        candidates.Add(offsets[index].Minutes);
      }
    }

    foreach (var minutes in candidates)
    {
      if (OffsetAt(localSeconds - (minutes * 60L)) != minutes)
      {
        continue;
      }

      if (solved is not null)
      {
        return null;
      }

      solved = minutes;
    }

    return solved;
  }

  /// <summary>The position between the ones bracketing a UTC time, when they are close enough in time and space.</summary>
  public TimelinePlacement? Place(long utc)
  {
    if (points.Length == 0)
    {
      return null;
    }

    var after = PlaceInTime.LowerBound(times, utc);
    if (after < points.Length && times[after] == utc)
    {
      var exact = points[after];
      var error = Accuracy(exact);
      return error <= ErrorLimitMetres ? new TimelinePlacement(exact.Position, error, 0) : null;
    }

    if (after == 0 || after >= points.Length)
    {
      return null;
    }

    var before = points[after - 1];
    var next = points[after];
    var gap = next.Utc - before.Utc;
    var distance = GeoMath.Metres(before.Position, next.Position);
    if (gap > BracketSeconds || distance > BracketMetres)
    {
      return null;
    }

    var nearer = Math.Min(utc - before.Utc, next.Utc - utc);
    var speed = distance / Math.Max(1, gap);
    var errorMetres = (int)Math.Round(Math.Max(Accuracy(before), Accuracy(next)) + (speed * nearer));
    if (errorMetres > ErrorLimitMetres)
    {
      return null;
    }

    var fraction = (utc - before.Utc) / (double)gap;
    var position = new GeoPoint(
        Math.Round(before.Latitude + ((next.Latitude - before.Latitude) * fraction), 7),
        Math.Round(before.Longitude + ((next.Longitude - before.Longitude) * fraction), 7));
    return new TimelinePlacement(position, errorMetres, (int)GeoMath.RoundHalfUp(nearer / 60.0));
  }

  /// <summary>The nearest position within 30 minutes where the history shows the person staying.</summary>
  public TimelinePlacement? PlaceCoarse(long utc)
  {
    if (points.Length == 0)
    {
      return null;
    }

    var after = PlaceInTime.LowerBound(times, utc);
    var nearest = -1;
    foreach (var candidate in new[] { after - 1, after })
    {
      if (candidate >= 0 && candidate < points.Length && (nearest < 0 || Math.Abs(times[candidate] - utc) < Math.Abs(times[nearest] - utc)))
      {
        nearest = candidate;
      }
    }

    if (nearest < 0 || Math.Abs(times[nearest] - utc) > CoarseSeconds)
    {
      return null;
    }

    // The speed on the way from the nearest position toward the moment, else the way it came.
    var toward = utc >= times[nearest] ? nearest + 1 : nearest - 1;
    if (toward < 0 || toward >= points.Length)
    {
      toward = utc >= times[nearest] ? nearest - 1 : nearest + 1;
    }

    if (toward < 0 || toward >= points.Length)
    {
      return null;
    }

    var point = points[nearest];
    var speed = GeoMath.Metres(point.Position, points[toward].Position) / Math.Max(1, Math.Abs(times[toward] - times[nearest]));
    var apart = Math.Abs(times[nearest] - utc);
    var error = (int)Math.Round(Accuracy(point) + (speed * apart));
    return error <= CoarseErrorLimitMetres ? new TimelinePlacement(point.Position, error, (int)GeoMath.RoundHalfUp(apart / 60.0)) : null;
  }

  private static int Accuracy(LocationPoint point) => point.AccuracyMetres > 0 ? point.AccuracyMetres : TimelineMerge.UnknownAccuracyMetres;
}
