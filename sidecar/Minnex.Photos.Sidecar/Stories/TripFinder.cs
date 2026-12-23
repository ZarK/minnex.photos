using System.Globalization;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// A minnex item as trip detection reads it. <see cref="Position"/> is the place the user gave, else its own GPS,
/// else a hand placement along a route, else a route-inferred place (never an edge or left-out route position).
/// </summary>
public sealed record TripItem(
    long ItemId,
    StoryCaptureTime Time,
    GeoPoint? Position = null,
    string? CountryCode = null,
    IReadOnlyList<string>? PlaceIds = null,
    IReadOnlyList<string>? PersonIds = null,
    double? Temperature = null);

/// <summary>A home record of the user's own person, open on a side without a month.</summary>
public sealed record HomePeriod(GeoPoint Position, DateOnly? FromMonth = null, DateOnly? ToMonth = null)
{
  public bool Covers(int year, int month)
  {
    var key = (year * 12) + month;
    return (FromMonth is not { } from || key >= (from.Year * 12) + from.Month)
        && (ToMonth is not { } to || key <= (to.Year * 12) + to.Month);
  }
}

/// <summary>A curated event of kind trip, whose title names an overlapping trip.</summary>
public sealed record TripEvent(string Id, string Title, DateOnly Start, DateOnly? End);

/// <summary>A workout as a trip lists it: by its local start date, in start order.</summary>
public sealed record TripWorkout(string Id, DateOnly LocalDate, DateTime StartUtc);

/// <summary>
/// A named place as trips read it: its name, whether it is a generated unnamed area, and the town and the
/// county it lies in with their country.
/// </summary>
public sealed record TripPlace(string Name, bool GeneratedArea, string? Town = null, string? CountryCode = null, string? County = null);

/// <summary>A town a trip went to, with the country it lies in.</summary>
public sealed record TripTown(string Name, string? CountryCode);

/// <summary>
/// A trip found earlier, so a trip found again keeps its id: the items it held (a later trip takes those of a day they
/// share) and its days.
/// </summary>
public sealed record PriorTrip(string Id, IReadOnlyCollection<long> ItemIds, DateOnly? FirstDay = null, DateOnly? LastDay = null);

/// <summary>What trip detection knows about the library beyond the items.</summary>
public sealed record TripContext(
    IReadOnlyList<HomePeriod> Homes,
    string? HomeCountry,
    string? MePersonId,
    Func<string, TripPlace?> Place,
    Func<string, string?> CountryName,
    IReadOnlyList<TripEvent>? Events = null,
    IReadOnlyList<TripWorkout>? Workouts = null,
    IReadOnlyList<PriorTrip>? Prior = null);

/// <summary>A run of minnex items taken away from home, with the facts the trip list, trip page and chapters show.</summary>
public sealed record Trip(
    string Id,
    string Title,
    DateOnly FirstDay,
    DateOnly LastDay,
    int Days,
    int PhotoDays,
    GeoPoint Home,
    bool HomeFromRecord,
    IReadOnlyList<GeoPoint> Path,
    double PathMetres,
    double FarthestMetres,
    GeoPoint FarthestPoint,
    IReadOnlyList<string> Countries,
    IReadOnlyList<string> Places,
    IReadOnlyList<string> People,
    double? TemperatureMin,
    double? TemperatureMax,
    IReadOnlyList<string> WorkoutIds,
    string? EventId,
    IReadOnlyList<long> ItemIds);

public sealed record TripResult(IReadOnlyList<Trip> Trips, IReadOnlyDictionary<long, string> TripOfItem);

/// <summary>
/// A located photo with a day, as the home where no home record covers a month is found from: its position, its day
/// number and its cell of 0.05° × 0.1°.
/// </summary>
public readonly record struct HomePoint(GeoPoint Position, int Day)
{
  public (int Latitude, int Longitude) Cell => ((int)GeoMath.RoundHalfUp(Position.Latitude * 20), (int)GeoMath.RoundHalfUp(Position.Longitude * 10));
}

