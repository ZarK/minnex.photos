using System.Collections.Concurrent;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The kind of a calendar day row.</summary>
public enum CalendarDayKind
{
  Public,
  Observance,
  Tradition,
  Flag,
  Religious,
  School,
  Season,
}

/// <summary>
/// A named day of a country (holidays, observances, traditions, flag days and school holidays), of a religion, or of
/// the seasons. A school holiday spanning several days has one row per day. <see cref="Subdivision"/> is set for a
/// day of one subdivision of the country only (a state, county or canton); <see cref="LocalName"/> is the name in the
/// country's own language when the calendar data has one.
/// </summary>
public sealed record CalendarDay(
    DateOnly Date,
    string Name,
    CalendarDayKind Kind,
    string? Country = null,
    string? Religion = null,
    string? Subdivision = null,
    string? LocalName = null);

/// <summary>
/// A source of calendar days. Holidays, observances, flag days and traditions come from the calendar pack shipped
/// with the application; religious days and the seasons are computed. A source answers per local date and loads
/// only what that date and country need.
/// </summary>
public interface ICalendarDaySource
{
  /// <summary>The source's days on a date that belong to no country (religious days and seasons), in the source's own order.</summary>
  IReadOnlyList<CalendarDay> DaysOn(DateOnly date) => [];

  /// <summary>
  /// The source's days of a country on a date: the national days and, when <paramref name="subdivision"/> is given,
  /// the days of that subdivision, without the national days that do not apply there.
  /// </summary>
  IReadOnlyList<CalendarDay> DaysOn(DateOnly date, string country, string? subdivision) => [];
}

/// <summary>
/// Spring equinox, Midsummer, Autumn equinox and Midwinter: the UTC day of each, from Meeus, Astronomical
/// Algorithms, chapter 27 (the mean instant corrected by the 24 periodic terms, then terrestrial time turned into
/// universal time).
/// </summary>
public sealed class SeasonCalendar : ICalendarDaySource
{
  public const string SpringEquinox = "Spring equinox";
  public const string Midsummer = "Midsummer";
  public const string AutumnEquinox = "Autumn equinox";
  public const string Midwinter = "Midwinter";

  private static readonly string[] Names = [SpringEquinox, Midsummer, AutumnEquinox, Midwinter];

  // Table 27.C: A, B (degrees), C (degrees per Julian century).
  private static readonly (double A, double B, double C)[] PeriodicTerms =
  [
      (485, 324.96, 1934.136), (203, 337.23, 32964.467), (199, 342.08, 20.186), (182, 27.85, 445267.112),
      (156, 73.14, 45036.886), (136, 171.52, 22518.443), (77, 222.54, 65928.934), (74, 296.72, 3034.906),
      (70, 243.58, 9037.513), (58, 119.81, 33718.147), (52, 297.17, 150.678), (50, 21.02, 2281.226),
      (45, 247.54, 29929.562), (44, 325.15, 31555.956), (29, 60.93, 4443.417), (18, 155.12, 67555.328),
      (17, 288.79, 4562.452), (16, 198.04, 62894.029), (14, 199.76, 31436.921), (12, 95.39, 14577.848),
      (12, 287.11, 31931.756), (12, 320.81, 34777.259), (9, 227.73, 1222.114), (8, 15.45, 16859.074),
  ];

  // Terrestrial time minus universal time in seconds at the start of each decade, 1800 to 2030.
  private static readonly (int Year, double Seconds)[] DeltaT =
  [
      (1800, 13.7), (1810, 12.5), (1820, 11.9), (1830, 7.1), (1840, 5.4), (1850, 6.8), (1860, 7.7), (1870, 1.4),
      (1880, -5.5), (1890, -5.9), (1900, -2.7), (1910, 10.5), (1920, 21.2), (1930, 24.0), (1940, 24.3), (1950, 29.1),
      (1960, 33.2), (1970, 40.2), (1980, 50.5), (1990, 56.9), (2000, 63.8), (2010, 66.1), (2020, 69.4), (2030, 72.0),
  ];

  private readonly ConcurrentDictionary<int, CalendarDay[]> years = new();

