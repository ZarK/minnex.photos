using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A date known only roughly: a month of a year, a season of a year, a year, a range of years, or
/// around a year. Its representative moment, at 12:00 in the middle of what is known, orders it
/// among other minnex items; it is never shown as a date and never used as a time of day.
/// </summary>
/// <param name="Precision">One of <c>month</c>, <c>season</c>, <c>year</c>, <c>range</c>, <c>about</c>.</param>
/// <param name="Season">One of <c>winter</c>, <c>spring</c>, <c>summer</c>, <c>autumn</c> for a season.</param>
/// <param name="Order">
/// The place of the photo in the order the user put it in with others of the same date (a rough sort), in milliseconds
/// after the representative moment: it breaks the tie between photos with one rough date, and is never shown.
/// </param>
public sealed record RoughDate(string Precision, int? Year, int? Month = null, string? Season = null, int? FromYear = null, int? ToYear = null, int Order = 0)
{
  /// <summary>The most an <see cref="Order"/> can be: it keeps the moment inside the day of the representative moment.</summary>
  public const int MaxOrder = 43_199_999;

  /// <summary>The first year a rough date may name.</summary>
  public const int FirstYear = 1850;

  /// <summary>Each season and the month in its middle: winter of a year sorts in January of that year.</summary>
  public static IReadOnlyDictionary<string, int> SeasonMiddleMonths { get; } = new Dictionary<string, int>(StringComparer.Ordinal)
  {
    ["winter"] = 1,
    ["spring"] = 4,
    ["summer"] = 7,
    ["autumn"] = 10,
  };

  public static RoughDate OfMonth(int year, int month) => new(CapturePrecision.Month, year, Month: month);

  public static RoughDate OfSeason(int year, string season) => new(CapturePrecision.Season, year, Season: season);

  public static RoughDate OfYear(int year) => new(CapturePrecision.Year, year);

  public static RoughDate About(int year) => new(CapturePrecision.About, year);

  /// <summary>A range of years; years given in reverse are stored in order.</summary>
  public static RoughDate OfRange(int fromYear, int toYear) =>
          new(CapturePrecision.Range, null, FromYear: Math.Min(fromYear, toYear), ToYear: Math.Max(fromYear, toYear));

  /// <summary>
  /// The moment that orders the date: the 15th of the month; the 15th of the season's middle month;
  /// 1 July of the year (also around a year); 1 July of the middle year of a range, halves rounded
  /// up. Always at 12:00.
  /// </summary>
  public DateTime RepresentativeMoment => Precision switch
  {
    CapturePrecision.Month => new DateTime(Year!.Value, Month!.Value, 15, 12, 0, 0),
    CapturePrecision.Season => new DateTime(Year!.Value, SeasonMiddleMonths[Season!], 15, 12, 0, 0),
    CapturePrecision.Range => new DateTime((FromYear!.Value + ToYear!.Value + 1) / 2, 7, 1, 12, 0, 0),
    CapturePrecision.Year or CapturePrecision.About => new DateTime(Year!.Value, 7, 1, 12, 0, 0),
    _ => throw new InvalidOperationException($"'{Precision}' is not a rough date precision."),
  };

  /// <summary>The representative moment moved on by the user's order among photos of the same date: what the date sorts by.</summary>
  public DateTime OrderedMoment => RepresentativeMoment.AddMilliseconds(Math.Clamp(Order, 0, MaxOrder));

  /// <summary>The same date at another place in the user's order.</summary>
  public RoughDate WithOrder(int order) => this with { Order = Math.Clamp(order, 0, MaxOrder) };

  /// <summary>The representative moment as <c>yyyy-MM-ddTHH:mm:ss</c>.</summary>
  public string MomentText => RepresentativeMoment.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

  /// <summary>
  /// Why the date cannot be stored, or null when it can: the fields its precision needs, years from
  /// <see cref="FirstYear"/> to the current year, a month from 1 to 12, a known season, and a range
  /// in order.
  /// </summary>
  public string? Problem(int currentYear)
  {
    bool YearOk(int? year) => year is { } value && value >= FirstYear && value <= currentYear;
    return Precision switch
    {
      CapturePrecision.Month when !YearOk(Year) || Month is not (>= 1 and <= 12) => "A month needs a year and a month from 1 to 12.",
      CapturePrecision.Season when !YearOk(Year) || Season is null || !SeasonMiddleMonths.ContainsKey(Season) => "A season needs a year and one of winter, spring, summer or autumn.",
      CapturePrecision.Year or CapturePrecision.About when !YearOk(Year) => $"A year must lie between {FirstYear} and this year.",
      CapturePrecision.Range when !YearOk(FromYear) || !YearOk(ToYear) || FromYear > ToYear => $"A range needs a first and a last year in order, between {FirstYear} and this year.",
      CapturePrecision.Month or CapturePrecision.Season or CapturePrecision.Year or CapturePrecision.About or CapturePrecision.Range => null,
      _ => $"'{Precision}' is not a rough date precision.",
    };
  }
}
