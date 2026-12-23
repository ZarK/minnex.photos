using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The positions of one location source read for a merge, with the offsets from UTC its chunks state.</summary>
public sealed record SourcePoints(string SourceId, string Format, IReadOnlyList<LocationPoint> Points, IReadOnlyList<UtcOffsetChange> Offsets);

/// <summary>A visit as the merge reads it: a row of a track file (no source id) or of a location source.</summary>
public sealed record TimelineVisit(
    string Id,
    string? SourceId,
    string? Name,
    string? Kind,
    DateTime ArrivalUtc,
    DateTime DepartureUtc,
    int? OffsetMinutes,
    string? ZoneName,
    GeoPoint Position,
    int? AccuracyMetres,
    int? RadiusMetres,
    string? PlaceKey,
    string? SemanticType,
    bool UserConfirmed,
    string SourceApp);

/// <summary>A workout as the merge reads it: its span, when it last changed, and its route in UTC.</summary>
public sealed record TimelineWorkout(string Id, DateTime StartUtc, DateTime EndUtc, string UpdatedAt, IReadOnlyList<LocationPoint> Route);

/// <summary>A move of a source that starts on the day merged, as the merge links it.</summary>
public sealed record TimelineMove(string Id, DateTime StartUtc, DateTime EndUtc, string? FromVisitId, string? ToVisitId, GeoPoint? Start, GeoPoint? End);

/// <summary>What the merge of one UTC day reads: the positions of the day and 12 hours around it, and the visits, workouts and moves around it.</summary>
public sealed record TimelineDayInputs(
    DateOnly Day,
    IReadOnlyList<SourcePoints> Sources,
    IReadOnlyList<TimelineVisit> Visits,
    IReadOnlyList<TimelineWorkout> Workouts,
    IReadOnlyList<TimelineMove> Moves);

/// <summary>A stay the merge made: from the visits that describe it, or found from positions alone.</summary>
public sealed record MergedStay(
    string Id,
    DateOnly OwnerDay,
    DateTime ArrivalUtc,
    DateTime DepartureUtc,
    GeoPoint Position,
    int? AccuracyMetres,
    int? RadiusMetres,
    string? Name,
    string? NameSource,
    string? VisitId,
    string? Kind,
    string? SemanticType,
    string? PlaceKey,
    int? OffsetMinutes,
    string? ZoneName,
    IReadOnlyList<string> Sources,
    bool FoundFromPositions);

/// <summary>The stays a move leaves and reaches, and the workout it overlaps by half or more.</summary>
public sealed record MoveLinks(string MoveId, string? FromStayId, string? ToStayId, string? ActivityId);

/// <summary>The merge of one UTC day.</summary>
public sealed record TimelineDay(
    DateOnly Day,
    IReadOnlyList<LocationPoint> Points,
    Box? Box,
    int TravelledMetres,
    IReadOnlyList<UtcOffsetChange> Offsets,
    IReadOnlyDictionary<string, int> SourcePoints,
    string WorkoutSignature,
    IReadOnlyList<MergedStay> Stays,
    IReadOnlyDictionary<string, string> VisitStays,
    IReadOnlyList<MoveLinks> Moves)
{
  /// <summary>Whether the day holds anything: positions, or stays it writes.</summary>
  public bool IsEmpty => Points.Count == 0 && Stays.Count == 0;

  /// <summary>A signature of what the day holds, so a merge that changed nothing places no photo again.</summary>
  public string Content()
  {
    var text = new StringBuilder();
    foreach (var point in Points)
    {
      text.Append(point.Utc).Append(',').Append(point.LatitudeE7).Append(',').Append(point.LongitudeE7).Append(',').Append(point.AccuracyMetres).Append(';');
    }

    foreach (var offset in Offsets)
    {
      text.Append('o').Append(offset.Utc).Append(',').Append(offset.Minutes).Append(';');
    }

    foreach (var stay in Stays)
    {
      text.Append(stay.Id).Append(',').Append(StoryTimes.Utc(stay.ArrivalUtc)).Append(',').Append(StoryTimes.Utc(stay.DepartureUtc)).Append(',')
          .Append(stay.Position.Latitude.ToString("R", CultureInfo.InvariantCulture)).Append(',')
          .Append(stay.Position.Longitude.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(stay.AccuracyMetres).Append(',').Append(stay.Name).Append(';');
    }

    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 16));
  }
}

