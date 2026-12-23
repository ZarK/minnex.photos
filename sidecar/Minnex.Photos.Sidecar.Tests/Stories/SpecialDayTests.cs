using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class SpecialDayTests
{
  public static void Run()
  {
    SeasonsMatchMeeusAndPublishedInstants();
    SeasonCalendarGivesTheUtcDay();
    BirthdaysMemorialsAndPersonalDates();
    DeceasedRemembrancePreferences();
    OrdinalsAndPossessives();
    HomeCountryDaysComeFirstWithoutDoubles();
    HolidaysWhereYouWereAndReligiousDays();
    HeadlineSkipsSchoolAndSeasons();
  }

  /// <summary>Calendar rows given by the test, in the order a shipped dataset would list them.</summary>
  private sealed class FixedCalendar(params CalendarDay[] days) : ICalendarDaySource
  {
    public IReadOnlyList<CalendarDay> DaysOn(DateOnly date) => days.Where(day => day.Date == date && day.Country is null).ToArray();

    public IReadOnlyList<CalendarDay> DaysOn(DateOnly date, string country, string? subdivision) =>
        days.Where(day => day.Date == date && day.Country == country && (day.Subdivision is null || day.Subdivision == subdivision)).ToArray();
  }

  /// <summary>School breaks at home given by the test for one date.</summary>
  private sealed class FixedSchool(DateOnly on, params SchoolBreakOnDay[] breaks) : ISchoolHolidayDays
  {
    public IReadOnlyList<SchoolBreakOnDay> BreaksOn(DateOnly date) => date == on ? breaks : [];
  }

  private static void SeasonsMatchMeeusAndPublishedInstants()
  {
    // Meeus, Astronomical Algorithms, example 27.a: the June solstice of 1962 at JDE 2437837.39245.
    Near(SeasonCalendar.JulianEphemerisDay(1962, 1), 2_437_837.39245, 0.00002, "The June solstice of 1962 matches Meeus' worked example.");

    // Published instants (UTC) of equinoxes and solstices.
    (int Year, int Season, DateTime Instant)[] published =
    [
        (2020, 0, Utc(2020, 3, 20, 3, 50)), (2020, 1, Utc(2020, 6, 20, 21, 44)), (2020, 2, Utc(2020, 9, 22, 13, 31)), (2020, 3, Utc(2020, 12, 21, 10, 2)),
        (2023, 0, Utc(2023, 3, 20, 21, 24)), (2023, 1, Utc(2023, 6, 21, 14, 58)), (2023, 2, Utc(2023, 9, 23, 6, 50)), (2023, 3, Utc(2023, 12, 22, 3, 27)),
        (2024, 0, Utc(2024, 3, 20, 3, 6)), (2024, 1, Utc(2024, 6, 20, 20, 51)), (2024, 2, Utc(2024, 9, 22, 12, 44)), (2024, 3, Utc(2024, 12, 21, 9, 21)),
    ];
    foreach (var (year, season, instant) in published)
    {
      var computed = SeasonCalendar.InstantUtc(year, season);
      Near((computed - instant).TotalMinutes, 0, 2, $"Season {season} of {year} lands within two minutes of the published instant.");
    }
  }

  private static void SeasonCalendarGivesTheUtcDay()
  {
    var calendar = new SeasonCalendar();
    var names = calendar.DaysOn(new DateOnly(2023, 12, 22));
    Check(names.Count == 1 && names[0].Name == SeasonCalendar.Midwinter && names[0].Kind == CalendarDayKind.Season, "Midwinter 2023 falls on 22 December in UTC.");
    Check(calendar.DaysOn(new DateOnly(2023, 12, 21)).Count == 0, "The day before is an ordinary day.");
    Check(SeasonCalendar.DaysOf(1850).Select(day => day.Date.Month).SequenceEqual([3, 6, 9, 12]), "Old years get their four season days too.");
  }

  private static SpecialDays Days(CalendarSettings? settings = null, IReadOnlyList<CalendarPerson>? people = null, IReadOnlyList<PersonalDate>? dates = null, params ICalendarDaySource[] sources) =>
      new(sources, settings ?? new CalendarSettings("NO", new HashSet<string> { "christian" }, true), people ?? [], dates ?? [], code => code == "IT" ? "Italy" : null);

  private static void BirthdaysMemorialsAndPersonalDates()
  {
    CalendarPerson[] people =
    [
        new("anna", "Anna Berg", new DateOnly(2017, 5, 17)),
        new("james", "James Holt", Died: new DateOnly(2020, 3, 1)),
        new("ben", "Ben Berg"),
        new("gone", "Merged Away", new DateOnly(2000, 5, 17), MergedAway: true),
        new("removed", "Removed Person", new DateOnly(2001, 5, 17), Removed: true),
    ];
    PersonalDate[] dates =
    [
        new("wedding", "anna", "ben", new DateOnly(2012, 8, 4), PersonalDateKind.Anniversary),
        new("met", "ben", null, new DateOnly(2023, 8, 5), PersonalDateKind.FirstMet),
        new("worded", "ben", null, new DateOnly(2010, 8, 6), PersonalDateKind.Other, "Moved to Oslo"),
        new("grave", "ben", null, new DateOnly(2010, 8, 7), PersonalDateKind.Memorial),
    ];
    var days = Days(people: people, dates: dates);
    var birthday = days.For(new DateOnly(2024, 5, 17), null).Single();
    Check(birthday.Id == "birthday:anna" && birthday.Text == "Anna’s 7th birthday" && birthday.Label == "Anna’s birthday", "A full birth date gives the first name and the ordinal age.");
    Equal(days.For(new DateOnly(2017, 5, 17), null).Single().Text, "The day Anna was born", "The birth date itself reads as the day the person was born.");
    Check(days.For(new DateOnly(2016, 5, 17), null).Count == 0, "No birthday before the birth year; merged-away and removed people give none.");
    Check(days.For(new DateOnly(2020, 3, 1), null).Count == 0, "Remembrance starts the year after the death.");
    Check(days.For(new DateOnly(2021, 3, 1), null).Count == 0, "Death anniversary remembrance is off by default.");
    var withDeathAnniversary = Days(new CalendarSettings("NO", new HashSet<string> { "christian" }, true, RememberOnDeathDay: true), people: people, dates: dates);
    Check(withDeathAnniversary.For(new DateOnly(2020, 3, 1), null).Count == 0, "Remembrance still starts the year after the death when opted in.");
    Equal(withDeathAnniversary.For(new DateOnly(2021, 3, 1), null).Single().Text, "Remembering James", "When opted in, a full death date gives remembrance.");
    Equal(days.For(new DateOnly(2024, 8, 4), null).Single().Text, "Anna and Ben: anniversary (12 years)", "A dated day between two people counts its years.");
    Equal(days.For(new DateOnly(2012, 8, 4), null).Single().Text, "Anna and Ben: anniversary", "In its own year there are no years to count.");
    Equal(days.For(new DateOnly(2024, 8, 5), null).Single().Text, "Ben: first met (1 year)", "One year reads in the singular.");
    Equal(days.For(new DateOnly(2011, 8, 6), null).Single().Text, "Ben: Moved to Oslo (1 year)", "The user's own wording replaces the kind word.");
    Equal(days.For(new DateOnly(2020, 8, 7), null).Single().Text, "Ben: memorial", "A memorial never counts years.");
    Equal(days.For(new DateOnly(2020, 8, 7), null).Single().Id, "personal:grave", "Personal date ids are semantic.");
  }

  private static void DeceasedRemembrancePreferences()
  {
    CalendarPerson[] people =
    [
        new("anna", "Anna Berg", new DateOnly(2017, 5, 17)),
        new("ella", "Ella Strand", new DateOnly(1940, 5, 5), new DateOnly(2010, 11, 15)),
        new("will", "William Reed", new DateOnly(1940, 4, 23), new DateOnly(2010, 4, 23)),
    ];
    PersonalDate[] dates =
    [
        new("custom_mem", "ella", null, new DateOnly(2015, 7, 1), PersonalDateKind.Memorial, "Candle by the fjord"),
    ];

    // 1. Default (RememberOnBirthday = true, RememberOnDeathDay = false)
    var defaultDays = Days(new CalendarSettings("NO", new HashSet<string>(), false), people, dates);
    var ellaBornDefault = defaultDays.For(new DateOnly(2026, 5, 5), null).Single();
    Check(ellaBornDefault.Id == "memorial:birthday:ella" && ellaBornDefault.Text == "Remembering Ella" && ellaBornDefault.Label == "Remembering Ella",
        "Default remembers a deceased person on their birthday as 'Remembering <Name>', never as a birthday with age.");
    Check(defaultDays.For(new DateOnly(1939, 5, 5), null).Count == 0, "No birthday remembrance before the person was born.");
    Check(defaultDays.For(new DateOnly(2026, 11, 15), null).Count == 0, "Default omits the death anniversary.");
    Equal(defaultDays.For(new DateOnly(2026, 5, 17), null).Single().Text, "Anna’s 9th birthday", "Living person birthdays are unchanged under default settings.");
    Equal(defaultDays.For(new DateOnly(2026, 7, 1), null).Single().Text, "Ella: Candle by the fjord", "Explicit personal memorial dates remain respected under default settings.");

    // 2. Both off (RememberOnBirthday = false, RememberOnDeathDay = false)
    var noneDays = Days(new CalendarSettings("NO", new HashSet<string>(), false, RememberOnBirthday: false, RememberOnDeathDay: false), people, dates);
    Check(noneDays.For(new DateOnly(2026, 5, 5), null).Count == 0, "Opting out of birthday remembrance omits the deceased person's birthday completely.");
    Check(noneDays.For(new DateOnly(2026, 11, 15), null).Count == 0, "Death anniversary remains omitted when off.");
    Equal(noneDays.For(new DateOnly(2026, 5, 17), null).Single().Text, "Anna’s 9th birthday", "Living person birthdays remain unchanged when both remembrance toggles are off.");
    Equal(noneDays.For(new DateOnly(2026, 7, 1), null).Single().Text, "Ella: Candle by the fjord", "Explicit personal memorial dates remain respected even when both auto toggles are off.");

    // 3. Both on (RememberOnBirthday = true, RememberOnDeathDay = true)
    var bothDays = Days(new CalendarSettings("NO", new HashSet<string>(), false, RememberOnBirthday: true, RememberOnDeathDay: true), people, dates);
    Equal(bothDays.For(new DateOnly(2026, 5, 5), null).Single().Text, "Remembering Ella", "Birthday remembrance emits when both toggles are on.");
    Equal(bothDays.For(new DateOnly(2026, 11, 15), null).Single().Text, "Remembering Ella", "Death anniversary remembrance emits when both toggles are on.");
    Check(bothDays.For(new DateOnly(2010, 11, 15), null).Count == 0, "Death anniversary still begins the year after passing.");
    Equal(bothDays.For(new DateOnly(2026, 4, 23), null).Count, 1, "When birth and death share the same month and day, only one remembrance entry is emitted.");
    Equal(bothDays.For(new DateOnly(2026, 5, 17), null).Single().Text, "Anna’s 9th birthday", "Living person birthdays remain unchanged when both toggles are on.");
    Equal(bothDays.For(new DateOnly(2026, 7, 1), null).Single().Text, "Ella: Candle by the fjord", "Explicit personal memorial dates remain respected when both toggles are on.");

    // 4. Death anniversary only (RememberOnBirthday = false, RememberOnDeathDay = true)
    var deathOnlyDays = Days(new CalendarSettings("NO", new HashSet<string>(), false, RememberOnBirthday: false, RememberOnDeathDay: true), people, dates);
    Check(deathOnlyDays.For(new DateOnly(2026, 5, 5), null).Count == 0, "Birthday is omitted when only death anniversary remembrance is enabled.");
    Equal(deathOnlyDays.For(new DateOnly(2026, 11, 15), null).Single().Text, "Remembering Ella", "Death anniversary emits when enabled alone.");
    Equal(deathOnlyDays.For(new DateOnly(2026, 4, 23), null).Single().Text, "Remembering William", "Same-month-day person emits death anniversary remembrance when birthday remembrance is off.");
    Equal(deathOnlyDays.For(new DateOnly(2026, 5, 17), null).Single().Text, "Anna’s 9th birthday", "Living person birthdays remain unchanged when only death anniversary is enabled.");
    Equal(deathOnlyDays.For(new DateOnly(2026, 7, 1), null).Single().Text, "Ella: Candle by the fjord", "Explicit personal memorial dates remain respected when only death anniversary is enabled.");

    // 5. End-to-end persistence via StoryLibraryContext + StoryQueries.ComingUp
    using var library = new StoryTestLibrary();
    library.Execute("INSERT INTO persons (id, name, born, died, state, created_by, created_at, updated_at) VALUES ('ella', 'Ella Strand', '1940-05-05', '2010-11-15', 'active', 'user', '2026-01-01', '2026-01-01');");
    var queries = new StoryQueries(library.Path);
    Check(queries.ComingUp(new DateOnly(2026, 5, 1), 10)["specialDays"]!.AsArray().Any(d => d!["id"]!.GetValue<string>() == "memorial:birthday:ella" && d["text"]!.GetValue<string>() == "Remembering Ella"),
        "ComingUp includes deceased birthday remembrance by default even without dated photos.");
    Check(!queries.ComingUp(new DateOnly(2026, 11, 10), 10)["specialDays"]!.AsArray().Any(d => d!["id"]!.GetValue<string>() == "memorial:ella"),
        "ComingUp omits deceased death anniversary by default.");

    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('days.rememberOnBirthday', 'false', 'c1', '2026-01-02'), ('days.rememberOnDeathDay', 'true', 'c2', '2026-01-02');");
    Check(!queries.ComingUp(new DateOnly(2026, 5, 1), 10)["specialDays"]!.AsArray().Any(d => d!["id"]!.GetValue<string>() == "memorial:birthday:ella"),
        "ComingUp omits deceased birthday remembrance once days.rememberOnBirthday is set false.");
    Check(queries.ComingUp(new DateOnly(2026, 11, 10), 10)["specialDays"]!.AsArray().Any(d => d!["id"]!.GetValue<string>() == "memorial:ella" && d["text"]!.GetValue<string>() == "Remembering Ella"),
        "ComingUp includes deceased death anniversary once days.rememberOnDeathDay is set true.");
  }

  private static void OrdinalsAndPossessives()
  {
    var expected = new Dictionary<int, string> { [1] = "1st", [2] = "2nd", [3] = "3rd", [4] = "4th", [11] = "11th", [12] = "12th", [13] = "13th", [21] = "21st", [22] = "22nd", [101] = "101st", [111] = "111th" };
    foreach (var (number, text) in expected)
    {
      Equal(SpecialDays.Ordinal(number), text, "Ordinals follow English rules.");
    }

    Equal(SpecialDays.Possessive("James"), "James’", "A name ending in s takes the apostrophe alone.");
    Equal(SpecialDays.Possessive("Anna"), "Anna’s", "Other names take ’s.");
  }

  private static void HomeCountryDaysComeFirstWithoutDoubles()
  {
    var eve = new DateOnly(2024, 12, 24);
    var calendar = new FixedCalendar(
        new CalendarDay(eve, "Christmas Eve", CalendarDayKind.Religious, Religion: "christian"),
        new CalendarDay(eve, "Christmas holidays", CalendarDayKind.School, "NO"),
        new CalendarDay(eve, "Christmas holidays", CalendarDayKind.School, "NO"),
        new CalendarDay(eve, "Christmas Eve", CalendarDayKind.Tradition, "NO"),
        new CalendarDay(eve, "Queen's Day", CalendarDayKind.Flag, "NO"),
        new CalendarDay(eve, "Half day", CalendarDayKind.Observance, "NO"),
        new CalendarDay(eve, "Heiligabend", CalendarDayKind.Public, "DE"));
    // School holidays come from the school calendar at home, once per name; a source's school rows cover a whole country and are left out.
    var christmasBreak = new SchoolBreakOnDay("Christmas holidays", SchoolBreakKind.Christmas, "NO", "NO-03", "2024-25", new DateOnly(2024, 12, 23), new DateOnly(2025, 1, 5), "test", null);
    var school = new FixedSchool(eve, christmasBreak, christmasBreak);
    var days = new SpecialDays([calendar, new FixedCalendar(new CalendarDay(eve, SeasonCalendar.Midwinter, CalendarDayKind.Season))], new CalendarSettings("NO", new HashSet<string> { "christian" }, true), [], [], code => code == "IT" ? "Italy" : null, school: school);
    var list = days.For(eve, "NO");
    Check(list.Select(day => day.Id).SequenceEqual(["tradition:NO:Christmas Eve", "tradition:NO:Half day", "flag:NO:Queen's Day", "season:Midwinter", "school:NO:Christmas holidays"]),
        $"Home traditions and flag days first; the religious day with a taken name is skipped; school holidays once per name; ranked; got {string.Join(", ", list.Select(day => day.Id))}.");
    Equal(list[^1].Text, "Christmas holidays, school", "School holidays say so.");
    Check(days.For(eve, "DE").Any(day => day.Group == SpecialDayGroup.Abroad), "Germany's holiday counts where the item was taken.");

    var noSchool = new SpecialDays([calendar], new CalendarSettings("NO", new HashSet<string>(), false), [], [], code => null, school: school);
    Check(noSchool.For(eve, "NO").All(day => day.Group != SpecialDayGroup.School), "School holidays show only when switched on.");
    Check(Days(null, null, null, calendar).For(eve, "NO").All(day => day.Group != SpecialDayGroup.School), "Without a school calendar there are no school holidays.");
    var unknownDay = new SpecialDays([calendar], new CalendarSettings("NO", new HashSet<string>(), true), [], [], code => null, school: new FixedSchool(eve.AddDays(1)));
    Check(unknownDay.For(eve, "NO").Where(day => day.Group == SpecialDayGroup.School).Select(day => day.Id).SequenceEqual(["school:NO:Christmas holidays"]),
        "Where the school calendar knows nothing of the day (a country it has no data for), a source's school rows answer, once per name.");
  }

  private static void HolidaysWhereYouWereAndReligiousDays()
  {
    var epiphany = new DateOnly(2024, 1, 6);
    var calendar = new FixedCalendar(
        new CalendarDay(epiphany, "Epiphany", CalendarDayKind.Public, "IT"),
        new CalendarDay(epiphany, "Epiphany", CalendarDayKind.Religious, Religion: "christian"),
        new CalendarDay(epiphany, "Old Christmas", CalendarDayKind.Religious, Religion: "orthodox"));
    var days = Days(null, null, null, calendar);
    var inItaly = days.For(epiphany, "IT");
    Check(inItaly.Count == 1 && inItaly[0].Text == "Epiphany, a holiday in Italy" && inItaly[0].Id == "abroad:IT:Epiphany", "A holiday of the country the item was taken in, abroad, names the country; the religious day of the same name is skipped.");
    var atHome = days.For(epiphany, "NO");
    Check(atHome.Count == 1 && atHome[0].Text == "Epiphany, Christian" && atHome[0].Id == "religious:christian:Epiphany", "At home the Christian day shows; the Orthodox calendar is not followed.");
    Check(days.For(epiphany, null).Count == 1, "An item without a known country gets no holiday where you were.");
    var orthodox = Days(new CalendarSettings("NO", new HashSet<string> { "orthodox" }, true), null, null, calendar);
    Equal(orthodox.For(epiphany, "NO").Single().Text, "Old Christmas, Orthodox Christian", "Following a religion adds its days.");
  }

  private static void HeadlineSkipsSchoolAndSeasons()
  {
    var school = new SpecialDay("school:NO:Summer holidays", SpecialDayGroup.School, "Summer holidays", "Summer holidays, school");
    var season = new SpecialDay("season:Midsummer", SpecialDayGroup.Season, "Midsummer", "Midsummer");
    var flag = new SpecialDay("flag:NO:Olsok", SpecialDayGroup.Flag, "Olsok", "Olsok");
    var tradition = new SpecialDay("tradition:NO:Midsummer Eve", SpecialDayGroup.Tradition, "Midsummer Eve", "Midsummer Eve");
    Check(SpecialDays.Headline([[school, season]]) is null, "School holidays and seasons never make the headline.");
    Equal(SpecialDays.Headline([[school, flag], [tradition, season]])?.Id, tradition.Id, "The highest rank among the block's items wins.");
    var italy = new SpecialDay("abroad:IT:Epiphany", SpecialDayGroup.Abroad, "Epiphany", "Epiphany, a holiday in Italy", "IT");
    var spain = new SpecialDay("abroad:ES:Epifanía", SpecialDayGroup.Abroad, "Epifanía", "Epifanía, a holiday in Spain", "ES");
    Equal(SpecialDays.Headline([[italy], [spain], [spain]])?.Id, spain.Id, "Of two holidays where you were, the one carried by more items wins.");
    var first = new SpecialDay("tradition:NO:A", SpecialDayGroup.Tradition, "A", "A");
    var second = new SpecialDay("tradition:NO:B", SpecialDayGroup.Tradition, "B", "B");
    Equal(SpecialDays.Headline([[first, second], [second]])?.Id, first.Id, "Equal ranks keep the order of an item's list.");
  }
}
