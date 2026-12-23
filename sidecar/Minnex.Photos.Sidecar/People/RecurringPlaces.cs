using System.Globalization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar.People;

public enum RecurringPlaceHint : byte
{
  Home,
  Work,
  Cabin,
  School,
  Other,
}

/// <summary>When photos there are taken: often in the evening, mostly weekdays by day, mostly weekends, at all times, or visits only.</summary>
public enum RecurringPlacePattern : byte
{
  Evening,
  Weekdays,
  Weekends,
  AllTimes,
  Visits,
}

/// <summary>
/// A minnex item with its own position (never an inferred one) and an effective capture time as local wall-clock
/// time; the persons in it; the place name it has, and whether that name is only a "near …" stand-in; and whether
/// it is veiled (a veiled item is no evidence at all: it counts no day and no person, and is never a representative).
/// </summary>
public readonly record struct RecurringPlaceItem(
        int Item,
        double Latitude,
        double Longitude,
        DateTime LocalTime,
        IReadOnlyList<int>? People = null,
        string? PlaceName = null,
        bool PlaceNameIsStandIn = false,
        bool Veiled = false,
        double PickScore = 40.0,
        bool PhotoLike = true);

/// <summary>One visit from a visit timeline, with the accuracy of its position in metres.</summary>
public readonly record struct VisitRecord(string Name, string? Kind, string Source, double Latitude, double Longitude, double AccuracyM, DateTime From, DateTime To);

/// <summary>A place that covers or dismisses a recurring place: a centre and a radius in metres.</summary>
public readonly record struct PlaceCircle(double Latitude, double Longitude, double RadiusM);

/// <summary>What a visit timeline says about a recurring place.</summary>
public sealed record VisitEvidence(string Source, string Name, int Visits, double AccuracyM);

public sealed record RecurringPlace(
        string Key,
        double Latitude,
        double Longitude,
        int RadiusM,
        int Days,
        string FirstDay,
        string LastDay,
        RecurringPlaceHint Hint,
        RecurringPlacePattern Pattern,
        int Visits,
        string Name,
        IReadOnlyList<(int Person, int Count)> People,
        VisitEvidence? VisitEvidence,
        bool Covered,
        int ItemCount,
        IReadOnlyList<int> Representatives);

