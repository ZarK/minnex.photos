namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The numbers of one workout source, worked out once when its file is read. Distances and heights are whole
/// metres, speeds metres per second; a number the source cannot give is null. <see cref="RouteDistanceMetres"/> and
/// <see cref="RouteAscentMetres"/> are worked out from the route alone, whatever the file states;
/// <see cref="HeartRateSamples"/> summarises the heart-rate readings of its points.
/// </summary>
public sealed record WorkoutNumbers(
    string Sport,
    DateTime StartUtc,
    DateTime EndUtc,
    int DurationSeconds,
    int DistanceMetres,
    int? AscentMetres,
    int? DescentMetres,
    int? MovingSeconds,
    double? BestSpeedMetresPerSecond,
    int? GroundLowMetres,
    int? GroundHighMetres,
    int? HeartRateAverage,
    int? HeartRateMaximum,
    int PointCount,
    IReadOnlyList<RoutePoint> FullRoute,
    IReadOnlyList<RoutePoint> SimplifiedRoute,
    int? RouteDistanceMetres = null,
    int? RouteAscentMetres = null,
    HeartRateSamples? HeartRateSamples = null)
{
  public bool HasRoute => FullRoute.Count >= 2;

  /// <summary>Whether any route point carries a heart rate, or the source states one.</summary>
  public bool HasHeartRate => HeartRateAverage is not null;
}

/// <summary>
/// The heart-rate readings of a source: how many seconds of its span they cover (steps of at most 30 s between
/// readings), their time-weighted mean, and their highest value after a 3-reading median, so a single spike is
/// not the maximum.
/// </summary>
public sealed record HeartRateSamples(int CoveredSeconds, int Average, int Maximum);

public static class WorkoutSummarizer
{
  /// <summary>Steps between two positions of this length or more are GPS jumps.</summary>
  public const double GpsJumpMetres = 2_000;

  /// <summary>A climb or a descent counts once it has gone this far from the last turning point.</summary>
  public const double HeightHysteresisMetres = 5;

  public const double MovingSpeedMetresPerSecond = 0.5;
  public const double LongestMovingStepSeconds = 120;
  public const double BestSpeedWindowSeconds = 30;
  public const double BestSpeedShortestWindowSeconds = 20;

  /// <summary>Speeds of this many metres per second or more are GPS jumps, not a skier.</summary>
  public const double FastestRealSpeed = 35;

  public const double SimplifyToleranceMetres = 12;
  public const int SimplifiedMaximumPoints = 600;

  /// <summary>Heart-rate readings further apart than this leave the time between them uncovered.</summary>
  public const double LongestHeartRateStepSeconds = 30;

  /// <summary>The sport from free texts (<see cref="WorkoutSports.FromText"/>).</summary>
  public static string SportOf(params string?[] texts) => WorkoutSports.FromText(texts);

  /// <summary>
  /// The sport of a parsed file and whether a structured value gave it: the file's own sport field, else the
  /// activity type an app wrote into the file name, else the patterns over the file's type text, its name and the
  /// file name.
  /// </summary>
  public static (string Sport, bool Structured) SportOf(ParsedTrack parsed, string fileStem)
  {
    ArgumentNullException.ThrowIfNull(parsed);
    ArgumentNullException.ThrowIfNull(fileStem);
    if (parsed.Sport is { } stated && stated != WorkoutSports.Other)
    {
      return (stated, true);
    }

    return WorkoutSports.FromFileName(fileStem) is { } named
        ? (named, true)
        : (WorkoutSports.FromText(parsed.SportText, parsed.Name, fileStem), false);
  }

