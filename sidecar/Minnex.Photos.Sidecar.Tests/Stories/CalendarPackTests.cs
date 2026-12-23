using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// The shipped calendar pack, the computed religious calendars and the home region. Religious days are checked
/// against the dates python-holidays gives (religious-reference.json, written by the pack generator).
/// </summary>
internal static class CalendarPackTests
{
  public static void Run(string repoRoot)
  {
    PackMatchesThePinnedGenerator(repoRoot);
    PackHoldsHolidaysOfEveryCountry();
    SubdivisionsAddAndRemoveNationalDays();
    AdminRegionsAndPlacesNameSubdivisions();
    FlagDaysAndTraditionsFollowTheirRules();
    PackLoadsOnlyTheCountriesAsked();
    ChristianAndOrthodoxDaysMatchTheReference(repoRoot);
    JewishDaysMatchTheReference(repoRoot);
    IslamicDaysMatchTheReference(repoRoot);
    ChineseDaysMatchTheReference(repoRoot);
    ReligiousDaysOfAnyYear();
    HinduAndBuddhistDaysComeFromThePack();
    HomeRegionFollowsSettingsHomesAndTheCapital();
    SpecialDaysReadThePack();
    DaySummariesAndQueriesServeTheCalendars();
    MeasureThePack();
    Console.WriteLine("Calendar pack tests passed.");
  }

  private static CalendarPack Pack => CalendarPack.Shipped;

  private static void PackMatchesThePinnedGenerator(string repoRoot)
  {
    var requirements = File.ReadAllText(Path.Combine(repoRoot, "scripts", "calendar", "requirements.txt"));
    var pinned = Regex.Match(requirements, @"^holidays==(\S+)", RegexOptions.Multiline).Groups[1].Value;
    Equal(Pack.SourceVersion, pinned, "The pack was generated with the python-holidays version the requirements pin.");
    Equal(Pack.SourceName, "python-holidays", "The pack names its holiday source.");
    Equal(Pack.SourceLicence, "MIT", "The pack names the source's licence.");
    Equal(Pack.SourceLine, $"python-holidays {pinned} (MIT)", "The source line names the source, version and licence.");
    Equal(Pack.Format, 1, "The pack is format 1.");
    Check(Pack.FirstYear == 1900 && Pack.LastYear == 2035, "The pack covers 1900 to 2035.");
    Equal(Pack.GeneratorSha256, NormalizedSha256(Path.Combine(repoRoot, "scripts", "calendar", "build-calendar-pack.py")), "The pack was written by the generator in the repository; regenerate it after changing the generator.");
    Equal(Pack.RequirementsSha256, NormalizedSha256(Path.Combine(repoRoot, "scripts", "calendar", "requirements.txt")), "The pack was written with the pinned requirements in the repository.");
  }