/// <summary>
/// Places people keep coming back to. Photos: items with their own position and a capture time on a grid of
/// 0.0014° of latitude (about 150 m, longitude scaled by the cosine of latitude); cells taken most distinct days
/// first, each with its 8 neighbours not yet taken; kept with 4 or more distinct days. Centre: the median latitude
/// and longitude; radius: the 80th percentile distance, clamped to 60..250 m. Hint: home when 40% of the days have a
/// photo from 18:00 to 06:59, else work when 60% are weekdays with a photo from 08:00 to 16:59, else cabin when 60%
/// are Saturdays or Sundays, else other. Visit timelines: visits grouped by name and position to 3 decimals, kept
/// with 3 or more visits; a group positioned to 200 m or better within 200 m of a photo place adds its evidence
/// there, the rest become places of their own (radius 80 m). A place is covered when a home record or workplace
/// place lies within its radius + 120 m, or, for a place from photos, a user place within its radius + 60 m.
/// A dismissal holds for every later place whose centre lies within the dismissed radius.
/// </summary>
public static class RecurringPlaces
{
  public const double GridDegrees = 0.0014;
  public const int MinimumDays = 4;
  public const int MinimumRadiusM = 60;
  public const int MaximumRadiusM = 250;
  public const int VisitPlaceRadiusM = 80;
  public const int MinimumVisits = 3;
  public const double VisitMatchAccuracyM = 200;
  public const double VisitMatchDistanceM = 200;
  public const double HomeCoverMarginM = 120;
  public const double UserPlaceCoverMarginM = 60;
  public const int MaximumRepresentatives = 8;
  private const double Radians = Math.PI / 180;
  private static readonly Regex HomeWords = new("home|hjem", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  private static readonly Regex WorkWords = new("office|work|jobb", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  private static readonly Regex SchoolWords = new("school|skole|univ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  private static readonly Regex CabinWords = new("cabin|hytte", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

  public static IReadOnlyList<RecurringPlace> Find(
          IReadOnlyList<RecurringPlaceItem> items,
          IReadOnlyList<VisitRecord> visits,
          IReadOnlyList<PlaceCircle> homesAndWorkplaces,
          IReadOnlyList<PlaceCircle> userPlaces,
          IReadOnlyList<PlaceCircle> dismissals)
  {
    var cells = new Dictionary<(int, int), List<int>>();
    for (var i = 0; i < items.Count; i++)
    {
      if (items[i].Veiled)
      {
        continue;
      }

      var key = CellOf(items[i].Latitude, items[i].Longitude);
      if (!cells.TryGetValue(key, out var list))
      {
        list = [];
        cells[key] = list;
      }

      list.Add(i);
    }

    var seeds = cells
            .Select(cell => (cell.Key, Days: cell.Value.Select(i => items[i].LocalTime.Date).Distinct().Count()))
            .OrderByDescending(cell => cell.Days)
            .ThenBy(cell => cell.Key.Item1)
            .ThenBy(cell => cell.Key.Item2)
            .ToArray();
    var taken = new HashSet<(int, int)>();
    var found = new List<(RecurringPlace Place, List<int> Members)>();
    foreach (var (key, _) in seeds)
    {
      if (taken.Contains(key))
      {
        continue;
      }

      var members = new List<int>();
      for (var dy = -1; dy <= 1; dy++)
      {
        for (var dx = -1; dx <= 1; dx++)
        {
          var near = (key.Item1 + dy, key.Item2 + dx);
          if (cells.TryGetValue(near, out var list) && taken.Add(near))
          {
            members.AddRange(list);
          }
        }
      }

      var days = members.GroupBy(i => items[i].LocalTime.Date).ToArray();
      if (days.Length < MinimumDays)
      {
        continue;
      }

      var latitude = Median(members.Select(i => items[i].Latitude));
      var longitude = Median(members.Select(i => items[i].Longitude));
      if (Dismissed(dismissals, latitude, longitude))
      {
        continue;
      }

      var spread = members.Select(i => GeoDistance.Metres(items[i].Latitude, items[i].Longitude, latitude, longitude)).Order().ToArray();
      var radius = (int)Math.Round(Math.Clamp(spread[(int)Math.Floor(spread.Length * 0.8)], MinimumRadiusM, MaximumRadiusM));
      var (hint, pattern) = HintOf(days.Select(day => (day.Key, day.Select(i => items[i].LocalTime.Hour).ToArray())).ToArray());
      var people = members
              .SelectMany(i => items[i].People ?? [])
              .GroupBy(person => person)
              .Select(group => (Person: group.Key, Count: group.Count()))
              .OrderByDescending(entry => entry.Count)
              .ThenBy(entry => entry.Person)
              .ToArray();
      var topName = members
              .Where(i => !string.IsNullOrEmpty(items[i].PlaceName))
              .GroupBy(i => items[i].PlaceName!)
              .Select(group => (Name: group.Key, Count: group.Count(), StandIn: items[group.First()].PlaceNameIsStandIn))
              .OrderByDescending(entry => entry.Count)
              .ThenBy(entry => entry.Name, StringComparer.Ordinal)
              .FirstOrDefault();
      var dayKeys = days.Select(day => day.Key).Order().ToArray();
      var covered = homesAndWorkplaces.Any(home => GeoDistance.Metres(home.Latitude, home.Longitude, latitude, longitude) < home.RadiusM + HomeCoverMarginM)
              || userPlaces.Any(place => GeoDistance.Metres(place.Latitude, place.Longitude, latitude, longitude) < place.RadiusM + UserPlaceCoverMarginM);
      var place = new RecurringPlace(
              KeyOf(latitude, longitude),
              latitude,
              longitude,
              radius,
              days.Length,
              DayText(dayKeys[0]),
              DayText(dayKeys[^1]),
              hint,
              pattern,
              0,
              topName.Name is { } name && !topName.StandIn ? name : string.Empty,
              people,
              null,
              covered,
              members.Count,
              Representatives(members.Select(i => (items[i].Item, items[i].LocalTime, items[i].PickScore, items[i].PhotoLike))));
      found.Add((place, members));
    }

    var places = found.Select(entry => entry.Place).ToList();
    foreach (var group in visits.GroupBy(visit => (visit.Name, Math.Round(visit.Latitude, 3), Math.Round(visit.Longitude, 3))))
    {
      var list = group.ToArray();
      if (list.Length < MinimumVisits)
      {
        continue;
      }

      var first = list[0];
      var accuracy = list.Max(visit => visit.AccuracyM);
      var evidence = new VisitEvidence(first.Source, first.Name, list.Length, accuracy);
      if (accuracy <= VisitMatchAccuracyM)
      {
        var index = places.FindIndex(place => place.ItemCount > 0
                && GeoDistance.Metres(place.Latitude, place.Longitude, first.Latitude, first.Longitude) < VisitMatchDistanceM);
        if (index >= 0)
        {
          var near = places[index];
          places[index] = near with { VisitEvidence = evidence, Name = near.Name.Length > 0 ? near.Name : first.Name };
          continue;
        }
      }

      if (Dismissed(dismissals, first.Latitude, first.Longitude))
      {
        continue;
      }

      var words = string.IsNullOrEmpty(first.Kind) ? first.Name : first.Kind;
      var hint = HomeWords.IsMatch(words) ? RecurringPlaceHint.Home
              : WorkWords.IsMatch(words) ? RecurringPlaceHint.Work
              : SchoolWords.IsMatch(words) ? RecurringPlaceHint.School
              : CabinWords.IsMatch(words) ? RecurringPlaceHint.Cabin
              : RecurringPlaceHint.Other;
      places.Add(new RecurringPlace(
              KeyOf(first.Latitude, first.Longitude),
              first.Latitude,
              first.Longitude,
              VisitPlaceRadiusM,
              list.Select(visit => visit.From.Date).Distinct().Count(),
              DayText(list.Min(visit => visit.From).Date),
              DayText(list.Max(visit => visit.To).Date),
              hint,
              RecurringPlacePattern.Visits,
              list.Length,
              first.Name,
              [],
              evidence,
              homesAndWorkplaces.Any(home => GeoDistance.Metres(home.Latitude, home.Longitude, first.Latitude, first.Longitude) < home.RadiusM + HomeCoverMarginM),
              0,
              []));
    }

    return [.. places.OrderByDescending(place => place.Days)];
  }

  /// <summary>The grid cell of a position: latitude and longitude scaled by the cosine of latitude, in steps of 0.0014°.</summary>
  public static (int, int) CellOf(double latitude, double longitude) =>
          ((int)Math.Round(latitude / GridDegrees), (int)Math.Round(longitude * Math.Cos(latitude * Radians) / GridDegrees));

  // A day counts once per test however many photos it has.
  private static (RecurringPlaceHint, RecurringPlacePattern) HintOf((DateTime Day, int[] Hours)[] days)
  {
    var evening = 0;
    var workday = 0;
    var weekend = 0;
    foreach (var (day, hours) in days)
    {
      var isWeekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
      if (isWeekend)
      {
        weekend++;
      }

      if (hours.Any(hour => hour >= 18 || hour < 7))
      {
        evening++;
      }

      if (!isWeekend && hours.Any(hour => hour is >= 8 and < 17))
      {
        workday++;
      }
    }

    double n = days.Length;
    return evening / n >= 0.4 ? (RecurringPlaceHint.Home, RecurringPlacePattern.Evening)
            : workday / n >= 0.6 ? (RecurringPlaceHint.Work, RecurringPlacePattern.Weekdays)
            : weekend / n >= 0.6 ? (RecurringPlaceHint.Cabin, RecurringPlacePattern.Weekends)
            : (RecurringPlaceHint.Other, RecurringPlacePattern.AllTimes);
  }

  private static bool Dismissed(IReadOnlyList<PlaceCircle> dismissals, double latitude, double longitude) =>
          dismissals.Any(d => GeoDistance.Metres(d.Latitude, d.Longitude, latitude, longitude) <= d.RadiusM);

  // Up to 8 minnex items spread over time, picking the highest-scoring photo-like item in each time bucket.
  private static int[] Representatives(IEnumerable<(int Item, DateTime Time, double PickScore, bool PhotoLike)> candidates)
  {
    var sorted = candidates.OrderBy(entry => entry.Time).ThenBy(entry => entry.Item).ToArray();
    if (sorted.Length <= MaximumRepresentatives)
    {
      return sorted.Select(entry => entry.Item).ToArray();
    }

    var picks = new int[MaximumRepresentatives];
    for (var bucket = 0; bucket < MaximumRepresentatives; bucket++)
    {
      var start = (int)((long)bucket * sorted.Length / MaximumRepresentatives);
      var end = (int)((long)(bucket + 1) * sorted.Length / MaximumRepresentatives);
      var mid = (start + end - 1) / 2.0;
      var best = start;
      for (var index = start + 1; index < end; index++)
      {
        var cand = sorted[index];
        var held = sorted[best];
        var better = cand.PhotoLike != held.PhotoLike ? cand.PhotoLike
            : cand.PickScore != held.PickScore ? cand.PickScore > held.PickScore
            : Math.Abs(index - mid) < Math.Abs(best - mid);
        if (better)
        {
          best = index;
        }
      }

      picks[bucket] = sorted[best].Item;
    }

    return picks;
  }

  private static double Median(IEnumerable<double> values)
  {
    var sorted = values.Order().ToArray();
    return sorted[sorted.Length >> 1];
  }

  private static string KeyOf(double latitude, double longitude) =>
          string.Create(CultureInfo.InvariantCulture, $"{latitude:F3},{longitude:F3}");

  private static string DayText(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