  public IReadOnlyList<CalendarDay> DaysOn(DateOnly date)
  {
    var days = years.GetOrAdd(date.Year, DaysOf);
    return days.Where(day => day.Date == date).ToArray();
  }

  /// <summary>The four season days of a year, in calendar order.</summary>
  public static CalendarDay[] DaysOf(int year) =>
      Enumerable.Range(0, 4).Select(index => new CalendarDay(DateOnly.FromDateTime(InstantUtc(year, index)), Names[index], CalendarDayKind.Season)).ToArray();

  /// <summary>The instant of the March equinox (0), June solstice (1), September equinox (2) or December solstice (3) in UTC.</summary>
  public static DateTime InstantUtc(int year, int season)
  {
    var jde = JulianEphemerisDay(year, season);
    var universal = jde - (DeltaTSeconds(year) / 86_400);
    return new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(universal - 2_451_545.0);
  }

  /// <summary>The Julian Ephemeris Day of the event, in terrestrial time.</summary>
  public static double JulianEphemerisDay(int year, int season)
  {
    if (season is < 0 or > 3)
    {
      throw new ArgumentOutOfRangeException(nameof(season), "A season index is 0 to 3.");
    }

    var mean = MeanJulianEphemerisDay(year, season);
    var t = (mean - 2_451_545.0) / 36_525;
    var w = Radians((35_999.373 * t) - 2.47);
    var lambda = 1 + (0.0334 * Math.Cos(w)) + (0.0007 * Math.Cos(2 * w));
    var sum = 0.0;
    foreach (var (a, b, c) in PeriodicTerms)
    {
      sum += a * Math.Cos(Radians(b + (c * t)));
    }

    return mean + (0.00001 * sum / lambda);
  }

  private static double MeanJulianEphemerisDay(int year, int season)
  {
    if (year < 1000)
    {
      var y = year / 1000.0;
      return season switch
      {
        0 => 1_721_139.29189 + (365_242.13740 * y) + (0.06134 * y * y) + (0.00111 * y * y * y) - (0.00071 * y * y * y * y),
        1 => 1_721_233.25401 + (365_241.72562 * y) - (0.05323 * y * y) + (0.00907 * y * y * y) + (0.00025 * y * y * y * y),
        2 => 1_721_325.70455 + (365_242.49558 * y) - (0.11677 * y * y) - (0.00297 * y * y * y) + (0.00074 * y * y * y * y),
        _ => 1_721_414.39987 + (365_242.88257 * y) - (0.00769 * y * y) - (0.00933 * y * y * y) - (0.00006 * y * y * y * y),
      };
    }

    var x = (year - 2000) / 1000.0;
    return season switch
    {
      0 => 2_451_623.80984 + (365_242.37404 * x) + (0.05169 * x * x) - (0.00411 * x * x * x) - (0.00057 * x * x * x * x),
      1 => 2_451_716.56767 + (365_241.62603 * x) + (0.00325 * x * x) + (0.00888 * x * x * x) - (0.00030 * x * x * x * x),
      2 => 2_451_810.21715 + (365_242.01767 * x) - (0.11575 * x * x) + (0.00337 * x * x * x) + (0.00078 * x * x * x * x),
      _ => 2_451_900.05952 + (365_242.74049 * x) - (0.06223 * x * x) - (0.00823 * x * x * x) + (0.00032 * x * x * x * x),
    };
  }

  /// <summary>Terrestrial time minus universal time in seconds, interpolated in the table by decade.</summary>
  internal static double DeltaTSeconds(int year)
  {
    if (year <= DeltaT[0].Year)
    {
      return DeltaT[0].Seconds;
    }

    for (var index = 1; index < DeltaT.Length; index++)
    {
      if (year <= DeltaT[index].Year)
      {
        var (fromYear, from) = DeltaT[index - 1];
        var (toYear, to) = DeltaT[index];
        return from + ((to - from) * (year - fromYear) / (toYear - fromYear));
      }
    }

    // Beyond the table the difference has grown by about a third of a second a year.
    return DeltaT[^1].Seconds + (0.3 * (year - DeltaT[^1].Year));
  }

  private static double Radians(double degrees) => degrees * Math.PI / 180;
}
