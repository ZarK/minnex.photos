using System.Collections.Concurrent;
using System.Globalization;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The religious days the sidecar computes with the calendars of .NET: Christian days from the Gregorian Easter,
/// Orthodox days from the Julian Easter, Jewish days from the Hebrew calendar, Islamic days from the Umm al-Qura
/// calendar and Chinese days from the Chinese lunisolar calendar (Qingming from the sun's position). A calendar
/// gives no day outside the years it covers: Hebrew 1583 to 2239, Umm al-Qura 30 April 1900 to 16 November 2077,
/// Chinese 1901 to 2100. Hindu and Buddhist days come from the calendar pack.
/// </summary>
public sealed class ReligiousCalendar : ICalendarDaySource
{
  public const string Christian = "christian";
  public const string Orthodox = "orthodox";
  public const string Jewish = "jewish";
  public const string Islamic = "islamic";
  public const string Chinese = "chinese";

  // Hebrew months numbered from Tishrei in a common year; in a leap year Adar II is month 7 and later months move up one.
  private const int Tishrei = 1;
  private const int Kislev = 3;
  private const int Adar = 6;
  private const int Nisan = 7;
  private const int Sivan = 9;

  private static readonly HebrewCalendar Hebrew = new();
  private static readonly UmAlQuraCalendar UmAlQura = new();
  private static readonly ChineseLunisolarCalendar ChineseCalendar = new();
  private static readonly JulianCalendar Julian = new();
  private static readonly int HebrewFirstYear = Hebrew.GetYear(Hebrew.MinSupportedDateTime);
  private static readonly int HebrewLastYear = Hebrew.GetYear(Hebrew.MaxSupportedDateTime);

  private readonly ConcurrentDictionary<int, CalendarDay[]> years = new();

  /// <summary>One shared calendar for the process: its years are computed once.</summary>
  public static ReligiousCalendar Shared { get; } = new();

  public IReadOnlyList<CalendarDay> DaysOn(DateOnly date)
  {
    var days = years.GetOrAdd(date.Year, DaysOf);
    return days.Where(day => day.Date == date).ToArray();
  }

  /// <summary>The computed religious days of a year, per religion in the order of its calendar.</summary>
  public static CalendarDay[] DaysOf(int year)
  {
    var days = new List<CalendarDay>();
    void Add(string religion, string name, DateOnly? date)
    {
      if (date is { } day && day.Year == year)
      {
        days.Add(new CalendarDay(day, name, CalendarDayKind.Religious, Religion: religion));
      }
    }

    var easter = GregorianEaster(year);
    Add(Christian, "Ash Wednesday", easter.AddDays(-46));
    Add(Christian, "Palm Sunday", easter.AddDays(-7));
    Add(Christian, "Good Friday", easter.AddDays(-2));
    Add(Christian, "Easter Sunday", easter);
    Add(Christian, "Ascension Day", easter.AddDays(39));
    Add(Christian, "Pentecost", easter.AddDays(49));
    Add(Christian, "Epiphany", new DateOnly(year, 1, 6));
    Add(Christian, "All Saints", new DateOnly(year, 11, 1));
    Add(Christian, "Christmas Eve", new DateOnly(year, 12, 24));
    Add(Christian, "Christmas Day", new DateOnly(year, 12, 25));

    // The fourth Sunday of Advent is the last Sunday on or before Christmas Eve.
    var eve = new DateOnly(year, 12, 24);
    var fourth = eve.AddDays(-(((int)eve.DayOfWeek - (int)DayOfWeek.Sunday + 7) % 7));
    string[] advent = ["First", "Second", "Third", "Fourth"];
    for (var index = 0; index < advent.Length; index++)
    {
      Add(Christian, $"{advent[index]} Sunday of Advent", fourth.AddDays(-7 * (3 - index)));
    }

    var orthodox = JulianEaster(year);
    Add(Orthodox, "Clean Monday", orthodox.AddDays(-48));
    Add(Orthodox, "Orthodox Good Friday", orthodox.AddDays(-2));
    Add(Orthodox, "Orthodox Easter", orthodox);
    Add(Orthodox, "Orthodox Pentecost", orthodox.AddDays(49));
    Add(Orthodox, "Orthodox Christmas", JulianChristmasIn(year));

    // Spring days fall in the Hebrew year that began the autumn before; autumn days in the one that begins that autumn.
    Add(Jewish, "Purim", HebrewDay(year + 3760, Adar, 14, secondAdar: true));
    Add(Jewish, "Passover", HebrewDay(year + 3760, Nisan, 15));
    Add(Jewish, "Shavuot", HebrewDay(year + 3760, Sivan, 6));
    Add(Jewish, "Rosh Hashanah", HebrewDay(year + 3761, Tishrei, 1));
    Add(Jewish, "Yom Kippur", HebrewDay(year + 3761, Tishrei, 10));
    Add(Jewish, "Sukkot", HebrewDay(year + 3761, Tishrei, 15));
    Add(Jewish, "Hanukkah", HebrewDay(year + 3761, Kislev, 25));

    foreach (var (name, month, day) in new[] { ("Ramadan begins", 9, 1), ("Eid al-Fitr", 10, 1), ("Eid al-Adha", 12, 10), ("Islamic New Year", 1, 1), ("Mawlid", 3, 12), ("Laylat al-Qadr", 9, 27) })
    {
      // A Gregorian year can hold a Hijri day twice.
      foreach (var date in IslamicDays(year, month, day))
      {
        Add(Islamic, name, date);
      }
    }

    Add(Chinese, "Lunar New Year", ChineseDay(year, 1, 1));
    Add(Chinese, "Qingming", Qingming(year));
    Add(Chinese, "Dragon Boat Festival", ChineseDay(year, 5, 5));
    Add(Chinese, "Mid-Autumn Festival", ChineseDay(year, 8, 15));
    return [.. days];
  }