  /// <summary>
  /// Works out the numbers and both route tiers of one parsed source. <paramref name="fileStem"/> is the file
  /// name without its extension, one of the sport texts. Returns null when the source has no time at all.
  /// </summary>
  /// <remarks>
  /// A recording starts and ends with its earliest and latest timed point; steps between track segments (a paused
  /// recording) add no distance. A workout record that states its own
  /// start and end keeps them, since its route may start late or stop early (a GPS fix found after the start); the
  /// route's seconds then count from the stated start and may be below 0 for a point before it. Totals follow the
  /// rules of one workout of several sources (<see cref="WorkoutMerge"/>): a total the recorder states (a FIT
  /// session, a health store's workout) wins over the route, and the route over any other stated total (TCX laps,
  /// a service's summary).
  /// </remarks>
  public static WorkoutNumbers? Summarize(ParsedTrack parsed, string fileStem)
  {
    ArgumentNullException.ThrowIfNull(parsed);
    // Points in time order: a point a few seconds before the one listed before it is taken where its time says.
    var timed = parsed.Points.Where(point => point.Utc is not null).ToArray();
    if (timed.Where((point, index) => index > 0 && point.Utc < timed[index - 1].Utc).Any())
    {
      timed = [.. timed.OrderBy(point => point.Utc)];
    }

    var located = timed.Where(point => point.HasPosition).ToArray();
    var session = parsed.Session;
    var statedSpan = parsed.StatedStartUtc is { } statedStart && parsed.StatedEndUtc is { } statedEnd && statedEnd >= statedStart;
    var start = statedSpan ? parsed.StatedStartUtc : timed.Length > 0 ? timed.Min(point => point.Utc!.Value) : parsed.StatedStartUtc ?? session?.StartUtc;
    if (start is not { } startUtc)
    {
      return null;
    }

    var endUtc = statedSpan
        ? parsed.StatedEndUtc!.Value
        : timed.Length > 0 ? timed.Max(point => point.Utc!.Value) : startUtc.AddSeconds(session?.ElapsedSeconds ?? 0);

    var along = new double[located.Length];
    var routeDistance = 0.0;
    var moving = 0.0;
    for (var index = 1; index < located.Length; index++)
    {
      var step = StepMetres(located[index - 1], located[index]);
      var counted = step < GpsJumpMetres && located[index].Segment == located[index - 1].Segment ? step : 0;
      routeDistance += counted;
      along[index] = along[index - 1] + counted;
      var stepSeconds = (located[index].Utc!.Value - located[index - 1].Utc!.Value).TotalSeconds;
      if (stepSeconds > 0 && stepSeconds <= LongestMovingStepSeconds && counted / stepSeconds >= MovingSpeedMetresPerSecond)
      {
        moving += stepSeconds;
      }
    }

    var recorder = TrackFiles.StatesRecorderTotals(parsed.Format);
    var recorded = timed.Where(point => point.RecordedDistance is not null).Select(point => point.RecordedDistance!.Value).DefaultIfEmpty(0).Max();
    var otherStated = Math.Max(recorded, Math.Max(parsed.LapDistance ?? 0, session?.TotalDistance ?? 0));
    var distance = recorder && session?.TotalDistance is > 0 and { } stated
        ? stated
        : located.Length >= 2 && routeDistance > 0 ? routeDistance : otherStated;

    var heights = located.Where(point => point.Elevation is not null).Select(point => point.Elevation!.Value).ToArray();
    var routeAscent = Climb(heights, up: true);
    double? ascent = recorder && session?.TotalAscent is > 0 and { } statedAscent
        ? statedAscent
        : routeAscent ?? (session?.TotalAscent is > 0 and { } otherAscent ? otherAscent : null);
    double? descent = recorder && session?.TotalDescent is > 0 and { } statedDescent ? statedDescent : Climb(heights, up: false);

    var seconds = located.Select(point => (point.Utc!.Value - startUtc).TotalSeconds).ToArray();
    var best = 0.0;
    var back = 0;
    for (var index = 0; index < located.Length; index++)
    {
      while (back < index && seconds[index] - seconds[back] > BestSpeedWindowSeconds)
      {
        back++;
      }

      var window = seconds[index] - seconds[back];
      if (window >= BestSpeedShortestWindowSeconds)
      {
        var speed = (along[index] - along[back]) / window;
        if (speed < FastestRealSpeed)
        {
          best = Math.Max(best, speed);
        }
      }
    }

    var samples = Samples(timed);
    var durationSeconds = (int)Math.Round((endUtc - startUtc).TotalSeconds);
    var (heartRateAverage, heartRateMaximum) = HeartRate(samples, session?.AverageHeartRate, session?.MaximumHeartRate);

    var ranked = heights.Order().ToArray();
    int? groundLow = ranked.Length > 0 ? (int)Math.Round(ranked[(int)(ranked.Length * 0.02)]) : null;
    int? groundHigh = ranked.Length > 0 ? (int)Math.Round(ranked[ranked.Length > 1 ? (int)(ranked.Length * 0.98) - 1 : 0]) : null;

    var full = new RoutePoint[located.Length];
    for (var index = 0; index < located.Length; index++)
    {
      var point = located[index];
      full[index] = new RoutePoint(
          point.Latitude!.Value,
          point.Longitude!.Value,
          (int)Math.Round(seconds[index]),
          point.Elevation is { } height ? (int)Math.Round(height) : null,
          point.HeartRate is > 0 ? point.HeartRate : null,
          (int)Math.Round(along[index]));
    }

    var simplified = SimplifiedTier(located, seconds, along, timed, startUtc);

    return new WorkoutNumbers(
        SportOf(parsed, fileStem).Sport,
        startUtc,
        endUtc,
        durationSeconds,
        (int)Math.Round(distance),
        ascent is { } climbed ? (int)Math.Round(climbed) : null,
        descent is { } dropped ? (int)Math.Round(dropped) : null,
        located.Length > 0 ? (int)Math.Round(moving) : null,
        best > 0 ? Math.Round(best, 1) : null,
        groundLow,
        groundHigh,
        heartRateAverage,
        heartRateMaximum,
        timed.Length,
        full,
        simplified,
        located.Length >= 2 ? (int)Math.Round(routeDistance) : null,
        routeAscent is { } routeClimb ? (int)Math.Round(routeClimb) : null,
        samples);
  }

