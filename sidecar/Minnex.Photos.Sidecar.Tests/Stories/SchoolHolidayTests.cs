using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// School holidays: the shipped calendars load with their sources, lookups at home give the
/// published dates, a municipality's calendar comes before its county's, the home region follows
/// the user's homes by date with Oslo as the Norwegian default, nothing is made up where no calendar
/// covers a region or year, the user's own calendar wins per kind of break, and a school calendar
/// file imports as the breaks it holds.
/// </summary>
internal static class SchoolHolidayTests
{
  public static void Run()
  {
    ShippedDatasetsLoadWithTheirSources();
    OsloDefaultGivesThePublishedBreaks();
    CountiesAndMunicipalitiesHaveTheirOwnWeeks();
    NothingIsMadeUpWhereNoCalendarCovers();
    OpenHolidaysRegionsFromTheHomeIsoCode();
    OwnCalendarWinsPerKindOfBreak();
    CalendarFilesImportTheirBreaks();
    CalendarFilesRoundTripThePublishedBreaks();
    SchoolCalendarCommandsAreLoggedAndUndone();
    HomeRegionFollowsTheHomesByDate();
    SpecialDaysShowTheHomeSchoolHolidays();
    GeodataGivesTheCountyAndTheRegion();
    MeasureLookups();
  }

  private static SchoolHolidays Lookup(string? region = null, string? homeCountry = "NO", OwnSchoolCalendar? own = null)
  {
    var pack = SchoolHolidayPack.Shipped;
    var homes = new HomeSchoolRegions(pack, region, homeCountry, [], null);
    return new SchoolHolidays(pack, own, homes.At);
  }

  private static string[] Names(SchoolHolidays school, int year, int month, int day) =>
      school.On(new DateOnly(year, month, day)).Breaks.Select(entry => entry.Name).ToArray();

  private static void ShippedDatasetsLoadWithTheirSources()
  {
    var pack = SchoolHolidayPack.Shipped;
    var norway = pack.Datasets.Single(dataset => dataset.Id == "no");
    var world = pack.Datasets.Single(dataset => dataset.Id == "openholidays");
    Check(norway.Breaks.Count > 300 && norway.Years.Count > 50, $"The Norwegian calendars hold their breaks and school years; got {norway.Breaks.Count} breaks in {norway.Years.Count} years.");
    Check(world.Breaks.Count > 4_000 && world.Regions.ContainsKey("DE-BY") && world.Regions["FR-IF-PA"].Iso == "FR-75", $"The OpenHolidays countries hold their school holidays; got {world.Breaks.Count}.");
    Check(world.Attribution.Contains("OpenHolidays API Data", StringComparison.Ordinal) && world.Attribution.Contains("Open Database License", StringComparison.Ordinal), "The ODbL attribution line ships with the data.");
    Check(world.Licence.StartsWith("ODbL-1.0", StringComparison.Ordinal) && norway.Attribution.Contains("NLOD 2.0", StringComparison.Ordinal), "Each dataset names its licence.");
    foreach (var dataset in pack.Datasets)
    {
      foreach (var entry in dataset.Breaks)
      {
        Check(dataset.Sources.ContainsKey(entry.Source), $"{dataset.Id}: the break {entry.First}..{entry.Last} names its source.");
        Check(entry.Last >= entry.First && entry.Last.DayNumber - entry.First.DayNumber < 130, $"{dataset.Id}: the break {entry.First}..{entry.Last} is a break.");
      }

      foreach (var source in dataset.Sources.Values)
      {
        Check((source.Url.StartsWith("https://", StringComparison.Ordinal) || source.Url.StartsWith("http://", StringComparison.Ordinal)) && DateOnly.TryParseExact(source.Retrieved, "yyyy-MM-dd", out _), $"{dataset.Id}: the source {source.Id} has an address and a retrieval date.");
      }
    }

    // Every Norwegian break sits inside its school year's school days, and no two breaks of a region's year overlap.
    var years = norway.Years.ToDictionary(year => (year.Region, year.SchoolYear));
    foreach (var group in norway.Breaks.Where(entry => entry.Kind != SchoolBreakKind.Summer).GroupBy(entry => (Region: entry.Regions[0], entry.SchoolYear)))
    {
      var year = years[group.Key];
      var ordered = group.OrderBy(entry => entry.First).ToArray();
      for (var index = 0; index < ordered.Length; index++)
      {
        Check(ordered[index].First > year.FirstDay && (year.LastDay is not { } last || ordered[index].Last < last), $"{group.Key}: the {ordered[index].Kind} break lies between the first and last school day.");
        Check(index == 0 || ordered[index].First > ordered[index - 1].Last, $"{group.Key}: breaks do not overlap.");
      }
    }

    foreach (var county in new[] { "NO-03", "NO-11", "NO-15", "NO-18", "NO-31", "NO-32", "NO-33", "NO-34", "NO-39", "NO-40", "NO-42", "NO-46", "NO-50", "NO-55", "NO-56" })
    {
      Check(norway.Breaks.Any(entry => entry.Regions.Contains(county)), $"The county {county} has calendar data.");
    }
  }

