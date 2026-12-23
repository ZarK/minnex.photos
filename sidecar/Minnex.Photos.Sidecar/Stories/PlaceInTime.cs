namespace Minnex.Photos.Sidecar.Stories;

/// <summary>Where an inferred place came from, in the order the sources are tried.</summary>
public enum InferredPlaceSource
{
  Route,
  Copy,

  /// <summary>The location history's positions bracketing the moment.</summary>
  Timeline,

  /// <summary>A stay of the location history (from the visit timelines, or found from positions).</summary>
  Visit,
  Nearby,

  /// <summary>The location history's nearest position, where it shows the person staying: low confidence.</summary>
  CoarseTimeline,
}

/// <summary>
/// A minnex item as place inference reads it. <see cref="Gps"/> is the GPS of its merged metadata (never a place
/// the user gave). <see cref="HasPositionOfItsOwn"/> covers a place the user gave and a route position the user
/// dragged it to. <see cref="PlaceId"/> is the finest named place of its own GPS, which names the spot for
/// items placed from it.
/// </summary>
public sealed record PlaceInTimeItem(
    long ItemId,
    StoryCaptureTime Time,
    GeoPoint? Gps = null,
    bool HasPositionOfItsOwn = false,
    bool NotHere = false,
    string? ContentType = null,
    string? PlaceId = null);

/// <summary>Another minnex item whose image embedding matches this one's with the given cosine.</summary>
public readonly record struct LookAlike(long ItemId, float Cosine);

/// <summary>
/// A location found for a minnex item without GPS from what else the library knows about its moment. It is never
/// GPS. <see cref="ContextOnly"/> items (screenshots and other saved images) show it but are not placed by it.
/// <see cref="NamePlaceId"/> is the place of the GPS photos the name comes from; <see cref="VisitName"/> is what
/// the visit timeline called the spot. For the location history, <see cref="ErrorMetres"/> is how far off the
/// position may be and <see cref="OffsetMinutes"/> the offset from UTC the capture time was read at.
/// </summary>
public sealed record InferredPlace(
    long ItemId,
    GeoPoint Position,
    InferredPlaceSource How,
    long? FromItemId,
    string? FromWorkoutId,
    string? FromVisitId,
    int? MinutesApart,
    bool ContextOnly,
    string? NamePlaceId,
    string? VisitName,
    string? FromStayId = null,
    int? ErrorMetres = null,
    int? OffsetMinutes = null);

/// <summary>
/// A stay of the location history as place inference reads it: a merged stay (<see cref="Id"/>, with the visit its
/// position comes from), or a visit no stay has been made of yet (no id). Times are UTC.
/// </summary>
public sealed record Stay(
    string? Id,
    string? VisitId,
    string? Name,
    DateTime ArrivalUtc,
    DateTime DepartureUtc,
    int? OffsetMinutes,
    GeoPoint Position,
    int? AccuracyMetres);

/// <summary>
/// The <c>place_in_time</c> sweep: an inferred place for every minnex item without a position of its own, first
/// found from the workout route at its time, a near-identical copy with GPS, the location history's positions
/// bracketing its moment, a stay of the location history (visits, and stays found from positions), a GPS photo
/// taken within 15 minutes on the local clock, and last the location history's nearest position where it shows
/// the person staying. Time sources need a real capture time; a copy does not. A capture time without an offset
/// is read in the location history at the one offset of that day that agrees with itself (the offset of the
/// zone the history was in at the time it gives). Sorted time indexes and binary search keep the sweep at
/// seconds for a million items.
/// </summary>
public static class PlaceInTime
{
  public const float CopyCosine = 0.95f;
  public const int VisitAccuracyMetres = 250;
  public const int NearbyMinutes = 15;

  /// <summary>Only visits starting this close to the item's time are checked (plus the one just before).</summary>
  public const int VisitWindowHours = 16;

  /// <summary>A visit without an offset is read at this offset from UTC.</summary>
  public const int VisitDefaultOffsetMinutes = 60;

  /// <summary>Content types that were saved somewhere, not taken of it: their place is context only.</summary>
  public static readonly IReadOnlySet<string> SavedContentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
  {
    "screenshot", "meme", "slide", "document", "receipt", "logo", "chart", "code", "whiteboard", "handwriting", "map",
  };