/// <summary>
/// The <c>find_trips</c> sweep. An item more than 50 km from home is away; a trip continues across a gap of up to
/// 48 hours, or up to 7 days while the next item is within 500 km of the last, ends at any item back home, and
/// needs 3 located items. It holds every dated item from its first to its last day; a day two trips share belongs
/// to the later one. One sorted pass.
/// </summary>
public static class TripFinder
{
  public const double AwayMetres = 50_000;
  public const double QuietGapHours = 48;
  public const double LongGapDays = 7;
  public const double LongGapReachMetres = 500_000;
  public const int MinimumItems = 3;
  public const double PathStepMetres = 1_000;

  private static readonly string[] Compass = ["north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west"];

  /// <param name="newId">Makes the id of a trip that shares less than half its items with every earlier trip.</param>
  /// <param name="fallbackHome">
  /// The home where no home record covers a month, when <paramref name="items"/> are only part of the library; by
  /// default it is found among the items (<see cref="FallbackHomeOf"/>). Asked for only when a month needs it.
  /// </param>
  public static TripResult Find(IReadOnlyList<TripItem> items, TripContext context, Func<string> newId, Func<GeoPoint?>? fallbackHome = null)
  {
    ArgumentNullException.ThrowIfNull(items);
    return Find([items], context, newId, fallbackHome ?? (() => FallbackHomeOf(items)));
  }

  /// <summary>
  /// The trips of spans of days, each span read on its own as the trips of the whole library would be: no trip crosses
  /// from one span to another. A trip keeps an earlier id by the items it shares over every span, as one sweep over
  /// the library keeps them, with the spans in the order of their days.
  /// </summary>
  /// <param name="spans">The items of each span, the spans in the order of their days and apart from each other.</param>
  /// <param name="fallbackHome">The home where no home record covers a month; asked for only when a month needs it.</param>
  public static TripResult Find(IReadOnlyList<IReadOnlyList<TripItem>> spans, TripContext context, Func<string> newId, Func<GeoPoint?> fallbackHome)
  {
    ArgumentNullException.ThrowIfNull(spans);
    ArgumentNullException.ThrowIfNull(context);
    ArgumentNullException.ThrowIfNull(newId);
    ArgumentNullException.ThrowIfNull(fallbackHome);

    var fallback = new Lazy<GeoPoint?>(fallbackHome);
    var found = new List<(Run Run, TripItem[] Members)>();
    foreach (var span in spans)
    {
      found.AddRange(RunsOf(span, context.Homes, fallback));
    }

    // A day two trips share belongs to the later one: each trip holds the items of its days no later trip takes, and
    // keeps an earlier id by them.
    var held = new List<TripItem>[found.Count];
    var taken = new HashSet<long>();
    foreach (var index in Enumerable.Range(0, found.Count).OrderByDescending(index => found[index].Run.Items[0].Time.Day!.Value).ThenByDescending(index => found[index].Run.Items[^1].Time.Day!.Value))
    {
      held[index] = found[index].Members.Where(item => taken.Add(item.ItemId)).ToList();
    }

    var ids = AssignIds(
        found.Select((trip, index) => (held[index], trip.Run.Items[0].Time.Day!.Value, trip.Run.Items[^1].Time.Day!.Value)).ToList(),
        context.Prior ?? [],
        newId);
    var trips = new List<Trip>(found.Count);
    var tripOfItem = new Dictionary<long, string>();
    for (var index = 0; index < found.Count; index++)
    {
      var run = found[index].Run;
      trips.Add(Describe(ids[index], run.Items[0].Time.Day!.Value, run.Items[^1].Time.Day!.Value, run.Home, run.Items, found[index].Members, context));
      foreach (var item in held[index])
      {
        tripOfItem[item.ItemId] = ids[index];
      }
    }

    return new TripResult(trips, tripOfItem);
  }