/// <summary>
/// The merge of one UTC day of the location history (<c>merge_timeline</c>), a pure function of the positions,
/// visits, workouts and moves around the day:
/// <list type="number">
/// <item>Clean each source: no (0, 0), no position rougher than 2 km, no spike faster than 300 m/s from both
/// neighbours, one position per second.</item>
/// <item>Per 5-minute slice keep the positions of the best source: a dedicated logger's fixes, then a phone's raw
/// GPS, then its Wi-Fi and cell fixes (and any fix rougher than 200 m), then an app's path points; lower sources
/// fill only slices the better ones leave empty.</item>
/// <item>Within a workout's span (60 s either side) its route is the timeline; other positions fill only gaps of
/// more than 2 minutes in the route.</item>
/// <item>Visits of every source become stays: the same stay when they overlap by half of the shorter or both ends
/// lie within 15 minutes, and their positions lie within the larger of 150 m and their two accuracies. The
/// most precise visit gives position, times and zone; a name the user gave comes first. A workout route that
/// leaves the stay clips its end (an app notices a departure minutes late). A stay is written by the day its
/// first visit arrives on.</item>
/// <item>Outside those stays, positions within 100 m of each other for 5 minutes or more are a stay found from
/// positions, cut at the day's ends.</item>
/// <item>Each move starting on the day is joined to the stays it leaves and reaches, and to the workout it
/// overlaps by half or more.</item>
/// <item>The offsets from UTC of the day: what the sources state, else a visit's, else the zone at the
/// position.</item>
/// </list>
/// </summary>
public static class TimelineMerge
{
  public const int SliceSeconds = 300;
  public const int RoughestAccuracyMetres = 2_000;
  public const int CoarseAccuracyMetres = 200;
  public const double SpikeMetresPerSecond = 300;
  public const int WorkoutGraceSeconds = 60;
  public const int RouteGapSeconds = 120;
  public const int StayMatchMinutes = 15;
  public const int StayMatchMetres = 150;
  public const int FoundStayMetres = 100;
  public const int FoundStaySeconds = 300;
  public const int MoveStayMinutes = 30;

  /// <summary>Positions this long before and after the day are read for its slices, stays and moves.</summary>
  public const int ContextSeconds = 12 * 3600;

  /// <summary>An accuracy of an unknown position when one is needed, as for a GPS fix.</summary>
  public const int UnknownAccuracyMetres = 30;

  private static readonly HashSet<string> LoggerFormats = new(StringComparer.Ordinal)
  {
    "owntracks", "gpslogger_csv", "geojson", "gpx_log", "fit_log", "arc_export", "arc_timeline",
  };