  /// <param name="items">Every minnex item of the library.</param>
  /// <param name="routeLinks">Workout links; only those that place their item (inside the route, not left out) are used.</param>
  /// <param name="lookAlikes">An item's look-alikes, most similar first.</param>
  /// <param name="stays">The stays of the location history, and the visits no stay has been made of yet.</param>
  /// <param name="timeline">The merged location history around the items' moments.</param>
  public static IReadOnlyList<InferredPlace> Infer(
      IReadOnlyList<PlaceInTimeItem> items,
      IEnumerable<WorkoutLink> routeLinks,
      Func<long, IReadOnlyList<LookAlike>> lookAlikes,
      IEnumerable<Stay> stays,
      TimelineWindow? timeline = null)
  {
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(routeLinks);
    ArgumentNullException.ThrowIfNull(lookAlikes);
    ArgumentNullException.ThrowIfNull(stays);
    timeline ??= TimelineWindow.Empty;

    var routes = new Dictionary<long, WorkoutLink>();
    foreach (var link in routeLinks)
    {
      if (link.PlacesItem)
      {
        routes[link.ItemId] = link;
      }
    }

    var byId = new Dictionary<long, PlaceInTimeItem>(items.Count);
    foreach (var item in items)
    {
      byId[item.ItemId] = item;
    }

    // Stays precise to 250 m or better, by arrival; photos with GPS by their local clock, so "minutes apart"
    // compares like with like.
    var precise = stays.Where(stay => (stay.AccuracyMetres ?? 0) <= VisitAccuracyMetres).OrderBy(stay => stay.ArrivalUtc).ToArray();
    var stayStarts = precise.Select(stay => stay.ArrivalUtc.Ticks).ToArray();
    var gps = items.Where(item => item.Gps is { IsNullIsland: false } && item.Time.IsReal)
        .Select(item => (Clock: item.Time.Local!.Value.Ticks, Item: item))
        .OrderBy(entry => entry.Clock)
        .ToArray();
    var gpsClocks = gps.Select(entry => entry.Clock).ToArray();
    var cells = NamingCells.From(items);

    var inferred = new List<InferredPlace>();
    var near = TimeSpan.FromMinutes(NearbyMinutes).Ticks;
    var window = TimeSpan.FromHours(VisitWindowHours).Ticks;
    foreach (var item in items)
    {
      if (item.Gps is { IsNullIsland: false } || item.HasPositionOfItsOwn || item.NotHere)
      {
        continue;
      }

      var real = item.Time.IsReal;
      var contextOnly = item.ContentType is { } type && SavedContentTypes.Contains(type);
      InferredPlace? found = null;
      if (real && routes.TryGetValue(item.ItemId, out var link))
      {
        found = new InferredPlace(item.ItemId, link.RoutePosition!.Value, InferredPlaceSource.Route, null, link.WorkoutId, null, null, contextOnly, null, null);
      }

      if (found is null)
      {
        foreach (var alike in lookAlikes(item.ItemId))
        {
          if (alike.Cosine < CopyCosine)
          {
            break;
          }

          if (byId.TryGetValue(alike.ItemId, out var copy) && copy.Gps is { IsNullIsland: false } copyGps)
          {
            found = new InferredPlace(item.ItemId, copyGps, InferredPlaceSource.Copy, copy.ItemId, null, null, null, contextOnly, copy.PlaceId, null);
            break;
          }
        }
      }

      // The capture time in UTC for the location history: a moment on the UTC clock as it is, else at its own
      // offset, else at the one offset of the history that agrees with itself.
      var clock = real ? item.Time.Local!.Value.Ticks : 0;
      var local = real ? (long)Math.Floor((item.Time.Local!.Value - DateTime.UnixEpoch).TotalSeconds) : 0;
      int? offset = !real ? null : item.Time.UtcClock ? 0 : item.Time.OffsetMinutes ?? timeline.SolveOffset(local);
      if (found is null && offset is { } minutesFromUtc && timeline.Place(local - (minutesFromUtc * 60L)) is { } bracketed)
      {
        found = new InferredPlace(item.ItemId, bracketed.Position, InferredPlaceSource.Timeline, null, null, null, bracketed.MinutesApart, contextOnly, cells.PlaceNear(bracketed.Position), null,
            ErrorMetres: bracketed.ErrorMetres, OffsetMinutes: minutesFromUtc);
      }

      if (found is null && real)
      {
        var first = Math.Max(0, LowerBound(stayStarts, clock - window) - 1);
        for (var index = first; index < precise.Length && stayStarts[index] <= clock + window; index++)
        {
          var stay = precise[index];
          // A local clock is read with the stay's own offset; a moment on the UTC clock already is UTC.
          var utc = item.Time.UtcClock ? clock : clock - TimeSpan.FromMinutes(stay.OffsetMinutes ?? VisitDefaultOffsetMinutes).Ticks;
          if (utc >= stay.ArrivalUtc.Ticks && utc <= stay.DepartureUtc.Ticks)
          {
            found = new InferredPlace(item.ItemId, stay.Position, InferredPlaceSource.Visit, null, null, stay.VisitId, null, contextOnly, cells.PlaceNear(stay.Position), stay.Name,
                FromStayId: stay.Id);
            break;
          }
        }

        if (found is null && gps.Length > 0)
        {
          var after = LowerBound(gpsClocks, clock);
          var best = -1;
          for (var candidate = after - 1; candidate <= after; candidate++)
          {
            if (candidate < 0 || candidate >= gps.Length)
            {
              continue;
            }

            var apart = Math.Abs(gpsClocks[candidate] - clock);
            if (apart <= near && (best < 0 || apart < Math.Abs(gpsClocks[best] - clock)))
            {
              best = candidate;
            }
          }

          if (best >= 0)
          {
            var source = gps[best].Item;
            var minutes = (int)GeoMath.RoundHalfUp(Math.Abs(gpsClocks[best] - clock) / (double)TimeSpan.TicksPerMinute);
            found = new InferredPlace(item.ItemId, source.Gps!.Value, InferredPlaceSource.Nearby, source.ItemId, null, null, minutes, contextOnly, source.PlaceId, null);
          }
        }
      }

      if (found is null && offset is { } coarseOffset && timeline.PlaceCoarse(local - (coarseOffset * 60L)) is { } coarse)
      {
        found = new InferredPlace(item.ItemId, coarse.Position, InferredPlaceSource.CoarseTimeline, null, null, null, coarse.MinutesApart, contextOnly, cells.PlaceNear(coarse.Position), null,
            ErrorMetres: coarse.ErrorMetres, OffsetMinutes: coarseOffset);
      }

      if (found is not null)
      {
        inferred.Add(found);
      }
    }

    return inferred;
  }