  /// <summary>The runs of one span with at least <see cref="MinimumItems"/> located items, each with every dated item of its days.</summary>
  private static List<(Run Run, TripItem[] Members)> RunsOf(IReadOnlyList<TripItem> items, IReadOnlyList<HomePeriod> homes, Lazy<GeoPoint?> fallback)
  {
    // Runs are found among exactly timed items with a position; date-only items join trips by their day.
    var located = items.Where(IsLocated)
        .OrderBy(item => item.Time.Local!.Value)
        .ThenBy(item => item.ItemId)
        .ToArray();
    var runs = new List<Run>();
    Run? current = null;
    foreach (var item in located)
    {
      var local = item.Time.Local!.Value;
      var home = HomeAt(homes, local.Year, local.Month, fallback);
      var position = item.Position!.Value;
      if (home is not { } homePoint || GeoMath.Metres(position, homePoint.Position) <= AwayMetres)
      {
        current = null;
        continue;
      }

      if (current is not null)
      {
        var gap = local - current.Last.Time.Local!.Value;
        if (gap.TotalHours <= QuietGapHours
            || (gap.TotalDays <= LongGapDays && GeoMath.Metres(position, current.Last.Position!.Value) < LongGapReachMetres))
        {
          current.Items.Add(item);
          continue;
        }
      }

      current = new Run(homePoint);
      current.Items.Add(item);
      runs.Add(current);
    }

    var dated = items.Where(item => item.Time.HasDay).OrderBy(item => item.Time.Day!.Value).ThenBy(item => item.ItemId).ToArray();
    var days = dated.Select(item => item.Time.Day!.Value.DayNumber).ToArray();
    var found = new List<(Run Run, TripItem[] Members)>();
    foreach (var run in runs)
    {
      if (run.Items.Count < MinimumItems)
      {
        continue;
      }

      var first = run.Items[0].Time.Day!.Value.DayNumber;
      var last = run.Items[^1].Time.Day!.Value.DayNumber;
      var from = LowerBound(days, first);
      var to = LowerBound(days, last + 1);
      found.Add((run, dated[from..to]));
    }

    return found;
  }

  /// <summary>
  /// The trip title says where the trip went: the overlapping trip event's title; else, for a trip to one
  /// country abroad, its main towns there with the country ("Chamonix-Mont-Blanc, France"); else the countries
  /// other than the home country, most photographed first, at most two; else the main towns at home; else the
  /// last part of the most photographed place's name; else how far and in which direction from home the
  /// farthest point lies, or <paramref name="withoutWay"/> when the trip has no such point.
  /// <paramref name="towns"/> are the trip's main towns, most photographed first.
  /// </summary>
  public static string Title(
      string? eventTitle,
      IReadOnlyList<string> countries,
      IReadOnlyList<string> places,
      GeoPoint home,
      GeoPoint farthest,
      double farthestMetres,
      TripContext context,
      IReadOnlyList<TripTown>? towns = null,
      string? withoutWay = null)
  {
    ArgumentNullException.ThrowIfNull(context);
    if (!string.IsNullOrWhiteSpace(eventTitle))
    {
      return eventTitle;
    }

    var abroadCodes = countries.Where(country => !string.Equals(country, context.HomeCountry, StringComparison.OrdinalIgnoreCase)).ToArray();
    var abroad = abroadCodes
        .Select(country => context.CountryName(country) ?? country)
        .Select(name => name.StartsWith("the ", StringComparison.Ordinal) ? name[4..] : name)
        .Take(2)
        .ToArray();
    if (abroadCodes.Length == 1)
    {
      var there = (towns ?? []).Where(town => string.Equals(town.CountryCode, abroadCodes[0], StringComparison.OrdinalIgnoreCase)).Select(town => town.Name).Take(2).ToArray();
      if (there.Length > 0)
      {
        return $"{string.Join(" and ", there)}, {abroad[0]}";
      }
    }

    if (abroad.Length > 0)
    {
      return string.Join(" and ", abroad);
    }

    if (towns is { Count: > 0 })
    {
      return string.Join(" and ", towns.Select(town => town.Name).Take(2));
    }

    if (places.Count > 0 && context.Place(places[0]) is { } place)
    {
      var comma = place.Name.LastIndexOf(',');
      return (comma < 0 ? place.Name : place.Name[(comma + 1)..]).Trim();
    }

    if (withoutWay is not null)
    {
      return withoutWay;
    }

    var tens = GeoMath.RoundHalfUp(farthestMetres / 10_000) * 10;
    var direction = Compass[(int)GeoMath.RoundHalfUp(GeoMath.InitialBearingDegrees(home, farthest) / 45) % 8];
    return $"{tens.ToString("N0", CultureInfo.InvariantCulture)} km {direction} of home";
  }

