using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>A break of the user's own school calendar: its kind, first and last day off, and its own name when it has one.</summary>
public sealed record OwnSchoolBreak(SchoolBreakKind Kind, DateOnly First, DateOnly Last, string? Name)
{
  public string SchoolYear => SchoolBreakKinds.SchoolYearOf(First, Kind);
}

/// <summary>
/// The user's own school calendar (the library setting <c>days.schoolCalendar</c>): breaks imported
/// from a calendar file or entered per school year. For the kinds of break it has in a school year,
/// it wins over the calendars shipped with the application.
/// </summary>
public sealed record OwnSchoolCalendar(string? Name, IReadOnlyList<OwnSchoolBreak> Breaks)
{
  /// <summary>The longest break a calendar keeps, in days: a summer holiday is at most about eighteen weeks.</summary>
  public const int LongestBreakDays = 130;

  public static readonly OwnSchoolCalendar Empty = new(null, []);

  /// <summary>The kinds of break the calendar has per school year.</summary>
  public IReadOnlySet<(string SchoolYear, SchoolBreakKind Kind)> Kinds { get; } = Breaks.Select(entry => (entry.SchoolYear, entry.Kind)).ToHashSet();

  /// <summary>The school years the calendar has breaks in.</summary>
  public IReadOnlySet<string> SchoolYears { get; } = Breaks.Select(entry => entry.SchoolYear).ToHashSet(StringComparer.Ordinal);

  /// <summary>The calendar as the setting stores it: breaks in date order, each {kind, first, last, name?}.</summary>
  public JsonObject ToJson()
  {
    var breaks = new JsonArray();
    foreach (var entry in Breaks.OrderBy(entry => entry.First).ThenBy(entry => entry.Kind))
    {
      var node = new JsonObject
      {
        ["kind"] = SchoolBreakKinds.Id(entry.Kind),
        ["first"] = entry.First.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["last"] = entry.Last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
      };
      if (entry.Name is { } name)
      {
        node["name"] = name;
      }

      breaks.Add(node);
    }

    var result = new JsonObject();
    if (Name is { } calendarName)
    {
      result["name"] = calendarName;
    }

    result["breaks"] = breaks;
    return result;
  }

  /// <summary>Reads the stored setting; a value that is not a calendar reads as no calendar.</summary>
  public static OwnSchoolCalendar FromJson(JsonNode? value)
  {
    if (value is not JsonObject root || root["breaks"] is not JsonArray array)
    {
      return Empty;
    }

    var breaks = new List<OwnSchoolBreak>();
    foreach (var node in array)
    {
      if (node is JsonObject entry
          && SchoolBreakKinds.Parse(Text(entry["kind"])) is { } kind
          && Day(Text(entry["first"])) is { } first
          && Day(Text(entry["last"])) is { } last
          && last >= first)
      {
        breaks.Add(new OwnSchoolBreak(kind, first, last, Text(entry["name"])));
      }
    }

    return new OwnSchoolCalendar(Text(root["name"]), breaks);
  }

  /// <summary>This calendar with the breaks of <paramref name="schoolYears"/> replaced by <paramref name="breaks"/>.</summary>
  public OwnSchoolCalendar Replace(IReadOnlySet<string> schoolYears, IEnumerable<OwnSchoolBreak> breaks, string? name) =>
      new(name ?? Name, Breaks.Where(entry => !schoolYears.Contains(entry.SchoolYear)).Concat(breaks).OrderBy(entry => entry.First).ThenBy(entry => entry.Kind).ToArray());

  private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

  private static DateOnly? Day(string? text) =>
      DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
}

/// <summary>
/// Where home is for the school calendar on a date: the country, the region codes it stands in (most
/// specific first, the country last) and how it was found: <c>setting</c> (the user chose the school
/// region), <c>home</c> (the user's own home at that date) or <c>default</c> (the home country's
/// default region, Oslo for Norway).
/// </summary>
public sealed record HomeSchoolRegion(string Country, IReadOnlyList<string> Chain, string How)
{
  /// <summary>The most specific region code.</summary>
  public string Code => Chain[0];
}