  /// <summary>Easter Sunday of the Gregorian calendar (the anonymous Gregorian algorithm in Meeus, chapter 8).</summary>
  public static DateOnly GregorianEaster(int year)
  {
    int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3;
    int h = ((19 * a) + b - d - g + 15) % 30, i = c / 4, k = c % 4, l = (32 + (2 * e) + (2 * i) - h - k) % 7;
    int m = (a + (11 * h) + (22 * l)) / 451, month = (h + l - (7 * m) + 114) / 31, day = ((h + l - (7 * m) + 114) % 31) + 1;
    return new DateOnly(year, month, day);
  }

  /// <summary>Easter Sunday of the Julian calendar (Meeus, chapter 8) as a Gregorian date.</summary>
  public static DateOnly JulianEaster(int year)
  {
    int a = year % 4, b = year % 7, c = year % 19, d = ((19 * c) + 15) % 30, e = ((2 * a) + (4 * b) - d + 34) % 7;
    int month = (d + e + 114) / 31, day = ((d + e + 114) % 31) + 1;
    return DateOnly.FromDateTime(Julian.ToDateTime(year, month, day, 0, 0, 0, 0));
  }

  /// <summary>The Gregorian date in <paramref name="year"/> of 25 December of the Julian calendar, if one falls in it.</summary>
  public static DateOnly? JulianChristmasIn(int year)
  {
    foreach (var julianYear in new[] { year - 1, year })
    {
      if (Try(Julian, julianYear, 12, 25) is { } date && date.Year == year)
      {
        return date;
      }
    }

    return null;
  }

  /// <summary>
  /// The day on which the sun's apparent longitude reaches 15° in China Standard Time (UTC+8): the solar term
  /// Qingming. The sun's position is Meeus' chapter 25 (about 0.01°, a quarter of an hour).
  /// </summary>
  public static DateOnly Qingming(int year)
  {
    var jde = SeasonCalendar.JulianEphemerisDay(year, 0) + 15.2;
    for (var step = 0; step < 6; step++)
    {
      var difference = 15 - ApparentSolarLongitude(jde);
      difference -= 360 * Math.Round(difference / 360);
      jde += difference / 0.9856;
    }

    var universal = jde - (SeasonCalendar.DeltaTSeconds(year) / 86_400);
    var china = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(universal - 2_451_545.0).AddHours(8);
    return DateOnly.FromDateTime(china);
  }

  /// <summary>The sun's apparent longitude in degrees at a Julian Ephemeris Day (Meeus, chapter 25).</summary>
  public static double ApparentSolarLongitude(double jde)
  {
    var t = (jde - 2_451_545.0) / 36_525;
    var l0 = 280.46646 + (36_000.76983 * t) + (0.0003032 * t * t);
    var m = Radians(357.52911 + (35_999.05029 * t) - (0.0001537 * t * t));
    var center = ((1.914602 - (0.004817 * t) - (0.000014 * t * t)) * Math.Sin(m)) + ((0.019993 - (0.000101 * t)) * Math.Sin(2 * m)) + (0.000289 * Math.Sin(3 * m));
    var omega = Radians(125.04 - (1_934.136 * t));
    var apparent = l0 + center - 0.00569 - (0.00478 * Math.Sin(omega));
    return ((apparent % 360) + 360) % 360;
  }

  private static DateOnly? HebrewDay(int hebrewYear, int commonMonth, int day, bool secondAdar = false)
  {
    if (hebrewYear < HebrewFirstYear || hebrewYear > HebrewLastYear)
    {
      return null;
    }

    var leap = Hebrew.IsLeapYear(hebrewYear);
    var month = leap && (commonMonth > Adar || (commonMonth == Adar && secondAdar)) ? commonMonth + 1 : commonMonth;
    return Try(Hebrew, hebrewYear, month, day);
  }

  private static IEnumerable<DateOnly> IslamicDays(int year, int month, int day)
  {
    // The Hijri year is about 11 days shorter, so Gregorian year y holds parts of Hijri years y - 580 to y - 578.
    for (var hijri = year - 581; hijri <= year - 577; hijri++)
    {
      if (Try(UmAlQura, hijri, month, day) is { } date && date.Year == year)
      {
        yield return date;
      }
    }
  }

  private static DateOnly? ChineseDay(int year, int month, int day)
  {
    if (year < ChineseCalendar.MinSupportedDateTime.Year || year > ChineseCalendar.MaxSupportedDateTime.Year - 1)
    {
      return null;
    }

    // A leap month takes the number after the month it repeats, so the months from it on move up one.
    var leap = ChineseCalendar.GetLeapMonth(year);
    return Try(ChineseCalendar, year, leap > 0 && leap <= month ? month + 1 : month, day);
  }

  private static DateOnly? Try(Calendar calendar, int year, int month, int day)
  {
    try
    {
      return DateOnly.FromDateTime(calendar.ToDateTime(year, month, day, 0, 0, 0, 0));
    }
    catch (ArgumentOutOfRangeException)
    {
      return null;
    }
  }

  private static double Radians(double degrees) => degrees * Math.PI / 180;
}