  /// <summary>
  /// The heart rate of one source: the average and maximum it states, else its readings' (a maximum the source
  /// does not state comes from its readings); none without either.
  /// </summary>
  public static (int? Average, int? Maximum) HeartRate(HeartRateSamples? samples, int? statedAverage, int? statedMaximum)
  {
    if (statedAverage is > 0)
    {
      return (statedAverage, statedMaximum is > 0 ? statedMaximum : samples?.Maximum);
    }

    return samples is null ? (null, statedMaximum is > 0 ? statedMaximum : null) : (samples.Average, samples.Maximum);
  }

  /// <summary>Whether heart-rate readings cover at least 80% of a span of this many seconds.</summary>
  public static bool CoversSpan(HeartRateSamples? samples, int durationSeconds) =>
      samples is not null && durationSeconds > 0 && samples.CoveredSeconds >= 0.8 * durationSeconds;

  /// <summary>
  /// The heart-rate readings of timed points in time order: the seconds they cover (a step of at most 30 s between
  /// two readings counts in full), the mean weighted by half the steps to the readings around each one (steps
  /// capped at 30 s), and the highest value of the readings after a median over each reading and its neighbours
  /// (the first and last reading count their own value twice). Null without readings.
  /// </summary>
  public static HeartRateSamples? Samples(IReadOnlyList<TrackPoint> timed)
  {
    ArgumentNullException.ThrowIfNull(timed);
    var readings = timed
        .Where(point => point.Utc is not null && point.HeartRate is > 0)
        .Select(point => (Utc: point.Utc!.Value, Beats: point.HeartRate!.Value))
        .OrderBy(reading => reading.Utc)
        .ToArray();
    if (readings.Length == 0)
    {
      return null;
    }

    var covered = 0.0;
    var weighted = 0.0;
    var weights = 0.0;
    for (var index = 0; index < readings.Length; index++)
    {
      var before = index > 0 ? (readings[index].Utc - readings[index - 1].Utc).TotalSeconds : 0;
      var after = index + 1 < readings.Length ? (readings[index + 1].Utc - readings[index].Utc).TotalSeconds : 0;
      if (index > 0 && before <= LongestHeartRateStepSeconds)
      {
        covered += before;
      }

      var weight = (Math.Min(before, LongestHeartRateStepSeconds) + Math.Min(after, LongestHeartRateStepSeconds)) / 2;
      weighted += weight * readings[index].Beats;
      weights += weight;
    }

    var average = weights > 0 ? weighted / weights : readings.Average(reading => reading.Beats);
    var maximum = 0;
    for (var index = 0; index < readings.Length; index++)
    {
      var previous = readings[Math.Max(0, index - 1)].Beats;
      var current = readings[index].Beats;
      var next = readings[Math.Min(readings.Length - 1, index + 1)].Beats;
      var median = Math.Max(Math.Min(previous, current), Math.Min(Math.Max(previous, current), next));
      maximum = Math.Max(maximum, median);
    }

    return new HeartRateSamples((int)Math.Round(covered), (int)Math.Round(average), maximum);
  }