/// <summary>A school break on a day, as special days and the calendar read it.</summary>
/// <param name="Source">"own" for the user's own calendar, else the source id of the shipped dataset.</param>
public sealed record SchoolBreakOnDay(string Name, SchoolBreakKind Kind, string Country, string Region, string SchoolYear, DateOnly First, DateOnly Last, string Source, string? Dataset);

/// <summary>What the school calendar knows of one day at home: its breaks, and whether the day is covered at all.</summary>
/// <param name="Known">
/// True when a break covers the day, or a calendar of the home region covers the day's school year
/// (between its first and last school day when it has them); its kinds of break may still leave some
/// out (<see cref="SchoolHolidays.Coverage"/> names them). False is "none known".
/// </param>
public sealed record SchoolDayAnswer(DateOnly Date, HomeSchoolRegion? Region, IReadOnlyList<SchoolBreakOnDay> Breaks, bool Known);

/// <summary>The school holidays of a date, for special days.</summary>
public interface ISchoolHolidayDays
{
  IReadOnlyList<SchoolBreakOnDay> BreaksOn(DateOnly date);

  /// <summary>
  /// Whether the school calendar knows the day at home: a break covers it, or a calendar of the home region covers
  /// its school year. Where it does not, the school rows of other calendar sources may answer.
  /// </summary>
  bool Knows(DateOnly date) => BreaksOn(date).Count > 0;
}

/// <summary>A position's country and its first-level region, from the offline geodata.</summary>
/// <param name="Municipality">In Norway, "NO-" and the four-digit municipality number; null elsewhere.</param>
/// <param name="Subdivision">The ISO 3166-2 code of the first-level region: in Norway the county ("NO-46").</param>
/// <param name="Admin1">The Natural Earth adm1_code of the admin-1 region at (or just off the coast of) the position.</param>
public sealed record PlaceRegion(string Country, string? Subdivision, string? Municipality, string? Admin1 = null);

/// <summary>The region a position lies in, from the offline geodata; null when it cannot be told.</summary>
public interface IRegionLookup
{
  PlaceRegion? RegionOf(double latitude, double longitude);
}

/// <summary>
/// Where home is for the school calendar, date by date: the school region the user chose; else the
/// region of the user's own home at that month (from the persons registry and the geodata); else
/// the home country's default region (Oslo for Norway). A home whose region cannot be told counts
/// as no home.
/// </summary>
public sealed class HomeSchoolRegions
{
  private readonly SchoolHolidayPack pack;
  private readonly HomeSchoolRegion? chosen;
  private readonly HomeSchoolRegion? fallback;
  private readonly IReadOnlyList<HomePeriod> homes;
  private readonly IRegionLookup? lookup;
  private readonly ConcurrentDictionary<GeoPoint, HomeSchoolRegion?> byPosition = new();

  public HomeSchoolRegions(SchoolHolidayPack pack, string? chosenRegion, string? homeCountry, IReadOnlyList<HomePeriod> homes, IRegionLookup? lookup)
  {
    ArgumentNullException.ThrowIfNull(pack);
    ArgumentNullException.ThrowIfNull(homes);
    this.pack = pack;
    this.homes = homes;
    this.lookup = lookup;
    chosen = chosenRegion is { Length: >= 2 } code ? new HomeSchoolRegion(code[..2], pack.Chain(code), "setting") : null;
    fallback = SchoolHolidayPack.DefaultRegion(homeCountry) is { } region
        ? new HomeSchoolRegion(region[..2], pack.Chain(region), "default")
        : homeCountry is { Length: 2 } country ? new HomeSchoolRegion(country, [country], "default") : null;
  }

  public HomeSchoolRegion? At(DateOnly date)
  {
    if (chosen is not null)
    {
      return chosen;
    }

    foreach (var home in homes)
    {
      if (home.Covers(date.Year, date.Month))
      {
        return byPosition.GetOrAdd(home.Position, RegionAt) ?? fallback;
      }
    }

    return fallback;
  }