  private static string NormalizedSha256(string path)
  {
    var text = File.ReadAllBytes(path);
    var normalized = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(text).Replace("\r\n", "\n", StringComparison.Ordinal));
    return Convert.ToHexStringLower(SHA256.HashData(normalized));
  }

  private static void PackHoldsHolidaysOfEveryCountry()
  {
    Equal(Pack.Countries.Count, 250, "The pack lists the 250 countries of the holiday data.");
    Check(Pack.Countries.Where(country => !Pack.Knows(country)).Order().SequenceEqual(["BV", "HM", "IO"]), "Every country but three uninhabited territories has holidays.");
    Equal(Pack.Countries.Sum(country => Pack.Subdivisions(country).Count), 624, "The pack lists 624 subdivisions.");
    var norway = Pack.DaysOn(new DateOnly(2024, 5, 17), "NO", null);
    Check(norway.Any(day => day is { Name: "Constitution Day", Kind: CalendarDayKind.Public, Country: "NO", LocalName: "Grunnlovsdag", Subdivision: null }), "17 May is Norway's Constitution Day, with its Norwegian name.");
    Check(Pack.DaysOn(new DateOnly(2024, 5, 1), "NO", null).Any(day => day.Name == "Labour Day"), "Labor Day reads as Labour Day.");
    // The source sorts the names of a date in each language; each day keeps its own native name.
    var latvia = Pack.DaysOn(new DateOnly(1991, 5, 1), "LV", null);
    Check(latvia.Any(day => day is { Name: "Labour Day", LocalName: "Darba svētki" }) && latvia.Any(day => day is { Name: "Constitutional Assembly Convocation Day", LocalName: "Latvijas Republikas Satversmes sapulces sasaukšanas diena" }), "Two holidays of one date keep their own native names.");
    Check(Pack.DaysOn(new DateOnly(2012, 1, 2), "CU", null).Single() is { Name: "Victory Day", LocalName: "Día de la Victoria" }, "A holiday beside a dropped observed day keeps its own native name.");
    Check(Pack.DaysOn(new DateOnly(1899, 12, 25), "NO", null).Count == 0, "Norway's holidays in the data begin in 1901.");
    Check(Pack.DaysOn(new DateOnly(2024, 4, 10), "MY", null).Any(day => day.Name == "Eid al-Fitr"), "Estimated dates keep the day's own name, without the estimate label.");

    // No entry says only that a day is observed, substituted, moved or a Sunday.
    var drop = new Regex(@"observed|substitute|in lieu|alternative holiday|replacement holiday|^Sunday$|\(from ", RegexOptions.IgnoreCase);
    var dropped = 0;
    var kinds = new HashSet<CalendarDayKind>();
    foreach (var country in new[] { "US", "GB", "NO", "SE", "DE", "JP", "CN", "IL", "SA", "IN", "BR", "AU", "KR", "KH" })
    {
      for (var date = new DateOnly(2000, 1, 1); date.Year <= 2030; date = date.AddDays(1))
      {
        foreach (var day in Pack.DaysOn(date, country, null))
        {
          dropped += drop.IsMatch(day.Name) ? 1 : 0;
          kinds.Add(day.Kind);
        }
      }
    }

    Equal(dropped, 0, "Observed, substitute and Sunday entries are left out.");
    Check(kinds.SetEquals([CalendarDayKind.Public, CalendarDayKind.Observance, CalendarDayKind.Flag, CalendarDayKind.Tradition]), $"Countries give public holidays, observances, flag days and traditions; got {string.Join(", ", kinds)}.");
  }

  private static void SubdivisionsAddAndRemoveNationalDays()
  {
    var epiphany = new DateOnly(2024, 1, 6);
    Check(Pack.DaysOn(epiphany, "DE", null).All(day => day.Name != "Epiphany"), "Epiphany is no national holiday in Germany.");
    Check(Pack.DaysOn(epiphany, "DE", "BE").All(day => day.Name != "Epiphany"), "Nor in Berlin.");
    var bavaria = Pack.DaysOn(epiphany, "DE", "BY").Single(day => day.Name == "Epiphany");
    Check(bavaria is { Subdivision: "BY", Kind: CalendarDayKind.Public, LocalName: "Heilige Drei Könige" }, "Bavaria keeps Epiphany, as a day of its own.");

    var presidents = new DateOnly(2024, 2, 19);
    Check(Pack.DaysOn(presidents, "US", null).Any(day => day.Name == "Washington's Birthday"), "The nation keeps Washington's Birthday.");
    var alaska = Pack.DaysOn(presidents, "US", "AK");
    Check(alaska.Any(day => day.Name == "Presidents' Day" && day.Subdivision == "AK") && alaska.All(day => day.Name != "Washington's Birthday"), "Alaska names the day Presidents' Day, and the national name is left out there.");

    Equal(Pack.DefaultSubdivision("NO"), "03", "Norway's default is Oslo.");
    Equal(Pack.DefaultSubdivision("DE"), "BE", "Germany's default is Berlin.");
    Equal(Pack.DefaultSubdivision("US"), "DC", "The United States' default is the District of Columbia.");
    Equal(Pack.DefaultSubdivision("FR"), null, "France's capital lies in no subdivision of the data: its national days apply.");
    Equal(Pack.DefaultSubdivision("SE"), null, "A country without subdivisions has no default.");
    Equal(Pack.SubdivisionName("NO", "50"), "Trøndelag", "Subdivisions have their names.");
    Check(Pack.Subdivisions("NO").Select(subdivision => subdivision.Code).SequenceEqual(["03", "11", "15", "18", "21", "22", "31", "32", "33", "34", "39", "40", "42", "46", "50", "55", "56"]), "Norway's subdivisions are the county numbers of 2024.");
  }

  private static void AdminRegionsAndPlacesNameSubdivisions()
  {
    Equal(Pack.Admin1("DEU-1591"), ("DE", "BY"), "Natural Earth's Bayern is subdivision BY.");
    Equal(Pack.Admin1("USA-3521"), ("US", "CA"), "California is subdivision CA.");
    Equal(Pack.Admin1("NOR-913"), ("NO", "46"), "Hordaland, a county before 2020, lies in Vestland.");
    Equal(Pack.Admin1("GBR-2023"), ("GB", "SCT"), "Edinburgh lies in Scotland.");
    Equal(Pack.SubdivisionOfPlace("no:county:46", "NO"), "46", "A Norwegian county place names its county.");
    Equal(Pack.SubdivisionOfPlace("no:county:12", "NO"), null, "An unknown county number names none.");
    Equal(Pack.SubdivisionOfPlace("admin1:DEU-1591", "DE"), "BY", "An admin-1 place names its subdivision.");
    Equal(Pack.SubdivisionOfPlace("admin1:DEU-1591", "AT"), null, "A place of another country names none.");
    Equal(Pack.SubdivisionOfPlace("no:municipality:0301", "NO"), null, "A town is no subdivision.");
  }

  private static void FlagDaysAndTraditionsFollowTheirRules()
  {
    Check(Has("NO", new DateOnly(2024, 2, 11), "Mother's Day", CalendarDayKind.Tradition), "Norway's Mother's Day is the second Sunday of February.");
    Check(Has("SE", new DateOnly(2024, 5, 26), "Mother's Day", CalendarDayKind.Tradition), "Sweden's Mother's Day is the last Sunday of May.");
    Check(Has("GB", new DateOnly(2024, 3, 10), "Mothering Sunday", CalendarDayKind.Tradition), "Mothering Sunday is three weeks before Easter.");
    Check(Has("US", new DateOnly(2024, 5, 18), "Armed Forces Day", CalendarDayKind.Flag), "Armed Forces Day is the third Saturday of May.");
    Check(Has("NO", new DateOnly(2024, 2, 21), "King Harald", CalendarDayKind.Flag) && !Has("NO", new DateOnly(1950, 2, 21), "King Harald", CalendarDayKind.Flag), "A flag day applies from its first year.");
    Check(Has("NO", new DateOnly(2025, 9, 8), "Storting Election Day", CalendarDayKind.Flag) && Has("NO", new DateOnly(2021, 9, 13), "Storting Election Day", CalendarDayKind.Flag), "The Storting election day is the second Monday of September every fourth year.");
    Check(Pack.Rules("NO").Single(rule => rule.Name == "Storting Election Day").DateIn(2024) is null, "No Storting election in 2024.");
    Check(Has("SE", new DateOnly(2022, 9, 11), "Riksdag Election Day", CalendarDayKind.Flag) && Has("SE", new DateOnly(2010, 9, 19), "Riksdag Election Day", CalendarDayKind.Flag), "The Riksdag election moved from the third to the second Sunday of September.");
    Check(Has("SE", new DateOnly(2004, 6, 6), "National Day and Swedish Flag Day", CalendarDayKind.Flag) && !Has("SE", new DateOnly(2005, 6, 6), "National Day and Swedish Flag Day", CalendarDayKind.Flag), "A flag day applies to its last year.");
    Check(Pack.DaysOn(new DateOnly(2005, 6, 6), "SE", null).Any(day => day.Kind == CalendarDayKind.Public), "From 2005 Sweden's National Day is a public holiday.");
    Check(Has("GB", new DateOnly(2021, 4, 21), "The Queen's birthday", CalendarDayKind.Flag) && !Has("GB", new DateOnly(2023, 4, 21), "The Queen's birthday", CalendarDayKind.Flag), "Royal flag days end.");
    Check(Has("LV", new DateOnly(2024, 12, 1), "Remembrance Day of the Victims of Communist Genocide (December)", CalendarDayKind.Flag), "Latvia's December day of mourning is the first Sunday of December.");
    foreach (var country in new[] { "NO", "SE", "DK", "US", "GB", "GR", "IT", "LV", "FR", "CZ" })
    {
      Check(Pack.Rules(country).Count > 0 && Pack.RuleSource(country) is not null, $"{country} has its own table with its source.");
    }

    Check(Pack.Rules("DE").Count == 0, "Countries without a table of their own have no flag days or traditions.");

    // The holiday source also lists some of the table's days as observances; the table's day is kept, once.
    var mothers = Pack.DaysOn(new DateOnly(2024, 5, 12), "US", null).Where(day => day.Name == "Mother's Day").ToArray();
    Check(mothers is [{ Kind: CalendarDayKind.Tradition }], $"Mother's Day in the United States is the table's tradition, once: {string.Join(", ", mothers.Select(day => day.Kind))}.");
    var easter = Pack.DaysOn(new DateOnly(2024, 3, 31), "US", "CA").Where(day => day.Name == "Easter Sunday").ToArray();
    Check(easter is [{ Kind: CalendarDayKind.Flag }], $"Easter Sunday is a flag day of the Flag Code, not an observance: {string.Join(", ", easter.Select(day => day.Kind))}.");
    Check(Pack.DaysOn(new DateOnly(2024, 3, 17), "US", null).Any(day => day.Name == "Saint Patrick's Day" && day.Kind == CalendarDayKind.Observance), "Observances the table does not have stay.");
    var grundlovsdag = Pack.DaysOn(new DateOnly(2024, 6, 5), "DK", null).Where(day => day.Name == "Constitution Day").ToArray();
    Check(grundlovsdag is [{ Kind: CalendarDayKind.Flag }], $"Denmark's Constitution Day is a flag day: {string.Join(", ", grundlovsdag.Select(day => day.Kind))}.");
  }

  private static bool Has(string country, DateOnly date, string name, CalendarDayKind kind) =>
      Pack.DaysOn(date, country, null).Any(day => day.Name == name && day.Kind == kind && day.Country == country);

  private static void PackLoadsOnlyTheCountriesAsked()
  {
    // A pack of its own, so what earlier tests read does not count.
    var pack = SyntheticPack();
    Equal(pack.LoadedCountries, 0, "Opening the pack reads no country's days.");
    var day = new DateOnly(2024, 3, 1);
    var national = pack.DaysOn(day, "XA", null);
    Check(national.Select(entry => entry.Name).SequenceEqual(["Spring Day", "Market Day"]), $"National days in pack order: {string.Join(", ", national.Select(entry => entry.Name))}.");
    Equal(pack.LoadedCountries, 1, "Asking for one country reads that country only.");
    var north = pack.DaysOn(day, "XA", "N");
    Check(north.Select(entry => entry.Name).SequenceEqual(["Market Day", "North Day"]), $"A subdivision drops the national day it does not keep and adds its own: {string.Join(", ", north.Select(entry => entry.Name))}.");
    Check(pack.DaysOn(new DateOnly(2024, 5, 1), "XA", null).Select(entry => entry.Name).SequenceEqual(["Workers' Day", "Flag Day"]), "A flag day with the name of a public holiday of the same date is left out; the holiday stays.");
    Check(pack.DaysOn(day, "XB", null).Count == 0 && pack.LoadedCountries == 1, "A country with no rows is not read.");
    Check(pack.DaysOn(new DateOnly(2024, 11, 1), "XA", null).Count == 0, "A day with nothing is empty.");
  }

  /// <summary>A small pack: country XA with a subdivision N and one flag-day rule that shares a holiday's name.</summary>
  private static CalendarPack SyntheticPack()
  {
    using var buffer = new MemoryStream();
    using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
    {
      void Add(string name, object value)
      {
        using var stream = zip.CreateEntry(name).Open();
        JsonSerializer.Serialize(stream, value);
      }

      Add("pack.json", new
      {
        format = 1,
        source = new { name = "test", version = "1", licence = "MIT", url = "https://example.org" },
        years = new[] { 2024, 2024 },
        generator = new { script = "a", requirements = "b" },
        countries = new Dictionary<string, object>
        {
          ["XA"] = new { rows = 5, english = "en_US", native = (string?)null, subdivisions = new[] { new[] { "N", "North" } }, @default = "N" },
          ["XB"] = new { rows = 0, english = "en_US", native = (string?)null, subdivisions = Array.Empty<string[]>(), @default = "" },
        },
        admin1 = new { source = "test", regions = new Dictionary<string, string[]> { ["XA-1"] = ["XA", "N"] } },
        rules = new Dictionary<string, object>
        {
          ["XA"] = new
          {
            source = "test",
            days = new object[]
            {
              new { name = "Workers' Day", kind = "flag", month = 5, day = 1, from = 2000 },
              new { name = "Flag Day", kind = "flag", month = 5, day = 1, from = 2000 },
            },
          },
        },
      });
      Add("religious.json", new { hindu = Array.Empty<string[]>(), buddhist = Array.Empty<string[]>() });
      Add("countries/XA.json", new
      {
        country = "XA",
        rows = new[]
        {
          new[] { "2024-03-01", "", "public", "Spring Day", "Vårdag" },
          new[] { "2024-03-01", "", "observance", "Market Day", "" },
          new[] { "2024-03-01", "N", "-", "Spring Day", "" },
          new[] { "2024-03-01", "N", "public", "North Day", "" },
          new[] { "2024-05-01", "", "public", "Workers' Day", "" },
        },
      });
    }

    return new CalendarPack(buffer.ToArray());
  }

  private static JsonElement Reference(string repoRoot) =>
      JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Calendar", "religious-reference.json"))).RootElement.GetProperty("days");

  private static DateOnly[] Dates(JsonElement year, string name) =>
      year.GetProperty(name).EnumerateArray().Select(value => DateOnly.ParseExact(value.GetString()!, "yyyy-MM-dd")).ToArray();

  private static DateOnly[] Computed(int year, string religion, string name) =>
      ReligiousCalendar.DaysOf(year).Where(day => day.Religion == religion && day.Name == name).Select(day => day.Date).ToArray();

  /// <summary>Compares a computed day with the reference for every year both give it; returns (same, off by one day, other).</summary>
  private static (int Same, int OffByOne, int Other, List<string> Differences) Compare(JsonElement reference, string religion, string name, string key, int from, int to, bool bothRequired = false)
  {
    var (same, offByOne, other) = (0, 0, 0);
    var differences = new List<string>();
    for (var year = from; year <= to; year++)
    {
      var expected = Dates(reference.GetProperty(year.ToString(System.Globalization.CultureInfo.InvariantCulture)), key);
      var computed = Computed(year, religion, name);
      if (expected.Length == 0 || computed.Length == 0)
      {
        Check(!bothRequired || expected.Length == computed.Length, $"{name} {year}: the reference has {expected.Length} dates, the computation {computed.Length}.");
        continue;
      }

      foreach (var date in computed)
      {
        var distance = expected.Min(day => Math.Abs(day.DayNumber - date.DayNumber));
        (same, offByOne, other) = distance switch { 0 => (same + 1, offByOne, other), 1 => (same, offByOne + 1, other), _ => (same, offByOne, other + 1) };
        if (distance != 0)
        {
          differences.Add($"{year}: {date:yyyy-MM-dd} vs {string.Join("/", expected)}");
        }
      }
    }

    return (same, offByOne, other, differences);
  }

  private static void ChristianAndOrthodoxDaysMatchTheReference(string repoRoot)
  {
    var reference = Reference(repoRoot);
    var easter = Compare(reference, ReligiousCalendar.Christian, "Easter Sunday", "easter", 1900, 2100, bothRequired: true);
    Check(easter.Same == 201 && easter.Differences.Count == 0, $"Easter matches in all 201 years: {string.Join("; ", easter.Differences)}");
    var orthodox = Compare(reference, ReligiousCalendar.Orthodox, "Orthodox Easter", "orthodoxEaster", 1900, 2100, bothRequired: true);
    Check(orthodox.Same == 201 && orthodox.Differences.Count == 0, $"Orthodox Easter matches in all 201 years: {string.Join("; ", orthodox.Differences)}");
    Check(Computed(2024, ReligiousCalendar.Christian, "First Sunday of Advent").Single() == new DateOnly(2024, 12, 1) && Computed(2023, ReligiousCalendar.Christian, "Fourth Sunday of Advent").Single() == new DateOnly(2023, 12, 24), "Advent Sundays count back from the last Sunday on or before Christmas Eve.");
    Check(Computed(2024, ReligiousCalendar.Orthodox, "Orthodox Christmas").Single() == new DateOnly(2024, 1, 7) && Computed(1900, ReligiousCalendar.Orthodox, "Orthodox Christmas").Single() == new DateOnly(1900, 1, 6), "Orthodox Christmas is 25 December of the Julian calendar (6 January in 1900, 7 January now).");
    Check(Computed(2024, ReligiousCalendar.Orthodox, "Clean Monday").Single() == new DateOnly(2024, 3, 18), "Clean Monday is 48 days before Orthodox Easter.");
    Console.WriteLine($"  Easter {easter.Same}/201, Orthodox Easter {orthodox.Same}/201 same as python-holidays.");
  }

  private static void JewishDaysMatchTheReference(string repoRoot)
  {
    var reference = Reference(repoRoot);
    foreach (var (name, key) in new[] { ("Purim", "purim"), ("Passover", "passover"), ("Shavuot", "shavuot"), ("Rosh Hashanah", "roshHashanah"), ("Yom Kippur", "yomKippur"), ("Sukkot", "sukkot"), ("Hanukkah", "hanukkah") })
    {
      var result = Compare(reference, ReligiousCalendar.Jewish, name, key, 1900, 2100);
      Check(result.Same >= 150 && result.Differences.Count == 0, $"{name} matches wherever the reference has a date ({result.Same} years): {string.Join("; ", result.Differences.Take(5))}");
      Console.WriteLine($"  {name}: {result.Same} years same as python-holidays.");
    }
  }

  private static void IslamicDaysMatchTheReference(string repoRoot)
  {
    var reference = Reference(repoRoot);
    foreach (var (name, key) in new[] { ("Ramadan begins", "ramadanBegins"), ("Eid al-Fitr", "eidAlFitr"), ("Eid al-Adha", "eidAlAdha"), ("Islamic New Year", "islamicNewYear"), ("Mawlid", "mawlid"), ("Laylat al-Qadr", "laylatAlQadr") })
    {
      var recent = Compare(reference, ReligiousCalendar.Islamic, name, key, 1990, 2077);
      Check(recent.Same >= 85 && recent.Differences.Count == 0, $"{name} matches in every year from 1990 to 2077 ({recent.Same} same): {string.Join("; ", recent.Differences.Take(5))}");
      var early = Compare(reference, ReligiousCalendar.Islamic, name, key, 1900, 1989);
      // Before 1990 the Umm al-Qura tables were not yet the observed calendar; both sources estimate.
      Check(early.Other <= 2 && early.OffByOne <= 30, $"{name} before 1990 is mostly within a day of the reference ({early.Same} same, {early.OffByOne} one day apart, {early.Other} more): {string.Join("; ", early.Differences.Take(5))}");
      Console.WriteLine($"  {name}: 1990-2077 {recent.Same} same; before 1990 {early.Same} same, {early.OffByOne} one day apart, {early.Other} more.");
    }

    Check(Computed(2000, ReligiousCalendar.Islamic, "Eid al-Fitr").SequenceEqual([new DateOnly(2000, 1, 8), new DateOnly(2000, 12, 27)]), "2000 holds Eid al-Fitr twice.");
    Check(ReligiousCalendar.DaysOf(2090).All(day => day.Religion != ReligiousCalendar.Islamic), "The Umm al-Qura calendar ends in 2077; later years get no Islamic days.");
  }

  private static void ChineseDaysMatchTheReference(string repoRoot)
  {
    var reference = Reference(repoRoot);
    var newYear = Compare(reference, ReligiousCalendar.Chinese, "Lunar New Year", "lunarNewYear", 1901, 2100);
    Check(newYear.Other == 0 && newYear.OffByOne <= 1, $"Lunar New Year matches in all years but at most one, a day apart: {string.Join("; ", newYear.Differences)}");
    foreach (var (name, key) in new[] { ("Dragon Boat Festival", "dragonBoat"), ("Mid-Autumn Festival", "midAutumn") })
    {
      var result = Compare(reference, ReligiousCalendar.Chinese, name, key, 1901, 2100);
      Check(result.Same == 200 && result.Differences.Count == 0, $"{name} matches in all 200 years: {string.Join("; ", result.Differences.Take(5))}");
    }

    var qingming = Compare(reference, ReligiousCalendar.Chinese, "Qingming", "qingming", 1901, 2099, bothRequired: true);
    Check(qingming.Same == 199 && qingming.Differences.Count == 0, $"Qingming from the sun's longitude matches every year from 1901 to 2099: {string.Join("; ", qingming.Differences)}");
    Console.WriteLine($"  Lunar New Year {newYear.Same}/200 same ({string.Join("; ", newYear.Differences)}); Qingming {qingming.Same}/199.");
  }

  private static void ReligiousDaysOfAnyYear()
  {
    // A wrong clock or a scanned photo can give any year; the calendars that do not cover it give no day.
    foreach (var year in new[] { 1, 2, 1000, 1582, 1583, 2239, 2240, 9998, 9999 })
    {
      var days = ReligiousCalendar.DaysOf(year);
      Check(days.Any(day => day.Name == "Easter Sunday") && days.All(day => day.Date.Year == year), $"{year} has its Easter and only days of its own year.");
      Check(days.Any(day => day.Religion == ReligiousCalendar.Jewish) == year is >= 1583 and <= 2239, $"{year} has Jewish days only inside the Hebrew calendar's years.");
      Check(ReligiousCalendar.Shared.DaysOn(new DateOnly(year, 12, 25)).Any(day => day.Name == "Christmas Day"), $"Christmas Day {year}.");
    }
  }

  private static void HinduAndBuddhistDaysComeFromThePack()
  {
    int Count(string religion, string name, int year) =>
        Enumerable.Range(0, DateTime.IsLeapYear(year) ? 366 : 365).Select(offset => new DateOnly(year, 1, 1).AddDays(offset))
            .Count(date => Pack.DaysOn(date).Any(day => day.Religion == religion && day.Name == name));
    foreach (var year in new[] { 1901, 1950, 2024, 2100 })
    {
      Equal(Count("hindu", "Diwali", year), 1, $"Diwali once in {year}.");
      Equal(Count("buddhist", "Vesak", year), 1, $"Vesak once in {year}.");
    }

    Equal(Count("hindu", "Holi", 2024), 1, "Holi in 2024.");
    Equal(Count("hindu", "Holi", 1990), 0, "Holi has no data before 2001.");
    var diwali = Enumerable.Range(1901, 200).SelectMany(year => Enumerable.Range(0, 92).Select(offset => new DateOnly(year, 10, 1).AddDays(offset)))
        .Where(date => Pack.DaysOn(date).Any(day => day.Name == "Diwali")).ToArray();
    Check(diwali.Length == 200, $"Diwali falls in October or November every year from 1901 to 2100 ({diwali.Length}).");
  }

  private static void HomeRegionFollowsSettingsHomesAndTheCapital()
  {
    var positions = new CalendarRegions(
        Pack,
        (lat, _) => lat > 60 ? "4601" : lat > 59 ? "0301" : null,
        (lat, _) => lat < 0 ? "DEU-1591" : null);
    Equal(positions.SubdivisionAt("NO", 60.4, 5.3), "46", "In Norway the nearest address gives the county.");
    Equal(positions.SubdivisionAt("DE", -1, 0), "BY", "Elsewhere the admin-1 region gives the subdivision.");
    Equal(positions.SubdivisionAt("AT", -1, 0), null, "A region of another country gives none.");
    Equal(positions.SubdivisionAt("NO", 10, 10), null, "Nothing near gives none.");

    HomePeriod[] homes =
    [
        new(new GeoPoint(60.4, 5.3), null, new DateOnly(2010, 12, 1)),
        new(new GeoPoint(59.9, 10.7), new DateOnly(2011, 1, 1)),
    ];
    var norway = new LibraryCalendarRegions(Pack, "NO", null, homes, positions);
    Equal(norway.HomeSubdivision(new DateOnly(2010, 12, 31)), "46", "Until the move the home is in Vestland.");
    Equal(norway.HomeSubdivision(new DateOnly(2011, 1, 1)), "03", "From the month of the move it is in Oslo.");
    Equal(new LibraryCalendarRegions(Pack, "NO", null, [], positions).HomeSubdivision(new DateOnly(2011, 1, 1)), "03", "Without homes the capital region counts.");
    Equal(new LibraryCalendarRegions(Pack, "NO", "NO-18", homes, positions).HomeSubdivision(new DateOnly(2005, 1, 1)), "18", "The home region chosen in Settings wins.");
    Equal(new LibraryCalendarRegions(Pack, "SE", "NO-18", homes, positions).HomeSubdivision(new DateOnly(2005, 1, 1)), null, "A chosen region of another country does not count; Sweden has no subdivisions.");
    var abroad = new LibraryCalendarRegions(Pack, "DE", null, [new HomePeriod(new GeoPoint(60.4, 5.3))], positions);
    Equal(abroad.HomeSubdivision(new DateOnly(2020, 1, 1)), "BE", "A home outside the home country gives the capital region.");
    Equal(norway.SubdivisionOfPlaces(["no:municipality:4601", "no:county:46", "country:NO"], "NO"), "46", "An item's region is the first of its places that names one.");
  }

  private static void SpecialDaysReadThePack()
  {
    var settings = new CalendarSettings("NO", new HashSet<string> { "christian", "jewish" }, true);
    var days = new SpecialDays([Pack, ReligiousCalendar.Shared, new SeasonCalendar()], settings, [], [], StoryLibraryContext.CountryName, new LibraryCalendarRegions(Pack, "NO", null, [], null));
    Check(days.For(new DateOnly(2024, 5, 17), null).Any(day => day.Id == "holiday:NO:Constitution Day" && day.Group == SpecialDayGroup.Holiday), "17 May is a home holiday.");
    Check(days.For(new DateOnly(2024, 2, 11), null).Any(day => day.Id == "tradition:NO:Mother's Day"), "Mother's Day is a home tradition.");
    Check(days.For(new DateOnly(2024, 7, 29), null).Any(day => day.Id == "flag:NO:Olsok" && day.Group == SpecialDayGroup.Flag), "Olsok is a flag day.");
    var eve = days.For(new DateOnly(2024, 12, 24), null);
    Check(eve.Count(day => day.Label == "Christmas Eve") == 1 && eve.Any(day => day.Id == "tradition:NO:Christmas Eve"), "Christmas Eve shows once, as the home tradition.");
    Check(days.For(new DateOnly(2024, 4, 23), null).Any(day => day.Id == "religious:jewish:Passover" && day.Text == "Passover, Jewish"), "A followed religion adds its days.");
    Check(days.For(new DateOnly(2024, 4, 10), null).All(day => day.Religion != "islamic"), "A religion not followed adds none.");
    var bavaria = days.For(new DateOnly(2024, 1, 6), "DE", "BY");
    Check(bavaria.Any(day => day.Id == "abroad:DE:Epiphany" && day.Text == "Epiphany, a holiday in Germany"), "Epiphany in Bavaria is a holiday where you were.");
    Check(days.For(new DateOnly(2024, 1, 6), "DE", null).All(day => day.Group != SpecialDayGroup.Abroad), "Elsewhere in Germany it is not.");

    var noNational = new SpecialDays([Pack, ReligiousCalendar.Shared, new SeasonCalendar()], settings with { National = false }, [], [], StoryLibraryContext.CountryName, new LibraryCalendarRegions(Pack, "NO", null, [], null));
    Check(noNational.For(new DateOnly(2024, 5, 17), null).All(day => day.Group is not (SpecialDayGroup.Holiday or SpecialDayGroup.Flag or SpecialDayGroup.Tradition)), "With the national calendar off, the home country's days are not special.");
    Check(noNational.For(new DateOnly(2024, 4, 23), null).Any(day => day.Id == "religious:jewish:Passover"), "A followed religion still adds its days.");
    Check(noNational.For(new DateOnly(2024, 1, 6), "DE", "BY").Any(day => day.Id == "abroad:DE:Epiphany"), "A holiday where you were still counts.");
    Check(noNational.For(new DateOnly(2024, 4, 23), null).Any(day => day.Id == "religious:jewish:Passover")
          && new SpecialDays([Pack, ReligiousCalendar.Shared], settings with { Family = false }, [], [], StoryLibraryContext.CountryName).For(new DateOnly(2024, 5, 17), null).Any(day => day.Group == SpecialDayGroup.Holiday),
          "With the family calendar off, the other calendars still count.");
    Check(days.For(new DateOnly(2024, 3, 20), null).Any(day => day.Group == SpecialDayGroup.Season)
          && noNational.For(new DateOnly(2024, 3, 20), null).Any(day => day.Group == SpecialDayGroup.Season)
          && new SpecialDays([Pack, new SeasonCalendar()], settings with { Seasons = false }, [], [], StoryLibraryContext.CountryName).For(new DateOnly(2024, 3, 20), null).All(day => day.Group != SpecialDayGroup.Season),
          "The equinoxes and solstices are a calendar of their own, on unless turned off.");

    var sweden = new SpecialDays([Pack], new CalendarSettings("SE", new HashSet<string>(), false), [], [], StoryLibraryContext.CountryName);
    var midsummer = sweden.For(new DateOnly(2024, 6, 21), null).Single();
    Check(midsummer is { Id: "tradition:SE:Midsummer Eve", Group: SpecialDayGroup.Tradition, Observance: true }, "An observance of the holiday source is filed as a tradition and marked as an observance.");
    Check(!sweden.For(new DateOnly(2024, 2, 21), null).Any() && days.For(new DateOnly(2024, 2, 21), null).Single() is { Group: SpecialDayGroup.Flag, Observance: false }, "Flag days are no observances.");
    var american = new SpecialDays([Pack], new CalendarSettings("US", new HashSet<string>(), false), [], [], StoryLibraryContext.CountryName);
    Check(american.For(new DateOnly(2024, 5, 12), null).Single(day => day.Label == "Mother's Day") is { Id: "tradition:US:Mother's Day", Observance: false }, "A tradition of the table is no observance, though the holiday source lists it too.");

    var berlin = new SpecialDays([Pack], new CalendarSettings("DE", new HashSet<string>(), false), [], [], StoryLibraryContext.CountryName, new LibraryCalendarRegions(Pack, "DE", "DE-BE", [], null));
    var trip = berlin.For(new DateOnly(2024, 1, 6), "DE", "BY");
    Check(trip.Any(day => day.Id == "abroad:DE:Epiphany" && day.Text == "Epiphany, a holiday in Bayern"), "At home in Berlin, Epiphany in Bavaria is a holiday where you were, named by its region.");
    Check(berlin.For(new DateOnly(2024, 10, 3), "DE", "BY").Count(day => day.Label == "German Unity Day") == 1, "A national holiday counts once, at home.");
  }

  private static void DaySummariesAndQueriesServeTheCalendars()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting("days.homeCountry", "NO");
    var item = library.AddItem("2024-05-17T12:00:00", lat: 59.9, lon: 10.7);
    library.RunOnItems(new SummarizeDaysStageExecutor(), [item]);
    var caption = JsonNode.Parse(library.Scalar<string>("SELECT caption FROM day_summaries WHERE date = '2024-05-17';"))!.AsArray();
    Check(caption.Any(bit => bit!["kind"]!.GetValue<string>() == "special_day" && bit["text"]!.GetValue<string>() == "Constitution Day"), $"The day's caption names the home holiday: {caption.ToJsonString()}");

    var regions = new CalendarRegions(Pack, (lat, _) => lat > 60 ? "4601" : null, null);
    var queries = new StoryQueries(library.Path, regions);
    var days = queries.CalendarDays(new DateOnly(2024, 5, 17), new DateOnly(2024, 5, 19))["days"]!.AsArray();
    Check(days.Any(day => day!["name"]!.GetValue<string>() == "Constitution Day" && day["localName"]!.GetValue<string>() == "Grunnlovsdag" && day["kind"]!.GetValue<string>() == "public"), "calendar.days lists the home holidays with their own names.");
    Check(days.Any(day => day!["name"]!.GetValue<string>() == "Pentecost" && day["religion"]?.GetValue<string>() == "christian"), "calendar.days lists religious days.");
    var list = queries.CalendarRegions(null);
    Check(list["country"]!.GetValue<string>() == "NO" && list["default"]!.GetValue<string>() == "03" && list["home"]!.GetValue<string>() == "03" && list["chosen"] is null, "calendar.regions lists the home country, its default and today's home region.");
    Check(list["subdivisions"]!.AsArray().Any(entry => entry!["value"]!.GetValue<string>() == "NO-46" && entry["name"]!.GetValue<string>() == "Vestland"), "Each subdivision has the value the home region setting takes.");
    Check(list["sources"]!["holidays"]!.GetValue<string>() == Pack.SourceLine && list["sources"]!["traditions"] is not null, "calendar.regions names the data sources.");
    library.SetSetting("days.homeRegion", "NO-46");
    var chosen = queries.CalendarRegions(null);
    Check(chosen["chosen"]!.GetValue<string>() == "46" && chosen["home"]!.GetValue<string>() == "46", "The home region chosen in Settings counts.");
    Equal(queries.CalendarRegions("DE")["default"]!.GetValue<string>(), "BE", "Another country's regions can be listed.");

    using var swedish = new StoryTestLibrary();
    swedish.SetSetting("days.homeCountry", "SE");
    var photos = new[] { swedish.AddItem("2023-06-06T12:00:00"), swedish.AddItem("2023-06-23T20:00:00") };
    swedish.RunOnItems(new SummarizeDaysStageExecutor(), photos);
    swedish.ShowAll();
    var comingUp = new StoryQueries(swedish.Path).ComingUp(new DateOnly(2024, 6, 1), 42)["specialDays"]!.AsArray().Select(day => day!["id"]!.GetValue<string>()).ToArray();
    Check(comingUp.Contains("holiday:SE:National Day") && !comingUp.Contains("tradition:SE:Midsummer Eve"), $"Coming up lists holidays with photos but no observances: {string.Join(", ", comingUp)}");
  }

  private static void MeasureThePack()
  {
    var bytes = typeof(CalendarPack).Assembly.GetManifestResourceStream(CalendarPack.ResourceName)!.Length;
    using var stream = typeof(CalendarPack).Assembly.GetManifestResourceStream(CalendarPack.ResourceName)!;
    var archive = new byte[stream.Length];
    stream.ReadExactly(archive);
    var open = Stopwatch.StartNew();
    var pack = new CalendarPack(archive);
    open.Stop();
    var first = Stopwatch.StartNew();
    pack.DaysOn(new DateOnly(2024, 1, 1), "NO", "03");
    first.Stop();
    var us = Stopwatch.StartNew();
    pack.DaysOn(new DateOnly(2024, 1, 1), "US", "CA");
    us.Stop();
    var all = Stopwatch.StartNew();
    foreach (var country in pack.Countries)
    {
      pack.DaysOn(new DateOnly(2024, 1, 1), country, null);
    }

    all.Stop();
    var lookups = 0;
    var lookup = Stopwatch.StartNew();
    for (var date = new DateOnly(1990, 1, 1); date.Year < 2030; date = date.AddDays(1))
    {
      lookups += pack.DaysOn(date, "NO", "03").Count >= 0 ? 1 : 0;
      lookups += pack.DaysOn(date, "DE", "BY").Count >= 0 ? 1 : 0;
    }

    lookup.Stop();
    Console.WriteLine($"  Pack {bytes:N0} bytes; open (header, religious tables) {open.Elapsed.TotalMilliseconds:F1} ms; first Norway lookup {first.Elapsed.TotalMilliseconds:F1} ms; United States {us.Elapsed.TotalMilliseconds:F1} ms; all {pack.LoadedCountries} countries {all.Elapsed.TotalMilliseconds:F0} ms; {lookups:N0} lookups {lookup.Elapsed.TotalMilliseconds * 1000 / lookups:F2} µs each.");
  }
}