  /// <summary>
  /// Walks the heights; a rise (or drop) counts once it is 5 m or more past the lowest (highest) point since the
  /// last counted step. None with fewer than two heights.
  /// </summary>
  public static double? Climb(IReadOnlyList<double> heights, bool up)
  {
    ArgumentNullException.ThrowIfNull(heights);
    if (heights.Count < 2)
    {
      return null;
    }

    var total = 0.0;
    var turn = heights[0];
    for (var index = 1; index < heights.Count; index++)
    {
      var height = heights[index];
      var gain = up ? height - turn : turn - height;
      if (gain < 0)
      {
        turn = height;
      }
      else if (gain >= HeightHysteresisMetres)
      {
        total += gain;
        turn = height;
      }
    }

    return total;
  }

  /// <summary>
  /// Douglas–Peucker on an equirectangular projection (x = longitude × 111,320 × cos of the first latitude,
  /// y = latitude × 110,540, in metres), keeping the first and last point; returns the indexes kept.
  /// </summary>
  public static List<int> Simplify(IReadOnlyList<GeoPoint> points, double toleranceMetres)
  {
    ArgumentNullException.ThrowIfNull(points);
    if (points.Count < 3)
    {
      return [.. Enumerable.Range(0, points.Count)];
    }

    var cosine = Math.Cos(points[0].Latitude * Math.PI / 180);
    var x = new double[points.Count];
    var y = new double[points.Count];
    for (var index = 0; index < points.Count; index++)
    {
      x[index] = points[index].Longitude * GeoMath.MetresPerDegreeLongitude * cosine;
      y[index] = points[index].Latitude * GeoMath.MetresPerDegreeLatitude;
    }

    var keep = new bool[points.Count];
    keep[0] = true;
    keep[^1] = true;
    var stack = new Stack<(int First, int Last)>();
    stack.Push((0, points.Count - 1));
    while (stack.Count > 0)
    {
      var (first, last) = stack.Pop();
      var dx = x[last] - x[first];
      var dy = y[last] - y[first];
      var length = Math.Sqrt((dx * dx) + (dy * dy));
      if (length == 0)
      {
        length = 1e-9;
      }

      var farthest = -1;
      var farthestDistance = toleranceMetres;
      for (var index = first + 1; index < last; index++)
      {
        var distance = Math.Abs((dy * (x[index] - x[first])) - (dx * (y[index] - y[first]))) / length;
        if (distance > farthestDistance)
        {
          farthest = index;
          farthestDistance = distance;
        }
      }

      if (farthest >= 0)
      {
        keep[farthest] = true;
        stack.Push((first, farthest));
        stack.Push((farthest, last));
      }
    }

    var kept = new List<int>();
    for (var index = 0; index < keep.Length; index++)
    {
      if (keep[index])
      {
        kept.Add(index);
      }
    }

    return kept;
  }