  private static void OsloDefaultGivesThePublishedBreaks()
  {
    // Oslo kommune, forskrift om skole- og feriedager 2026-2027 (Lovdata FOR-2025-06-25-3097) and its web page for 2027-2028.
    var oslo = Lookup();
    var region = oslo.On(new DateOnly(2026, 9, 30)).Region!;
    Check(region.Code == "NO-03" && region.How == "default" && region.Country == "NO", $"Without a home, Norway's school region is Oslo; got {region.Code} ({region.How}).");
    Check(Names(oslo, 2026, 9, 28).SequenceEqual(["Autumn break"]) && Names(oslo, 2026, 10, 2).SequenceEqual(["Autumn break"]), "The autumn break is week 40, 28 September to 2 October 2026.");
    Check(Names(oslo, 2026, 10, 5).Length == 0 && oslo.On(new DateOnly(2026, 10, 5)).Known, "The next Monday is a school day, and known to be.");
    Check(Names(oslo, 2027, 1, 3).SequenceEqual(["Christmas holidays"]) && Names(oslo, 2027, 1, 4).Length == 0, "The Christmas holidays end the day before the first school day, 4 January 2027.");
    Check(Names(oslo, 2027, 2, 22).SequenceEqual(["Winter break"]) && Names(oslo, 2027, 3, 30).SequenceEqual(["Easter break"]), "Winter break in week 8; the Easter break runs to Tuesday 30 March 2027.");
    Check(Names(oslo, 2027, 5, 7).SequenceEqual(["Day off"]) && Names(oslo, 2027, 5, 6).Length == 0, "The Friday after Ascension Day is a day off; Ascension Day itself is a public holiday, not a school break.");
    Check(Names(oslo, 2027, 6, 19).SequenceEqual(["Summer holidays"]) && Names(oslo, 2027, 8, 15).SequenceEqual(["Summer holidays"]) && Names(oslo, 2027, 8, 16).Length == 0, "The summer holidays run from the day after the last school day (18 June 2027) to the day before the first (16 August 2027).");
    Check(Names(oslo, 2027, 9, 13).SequenceEqual(["Day off"]) && Names(oslo, 2028, 4, 18).SequenceEqual(["Easter break"]), "Election day 2027 and the Easter break of 2028 come from the published 2027-2028 calendar.");
    Check(Names(oslo, 2016, 10, 5).SequenceEqual(["Autumn break"]) && Names(oslo, 2020, 4, 14).SequenceEqual(["Easter break"]), "Older Oslo school years come from Utdanningsetaten's published school calendars.");
    Check(Names(oslo, 2021, 9, 13).SequenceEqual(["Day off"]) && Names(oslo, 2023, 1, 1).SequenceEqual(["Christmas holidays"]) && Names(oslo, 2023, 1, 2).SequenceEqual(["Day off"]) && Names(oslo, 2023, 1, 3).Length == 0, "The archived Oslo pages give 2021-22 to 2023-24: election day 2021, and 2 January 2023 off after the Christmas holidays.");
    Check(Names(oslo, 2023, 7, 1).SequenceEqual(["Summer holidays"]) && Names(oslo, 2023, 8, 21).Length == 0, "The summer of 2023 runs from the last school day of 2022-23 to the first of 2023-24.");
    Check(Names(oslo, 2018, 12, 21).SequenceEqual(["Christmas holidays"]) && Names(oslo, 2019, 1, 2).SequenceEqual(["Christmas holidays"]) && Names(oslo, 2019, 1, 3).Length == 0 && Names(oslo, 2019, 8, 16).SequenceEqual(["Summer holidays"]), "The archived Oslo page of August 2018 gives 2018-19: Christmas from 21 December to 2 January, and the summer of 2019.");
    Check(Names(oslo, 2018, 3, 26).SequenceEqual(["Easter break"]) && Names(oslo, 2018, 6, 22).SequenceEqual(["Summer holidays"]) && Names(oslo, 2018, 6, 21).Length == 0, "The archived page of September 2017 gives 2017-18, whose last school day was Thursday 21 June 2018.");
    Check(Names(oslo, 2014, 10, 1).SequenceEqual(["Autumn break"]) && Names(oslo, 2015, 5, 15).SequenceEqual(["Day off"]) && Names(oslo, 2015, 7, 1).SequenceEqual(["Summer holidays"]), "Utdanningsetaten's archived page of October 2014 gives 2014-15.");
    Check(Names(oslo, 2013, 4, 2).SequenceEqual(["Easter break"]) && Names(oslo, 2013, 9, 9).SequenceEqual(["Day off"]) && Names(oslo, 2014, 5, 30).SequenceEqual(["Day off"]), "Its pages of 2013 give 2012-13 and 2013-14.");
    Check(Names(oslo, 2011, 10, 3).SequenceEqual(["Autumn break"]) && Names(oslo, 2012, 4, 30).SequenceEqual(["Day off"]) && Names(oslo, 2012, 7, 1).SequenceEqual(["Summer holidays"]), "Its page of May 2012 gives 2011-12.");
    Check(!oslo.On(new DateOnly(2010, 10, 4)).Known && Names(oslo, 2010, 10, 4).Length == 0 && Names(oslo, 2011, 7, 1).Length == 0, "Before 2011-12 no Oslo calendar is known, and none is made up.");
  }

  private static void CountiesAndMunicipalitiesHaveTheirOwnWeeks()
  {
    // Rogaland fylkeskommune (FOR-2025-06-17-1080): autumn break week 41, winter break week 7 in 2027.
    var rogaland = Lookup("NO-11");
    Check(rogaland.On(new DateOnly(2026, 10, 1)).Region!.How == "setting", "A chosen school region is used as it is.");
    Check(Names(rogaland, 2026, 9, 30).Length == 0 && Names(rogaland, 2026, 10, 6).SequenceEqual(["Autumn break"]), "Rogaland's autumn break is week 41, not Oslo's week 40.");
    Check(Names(rogaland, 2027, 2, 16).SequenceEqual(["Winter break"]) && Names(rogaland, 2027, 2, 23).Length == 0, "Rogaland's winter break is week 7 in 2027.");
    Check(Names(rogaland, 2026, 12, 28).Length == 0, "Rogaland's county calendar leaves Christmas to each school, so no Christmas holidays are known for the county.");
    var coverage = rogaland.Coverage(new DateOnly(2026, 8, 1), new DateOnly(2027, 7, 31)).Single();
    Check(coverage.Known && !coverage.Kinds.Contains("christmas") && coverage.Kinds.Contains("autumn") && coverage.Sources.SequenceEqual(["rogaland-lovdata-2025-06-17-1080"]), "The coverage names the kinds the county's calendar has, and its source.");

    // Stavanger's own calendar (NLOD dataset) comes before Rogaland's, and has Christmas.
    var stavanger = Lookup("NO-1103");
    Check(Names(stavanger, 2026, 12, 28).SequenceEqual(["Christmas holidays"]) && Names(stavanger, 2027, 2, 15).SequenceEqual(["Winter break"]), "A municipality's calendar is used for its school year.");
    Check(Names(stavanger, 2015, 10, 7).SequenceEqual(["Autumn break"]) && Names(stavanger, 2016, 2, 16).SequenceEqual(["Winter break"]), "Stavanger's open data reaches back to 2015-16, with winter break in week 7.");

    // A municipality without its own calendar follows its county: Voss uses Vestland's.
    var voss = Lookup("NO-4621");
    Check(Names(voss, 2026, 11, 6).SequenceEqual(["Day off"]) && voss.On(new DateOnly(2026, 11, 6)).Breaks[0].Region == "NO-46", "A municipality without data falls back to its county's calendar.");
    Check(Names(voss, 2027, 2, 24).Length == 0, "Vestland's county calendar leaves the winter break to the municipality, so none is known.");

    // Trøndelag's archive reaches back to 2020-21.
    var trondelag = Lookup("NO-50");
    Check(Names(trondelag, 2022, 4, 19).SequenceEqual(["Easter break"]) && Names(trondelag, 2020, 10, 7).SequenceEqual(["Autumn break"]), "Trøndelag's earlier school years come from the county's archived calendars.");

    // Trondheim's schools break for Christmas after 18 December 2026; Trøndelag's upper secondary schools teach until 22 December.
    var trondheim = Lookup("NO-5001");
    Check(Names(trondheim, 2026, 12, 21).SequenceEqual(["Christmas holidays"]) && Names(trondelag, 2026, 12, 21).Length == 0, "A municipality's calendar wins over its county's where the two differ.");

    // Sandnes sets the Christmas holidays that Rogaland's county calendar leaves to each school.
    Check(Names(Lookup("NO-1108"), 2026, 12, 28).SequenceEqual(["Christmas holidays"]), "Sandnes's own calendar has its Christmas holidays.");
  }