  /// <param name="offsetAt">The offset in minutes at a position and time (Unix seconds) where no source states one.</param>
  public static TimelineDay Merge(TimelineDayInputs inputs, Func<GeoPoint, long, int?> offsetAt)
  {
    ArgumentNullException.ThrowIfNull(inputs);
    ArgumentNullException.ThrowIfNull(offsetAt);
    var dayStart = LocationFiles.StartOf(inputs.Day);
    var dayEnd = dayStart + 86_400;
    var windowStart = dayStart - ContextSeconds;
    var windowEnd = dayEnd + ContextSeconds;

    var merged = MergePoints(inputs, windowStart, windowEnd);
    var dayPoints = merged.Where(point => point.Point.Utc >= dayStart && point.Point.Utc < dayEnd).ToArray();
    var points = dayPoints.Select(point => point.Point).ToArray();
    var sourcePoints = dayPoints.GroupBy(point => point.SourceId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    var clusters = Clusters(inputs.Visits);
    var visitStays = new Dictionary<string, string>(StringComparer.Ordinal);
    var stays = new List<MergedStay>();
    var allStays = new List<MergedStay>();
    foreach (var cluster in clusters)
    {
      var stay = StayOf(cluster, inputs.Workouts);
      allStays.Add(stay);
      if (stay.OwnerDay == inputs.Day)
      {
        stays.Add(stay);
        foreach (var member in cluster)
        {
          visitStays[member.Id] = stay.Id;
        }
      }
    }

    var offsets = Offsets(dayPoints, inputs, dayStart, dayEnd, offsetAt);
    var found = FoundStays(merged, clusters, inputs.Day, dayStart, dayEnd, offsets, offsetAt);
    stays.AddRange(found);
    allStays.AddRange(found);
    var moves = inputs.Moves
        .Where(move => move.StartUtc >= LocationFiles.FromUnixSeconds(dayStart) && move.StartUtc < LocationFiles.FromUnixSeconds(dayEnd))
        .Select(move => Links(move, allStays, clusters, inputs.Workouts))
        .ToArray();
    return new TimelineDay(
        inputs.Day,
        points,
        points.Length > 0 ? Box.Of(points) : null,
        Travelled(points),
        offsets,
        sourcePoints,
        WorkoutSignature(inputs.Workouts, dayStart, dayEnd),
        stays.OrderBy(stay => stay.ArrivalUtc).ThenBy(stay => stay.Id, StringComparer.Ordinal).ToArray(),
        visitStays,
        moves);
  }

  /// <summary>The signature of the workouts that overlap a day (60 s either side): their ids and when they changed.</summary>
  public static string WorkoutSignature(IEnumerable<TimelineWorkout> workouts, long dayStart, long dayEnd)
  {
    var from = LocationFiles.FromUnixSeconds(dayStart - WorkoutGraceSeconds);
    var to = LocationFiles.FromUnixSeconds(dayEnd + WorkoutGraceSeconds);
    var parts = workouts
        .Where(workout => workout.StartUtc < to && workout.EndUtc > from)
        .Select(workout => workout.Id + "@" + workout.UpdatedAt)
        .Order(StringComparer.Ordinal)
        .ToArray();
    return parts.Length == 0 ? string.Empty : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))).AsSpan(0, 16));
  }

  /// <summary>A merged position with the source and rank it came from.</summary>
  internal readonly record struct Ranked(LocationPoint Point, string SourceId, int Class);

  /// <summary>
  /// The rank of a position: 0 a workout route, 1 a dedicated logger's fix, 2 a phone's raw GPS fix, 3 a Wi-Fi,
  /// cell or unknown fix and any fix rougher than 200 m, 4 a point of an app's path.
  /// </summary>
  internal static int ClassOf(string format, LocationPoint point)
  {
    if (point.Kind == LocationPointKind.Route)
    {
      return 0;
    }

    if (point.Kind == LocationPointKind.Path)
    {
      return 4;
    }

    var coarse = point.AccuracyMetres > CoarseAccuracyMetres || point.Kind is LocationPointKind.Wifi or LocationPointKind.Cell;
    if (LoggerFormats.Contains(format))
    {
      return coarse ? 3 : 1;
    }

    return !coarse && point.Kind is LocationPointKind.Gps or LocationPointKind.Edit ? 2 : 3;
  }

  internal static List<Ranked> MergePoints(TimelineDayInputs inputs, long windowStart, long windowEnd)
  {
    var ranked = new List<Ranked>();
    foreach (var source in inputs.Sources)
    {
      foreach (var point in Clean(source.Points.Where(point => point.Utc >= windowStart && point.Utc < windowEnd)))
      {
        ranked.Add(new Ranked(point, source.SourceId, ClassOf(source.Format, point)));
      }
    }

    ranked.Sort(static (a, b) => a.Point.Utc != b.Point.Utc ? a.Point.Utc.CompareTo(b.Point.Utc) : a.Class.CompareTo(b.Class));

    // Per 5-minute slice, the positions of the best stream (a source's positions of one rank).
    var selected = new List<Ranked>(ranked.Count);
    var index = 0;
    while (index < ranked.Count)
    {
      var slice = (ranked[index].Point.Utc - windowStart) / SliceSeconds;
      var end = index;
      while (end < ranked.Count && (ranked[end].Point.Utc - windowStart) / SliceSeconds == slice)
      {
        end++;
      }

      (string SourceId, int Class) best = default;
      var bestCount = -1;
      foreach (var stream in ranked.GetRange(index, end - index).GroupBy(entry => (entry.SourceId, entry.Class)))
      {
        var count = stream.Count();
        if (bestCount < 0 || stream.Key.Class < best.Class
            || (stream.Key.Class == best.Class && (count > bestCount || (count == bestCount && string.CompareOrdinal(stream.Key.SourceId, best.SourceId) < 0))))
        {
          best = stream.Key;
          bestCount = count;
        }
      }

      for (var at = index; at < end; at++)
      {
        if (ranked[at].SourceId == best.SourceId && ranked[at].Class == best.Class)
        {
          selected.Add(ranked[at]);
        }
      }

      index = end;
    }

    // Within a workout's span its route is the timeline; other positions fill gaps of more than 2 minutes in it.
    foreach (var workout in inputs.Workouts.Where(workout => workout.Route.Count > 0))
    {
      var route = workout.Route.Where(point => point.Utc >= windowStart && point.Utc < windowEnd).OrderBy(point => point.Utc).ToArray();
      if (route.Length == 0)
      {
        continue;
      }

      var spanStart = LocationFiles.UnixSeconds(workout.StartUtc) - WorkoutGraceSeconds;
      var spanEnd = LocationFiles.UnixSeconds(workout.EndUtc) + WorkoutGraceSeconds;
      var times = route.Select(point => point.Utc).ToArray();
      selected.RemoveAll(entry => entry.Point.Utc >= spanStart && entry.Point.Utc <= spanEnd && Covered(times, entry.Point.Utc));
      selected.AddRange(route.Select(point => new Ranked(point with { Kind = LocationPointKind.Route }, "workout:" + workout.Id, 0)));
    }

    selected.Sort(static (a, b) => a.Point.Utc != b.Point.Utc ? a.Point.Utc.CompareTo(b.Point.Utc) : a.Class.CompareTo(b.Class));

    // One position per second across sources: a second position within the larger accuracy is the same fix.
    var result = new List<Ranked>(selected.Count);
    foreach (var entry in selected)
    {
      var same = false;
      for (var back = result.Count - 1; back >= 0 && result[back].Point.Utc == entry.Point.Utc; back--)
      {
        var limit = Math.Max(10, Math.Max(result[back].Point.AccuracyMetres, entry.Point.AccuracyMetres));
        if (GeoMath.Metres(result[back].Point.Position, entry.Point.Position) <= limit)
        {
          same = true;
          break;
        }
      }

      if (!same)
      {
        result.Add(entry);
      }
    }

    return result;
  }

  /// <summary>Whether a time lies between two route points no more than 2 minutes apart (or on a route point).</summary>
  private static bool Covered(long[] routeTimes, long utc)
  {
    var after = PlaceInTime.LowerBound(routeTimes, utc);
    if (after < routeTimes.Length && routeTimes[after] == utc)
    {
      return true;
    }

    return after > 0 && after < routeTimes.Length && routeTimes[after] - routeTimes[after - 1] <= RouteGapSeconds;
  }

  /// <summary>
  /// A source's positions in time order without (0, 0), positions rougher than 2 km, positions that jump away and
  /// back faster than 300 m/s, and second positions in one second (the more precise stays).
  /// </summary>
  internal static List<LocationPoint> Clean(IEnumerable<LocationPoint> points)
  {
    var sorted = points
        .Where(point => !(point.LatitudeE7 == 0 && point.LongitudeE7 == 0) && point.AccuracyMetres <= RoughestAccuracyMetres)
        .OrderBy(point => point.Utc)
        .ThenBy(point => point.AccuracyMetres == 0 ? int.MaxValue : point.AccuracyMetres)
        .ToList();
    var unique = new List<LocationPoint>(sorted.Count);
    foreach (var point in sorted)
    {
      if (unique.Count == 0 || unique[^1].Utc != point.Utc)
      {
        unique.Add(point);
      }
    }

    var kept = new List<LocationPoint>(unique.Count);
    for (var index = 0; index < unique.Count; index++)
    {
      if (kept.Count > 0 && index + 1 < unique.Count
          && Speed(kept[^1], unique[index]) > SpikeMetresPerSecond && Speed(unique[index], unique[index + 1]) > SpikeMetresPerSecond
          && Speed(kept[^1], unique[index + 1]) <= SpikeMetresPerSecond)
      {
        continue;
      }

      kept.Add(unique[index]);
    }

    return kept;
  }

  private static double Speed(LocationPoint from, LocationPoint to) =>
      GeoMath.Metres(from.Position, to.Position) / Math.Max(1, Math.Abs(to.Utc - from.Utc));

  /// <summary>Metres travelled: a position counts once it is farther from the last counted one than either one's accuracy (20 m at least), so standing still adds nothing.</summary>
  internal static int Travelled(IReadOnlyList<LocationPoint> points)
  {
    if (points.Count < 2)
    {
      return 0;
    }

    var anchor = points[0];
    var metres = 0.0;
    for (var index = 1; index < points.Count; index++)
    {
      var point = points[index];
      var distance = GeoMath.Metres(anchor.Position, point.Position);
      if (distance > Math.Max(20, Math.Max(anchor.AccuracyMetres, point.AccuracyMetres)))
      {
        metres += distance;
        anchor = point;
      }
    }

    return (int)Math.Round(metres);
  }

  /// <summary>
  /// Visits in stays: in arrival order each visit joins the first stay whose first visit it matches (overlap of
  /// half the shorter, or both ends within 15 minutes; positions within the larger of 150 m and both accuracies),
  /// else it starts a stay of its own.
  /// </summary>
  internal static List<List<TimelineVisit>> Clusters(IReadOnlyList<TimelineVisit> visits)
  {
    var clusters = new List<List<TimelineVisit>>();
    foreach (var visit in visits.OrderBy(visit => visit.ArrivalUtc).ThenBy(visit => visit.DepartureUtc).ThenBy(visit => visit.Id, StringComparer.Ordinal))
    {
      var joined = false;
      foreach (var cluster in clusters)
      {
        if (Matches(cluster[0], visit))
        {
          cluster.Add(visit);
          joined = true;
          break;
        }
      }

      if (!joined)
      {
        clusters.Add([visit]);
      }
    }

    return clusters;
  }

  internal static bool Matches(TimelineVisit anchor, TimelineVisit visit)
  {
    var limit = Math.Max(StayMatchMetres, (anchor.AccuracyMetres ?? 0) + (visit.AccuracyMetres ?? 0));
    if (GeoMath.Metres(anchor.Position, visit.Position) > limit)
    {
      return false;
    }

    var overlap = (Min(anchor.DepartureUtc, visit.DepartureUtc) - Max(anchor.ArrivalUtc, visit.ArrivalUtc)).TotalSeconds;
    var shorter = Math.Min((anchor.DepartureUtc - anchor.ArrivalUtc).TotalSeconds, (visit.DepartureUtc - visit.ArrivalUtc).TotalSeconds);
    if (overlap > 0 && overlap >= 0.5 * shorter)
    {
      return true;
    }

    return Math.Abs((anchor.ArrivalUtc - visit.ArrivalUtc).TotalMinutes) <= StayMatchMinutes
        && Math.Abs((anchor.DepartureUtc - visit.DepartureUtc).TotalMinutes) <= StayMatchMinutes;
  }

  /// <summary>The stay of a cluster of visits, its ends clipped where a workout route shows the person away.</summary>
  internal static MergedStay StayOf(List<TimelineVisit> cluster, IReadOnlyList<TimelineWorkout> workouts)
  {
    var anchor = cluster[0];
    // A visit that states no accuracy gives way to every visit that states one.
    var best = cluster
        .OrderBy(visit => visit.AccuracyMetres ?? int.MaxValue)
        .ThenBy(visit => visit.SourceId is null ? 1 : 0)
        .ThenBy(visit => visit.ArrivalUtc)
        .ThenBy(visit => visit.Id, StringComparer.Ordinal)
        .First();
    var named = cluster.Where(visit => visit.Name is not null)
        .OrderBy(visit => visit.UserConfirmed ? 0 : 1)
        .ThenBy(visit => visit == best ? 0 : 1)
        .ThenBy(visit => visit.AccuracyMetres ?? 0)
        .ThenBy(visit => visit.Id, StringComparer.Ordinal)
        .FirstOrDefault();
    var ordered = new[] { best }.Concat(cluster.Where(visit => visit != best)).ToArray();
    var radius = ordered.Select(visit => visit.RadiusMetres).FirstOrDefault(value => value is not null);
    var (arrival, departure) = Clip(best.ArrivalUtc, best.DepartureUtc, best.Position, Math.Max(100, Math.Max(best.AccuracyMetres ?? 0, radius ?? 0)), workouts);
    return new MergedStay(
        StayId("visit|" + anchor.Id),
        DateOnly.FromDateTime(anchor.ArrivalUtc),
        arrival,
        departure,
        best.Position,
        best.AccuracyMetres,
        radius,
        named?.Name,
        named is null ? null : named.UserConfirmed ? "user" : named.SourceApp,
        best.Id,
        ordered.Select(visit => visit.Kind).FirstOrDefault(value => value is not null),
        cluster.OrderBy(visit => visit.UserConfirmed ? 0 : 1).Select(visit => visit.SemanticType).FirstOrDefault(value => value is not null),
        ordered.Select(visit => visit.PlaceKey).FirstOrDefault(value => value is not null),
        ordered.Select(visit => visit.OffsetMinutes).FirstOrDefault(value => value is not null),
        ordered.Select(visit => visit.ZoneName).FirstOrDefault(value => value is not null),
        cluster.Select(visit => visit.Id).Order(StringComparer.Ordinal).ToArray(),
        FoundFromPositions: false);
  }

  /// <summary>
  /// Clips a stay by the routes of the workouts inside it: when a route is away (farther than the stay's reach)
  /// only in the stay's later half, the stay ended when the route left; when only in its earlier half, it began
  /// when the route came back.
  /// </summary>
  private static (DateTime Arrival, DateTime Departure) Clip(DateTime arrival, DateTime departure, GeoPoint position, int reachMetres, IReadOnlyList<TimelineWorkout> workouts)
  {
    var from = LocationFiles.UnixSeconds(arrival);
    var to = LocationFiles.UnixSeconds(departure);
    var middle = from + ((to - from) / 2);
    foreach (var workout in workouts)
    {
      var inside = workout.Route.Where(point => point.Utc > from && point.Utc < to).OrderBy(point => point.Utc).ToArray();
      var away = inside.Where(point => GeoMath.Metres(point.Position, position) > reachMetres).ToArray();
      if (away.Length == 0)
      {
        continue;
      }

      if (away[0].Utc > middle)
      {
        to = Math.Min(to, away[0].Utc);
      }
      else if (away[^1].Utc < middle && inside.FirstOrDefault(point => point.Utc > away[^1].Utc) is { Utc: > 0 } back)
      {
        from = Math.Max(from, back.Utc);
      }
    }

    return (LocationFiles.FromUnixSeconds(from), LocationFiles.FromUnixSeconds(Math.Max(from, to)));
  }

  internal static string StayId(string key) => "stay_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));

  /// <summary>
  /// Stays found from positions outside the visits' stays: positions within 100 m of a run's first one for 5
  /// minutes or more, at their mean position, cut at the day's ends.
  /// </summary>
  internal static List<MergedStay> FoundStays(List<Ranked> merged, List<List<TimelineVisit>> clusters, DateOnly day, long dayStart, long dayEnd, IReadOnlyList<UtcOffsetChange> offsets, Func<GeoPoint, long, int?> offsetAt)
  {
    var visited = clusters
        .Select(cluster => (From: LocationFiles.UnixSeconds(cluster.Min(visit => visit.ArrivalUtc)), To: LocationFiles.UnixSeconds(cluster.Max(visit => visit.DepartureUtc))))
        .ToArray();
    var points = merged.Where(entry => !visited.Any(span => entry.Point.Utc >= span.From && entry.Point.Utc <= span.To)).ToArray();
    var stays = new List<MergedStay>();
    var index = 0;
    while (index < points.Length)
    {
      var end = index + 1;
      while (end < points.Length && GeoMath.Metres(points[index].Point.Position, points[end].Point.Position) <= FoundStayMetres)
      {
        end++;
      }

      var first = points[index].Point.Utc;
      var last = points[end - 1].Point.Utc;
      if (last - first < FoundStaySeconds)
      {
        index++;
        continue;
      }

      var arrival = Math.Max(first, dayStart);
      var departure = Math.Min(last, dayEnd);
      if (arrival < departure)
      {
        var run = points.AsSpan(index, end - index).ToArray();
        var latitude = run.Average(entry => entry.Point.Latitude);
        var longitude = run.Average(entry => entry.Point.Longitude);
        var centre = new GeoPoint(Math.Round(latitude, 7), Math.Round(longitude, 7));
        var distances = run.Select(entry => GeoMath.Metres(centre, entry.Point.Position)).Order().ToArray();
        var accuracies = run.Where(entry => entry.Point.AccuracyMetres > 0).Select(entry => entry.Point.AccuracyMetres).Order().ToArray();
        var spread = distances[(int)Math.Floor(0.8 * (distances.Length - 1))];
        var accuracy = Math.Max(spread, accuracies.Length > 0 ? accuracies[accuracies.Length / 2] : UnknownAccuracyMetres);
        stays.Add(new MergedStay(
            StayId("positions|" + StoryTimes.Day(day) + "|" + arrival.ToString(CultureInfo.InvariantCulture)),
            day,
            LocationFiles.FromUnixSeconds(arrival),
            LocationFiles.FromUnixSeconds(departure),
            centre,
            (int)Math.Round(accuracy),
            (int)Math.Round(distances[^1]),
            null,
            null,
            null,
            null,
            null,
            null,
            OffsetOf(offsets, arrival) ?? offsetAt(centre, arrival),
            null,
            run.Select(entry => entry.SourceId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            FoundFromPositions: true));
      }

      index = end;
    }

    return stays;
  }

  /// <summary>The offset in effect at a time: the last change at or before it.</summary>
  public static int? OffsetOf(IReadOnlyList<UtcOffsetChange> changes, long utc)
  {
    int? found = null;
    foreach (var change in changes)
    {
      if (change.Utc > utc)
      {
        break;
      }

      found = change.Minutes;
    }

    return found;
  }

  /// <summary>
  /// The offsets from UTC through the day, where they change: at each position the offset its source stated,
  /// else a visit's that covers the time, else the zone's at the position (asked at most every 15 minutes or 20
  /// km). A day without positions takes its visits' offsets.
  /// </summary>
  internal static IReadOnlyList<UtcOffsetChange> Offsets(IReadOnlyList<Ranked> dayPoints, TimelineDayInputs inputs, long dayStart, long dayEnd, Func<GeoPoint, long, int?> offsetAt)
  {
    var stated = inputs.Sources.ToDictionary(source => source.SourceId, source => source.Offsets.OrderBy(change => change.Utc).ToArray(), StringComparer.Ordinal);
    var visits = inputs.Visits
        .Where(visit => visit.OffsetMinutes is not null)
        .Select(visit => (From: LocationFiles.UnixSeconds(visit.ArrivalUtc), To: LocationFiles.UnixSeconds(visit.DepartureUtc), Minutes: visit.OffsetMinutes!.Value))
        .OrderBy(visit => visit.From)
        .ToArray();
    var changes = new List<UtcOffsetChange>();
    void Add(long utc, int minutes)
    {
      if (changes.Count == 0 || changes[^1].Minutes != minutes)
      {
        changes.Add(new UtcOffsetChange(utc, minutes));
      }
    }

    long lastAsked = long.MinValue;
    GeoPoint lastPosition = default;
    int? lastZone = null;
    foreach (var entry in dayPoints)
    {
      var utc = entry.Point.Utc;
      int? minutes = stated.TryGetValue(entry.SourceId, out var sourceOffsets) ? OffsetOf(sourceOffsets, utc) : null;
      if (minutes is null)
      {
        foreach (var visit in visits)
        {
          if (visit.From > utc)
          {
            break;
          }

          if (utc <= visit.To)
          {
            minutes = visit.Minutes;
          }
        }
      }

      if (minutes is null)
      {
        if (lastZone is null || utc - lastAsked >= 900 || GeoMath.Metres(lastPosition, entry.Point.Position) > 20_000)
        {
          lastZone = offsetAt(entry.Point.Position, utc);
          lastAsked = utc;
          lastPosition = entry.Point.Position;
        }

        minutes = lastZone;
      }

      if (minutes is { } value)
      {
        Add(utc, value);
      }
    }

    if (dayPoints.Count == 0)
    {
      foreach (var visit in inputs.Visits.OrderBy(visit => visit.ArrivalUtc))
      {
        var from = Math.Max(dayStart, LocationFiles.UnixSeconds(visit.ArrivalUtc));
        if (from >= dayEnd || LocationFiles.UnixSeconds(visit.DepartureUtc) < dayStart)
        {
          continue;
        }

        if ((visit.OffsetMinutes ?? offsetAt(visit.Position, from)) is { } value)
        {
          Add(from, value);
        }
      }
    }

    // The first offset covers the day from its start.
    if (changes.Count > 0 && changes[0].Utc > dayStart)
    {
      changes[0] = changes[0] with { Utc = dayStart };
    }

    return changes;
  }

  private static MoveLinks Links(TimelineMove move, List<MergedStay> stays, List<List<TimelineVisit>> clusters, IReadOnlyList<TimelineWorkout> workouts)
  {
    string? StayOfVisit(string? visitId)
    {
      if (visitId is null)
      {
        return null;
      }

      foreach (var cluster in clusters)
      {
        if (cluster.Any(visit => visit.Id == visitId))
        {
          return StayId("visit|" + cluster[0].Id);
        }
      }

      return null;
    }

    string? Nearest(Func<MergedStay, DateTime> time, DateTime at, GeoPoint? position) => stays
        .Where(stay => Math.Abs((time(stay) - at).TotalMinutes) <= MoveStayMinutes
            && (position is not { } place || GeoMath.Metres(stay.Position, place) <= 1_000 + (stay.AccuracyMetres ?? 0)))
        .OrderBy(stay => Math.Abs((time(stay) - at).TotalSeconds))
        .ThenBy(stay => stay.Id, StringComparer.Ordinal)
        .Select(stay => stay.Id)
        .FirstOrDefault();

    var duration = (move.EndUtc - move.StartUtc).TotalSeconds;
    var activity = duration <= 0
        ? null
        : workouts
            .Select(workout => (workout.Id, Overlap: (Min(workout.EndUtc, move.EndUtc) - Max(workout.StartUtc, move.StartUtc)).TotalSeconds))
            .Where(candidate => candidate.Overlap >= 0.5 * duration)
            .OrderByDescending(candidate => candidate.Overlap)
            .ThenBy(candidate => candidate.Id, StringComparer.Ordinal)
            .Select(candidate => candidate.Id)
            .FirstOrDefault();
    return new MoveLinks(
        move.Id,
        StayOfVisit(move.FromVisitId) ?? Nearest(stay => stay.DepartureUtc, move.StartUtc, move.Start),
        StayOfVisit(move.ToVisitId) ?? Nearest(stay => stay.ArrivalUtc, move.EndUtc, move.End),
        activity);
  }

  private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

  private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
}