  private HomeSchoolRegion? RegionAt(GeoPoint position)
  {
    if (lookup?.RegionOf(position.Latitude, position.Longitude) is not { } place)
    {
      return null;
    }

    if (place.Municipality is { } municipality && pack.IsRegionCode(municipality))
    {
      return new HomeSchoolRegion(place.Country, pack.Chain(municipality), "home");
    }

    if (place.Subdivision is { } subdivision)
    {
      if (pack.Region(subdivision) is not null)
      {
        return new HomeSchoolRegion(place.Country, pack.Chain(subdivision), "home");
      }

      // A first-level region the pack knows by its ISO code, such as a French département or a Swiss canton.
      var chain = new List<string>();
      foreach (var code in pack.RegionsWithIso(subdivision))
      {
        chain.AddRange(pack.Chain(code).Where(entry => !chain.Contains(entry, StringComparer.Ordinal)));
      }

      if (chain.Count > 0)
      {
        chain.Remove(place.Country);
        chain.Add(place.Country);
        return new HomeSchoolRegion(place.Country, chain, "home");
      }
    }

    return new HomeSchoolRegion(place.Country, [place.Country], "home");
  }
}

/// <summary>
/// The school holidays at home, per date: the user's own calendar first, for the kinds of break it
/// has in a school year, and the calendars shipped with the application for the rest. In a dataset
/// whose regions have their own school year rows (Norway: a municipality's calendar and its county's),
/// the most specific region with a calendar for the school year is used alone; in a dataset without
/// (the OpenHolidays countries) every region the home lies in counts. Where nothing covers the home
/// region in a school year, the answer is "none known": no pattern is ever made up. Answers are
/// computed per date on demand and cached, so nothing waits on the library.
/// </summary>
public sealed class SchoolHolidays : ISchoolHolidayDays
{
  public const string OwnSource = "own";

  private readonly SchoolHolidayPack pack;
  private readonly OwnSchoolCalendar own;
  private readonly Func<DateOnly, HomeSchoolRegion?> regionAt;
  private readonly ConcurrentDictionary<DateOnly, SchoolDayAnswer> answers = new();

  public SchoolHolidays(SchoolHolidayPack pack, OwnSchoolCalendar? own, Func<DateOnly, HomeSchoolRegion?> regionAt)
  {
    ArgumentNullException.ThrowIfNull(pack);
    ArgumentNullException.ThrowIfNull(regionAt);
    this.pack = pack;
    this.own = own ?? OwnSchoolCalendar.Empty;
    this.regionAt = regionAt;
  }

  /// <summary>The user's own school calendar.</summary>
  public OwnSchoolCalendar Own => own;

  public IReadOnlyList<SchoolBreakOnDay> BreaksOn(DateOnly date) => On(date).Breaks;

  public bool Knows(DateOnly date) => On(date).Known;

  public SchoolDayAnswer On(DateOnly date) => answers.GetOrAdd(date, Compute);

  /// <summary>
  /// Per school year from <paramref name="from"/> to <paramref name="to"/>: where the home region's
  /// school calendar comes from, the kinds of break known, or none known.
  /// </summary>
  public IReadOnlyList<SchoolYearCoverage> Coverage(DateOnly from, DateOnly to)
  {
    var result = new List<SchoolYearCoverage>();
    var first = SchoolBreakKinds.StartYear(SchoolBreakKinds.SchoolYearOf(from))!.Value;
    var last = SchoolBreakKinds.StartYear(SchoolBreakKinds.SchoolYearOf(to))!.Value;
    for (var start = first; start <= last; start++)
    {
      var schoolYear = SchoolBreakKinds.SchoolYear(start);
      var region = regionAt(new DateOnly(start, 10, 1));
      var sources = new SortedSet<string>(StringComparer.Ordinal);
      var kinds = new SortedSet<SchoolBreakKind>();
      foreach (var entry in own.Breaks.Where(entry => entry.SchoolYear == schoolYear))
      {
        sources.Add(OwnSource);
        kinds.Add(entry.Kind);
      }

      if (region is not null)
      {
        foreach (var (dataset, regionCode) in Calendars(region, schoolYear))
        {
          foreach (var entry in dataset.BreaksOf(regionCode).Where(entry => entry.SchoolYear == schoolYear && !own.Kinds.Contains((schoolYear, entry.Kind))))
          {
            sources.Add(entry.Source);
            kinds.Add(entry.Kind);
          }
        }
      }

      result.Add(new SchoolYearCoverage(schoolYear, region, kinds.Count > 0, sources.ToArray(), kinds.Select(SchoolBreakKinds.Id).ToArray()));
    }

    return result;
  }