  /// <summary>A dataset of one county with one school year and its next school year's first day.</summary>
  private const string OneYearDataset = """
      {
        "dataset": "test", "title": "Test", "version": "1", "licence": "test", "attribution": "test",
        "regions": { "columns": ["code", "name", "parent", "iso", "groups"], "rows": [["NO-99", "Test county", null, "NO-99", []]] },
        "sources": { "columns": ["id", "publisher", "title", "url", "level", "retrieved"], "rows": [["test-source", "Test", "Test calendar", "https://example.org/test", "grunnskole", "2026-09-29"]] },
        "years": { "columns": ["region", "schoolYear", "firstDay", "lastDay", "source", "note"], "rows": [
          ["NO-99", "2030-31", "2030-08-19", "2031-06-20", "test-source", null],
          ["NO-99", "2031-32", "2031-08-18", null, "test-source", null]] },
        "breaks": { "columns": ["regions", "schoolYear", "kind", "first", "last", "name", "source", "note"], "rows": [
          ["NO-99", "2030-31", "autumn", "2030-09-30", "2030-10-04", null, "test-source", null],
          ["NO-99", "2030-31", "other", "2031-05-30", "2031-05-30", null, "test-source", null]] }
      }
      """;

  private static void NothingIsMadeUpWhereNoCalendarCovers()
  {
    // A dataset with one school year: exactly its rows and the summer between its two known school days, nothing else.
    var dataset = SchoolDataset.Parse(new MemoryStream(Encoding.UTF8.GetBytes(OneYearDataset)));
    var pack = new SchoolHolidayPack([dataset]);
    var school = new SchoolHolidays(pack, null, new HomeSchoolRegions(pack, "NO-99", "NO", [], null).At);
    var breakDays = new List<DateOnly>();
    for (var date = new DateOnly(2028, 1, 1); date <= new DateOnly(2034, 12, 31); date = date.AddDays(1))
    {
      var answer = school.On(date);
      breakDays.AddRange(answer.Breaks.Select(_ => date));
      var covered = date >= new DateOnly(2030, 8, 19) && date <= new DateOnly(2031, 8, 17);
      Check(answer.Known == covered, $"Only the school days of the covered year and the summer after it are known; {date:yyyy-MM-dd} says {answer.Known}.");
    }

    var expected = Enumerable.Range(0, 5).Select(offset => new DateOnly(2030, 9, 30).AddDays(offset))
        .Append(new DateOnly(2031, 5, 30))
        .Concat(Enumerable.Range(0, 58).Select(offset => new DateOnly(2031, 6, 21).AddDays(offset)))
        .ToArray();
    Check(breakDays.SequenceEqual(expected), $"Breaks fall only on the dataset's days: the autumn break, the day off and the summer from 21 June to 17 August 2031; got {breakDays.Count} days.");
    var coverage = school.Coverage(new DateOnly(2029, 8, 1), new DateOnly(2032, 7, 31));
    Check(coverage.Select(year => (year.SchoolYear, year.Known)).SequenceEqual([("2029-30", false), ("2030-31", true), ("2031-32", false)]), "A school year known only by its first school day is none known, like a year without data.");
    Check(coverage[1].Sources.SequenceEqual(["test-source"]) && coverage[1].Kinds.SequenceEqual(["autumn", "summer", "other"]), "The coverage names the source and the kinds.");

    // Two datasets with the same county: the first with breaks for a school year answers alone.
    var second = SchoolDataset.Parse(new MemoryStream(Encoding.UTF8.GetBytes(OneYearDataset.Replace("\"test\"", "\"second\"", StringComparison.Ordinal).Replace("2030-09-30", "2030-10-07", StringComparison.Ordinal).Replace("2030-10-04", "2030-10-11", StringComparison.Ordinal))));
    var both = new SchoolHolidayPack([dataset, second]);
    var first = new SchoolHolidays(both, null, new HomeSchoolRegions(both, "NO-99", "NO", [], null).At);
    Check(first.On(new DateOnly(2030, 10, 1)).Breaks.Single().Dataset == "test" && first.On(new DateOnly(2030, 10, 8)).Breaks.Count == 0, "Where the first dataset has a school year, a later dataset's breaks for it do not count.");

    // Oslo before the collected school years.
    var oslo = Lookup();
    Check(oslo.Coverage(new DateOnly(1995, 8, 1), new DateOnly(1999, 7, 31)).All(year => !year.Known && year.Sources.Count == 0), "Oslo in the 1990s is none known.");
    Check(oslo.On(new DateOnly(1997, 10, 1)) is { Known: false, Breaks.Count: 0 }, "No autumn break is made up for an old school year.");
    Check(oslo.Coverage(new DateOnly(2026, 8, 1), new DateOnly(2027, 7, 31)).Single().Known, "The coverage says known for a covered school year.");

    // Countries without school calendars: none known, never a guessed pattern.
    var japan = Lookup(homeCountry: "JP");
    Check(japan.On(new DateOnly(2026, 8, 10)) is { Known: false, Breaks.Count: 0 } && japan.On(new DateOnly(2026, 8, 10)).Region!.Code == "JP", "A home country without school calendars has none known.");
    var sweden = Lookup(homeCountry: "SE");
    Check(sweden.Coverage(new DateOnly(2020, 8, 1), new DateOnly(2026, 7, 31)).All(year => !year.Known), "Sweden's school holidays are not in the open data: none known in every year.");
    var noHome = Lookup(homeCountry: null);
    Check(noHome.On(new DateOnly(2026, 9, 30)) is { Region: null, Known: false, Breaks.Count: 0 }, "Without a home country nothing is known.");

  }