  /// <summary>Keeps every k-th of more than 600 points, k = ⌈n ÷ 600⌉, plus the last point.</summary>
  public static List<int> Thin(List<int> kept)
  {
    ArgumentNullException.ThrowIfNull(kept);
    if (kept.Count <= SimplifiedMaximumPoints)
    {
      return kept;
    }

    var step = (kept.Count + SimplifiedMaximumPoints - 1) / SimplifiedMaximumPoints;
    var thinned = new List<int>();
    for (var index = 0; index < kept.Count; index += step)
    {
      thinned.Add(kept[index]);
    }

    if (thinned[^1] != kept[^1])
    {
      thinned.Add(kept[^1]);
    }

    return thinned;
  }

  /// <summary>
  /// The simplified tier with the heart rate of a full tier that gained it: each kept point takes the average of
  /// the full tier's readings since the kept point before it; with none, the nearest reading within 30 s.
  /// </summary>
  public static RoutePoint[] WithHeartRate(IReadOnlyList<RoutePoint> simplified, IReadOnlyList<RoutePoint> full)
  {
    ArgumentNullException.ThrowIfNull(simplified);
    ArgumentNullException.ThrowIfNull(full);
    var readings = full.Where(point => point.HeartRate is not null).Select(point => (Seconds: (double)point.Seconds, Beats: point.HeartRate!.Value)).OrderBy(reading => reading.Seconds).ToArray();
    var route = new RoutePoint[simplified.Count];
    var next = 0;
    var previous = double.NegativeInfinity;
    for (var index = 0; index < simplified.Count; index++)
    {
      var at = (double)simplified[index].Seconds;
      route[index] = simplified[index] with { HeartRate = HeartRateAt(readings, at, previous, ref next) };
      previous = at;
    }

    return route;
  }

  private static int? HeartRateAt((double Seconds, int Beats)[] readings, double at, double previous, ref int next)
  {
    var sum = 0L;
    var count = 0;
    while (next < readings.Length && readings[next].Seconds <= at)
    {
      if (readings[next].Seconds > previous)
      {
        sum += readings[next].Beats;
        count++;
      }

      next++;
    }

    if (count > 0)
    {
      return (int)Math.Round((double)sum / count);
    }

    var nearest = -1;
    for (var candidate = Math.Max(0, next - 1); candidate <= Math.Min(readings.Length - 1, next); candidate++)
    {
      if (nearest < 0 || Math.Abs(readings[candidate].Seconds - at) < Math.Abs(readings[nearest].Seconds - at))
      {
        nearest = candidate;
      }
    }

    return nearest >= 0 && Math.Abs(readings[nearest].Seconds - at) <= 30 ? readings[nearest].Beats : null;
  }

  private static RoutePoint[] SimplifiedTier(TrackPoint[] located, double[] seconds, double[] along, TrackPoint[] timed, DateTime startUtc)
  {
    var positions = located.Select(point => new GeoPoint(point.Latitude!.Value, point.Longitude!.Value)).ToArray();
    var kept = Thin(Simplify(positions, SimplifyToleranceMetres));

    // The heart rate of a kept point: the average of the readings since the kept point before it; with none,
    // the nearest reading within 30 s.
    var readings = timed
        .Where(point => point.HeartRate is > 0)
        .Select(point => (Seconds: (point.Utc!.Value - startUtc).TotalSeconds, Beats: point.HeartRate!.Value))
        .OrderBy(reading => reading.Seconds)
        .ToArray();
    var route = new RoutePoint[kept.Count];
    var next = 0;
    var previous = double.NegativeInfinity;
    for (var index = 0; index < kept.Count; index++)
    {
      var source = kept[index];
      var at = seconds[source];
      var beats = HeartRateAt(readings, at, previous, ref next);
      previous = at;
      var point = located[source];
      route[index] = new RoutePoint(
          Math.Round(point.Latitude!.Value, 5),
          Math.Round(point.Longitude!.Value, 5),
          (int)Math.Round(at),
          point.Elevation is { } height ? (int)Math.Round(height) : null,
          beats,
          (int)Math.Round(along[source]));
    }

    return route;
  }

  private static double StepMetres(TrackPoint a, TrackPoint b) =>
      GeoMath.Metres(a.Latitude!.Value, a.Longitude!.Value, b.Latitude!.Value, b.Longitude!.Value);
}
