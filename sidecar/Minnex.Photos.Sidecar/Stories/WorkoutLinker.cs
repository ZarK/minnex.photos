namespace Minnex.Photos.Sidecar.Stories;

/// <summary>A workout as linking reads it: its UTC span, the offset where it started and its full route tier.</summary>
public sealed record LinkWorkout(string Id, DateTime StartUtc, DateTime EndUtc, int OffsetMinutes, WorkoutRoute? Route)
{
  public bool HasRoute => Route is { HasRoute: true };
}

/// <summary>
/// A minnex item as linking reads it. <see cref="HasPlacementOfItsOwn"/> is a place the user gave or a hand
/// placement along a route; <see cref="LeftOutOf"/> holds the workouts the user said it was not taken on.
/// </summary>
public sealed record LinkItem(
    long ItemId,
    StoryCaptureTime Time,
    GeoPoint? Gps,
    string? CameraModel,
    bool HasPlacementOfItsOwn = false,
    IReadOnlyCollection<string>? LeftOutOf = null)
{
  public bool IsLeftOutOf(string workoutId) => LeftOutOf is { } workouts && workouts.Contains(workoutId);
}

/// <summary>
/// A minnex item taken during a workout, with the route position at its (corrected) time. The position is null for
/// a workout without a route; <see cref="Edge"/> marks a position outside the route's recording (with 60 s of
/// grace), which is recorded but never used to place the item.
/// </summary>
public sealed record WorkoutLink(
    long ItemId,
    string WorkoutId,
    double SecondsFromStart,
    GeoPoint? RoutePosition,
    int? Elevation,
    double? KmAlong,
    bool Edge,
    int ClockShiftMinutes,
    int? OffMetres,
    bool LeftOut)
{
  /// <summary>The route puts the item here: a position inside the recording, from a workout it was not left out of.</summary>
  public bool PlacesItem => RoutePosition is not null && !Edge && !LeftOut;
}

/// <summary>A proven camera clock shift of one camera model on one workout, with the evidence behind it.</summary>
public sealed record ClockCorrection(
    string WorkoutId,
    string CameraModel,
    int ShiftMinutes,
    double MedianMetresAtZero,
    double MedianMetresAtShift,
    int GpsItems,
    int PlacedItems);

public sealed record WorkoutLinkResult(IReadOnlyList<WorkoutLink> Links, IReadOnlyList<ClockCorrection> Corrections);

/// <summary>
/// Links minnex items to the workouts they were taken during, finds each one's route position and corrects camera
/// clocks that the camera's own GPS items prove wrong. Items and workouts are merged as time-sorted sequences:
/// the work grows with items plus workouts, never items times workouts.
/// </summary>
public static class WorkoutLinker
{
  /// <summary>Items up to ten minutes either side of a workout still count as taken during it.</summary>
  public const int MarginSeconds = 600;

  public const int ClockSearchMinutes = 180;
  public const int ClockMinimumGpsItems = 3;
  public const double ClockAcceptRatio = 0.6;
  public const double ClockMinimumMedianMetres = 100;

  public static WorkoutLinkResult Link(IReadOnlyList<LinkItem> items, IReadOnlyList<LinkWorkout> workouts)
  {
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(workouts);
    var utcIndex = new SpanIndex(workouts, workout => workout.StartUtc.Ticks, workout => workout.EndUtc.Ticks);
    var localIndex = new SpanIndex(
        workouts,
        workout => workout.StartUtc.AddMinutes(workout.OffsetMinutes).Ticks,
        workout => workout.EndUtc.AddMinutes(workout.OffsetMinutes).Ticks);

    var links = new WorkoutLink?[items.Count];
    var margin = TimeSpan.FromSeconds(MarginSeconds).Ticks;
    for (var index = 0; index < items.Count; index++)
    {
      var item = items[index];
      if (!item.Time.IsReal)
      {
        continue;
      }

      // An item's own offset turns its clock into UTC; without one, each workout's offset does.
      var clock = item.Time.Local!.Value.Ticks;
      var withOwnOffset = item.Time.OffsetMinutes is not null;
      var at = withOwnOffset ? clock - TimeSpan.FromMinutes(item.Time.OffsetMinutes!.Value).Ticks : clock;
      var spans = withOwnOffset ? utcIndex : localIndex;
      LinkWorkout? chosen = null;
      foreach (var candidate in spans.Containing(at, margin))
      {
        if (chosen is null || Prefer(candidate, chosen, at, spans))
        {
          chosen = candidate;
        }
      }

      if (chosen is null)
      {
        continue;
      }

      var utcTicks = withOwnOffset ? at : clock - TimeSpan.FromMinutes(chosen.OffsetMinutes).Ticks;
      var seconds = (utcTicks - chosen.StartUtc.Ticks) / (double)TimeSpan.TicksPerSecond;
      links[index] = Place(item, chosen, seconds, 0);
    }

    var corrections = CorrectClocks(items, workouts, links);
    return new WorkoutLinkResult([.. links.Where(link => link is not null)!], corrections);
  }

  /// <summary>
  /// When several workouts contain the time: the one with a route, then the one whose span contains the time
  /// without the ten-minute margin, then the earliest start.
  /// </summary>
  private static bool Prefer(LinkWorkout candidate, LinkWorkout current, long at, SpanIndex index)
  {
    if (candidate.HasRoute != current.HasRoute)
    {
      return candidate.HasRoute;
    }

    var candidateInside = index.ContainsWithoutMargin(candidate, at);
    var currentInside = index.ContainsWithoutMargin(current, at);
    if (candidateInside != currentInside)
    {
      return candidateInside;
    }

    return candidate.StartUtc < current.StartUtc;
  }