  private static void OpenHolidaysRegionsFromTheHomeIsoCode()
  {
    var pack = SchoolHolidayPack.Shipped;
    var bavariaHome = new HomeSchoolRegions(pack, null, "NO", [new HomePeriod(new GeoPoint(48.14, 11.58))], new FixedRegions((48.14, 11.58, new PlaceRegion("DE", "DE-BY", null))));
    var bavaria = new SchoolHolidays(pack, null, bavariaHome.At);
    // OpenHolidays, DE Sommerferien BY: 29 July to 9 September 2024.
    var summer = bavaria.On(new DateOnly(2024, 8, 15));
    Check(summer.Region is { Country: "DE", How: "home" } && summer.Breaks.Select(entry => entry.Name).SequenceEqual(["Summer holidays"]) && summer.Breaks[0].First == new DateOnly(2024, 7, 29) && summer.Breaks[0].Last == new DateOnly(2024, 9, 9), $"A home in Bavaria gets Bavaria's summer holidays; got {string.Join(", ", summer.Breaks.Select(entry => $"{entry.Name} {entry.First}..{entry.Last}"))}.");
    Check(bavaria.On(new DateOnly(2024, 7, 26)).Breaks.Count == 0 && bavaria.On(new DateOnly(2024, 7, 26)).Known, "Bavaria's schools are in session on the Friday before, and that is known.");

    // A French département reaches its school zone's region through the pack's ISO codes.
    var parisHome = new HomeSchoolRegions(pack, null, "FR", [new HomePeriod(new GeoPoint(48.85, 2.35))], new FixedRegions((48.85, 2.35, new PlaceRegion("FR", "FR-75", null))));
    var paris = new SchoolHolidays(pack, null, parisHome.At);
    var christmas = paris.On(new DateOnly(2024, 12, 27));
    Check(christmas.Breaks.Any(entry => entry.Kind == SchoolBreakKind.Christmas) && christmas.Region!.Chain.Contains("FR-IF"), $"Paris (FR-75) lies in Île-de-France and gets its Christmas holidays; got {string.Join(", ", christmas.Region?.Chain ?? [])}.");
  }

  private static void OwnCalendarWinsPerKindOfBreak()
  {
    var own = new OwnSchoolCalendar("Our school", [new OwnSchoolBreak(SchoolBreakKind.Autumn, new DateOnly(2026, 10, 5), new DateOnly(2026, 10, 9), null)]);
    var oslo = Lookup(own: own);
    Check(Names(oslo, 2026, 9, 30).Length == 0, "The user's own autumn break replaces Oslo's week 40 in that school year.");
    Check(oslo.On(new DateOnly(2026, 10, 6)).Breaks.Single() is { Name: "Autumn break", Source: SchoolHolidays.OwnSource }, "The user's own autumn break shows.");
    Check(Names(oslo, 2027, 2, 23).SequenceEqual(["Winter break"]), "Kinds the user's calendar does not have still come from the shipped calendar.");
    Check(Names(oslo, 2025, 9, 30).SequenceEqual(["Autumn break"]), "Other school years keep the shipped calendar.");
    var coverage = oslo.Coverage(new DateOnly(2026, 8, 1), new DateOnly(2027, 7, 31)).Single();
    Check(coverage.Sources.Contains(SchoolHolidays.OwnSource) && coverage.Sources.Contains("oslo-lovdata-2025-06-25-3097"), "The coverage names both the user's calendar and the shipped one.");
  }

  /// <summary>A school calendar file shaped like the published ones: one event per day, school days and public holidays among the breaks.</summary>
  internal static string SampleCalendarFile()
  {
    var ics = new StringBuilder();
    ics.Append("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Minnex Photos test//school//NO\r\nX-WR-CALNAME:Eksempel skole 2026-27\r\n");
    void Event(string start, string? end, string summary, params string[] extra)
    {
      ics.Append("BEGIN:VEVENT\r\nUID:").Append(Guid.NewGuid().ToString("N")).Append("@test\r\n");
      ics.Append(start).Append("\r\n");
      if (end is not null)
      {
        ics.Append(end).Append("\r\n");
      }

      ics.Append("SUMMARY:").Append(summary).Append("\r\n");
      foreach (var line in extra)
      {
        ics.Append(line).Append("\r\n");
      }

      ics.Append("END:VEVENT\r\n");
    }

    Event("DTSTART;VALUE=DATE:20260817", "DTEND;VALUE=DATE:20260818", "Første skoledag");
    Event("DTSTART;VALUE=DATE:20260818", "DTEND;VALUE=DATE:20260819", "Vanlig Skoledag");
    Event("DTSTART;VALUE=DATE:20261005", "DTEND;VALUE=DATE:20261010", "Høstferie", "BEGIN:VALARM", "ACTION:DISPLAY", "TRIGGER:-P1D", "SUMMARY:Foreldremøte", "END:VALARM");
    Event("DTSTART;TZID=Europe/Oslo:20261113T000000", "DTEND;TZID=Europe/Oslo:20261114T000000", "Planleggingsdag\\, elevene har fri");
    Event("DTSTART;VALUE=DATE:20261221", "DTEND;VALUE=DATE:20270104", "Jule\r\n ferie");
    for (var day = 22; day <= 26; day++)
    {
      Event($"DTSTART;VALUE=DATE:202702{day}", $"DTEND;VALUE=DATE:202702{day + 1}", "Vinterferie", "DESCRIPTION:Elevdag: nei");
    }

    Event("DTSTART;VALUE=DATE:20270322", "DTEND;VALUE=DATE:20270325", "Påskeferie");
    Event("DTSTART;VALUE=DATE:20270325", null, "Skjærtorsdag");
    Event("DTSTART;VALUE=DATE:20270326", null, "Langfredag");
    Event("DTSTART;VALUE=DATE:20270329", null, "2. påskedag");
    Event("DTSTART;VALUE=DATE:20270506", null, "Kristi Himmelfartsdag");
    Event("DTSTART;VALUE=DATE:20270618", null, "Siste skoledag før sommerferien");
    Event("DTSTART;VALUE=DATE:20270619", null, "Sommerferie", "DURATION:P58D");
    Event("DTSTART;VALUE=DATE:20260901", null, "Fri", "RRULE:FREQ=WEEKLY;COUNT=3");
    ics.Append("END:VCALENDAR\r\n");
    return ics.ToString();
  }