  private SchoolDayAnswer Compute(DateOnly date)
  {
    var region = regionAt(date);
    var breaks = new List<SchoolBreakOnDay>();
    var country = region?.Country ?? string.Empty;
    var regionCode = region?.Code ?? string.Empty;
    foreach (var entry in own.Breaks)
    {
      if (date >= entry.First && date <= entry.Last)
      {
        breaks.Add(new SchoolBreakOnDay(entry.Name ?? SchoolBreakKinds.Name(entry.Kind), entry.Kind, country, regionCode, entry.SchoolYear, entry.First, entry.Last, OwnSource, null));
      }
    }

    var known = own.SchoolYears.Contains(SchoolBreakKinds.SchoolYearOf(date)) || breaks.Count > 0;
    if (region is not null)
    {
      // A day can sit in two school years' rows: the summer of the year that ended and the start of the next.
      var schoolYears = new[] { SchoolBreakKinds.SchoolYearOf(date), SchoolBreakKinds.SchoolYear(SchoolBreakKinds.StartYear(SchoolBreakKinds.SchoolYearOf(date))!.Value - 1) };
      foreach (var schoolYear in schoolYears)
      {
        foreach (var (dataset, code) in Calendars(region, schoolYear))
        {
          // A calendar with school days covers them; one without covers its school year.
          if (schoolYear == schoolYears[0] && dataset.Knows(code, schoolYear)
              && (dataset.YearOf(code, schoolYear) is not { } days || (date >= days.FirstDay && (days.LastDay is not { } lastDay || date <= lastDay))))
          {
            known = true;
          }

          foreach (var entry in dataset.BreaksOf(code))
          {
            if (entry.SchoolYear == schoolYear && entry.Contains(date) && !own.Kinds.Contains((entry.SchoolYear, entry.Kind)))
            {
              breaks.Add(new SchoolBreakOnDay(entry.DisplayName, entry.Kind, region.Country, code, entry.SchoolYear, entry.First, entry.Last, entry.Source, dataset.Id));
            }
          }
        }
      }
    }

    return new SchoolDayAnswer(date, region, breaks, known || breaks.Count > 0);
  }

  /// <summary>
  /// The datasets and region codes whose rows make the home region's calendar for a school year.
  /// Where a region of the chain has its own year rows, the most specific such region alone; else
  /// every region of the chain the dataset knows for that year. The first dataset with breaks for
  /// the school year answers alone, so two sources of one country never both count.
  /// </summary>
  private IEnumerable<(SchoolDataset Dataset, string Region)> Calendars(HomeSchoolRegion region, string schoolYear)
  {
    foreach (var dataset in pack.Datasets)
    {
      var calendars = new List<(SchoolDataset, string)>();
      var withYear = region.Chain.FirstOrDefault(code => dataset.HasYear(code, schoolYear));
      if (withYear is not null)
      {
        calendars.Add((dataset, withYear));
      }
      else
      {
        calendars.AddRange(region.Chain.Where(code => dataset.Knows(code, schoolYear)).Select(code => (dataset, code)));
      }

      foreach (var calendar in calendars)
      {
        yield return calendar;
      }

      if (calendars.Any(calendar => dataset.Knows(calendar.Item2, schoolYear)))
      {
        yield break;
      }
    }
  }
}

/// <summary>
/// Where the home region's school calendar of one school year comes from: the user's own calendar
/// ("own"), source ids of the shipped datasets, or nothing ("none known").
/// </summary>
public sealed record SchoolYearCoverage(string SchoolYear, HomeSchoolRegion? Region, bool Known, IReadOnlyList<string> Sources, IReadOnlyList<string> Kinds);