  /// <summary>
  /// A trip told by the photos a view shows, for a trip found from more: its days and its home stay what all the evidence
  /// made them, and everything else comes from <paramref name="shown"/> alone, by the rules that told the trip when it was
  /// found. Photos that show no way (no position away from home) and name no place leave a title of the trip's days.
  /// </summary>
  /// <param name="shown">The dated items the view shows of the trip, by day and then by id.</param>
  public static Trip Retold(string id, DateOnly first, DateOnly last, GeoPoint home, bool homeFromRecord, IReadOnlyList<TripItem> shown, TripContext context)
  {
    ArgumentNullException.ThrowIfNull(shown);
    ArgumentNullException.ThrowIfNull(context);
    var way = shown.Where(item => IsLocated(item) && GeoMath.Metres(item.Position!.Value, home) > AwayMetres)
        .OrderBy(item => item.Time.Local!.Value)
        .ThenBy(item => item.ItemId)
        .ToArray();
    return Describe(id, first, last, new Home(home, homeFromRecord), way, shown, context, way.Length == 0 ? Chapters.SpanText(first, last) : null);
  }

  private static Trip Describe(string id, DateOnly first, DateOnly last, Home home, IReadOnlyList<TripItem> way, IReadOnlyList<TripItem> members, TripContext context, string? withoutWay = null)
  {
    var photoDays = way.Select(item => item.Time.Day!.Value).Distinct().Count();

    var countries = Ranked(members.Select(item => item.CountryCode));
    var places = Ranked(members.SelectMany(item => item.PlaceIds ?? []).Where(place => context.Place(place) is not { GeneratedArea: true }));
    var people = Ranked(members.SelectMany(item => (item.PersonIds ?? []).Distinct()).Where(person => person != context.MePersonId));

    var path = new List<GeoPoint>();
    var pathMetres = 0.0;
    var farthestMetres = 0.0;
    var farthest = way.Count > 0 ? way[0].Position!.Value : home.Position;
    foreach (var item in way)
    {
      var position = item.Position!.Value;
      var fromHome = GeoMath.Metres(position, home.Position);
      if (fromHome > farthestMetres)
      {
        farthestMetres = fromHome;
        farthest = position;
      }

      if (path.Count == 0)
      {
        path.Add(position);
      }
      else if (GeoMath.Metres(position, path[^1]) > PathStepMetres)
      {
        pathMetres += GeoMath.Metres(position, path[^1]);
        path.Add(position);
      }
    }

    var temperatures = members.Where(item => item.Temperature is not null).Select(item => item.Temperature!.Value).ToArray();
    var trip = (context.Events ?? [])
        .FirstOrDefault(tripEvent => tripEvent.Start <= last && (tripEvent.End ?? tripEvent.Start) >= first);
    var workouts = (context.Workouts ?? [])
        .Where(workout => workout.LocalDate >= first && workout.LocalDate <= last)
        .OrderBy(workout => workout.StartUtc)
        .Select(workout => workout.Id)
        .ToArray();

    return new Trip(
        id,
        Title(trip?.Title, countries, places, home.Position, farthest, farthestMetres, context, MainTowns(members, context), withoutWay),
        first,
        last,
        last.DayNumber - first.DayNumber + 1,
        photoDays,
        home.Position,
        home.FromRecord,
        path,
        pathMetres,
        farthestMetres,
        farthest,
        countries,
        places,
        people,
        temperatures.Length > 0 ? temperatures.Min() : null,
        temperatures.Length > 0 ? temperatures.Max() : null,
        workouts,
        trip?.Id,
        members.Select(item => item.ItemId).ToArray());
  }

  /// <summary>The least share of a trip's photos with a town that makes the town one of its main towns.</summary>
  private const double MainTownShare = 0.25;

  /// <summary>
  /// The towns a trip mostly went to: those that hold at least a quarter of its photos with a town, most
  /// photographed first. A photo's town is the one of its finest named place.
  /// </summary>
  private static TripTown[] MainTowns(IReadOnlyList<TripItem> members, TripContext context)
  {
    // By town; a trip whose photos name no town at all is told by its counties instead.
    var towns = Ranked(members, context, place => place.Town);
    return towns.Length > 0 ? towns : Ranked(members, context, place => place.County);
  }

  private static TripTown[] Ranked(IReadOnlyList<TripItem> members, TripContext context, Func<TripPlace, string?> nameOf)
  {
    var counts = new Dictionary<(string Name, string? Country), (int Count, int First)>();
    var total = 0;
    foreach (var item in members)
    {
      var place = (item.PlaceIds ?? []).Select(context.Place).FirstOrDefault(found => found is { GeneratedArea: false } && nameOf(found) is not null);
      if (place is null)
      {
        continue;
      }

      var key = (nameOf(place)!, place.CountryCode?.ToUpperInvariant());
      counts[key] = counts.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.First) : (1, counts.Count);
      total++;
    }