  private static readonly (SchoolBreakKind Kind, string First, string Last, string? Name)[] SampleBreaks =
  [
    (SchoolBreakKind.Autumn, "2026-10-05", "2026-10-09", null),
    (SchoolBreakKind.Other, "2026-11-13", "2026-11-13", "Planleggingsdag, elevene har fri"),
    (SchoolBreakKind.Christmas, "2026-12-21", "2027-01-03", null),
    (SchoolBreakKind.Winter, "2027-02-22", "2027-02-26", null),
    (SchoolBreakKind.Easter, "2027-03-22", "2027-03-29", null),
    (SchoolBreakKind.Summer, "2027-06-19", "2027-08-15", null),
  ];

  private static void CalendarFilesImportTheirBreaks()
  {
    var imported = SchoolCalendarFile.Read(SampleCalendarFile());
    Equal(imported.Name, "Eksempel skole 2026-27", "The calendar's name is read.");
    var got = imported.Breaks.Select(entry => (entry.Kind, entry.First.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entry.Last.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), entry.Name)).ToArray();
    Check(got.SequenceEqual(SampleBreaks), $"Daily events merge into one break, a folded summary and an escaped comma read back, an alarm's summary is not the event's, all-day ends are exclusive, public holidays join the Easter break, and a duration counts days; got {string.Join("; ", got)}.");
    Check(imported.Skipped.ContainsKey("Vanlig Skoledag") && imported.Skipped.ContainsKey("Siste skoledag før sommerferien") && imported.Skipped.ContainsKey("Fri"), "School days and a recurring event are skipped and counted.");
    Equal(imported.Events, 18, "Every event of the file is counted.");

    // The stored form reads back as the same calendar.
    var calendar = new OwnSchoolCalendar(imported.Name, imported.Breaks);
    var again = OwnSchoolCalendar.FromJson(JsonNode.Parse(calendar.ToJson().ToJsonString()));
    Check(again.Name == calendar.Name && again.Breaks.SequenceEqual(calendar.Breaks), "The user's calendar round-trips through its stored JSON.");

