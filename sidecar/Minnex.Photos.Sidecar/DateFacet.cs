// The Dates dimension: year, month and day in calendar order, with years newest first. A date known
// only to the month sits under its month as "Day not known"; a date known only to the year, a
// season, a range or "around" a year sits under its year as "Month not known"; an undated minnex
// item holds "No date", always last. Node ids are stable and semantic: "date:2024",
// "date:2024-05", "date:2024-05-17", "date:2024-05~", "date:2024~" and "date:none".

namespace Minnex.Photos.Sidecar;

using System.Globalization;

internal static class DateFacet
{
  public const string DimensionKey = "date";

  public const string NoDateId = "date:none";

  public static FacetDimensionDefinition Definition { get; } = new(
      DimensionKey,
      "Dates",
      "Date",
      FacetDimensionKind.Hierarchy,
      FacetDimensionOptions.NaturalOrder,
      FacetPresentation.Calendar);

  public static string YearId(int year) => string.Create(CultureInfo.InvariantCulture, $"date:{year:D4}");

  public static string MonthId(int year, int month) => string.Create(CultureInfo.InvariantCulture, $"date:{year:D4}-{month:D2}");

  public static string DayId(DateOnly day) => string.Create(CultureInfo.InvariantCulture, $"date:{day.Year:D4}-{day.Month:D2}-{day.Day:D2}");

  public static string MonthNotKnownId(int year) => string.Create(CultureInfo.InvariantCulture, $"date:{year:D4}~");

  public static string DayNotKnownId(int year, int month) => string.Create(CultureInfo.InvariantCulture, $"date:{year:D4}-{month:D2}~");

  /// <summary>Adds the year, month and day nodes of a known day and returns the day's id.</summary>
  public static string AddDay(FacetIndexBatch batch, DateOnly day)
  {
    AddMonth(batch, day.Year, day.Month);
    var id = DayId(day);
    var weekday = CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(day.DayOfWeek);
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(id, $"{weekday} {day.Day.ToString(CultureInfo.InvariantCulture)}", MonthId(day.Year, day.Month), day.Day));
    return id;
  }

  /// <summary>Adds the nodes of a date known to the month only and returns the id of its "Day not known" node.</summary>
  public static string AddDayNotKnown(FacetIndexBatch batch, int year, int month)
  {
    AddMonth(batch, year, month);
    var id = DayNotKnownId(year, month);
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(id, "Day not known", MonthId(year, month), 32));
    return id;
  }

  /// <summary>Adds the nodes of a date known only roughly within a year and returns the id of its "Month not known" node.</summary>
  public static string AddMonthNotKnown(FacetIndexBatch batch, int year)
  {
    AddYear(batch, year);
    var id = MonthNotKnownId(year);
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(id, "Month not known", YearId(year), 13));
    return id;
  }

  /// <summary>Adds the "No date" node and returns its id.</summary>
  public static string AddNoDate(FacetIndexBatch batch)
  {
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(NoDateId, "No date", null, long.MaxValue, Flags: FacetNodeFlags.Missing));
    return NoDateId;
  }

  private static void AddYear(FacetIndexBatch batch, int year) =>
      batch.UpsertNode(DimensionKey, new FacetNodeSpec(YearId(year), year.ToString(CultureInfo.InvariantCulture), null, -year));

  private static void AddMonth(FacetIndexBatch batch, int year, int month)
  {
    AddYear(batch, year);
    var name = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month);
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(MonthId(year, month), name, YearId(year), month));
  }
}