    return counts
        .Where(entry => entry.Value.Count >= MainTownShare * total)
        .OrderByDescending(entry => entry.Value.Count).ThenBy(entry => entry.Value.First)
        .Select(entry => new TripTown(entry.Key.Name, entry.Key.Country))
        .ToArray();
  }

  /// <summary>Keys ordered by how many times they occur, most first; equal counts keep the order they were first met.</summary>
  private static string[] Ranked(IEnumerable<string?> keys)
  {
    var counts = new Dictionary<string, (int Count, int First)>(StringComparer.Ordinal);
    var order = 0;
    foreach (var key in keys)
    {
      if (key is null)
      {
        continue;
      }

      counts[key] = counts.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.First) : (1, order++);
    }

    return counts.OrderByDescending(entry => entry.Value.Count).ThenBy(entry => entry.Value.First).Select(entry => entry.Key).ToArray();
  }

  /// <summary>
  /// A trip keeps the id of the earlier trip with which it shares at least half the items it holds, the earlier trip
  /// with the largest share first; each earlier id goes to one trip at most. A trip that holds no item, as a later trip
  /// of the same first day takes them all, keeps the id of an earlier trip of the same days that held none either.
  /// </summary>
  private static string[] AssignIds(List<(List<TripItem> Held, DateOnly FirstDay, DateOnly LastDay)> trips, IReadOnlyList<PriorTrip> prior, Func<string> newId)
  {
    var priorOfItem = new Dictionary<long, int>();
    for (var index = 0; index < prior.Count; index++)
    {
      foreach (var itemId in prior[index].ItemIds)
      {
        priorOfItem.TryAdd(itemId, index);
      }
    }

    var candidates = new List<(int Trip, int Prior, int Shared)>();
    for (var index = 0; index < trips.Count; index++)
    {
      var shared = new Dictionary<int, int>();
      foreach (var item in trips[index].Held)
      {
        if (priorOfItem.TryGetValue(item.ItemId, out var earlier))
        {
          shared[earlier] = shared.GetValueOrDefault(earlier) + 1;
        }
      }

      foreach (var (earlier, count) in shared)
      {
        if (count * 2 >= trips[index].Held.Count)
        {
          candidates.Add((index, earlier, count));
        }
      }
    }

    var ids = new string?[trips.Count];
    var used = new HashSet<int>();
    foreach (var (trip, earlier, _) in candidates.OrderByDescending(candidate => candidate.Shared).ThenBy(candidate => candidate.Trip))
    {
      if (ids[trip] is null && used.Add(earlier))
      {
        ids[trip] = prior[earlier].Id;
      }
    }

    for (var index = 0; index < trips.Count; index++)
    {
      if (ids[index] is not null || trips[index].Held.Count > 0)
      {
        continue;
      }

      for (var earlier = 0; earlier < prior.Count; earlier++)
      {
        if (prior[earlier].ItemIds.Count == 0 && prior[earlier].FirstDay == trips[index].FirstDay && prior[earlier].LastDay == trips[index].LastDay && used.Add(earlier))
        {
          ids[index] = prior[earlier].Id;
          break;
        }
      }
    }

    return ids.Select(id => id ?? newId()).ToArray();
  }

  /// <summary>
  /// Home at a month: the first home record of the user's own person whose months contain it; else the median point
  /// of the 0.05° × 0.1° cell with the most distinct photo days.
  /// </summary>
  private static Home? HomeAt(IReadOnlyList<HomePeriod> homes, int year, int month, Lazy<GeoPoint?> fallback)
  {
    foreach (var home in homes)
    {
      if (home.Covers(year, month))
      {
        return new Home(home.Position, true);
      }
    }

    return fallback.Value is { } point ? new Home(point, false) : null;
  }

  /// <summary>
  /// The home at a month as <see cref="Find"/> reads it, with whether a home record gives it; null when no home is known.
  /// <paramref name="fallback"/> is read only when no home record covers the month.
  /// </summary>
  internal static (GeoPoint Position, bool FromRecord)? HomeOf(IReadOnlyList<HomePeriod> homes, int year, int month, Lazy<GeoPoint?> fallback) =>
      HomeAt(homes, year, month, fallback) is { } home ? (home.Position, home.FromRecord) : null;

  /// <summary>
  /// Whether a located item ends any run before it, as <see cref="Find"/> reads it: it is within reach of home, or
  /// no home is known at its month. A run never continues across such an item.
  /// </summary>
  internal static bool EndsRun(TripItem item, IReadOnlyList<HomePeriod> homes, Lazy<GeoPoint?> fallback)
  {
    var local = item.Time.Local!.Value;
    return HomeAt(homes, local.Year, local.Month, fallback) is not { } home || GeoMath.Metres(item.Position!.Value, home.Position) <= AwayMetres;
  }

  /// <summary>Whether a trip item takes part in finding runs: an exact time and a position.</summary>
  internal static bool IsLocated(TripItem item) => item.Position is { IsNullIsland: false } && item.Time.HasTimeOfDay;

  /// <summary>The home where no home record covers a month: the median point of the 0.05° × 0.1° cell with the most distinct photo days.</summary>
  public static GeoPoint? FallbackHomeOf(IReadOnlyList<TripItem> items) => FallbackHomeOf(items.Select(HomePointOf).OfType<HomePoint>());

  /// <summary>
  /// The home where no home record covers a month, from the located photos with a day: the median point of the cell with
  /// the most distinct photo days (<see cref="TopHomeCell"/>).
  /// </summary>
  internal static GeoPoint? FallbackHomeOf(IEnumerable<HomePoint> points)
  {
    var cells = new Dictionary<(int, int), (HashSet<int> Days, List<GeoPoint> Points)>();
    foreach (var point in points)
    {
      if (!cells.TryGetValue(point.Cell, out var cell))
      {
        cell = ([], []);
        cells[point.Cell] = cell;
      }

      cell.Days.Add(point.Day);
      cell.Points.Add(point.Position);
    }

    return TopHomeCell(cells.Select(cell => (cell.Key, cell.Value.Days.Count, cell.Value.Days.Min()))) is { } top ? MedianOf(cells[top].Points) : null;
  }

  /// <summary>
  /// The cell the home is found in where no home record covers a month: the one with the most distinct photo days; on
  /// equal day counts the one photographed first, then the southern-most, then the western-most. Null without cells.
  /// </summary>
  internal static (int Latitude, int Longitude)? TopHomeCell(IEnumerable<((int Latitude, int Longitude) Cell, int Days, int FirstDay)> cells)
  {
    ((int Latitude, int Longitude) Cell, int Days, int FirstDay)? top = null;
    foreach (var cell in cells)
    {
      if (top is not { } best
          || cell.Days > best.Days
          || (cell.Days == best.Days && (cell.FirstDay < best.FirstDay
              || (cell.FirstDay == best.FirstDay && (cell.Cell.Latitude < best.Cell.Latitude
                  || (cell.Cell.Latitude == best.Cell.Latitude && cell.Cell.Longitude < best.Cell.Longitude))))))
      {
        top = cell;
      }
    }

    return top?.Cell;
  }

  /// <summary>The median latitude and the median longitude of the points of a cell, each the upper one of an even count.</summary>
  internal static GeoPoint MedianOf(IReadOnlyCollection<GeoPoint> points)
  {
    var latitudes = points.Select(point => point.Latitude).Order().ToArray();
    var longitudes = points.Select(point => point.Longitude).Order().ToArray();
    return new GeoPoint(latitudes[latitudes.Length >> 1], longitudes[longitudes.Length >> 1]);
  }

  /// <summary>The point an item gives the home found from the photos: a position other than 0, 0 on a day; null otherwise.</summary>
  internal static HomePoint? HomePointOf(TripItem item) =>
      item.Position is { IsNullIsland: false } position && item.Time.Day is { } day ? new HomePoint(position, day.DayNumber) : null;

  private static int LowerBound(int[] sorted, int value)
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

  private readonly record struct Home(GeoPoint Position, bool FromRecord);

  private sealed class Run(Home home)
  {
    public Home Home { get; } = home;

    public List<TripItem> Items { get; } = [];

    public TripItem Last => Items[^1];
  }
}