    // Summaries in other languages and ones that name no break.
    Equal(SchoolCalendarFile.KindOf("Herbstferien", out _), SchoolBreakKind.Autumn, "German autumn holidays are an autumn break.");
    Equal(SchoolCalendarFile.KindOf("Christmas holidays", out _), SchoolBreakKind.Christmas, "English Christmas holidays are the Christmas holidays.");
    Equal(SchoolCalendarFile.KindOf("Sportlov", out _), SchoolBreakKind.Winter, "Swedish sportlov is the winter break.");
    Equal(SchoolCalendarFile.KindOf("Inset day", out _), SchoolBreakKind.Other, "An inset day is a day off.");
    Check(SchoolCalendarFile.KindOf("Foreldremøte 7. trinn", out var holiday) is null && !holiday, "A parents' evening is no break.");
    Check(SchoolCalendarFile.KindOf("1. juledag", out holiday) is null && holiday, "A public holiday is no break of its own.");
    Check(SchoolCalendarFile.KindOf("Breakfast club", out _) is null, "A word that only starts like a break word is no break.");
    Equal(SchoolCalendarFile.KindOf("Pont de l'Ascension", out _), SchoolBreakKind.Other, "A French bridge day is a day off.");
    Equal(SchoolCalendarFile.KindOf("Unterrichtsfreier Tag", out _), SchoolBreakKind.Other, "A German day without lessons is a day off.");
    Check(SchoolCalendarFile.KindOf("Elternabend", out _) is null, "A parents' evening in German is no break either.");
    Check(SchoolCalendarFile.Read("BEGIN:VCALENDAR\r\nEND:VCALENDAR\r\n").Events == 0, "An empty calendar has no events.");
  }

  private static void CalendarFilesRoundTripThePublishedBreaks()
  {
    // Oslo's published breaks of two school years, summers included, written the way calendar programs write them.
    var norway = SchoolHolidayPack.Shipped.Datasets.Single(dataset => dataset.Id == "no");
    var published = norway.BreaksOf("NO-03").Where(entry => entry.SchoolYear is "2026-27" or "2027-28").OrderBy(entry => entry.First).ToArray();
    Check(published.Length >= 12 && published.Count(entry => entry.Kind == SchoolBreakKind.Summer) == 2, $"Oslo has two school years of breaks with their summers; got {published.Length}.");
    var summaries = new Dictionary<SchoolBreakKind, string>
    {
      [SchoolBreakKind.Autumn] = "Høstferie",
      [SchoolBreakKind.Christmas] = "Juleferie",
      [SchoolBreakKind.Winter] = "Vinterferie",
      [SchoolBreakKind.Easter] = "Påskeferie for elevene i Osloskolen, fra og med mandag i den stille uke; til og med dagen etter 2. påskedag når skoleruta sier det",
      [SchoolBreakKind.Summer] = "Sommerferie",
      [SchoolBreakKind.Other] = "Fridag for elevene, skolen er stengt; planleggingsdag for lærerne i hele Osloskolen",
    };
    const string name = "Skoleruta i Oslo, skoleårene 2026–2027 og 2027–2028; elevenes ferier og fridager (grunnskolen)";
    var file = CalendarFileOf(name, published.Select(entry => (summaries[entry.Kind], entry.First, entry.Last)));
    Check(file.Split("\r\n").All(line => Encoding.UTF8.GetByteCount(line) <= 75) && file.Contains("\r\n ", StringComparison.Ordinal), "The written file folds its long lines at 75 octets.");
    Check(!file.Contains(name, StringComparison.Ordinal) && !file.Contains(summaries[SchoolBreakKind.Other], StringComparison.Ordinal), "The name and the day off's summary are folded and escaped in the file.");

    var imported = SchoolCalendarFile.Read(file);
    Equal(imported.Name, name, "The calendar's escaped name reads back.");
    Equal(imported.Events, published.Length, "Every written event is read.");
    var expected = published.Select(entry => (entry.Kind, entry.First, entry.Last, entry.Kind == SchoolBreakKind.Other ? summaries[SchoolBreakKind.Other] : null)).ToArray();
    var got = imported.Breaks.Select(entry => (entry.Kind, entry.First, entry.Last, entry.Name)).ToArray();
    Check(got.SequenceEqual(expected), $"Every published break reads back as itself; got {string.Join("; ", got)}.");
  }

  /// <summary>
  /// Writes breaks the way calendar programs write them: CRLF lines folded at 75 octets without
  /// splitting a character, escaped text, and all-day events whose end is the day after the last day.
  /// </summary>
  private static string CalendarFileOf(string name, IEnumerable<(string Summary, DateOnly First, DateOnly Last)> events)
  {
    var lines = new List<string> { "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Minnex Photos//School calendar test//EN", "X-WR-CALNAME:" + Escape(name) };
    var number = 0;
    foreach (var (summary, first, last) in events)
    {
      lines.AddRange(
      [
        "BEGIN:VEVENT",
        $"UID:school-break-{++number}@example.test",
        "DTSTAMP:20260929T000000Z",
        "DTSTART;VALUE=DATE:" + first.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        "DTEND;VALUE=DATE:" + last.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        "SUMMARY:" + Escape(summary),
        "TRANSP:TRANSPARENT",
        "END:VEVENT",
      ]);
    }

    lines.Add("END:VCALENDAR");
    var file = new StringBuilder();
    foreach (var line in lines)
    {
      var octets = 0;
      foreach (var rune in line.EnumerateRunes())
      {
        if (octets + rune.Utf8SequenceLength > 75)
        {
          file.Append("\r\n ");
          octets = 1;
        }

        file.Append(rune.ToString());
        octets += rune.Utf8SequenceLength;
      }

      file.Append("\r\n");
    }

    return file.ToString();

    static string Escape(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(";", "\\;", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
  }

  private static void SchoolCalendarCommandsAreLoggedAndUndone()
  {
    using var library = new IntentTestLibrary();
    var import = library.Run("schoolCalendar.import", new { ics = SampleCalendarFile() }, surface: "settings");
    Check(import.LogIds.Count == 1 && import.Derivations.SequenceEqual(["special_days", "day_summaries", "leaves:day"]), "An import is one logged change that queues special days and day summaries.");
    Check(import.Created["schoolCalendar"]!["breaks"]!.GetValue<int>() == 6 && import.Created["schoolCalendar"]!["schoolYears"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(["2026-27"]), "The import reports its breaks and school years.");
    var stored = library.Service.Settings()["library"]!["days.schoolCalendar"]!;
    var calendar = OwnSchoolCalendar.FromJson(stored["value"]);
    Check(calendar.Name == "Eksempel skole 2026-27" && calendar.Breaks.Count == 6 && !stored["isDefault"]!.GetValue<bool>(), "The calendar is a library setting.");

    var again = library.Run("schoolCalendar.import", new { ics = SampleCalendarFile() }, surface: "settings");
    Check(OwnSchoolCalendar.FromJson(library.Service.Settings()["library"]!["days.schoolCalendar"]!["value"]).Breaks.SequenceEqual(calendar.Breaks), "Importing the same file again gives the same calendar.");

    library.Run("schoolCalendar.setBreaks", new { schoolYear = "2027-28", breaks = new[] { new { kind = "autumn", first = "2027-10-11", last = "2027-10-15" } } }, surface: "settings");
    var both = OwnSchoolCalendar.FromJson(library.Service.Settings()["library"]!["days.schoolCalendar"]!["value"]);
    Check(both.Breaks.Count == 7 && both.SchoolYears.SetEquals(["2026-27", "2027-28"]), "Entering a school year by hand adds it next to the imported one.");
    var emptied = library.Run("schoolCalendar.setBreaks", new { schoolYear = "2026-27", breaks = Array.Empty<object>() }, surface: "settings");
    Check(OwnSchoolCalendar.FromJson(library.Service.Settings()["library"]!["days.schoolCalendar"]!["value"]).SchoolYears.SetEquals(["2027-28"]), "An empty list takes a school year out.");
    library.Run("undo", new { changeSetId = emptied.ChangeSetId }, surface: "settings");
    Check(OwnSchoolCalendar.FromJson(library.Service.Settings()["library"]!["days.schoolCalendar"]!["value"]).Breaks.SequenceEqual(both.Breaks), "Undo puts the school year back.");

    library.Fails("schoolCalendar.setBreaks", new { schoolYear = "2026-27", breaks = new[] { new { kind = "spring", first = "2027-04-01", last = "2027-04-02" } } }, null, "payload.breaks[0].kind", surface: "settings");
    library.Fails("schoolCalendar.setBreaks", new { schoolYear = "2026-27", breaks = new[] { new { kind = "autumn", first = "2026-10-09", last = "2026-10-05" } } }, null, "payload.breaks[0].last", surface: "settings");
    library.Fails("schoolCalendar.setBreaks", new { schoolYear = "2026-27", breaks = new[] { new { kind = "autumn", first = "2027-10-11", last = "2027-10-15" } } }, null, "payload.breaks[0].first", surface: "settings");
    library.Fails("schoolCalendar.setBreaks", new { schoolYear = "2026-2027", breaks = Array.Empty<object>() }, null, "payload.schoolYear", surface: "settings");
    library.Fails("schoolCalendar.import", new { ics = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nDTSTART;VALUE=DATE:20261005\r\nSUMMARY:Foreldremøte\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n" }, null, "payload.ics", surface: "settings");
    library.Fails("schoolCalendar.import", new { ics = "not a calendar" }, null, "payload.ics", surface: "settings");

    var history = library.Service.SettingsHistory(0, 20).Entries;
    Check(history.Any(entry => entry.Text == "Own school calendar: 6 breaks") && history.Any(entry => entry.Text == "Own school calendar: 7 breaks"), $"The settings history describes the calendar by its breaks: {string.Join(" / ", history.Select(entry => entry.Text))}");
    Check(again.LogIds.Count == 0, "Importing the same file again logs no change.");

    // The school region: a region of the shipped calendars, a Norwegian municipality, or null for the home's.
    library.Run("settings.set", new { key = "days.schoolRegion", value = "NO-4601" }, surface: "settings");
    library.Run("settings.set", new { key = "days.schoolRegion", value = "NO-4621" }, surface: "settings");
    library.Run("settings.set", new { key = "days.schoolRegion", value = "DE-BY" }, surface: "settings");
    library.Fails("settings.set", new { key = "days.schoolRegion", value = "NO-99" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = "days.schoolRegion", value = "XX" }, null, "payload.value", surface: "settings");
    var reset = library.Run("settings.set", new { key = "days.schoolRegion", value = (string?)null }, surface: "settings");
    Check(reset.Derivations.SequenceEqual(["special_days", "day_summaries", "leaves:day"]) && library.Service.Settings()["library"]!["days.schoolRegion"]!["value"] is null, "Clearing the school region goes back to the home's region.");
  }

  private static void HomeRegionFollowsTheHomesByDate()
  {
    using var library = new IntentTestLibrary();
    var me = library.Run("people.create", new { name = "Kari" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("settings.set", new { key = "people.me", value = me }, surface: "settings");
    var stavangerHome = library.Run("homes.add", new { kind = "home", label = "Stavanger", location = new { lat = 58.97, lon = 5.73 }, from = "2015-01", to = "2020-12" }, new[] { me });
    Check(stavangerHome.Derivations.Contains("special_days"), "A home changes the school region by date, so special days are derived again.");
    library.Run("homes.add", new { kind = "home", label = "Bergen", location = new { lat = 60.39, lon = 5.32 }, from = "2021-01" }, new[] { me });
    var regions = new FixedRegions((58.97, 5.73, new PlaceRegion("NO", "NO-11", "NO-1103")), (60.39, 5.32, new PlaceRegion("NO", "NO-46", "NO-4601")));
    using (var connection = library.Open())
    {
      var school = StoryLibraryContext.Load(connection, CalendarRegions.FromLookup(regions)).School;
      Check(school.On(new DateOnly(2015, 10, 7)) is { Region.Code: "NO-1103", Region.How: "home" } stavanger && stavanger.Breaks.Single().Name == "Autumn break", "While the user lived in Stavanger, Stavanger's calendar counts.");
      Check(school.On(new DateOnly(2026, 9, 7)) is { Region.Code: "NO-4601" } bergen && bergen.Breaks.Single().Name == "Day off", "After the move, Bergen's calendar counts.");
      Check(school.On(new DateOnly(2012, 10, 3)).Region is { Code: "NO-03", How: "default" }, "Before the first home, the Norwegian default region (Oslo) counts.");
      var withoutGeodata = StoryLibraryContext.Load(connection).School;
      Check(withoutGeodata.On(new DateOnly(2026, 9, 7)).Region is { Code: "NO-03", How: "default" }, "Without geodata a home's region is not known and the default counts.");
    }

    library.Run("settings.set", new { key = "days.schoolRegion", value = "NO-50" }, surface: "settings");
    using (var connection = library.Open())
    {
      var chosen = StoryLibraryContext.Load(connection, CalendarRegions.FromLookup(regions)).School;
      Check(chosen.On(new DateOnly(2015, 10, 7)).Region is { Code: "NO-50", How: "setting" } && chosen.On(new DateOnly(2026, 10, 6)).Breaks.Single().Name == "Autumn break", "A chosen school region wins over the homes.");
    }
  }

  private static void SpecialDaysShowTheHomeSchoolHolidays()
  {
    var school = new FixedSchoolDays((new DateOnly(2024, 12, 24), new SchoolBreakOnDay("Christmas holidays", SchoolBreakKind.Christmas, "NO", "NO-03", "2024-25", new DateOnly(2024, 12, 23), new DateOnly(2025, 1, 5), "oslo", "no")));
    var calendar = new FixedCalendar(
        new CalendarDay(new DateOnly(2024, 12, 24), "Christmas Eve", CalendarDayKind.Tradition, "NO"),
        new CalendarDay(new DateOnly(2024, 12, 24), "Weihnachtsferien", CalendarDayKind.School, "DE"));
    var days = new SpecialDays([calendar], new CalendarSettings("NO", new HashSet<string>(), true), [], [], code => code, school: school);
    var list = days.For(new DateOnly(2024, 12, 24), "NO");
    Check(list.Select(day => day.Id).SequenceEqual(["tradition:NO:Christmas Eve", "school:NO:Christmas holidays"]), $"The home region's school holiday shows last; a calendar source's school rows of another country do not; got {string.Join(", ", list.Select(day => day.Id))}.");
    Equal(list[^1].Text, "Christmas holidays, school", "School holidays say so.");
    var off = new SpecialDays([calendar], new CalendarSettings("NO", new HashSet<string>(), false), [], [], code => code, school: school);
    Check(off.For(new DateOnly(2024, 12, 24), "NO").All(day => day.Group != SpecialDayGroup.School), "School holidays show only when switched on.");

    using var library = new IntentTestLibrary();
    using (var connection = library.Open())
    {
      var context = StoryLibraryContext.Load(connection);
      var autumn = context.SpecialDays().For(new DateOnly(2026, 9, 30), "NO");
      Check(autumn.Any(day => day.Id == "school:NO:Autumn break" && day.Group == SpecialDayGroup.School), "A new library in Norway shows Oslo's autumn break as a special day.");
    }

    // calendar.schoolHolidays: the breaks, the source or none known per school year, and the attribution.
    var queries = new StoryQueries(library.Path);
    var answer = queries.SchoolHolidays(new DateOnly(2008, 8, 1), new DateOnly(2027, 7, 31));
    var years = answer["schoolYears"]!.AsArray();
    Check(years.Count == 19 && years[0]!["schoolYear"]!.GetValue<string>() == "2008-09" && years[0]!["status"]!.GetValue<string>() == "none known", "A school year without a calendar says none known.");
    var covered = years.Single(year => year!["schoolYear"]!.GetValue<string>() == "2026-27")!;
    Check(covered["status"]!.GetValue<string>() == "known" && covered["region"]!["code"]!.GetValue<string>() == "NO-03" && covered["region"]!["how"]!.GetValue<string>() == "default"
        && covered["sources"]!.AsArray().Any(source => source!["url"]!.GetValue<string>() == "https://lovdata.no/dokument/LF/forskrift/2025-06-25-3097"), "A covered school year names its region and its source.");
    Check(answer["breaks"]!.AsArray().Any(entry => entry!["name"]!.GetValue<string>() == "Autumn break" && entry["first"]!.GetValue<string>() == "2026-09-28"), "The breaks between the dates are listed.");
    Check(answer["attribution"]!.AsArray().Select(line => line!.GetValue<string>()).SequenceEqual([SchoolHolidayPack.Shipped.Datasets[0].Attribution]) && answer["enabled"]!.GetValue<bool>() && answer["ownCalendar"] is null, "The attribution names the calendars used.");
  }

  private static void GeodataGivesTheCountyAndTheRegion()
  {
    var root = GeodataTestSupport.TempDirectory("school-regions");
    var indexRoot = GeodataTestSupport.TempDirectory("school-regions-index");
    try
    {
      Directory.CreateDirectory(Path.Combine(root, "addresses"));
      File.WriteAllText(Path.Combine(root, "addresses", "adresser.csv"), GeodataTestSupport.AddressCsv(
      [
        new GeodataTestSupport.FixtureAddress(60.3913, 5.3221, "Torgallmenningen 1", "5014", "Bergen", "Bergen", "4601"),
        new GeodataTestSupport.FixtureAddress(59.9139, 10.7522, "Karl Johans gate 1", "0154", "Oslo", "Oslo", "0301"),
      ]));
      // Natural Earth's admin-1 properties, with its Norwegian county from before 2020 (NO-12).
      static string Region(string code, string iso, string name, string country, string admin, int south, int west, int north, int east) =>
          "{\"type\":\"Feature\",\"properties\":{"
          + string.Create(CultureInfo.InvariantCulture, $"\"adm1_code\":\"{code}\",\"name\":\"{name}\",\"name_en\":\"{name}\",\"iso_a2\":\"{country}\",\"admin\":\"{admin}\",\"iso_3166_2\":\"{iso}\",\"latitude\":{(south + north) / 2.0},\"longitude\":{(west + east) / 2.0}}},")
          + "\"geometry\":{\"type\":\"Polygon\",\"coordinates\":[["
          + string.Create(CultureInfo.InvariantCulture, $"[{west},{south}],[{east},{south}],[{east},{north}],[{west},{north}],[{west},{south}]]]}}}}");
      File.WriteAllText(Path.Combine(root, "ne_10m_admin_1_states_provinces.geojson"),
          "{\"type\":\"FeatureCollection\",\"features\":[" + Region("NOR-1", "NO-12", "Hordaland", "NO", "Norway", 59, 4, 62, 12) + "," + Region("DEU-1", "DE-BY", "Bavaria", "DE", "Germany", 47, 9, 50, 13) + "]}");
      using var geodata = new GeodataService(new GeodataOptions(() => TestGeodata.AllIn(root), indexRoot));
      var lookup = new GeodataRegionLookup(geodata);
      Equal(lookup.RegionOf(60.392, 5.323), new PlaceRegion("NO", "NO-46", "NO-4601", "NOR-1"), "In Norway the county is the first two digits of the nearest address's municipality number, not Natural Earth's old county.");
      Equal(lookup.RegionOf(59.914, 10.752), new PlaceRegion("NO", "NO-03", "NO-0301", "NOR-1"), "Oslo is county 03.");
      Equal(lookup.RegionOf(48.14, 11.58), new PlaceRegion("DE", "DE-BY", null, "DEU-1"), "Abroad the region is Natural Earth's admin-1 region with its ISO 3166-2 code and its adm1_code.");
      Equal(lookup.RegionOf(61.9, 11.9), new PlaceRegion("NO", null, null, "NOR-1"), "A Norwegian position far from any address has its country but no county.");
      Check(lookup.RegionOf(0.5, -30) is null, "A position in no region is not known.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(root);
      TestFileSystem.DeleteDirectoryWithRetry(indexRoot);
    }
  }

  private static void MeasureLookups()
  {
    var pack = SchoolHolidayPack.Shipped;
    var datasets = typeof(SchoolHolidayPack).Assembly.GetManifestResourceNames().Where(name => name.Contains(".SchoolCalendars.", StringComparison.Ordinal)).ToArray();
    var parse = Stopwatch.StartNew();
    foreach (var name in datasets)
    {
      using var stream = typeof(SchoolHolidayPack).Assembly.GetManifestResourceStream(name)!;
      _ = SchoolDataset.Parse(stream);
    }

    parse.Stop();
    var school = new SchoolHolidays(pack, null, new HomeSchoolRegions(pack, "NO-1103", "NO", [], null).At);
    var days = 0;
    var breaks = 0;
    var lookups = Stopwatch.StartNew();
    for (var date = new DateOnly(2006, 1, 1); date < new DateOnly(2031, 1, 1); date = date.AddDays(1))
    {
      breaks += school.On(date).Breaks.Count;
      days++;
    }

    lookups.Stop();
    var cached = Stopwatch.StartNew();
    for (var round = 0; round < 100; round++)
    {
      for (var date = new DateOnly(2006, 1, 1); date < new DateOnly(2031, 1, 1); date = date.AddDays(1))
      {
        breaks += school.On(date).Breaks.Count;
      }
    }

    cached.Stop();
    Check(breaks > 0, "The measured lookups find breaks.");
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"School holidays: parse of {datasets.Length} datasets {parse.Elapsed.TotalMilliseconds:F1} ms; first lookup of {days} days {lookups.Elapsed.TotalMilliseconds:F1} ms ({lookups.Elapsed.TotalMilliseconds * 1000 / days:F1} µs a day); cached {cached.Elapsed.TotalMilliseconds * 1000 / (days * 100.0):F2} µs a day."));
  }

  /// <summary>Regions given by the test for positions.</summary>
  private sealed class FixedRegions(params (double Lat, double Lon, PlaceRegion Region)[] regions) : IRegionLookup
  {
    public PlaceRegion? RegionOf(double latitude, double longitude) =>
        regions.FirstOrDefault(entry => Math.Abs(entry.Lat - latitude) < 1e-6 && Math.Abs(entry.Lon - longitude) < 1e-6).Region;
  }

  /// <summary>School breaks given by the test for dates.</summary>
  private sealed class FixedSchoolDays(params (DateOnly Date, SchoolBreakOnDay Break)[] breaks) : ISchoolHolidayDays
  {
    public IReadOnlyList<SchoolBreakOnDay> BreaksOn(DateOnly date) => breaks.Where(entry => entry.Date == date).Select(entry => entry.Break).ToArray();
  }

  /// <summary>Calendar rows given by the test.</summary>
  private sealed class FixedCalendar(params CalendarDay[] days) : ICalendarDaySource
  {
    public IReadOnlyList<CalendarDay> DaysOn(DateOnly date) => days.Where(day => day.Date == date && day.Country is null).ToArray();

    public IReadOnlyList<CalendarDay> DaysOn(DateOnly date, string country, string? subdivision) =>
        days.Where(day => day.Date == date && day.Country == country && (day.Subdivision is null || day.Subdivision == subdivision)).ToArray();
  }
}