  internal static int LowerBound(long[] sorted, long value)
  {
    var low = 0;
    var high = sorted.Length;
    while (low < high)
    {
      var middle = (low + high) >> 1;
      if (sorted[middle] < value)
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

  /// <summary>
  /// Where GPS photos were, so a place found another way takes the same local name: cells of 1/300° latitude by
  /// 1/150° longitude (about 370 m square in the Nordics), each naming the place of the first GPS photo in it.
  /// </summary>
  public sealed class NamingCells
  {
    public const int RowsPerDegree = 300;
    public const int ColumnsPerDegree = 150;

    private readonly Dictionary<(int Row, int Column), string> cells;

    private NamingCells(Dictionary<(int Row, int Column), string> cells) => this.cells = cells;

    public static NamingCells From(IEnumerable<PlaceInTimeItem> items)
    {
      var cells = new Dictionary<(int Row, int Column), string>();
      foreach (var item in items)
      {
        if (item.Gps is { IsNullIsland: false } gps && item.PlaceId is { } place)
        {
          cells.TryAdd(Cell(gps), place);
        }
      }

      return new NamingCells(cells);
    }

    /// <summary>The place of the GPS photos in the position's cell, else in one of the 8 cells around it.</summary>
    public string? PlaceNear(GeoPoint position)
    {
      var (row, column) = Cell(position);
      if (cells.TryGetValue((row, column), out var place))
      {
        return place;
      }

      for (var dy = -1; dy <= 1; dy++)
      {
        for (var dx = -1; dx <= 1; dx++)
        {
          if (cells.TryGetValue((row + dy, column + dx), out place))
          {
            return place;
          }
        }
      }

      return null;
    }

    /// <summary>The cell of a position: its row of latitude and column of longitude.</summary>
    public static (int Row, int Column) Cell(GeoPoint position) =>
        ((int)GeoMath.RoundHalfUp(position.Latitude * RowsPerDegree), (int)GeoMath.RoundHalfUp(position.Longitude * ColumnsPerDegree));
  }
}