  private static WorkoutLink Place(LinkItem item, LinkWorkout workout, double seconds, int shiftMinutes)
  {
    var leftOut = item.IsLeftOutOf(workout.Id);
    if (!workout.HasRoute)
    {
      return new WorkoutLink(item.ItemId, workout.Id, seconds, null, null, null, false, shiftMinutes, null, leftOut);
    }

    var at = workout.Route!.At(seconds);
    var position = new GeoPoint(Math.Round(at.Position.Latitude, 5), Math.Round(at.Position.Longitude, 5));
    int? off = item.Gps is { } gps ? (int)GeoMath.RoundHalfUp(GeoMath.Metres(gps, at.Position)) : null;
    return new WorkoutLink(
        item.ItemId,
        workout.Id,
        seconds,
        position,
        at.Elevation,
        Math.Round(at.KmAlong, 2),
        !at.Inside,
        shiftMinutes,
        off,
        leftOut);
  }

  /// <summary>
  /// Per workout and camera model: with at least 3 linked items with their own GPS (not left out) and at least 1
  /// item placed from the route, the whole-minute shift in −180..180 that gives the smallest median distance of the
  /// GPS items to the route. Accepted when it is not 0, its median is under 0.6 of the unshifted one, and the
  /// unshifted one is over 100 m; the placed items then take their route position at their time plus the shift.
  /// </summary>
  private static List<ClockCorrection> CorrectClocks(IReadOnlyList<LinkItem> items, IReadOnlyList<LinkWorkout> workouts, WorkoutLink?[] links)
  {
    var byId = workouts.ToDictionary(workout => workout.Id, StringComparer.Ordinal);
    var groups = new Dictionary<(string Workout, string Model), List<int>>();
    for (var index = 0; index < items.Count; index++)
    {
      if (links[index] is not { } link || link.LeftOut || items[index].CameraModel is not { } model || !byId[link.WorkoutId].HasRoute)
      {
        continue;
      }

      var key = (link.WorkoutId, model);
      if (!groups.TryGetValue(key, out var members))
      {
        members = [];
        groups[key] = members;
      }

      members.Add(index);
    }

    var corrections = new List<ClockCorrection>();
    foreach (var ((workoutId, model), members) in groups.OrderBy(group => group.Key.Workout, StringComparer.Ordinal).ThenBy(group => group.Key.Model, StringComparer.Ordinal))
    {
      var gps = members.Where(index => items[index].Gps is not null).ToArray();
      var placed = members.Where(index => items[index].Gps is null && !items[index].HasPlacementOfItsOwn).ToArray();
      if (gps.Length < ClockMinimumGpsItems || placed.Length == 0)
      {
        continue;
      }

      var workout = byId[workoutId];
      var route = workout.Route!;
      var distances = new double[gps.Length];
      double MedianAt(int shift)
      {
        for (var k = 0; k < gps.Length; k++)
        {
          var index = gps[k];
          distances[k] = GeoMath.Metres(items[index].Gps!.Value, route.At(links[index]!.SecondsFromStart + (shift * 60)).Position);
        }

        Array.Sort(distances);
        return distances[distances.Length >> 1];
      }

      var atZero = MedianAt(0);
      var bestShift = 0;
      var bestMedian = atZero;
      for (var shift = -ClockSearchMinutes; shift <= ClockSearchMinutes; shift++)
      {
        var median = MedianAt(shift);
        if (median < bestMedian - 1)
        {
          bestShift = shift;
          bestMedian = median;
        }
      }

      if (bestShift == 0 || bestMedian >= atZero * ClockAcceptRatio || atZero <= ClockMinimumMedianMetres)
      {
        continue;
      }

      foreach (var index in placed)
      {
        links[index] = Place(items[index], workout, links[index]!.SecondsFromStart + (bestShift * 60), bestShift);
      }

      corrections.Add(new ClockCorrection(workoutId, model, bestShift, atZero, bestMedian, gps.Length, placed.Length));
    }

    return corrections;
  }

  /// <summary>Workout spans sorted by start, with the longest span, so the spans that contain a time are found by binary search.</summary>
  private sealed class SpanIndex
  {
    private readonly LinkWorkout[] workouts;
    private readonly long[] starts;
    private readonly long[] ends;
    private readonly long longest;
    private readonly Dictionary<LinkWorkout, int> positions = new(ReferenceEqualityComparer.Instance);

    public SpanIndex(IReadOnlyList<LinkWorkout> source, Func<LinkWorkout, long> start, Func<LinkWorkout, long> end)
    {
      workouts = [.. source.OrderBy(start)];
      starts = workouts.Select(start).ToArray();
      ends = workouts.Select(end).ToArray();
      for (var index = 0; index < workouts.Length; index++)
      {
        longest = Math.Max(longest, ends[index] - starts[index]);
        positions[workouts[index]] = index;
      }
    }

    public IEnumerable<LinkWorkout> Containing(long at, long margin)
    {
      // The last span that starts at or before the time plus the margin, walking back while a span can still reach it.
      var high = UpperBound(at + margin) - 1;
      for (var index = high; index >= 0 && starts[index] >= at - margin - longest; index--)
      {
        if (at >= starts[index] - margin && at <= ends[index] + margin)
        {
          yield return workouts[index];
        }
      }
    }

    public bool ContainsWithoutMargin(LinkWorkout workout, long at)
    {
      var index = positions[workout];
      return at >= starts[index] && at <= ends[index];
    }

    private int UpperBound(long value)
    {
      var low = 0;
      var high = starts.Length;
      while (low < high)
      {
        var middle = (low + high) >> 1;
        if (starts[middle] <= value)
        {
          low = middle + 1;
        }
        else
        {
          high = middle;
        }
      }

      return low;
    }
  }
}
