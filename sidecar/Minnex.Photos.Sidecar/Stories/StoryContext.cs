using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// What other features know about a minnex item that the stories read: its named places (finest
/// first), its country, whose place it was taken at, its inferred place and the people in it. A
/// value the library does not know is null; every story works without it.
/// </summary>
internal sealed record StoryItemFacts(
    IReadOnlyList<string>? PlaceIds = null,
    string? PlaceName = null,
    string? CountryCode = null,
    string? WhosePlace = null,
    bool WhosePlaceBaseline = false,
    InferredPlaceSource? WhosePlaceInferred = null,
    InferredPlace? Inferred = null,
    string? InferredLocalName = null,
    IReadOnlyList<string>? PersonIds = null,
    string? WhosePlaceTarget = null);

/// <summary>
/// The facts of minnex items that the places and people features derive (named places, whose
/// place, inferred places, the people in a photo). The feature that stores each fact implements
/// its part; a library without such a feature has no such facts.
/// </summary>
internal interface IStoryItemFacts
{
  /// <summary>Fills <paramref name="facts"/> for <paramref name="items"/> by index, leaving null what is not known.</summary>
  void Load(SqliteConnection connection, IReadOnlyList<StoryItem> items, StoryItemFacts?[] facts, CancellationToken cancellationToken);

  /// <summary>The name of a named place and whether it is a generated unnamed area, or null.</summary>
  TripPlace? Place(SqliteConnection connection, string placeId);
}

/// <summary>A person of the persons registry as the stories read them.</summary>
internal sealed record StoryPersonRecord(string Id, string Name, DateOnly? Born, DateOnly? Died, bool Hidden, bool Removed, bool MergedAway);

/// <summary>
/// The library-wide inputs of the stories: the calendar settings, whether weather lookups are on,
/// the user's own person and homes, the persons registry and personal dates. Read once per pass.
/// </summary>
internal sealed class StoryLibraryContext
{
  private StoryLibraryContext(
      CalendarSettings calendar,
      bool weatherOn,
      string? mePersonId,
      IReadOnlyList<HomePeriod> homes,
      IReadOnlyList<StoryPersonRecord> people,
      IReadOnlyList<PersonalDate> personalDates,
      IReadOnlyList<CalendarDay> calendarRows,
      ICalendarRegions calendarRegions,
      SchoolHolidays school)
  {
    Calendar = calendar;
    WeatherOn = weatherOn;
    MePersonId = mePersonId;
    Homes = homes;
    People = people;
    PersonalDates = personalDates;
    CalendarRows = calendarRows;
    CalendarRegions = calendarRegions;
    School = school;
  }

  public CalendarSettings Calendar { get; }

  public bool WeatherOn { get; }

  public string? MePersonId { get; }

  public IReadOnlyList<HomePeriod> Homes { get; }

  public IReadOnlyList<StoryPersonRecord> People { get; }

  public IReadOnlyList<PersonalDate> PersonalDates { get; }

  /// <summary>The rows of <c>calendar_days</c>: the calendar data shipped with the application.</summary>
  public IReadOnlyList<CalendarDay> CalendarRows { get; }

  /// <summary>The home subdivision by date and the subdivisions of places.</summary>
  public ICalendarRegions CalendarRegions { get; }

  /// <summary>
  /// The school holidays at home by date: the user's own school calendar, then the calendars shipped
  /// with the application, for the school region the user chose or the region of the user's home at
  /// that date (default Oslo in Norway).
  /// </summary>
  public SchoolHolidays School { get; }

  /// <param name="connection">The library database.</param>
  /// <param name="regions">
  /// Finds the subdivision and the region of the user's homes (<see cref="Stories.CalendarRegions.Lookup"/>); null uses
  /// the home and school region settings and the home country's default region only.
  /// </param>
  public static StoryLibraryContext Load(SqliteConnection connection, CalendarRegions? regions = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var ctx = new IntentSqlContext(connection);
    var homeCountry = IntentSettings.LibraryValue(ctx, IntentSettings.HomeCountry)?.GetValue<string>();
    var religions = IntentSettings.LibraryValue(ctx, IntentSettings.Religions) is JsonArray array
        ? array.Select(node => node?.GetValue<string>()).Where(value => value is not null).Select(value => value!).ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>(StringComparer.Ordinal);
    var school = IntentSettings.LibraryValue(ctx, IntentSettings.SchoolHolidays)?.GetValue<bool>() ?? false;
    var national = IntentSettings.LibraryValue(ctx, IntentSettings.National)?.GetValue<bool>() ?? true;
    var family = IntentSettings.LibraryValue(ctx, IntentSettings.Family)?.GetValue<bool>() ?? true;
    var seasons = IntentSettings.LibraryValue(ctx, IntentSettings.Seasons)?.GetValue<bool>() ?? true;
    var rememberOnBirthday = IntentSettings.LibraryValue(ctx, IntentSettings.RememberOnBirthday)?.GetValue<bool>() ?? true;
    var rememberOnDeathDay = IntentSettings.LibraryValue(ctx, IntentSettings.RememberOnDeathDay)?.GetValue<bool>() ?? false;
    var weather = IntentSettings.LibraryValue(ctx, IntentSettings.Weather)?.GetValue<bool>() ?? false;
    var homeRegion = IntentSettings.LibraryValue(ctx, IntentSettings.HomeRegion)?.GetValue<string>();
    var me = IntentSettings.LibraryValue(ctx, IntentSettings.Me)?.GetValue<string>();
    var schoolRegion = IntentSettings.LibraryValue(ctx, IntentSettings.SchoolRegion)?.GetValue<string>();
    var ownCalendar = OwnSchoolCalendar.FromJson(IntentSettings.LibraryValue(ctx, IntentSettings.SchoolCalendar));
    var people = LoadPeople(connection);
    var homes = me is null ? Array.Empty<HomePeriod>() : LoadHomes(connection, me);
    var pack = regions?.Pack ?? CalendarPack.Shipped;
    var schoolPack = SchoolHolidayPack.Shipped;
    var homeRegions = new HomeSchoolRegions(schoolPack, schoolRegion, homeCountry, homes, regions?.Lookup);
    return new StoryLibraryContext(
        new CalendarSettings(homeCountry, religions, school, national, family, seasons, rememberOnBirthday, rememberOnDeathDay),
        weather,
        me,
        homes,
        people,
        LoadPersonalDates(connection),
        CalendarDayTable.LoadAll(connection),
        new LibraryCalendarRegions(pack, homeCountry, homeRegion, homes, regions),
        new SchoolHolidays(schoolPack, ownCalendar, homeRegions.At));
  }

  /// <summary>The home records of the user's own person, without the rest of the context; empty when no person is the user.</summary>
  public static IReadOnlyList<HomePeriod> LoadOwnHomes(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var ctx = new IntentSqlContext(connection);
    var me = IntentSettings.LibraryValue(ctx, IntentSettings.Me)?.GetValue<string>();
    return me is null ? Array.Empty<HomePeriod>() : LoadHomes(connection, me);
  }

  /// <summary>
  /// The special days of the library's calendars: the calendar pack (holidays, observances, flag days, traditions,
  /// Hindu and Buddhist days), the computed religious days and seasons, rows of <c>calendar_days</c>, school holidays
  /// and personal dates. A person the user hid has no special day: no birthday, no memorial, and no date of theirs or
  /// shared with them.
  /// </summary>
  public SpecialDays SpecialDays(CalendarPack? pack = null)
  {
    var hidden = People.Where(person => person.Hidden).Select(person => person.Id).ToHashSet(StringComparer.Ordinal);
    return new(
        new ICalendarDaySource[] { pack ?? CalendarPack.Shipped, ReligiousCalendar.Shared, new SeasonCalendar(), new CalendarDayTable(CalendarRows) },
        Calendar,
        People.Where(person => !person.Hidden).Select(person => new CalendarPerson(person.Id, person.Name, person.Born, person.Died, person.MergedAway, person.Removed)).ToArray(),
        PersonalDates.Where(date => !hidden.Contains(date.PersonId) && (date.WithPersonId is null || !hidden.Contains(date.WithPersonId))).ToArray(),
        CountryName,
        CalendarRegions,
        School);
  }

  /// <summary>The people as captions read them: removed and merged people are left out.</summary>
  public IReadOnlyDictionary<string, StoryPerson> StoryPeople() => People
      .Where(person => !person.Removed && !person.MergedAway)
      .ToDictionary(person => person.Id, person => new StoryPerson(person.Id, person.Name, person.Born, person.Hidden), StringComparer.Ordinal);

  /// <summary>The English name of a country code; null for an unknown code.</summary>
  public static string? CountryName(string code)
  {
    if (string.IsNullOrWhiteSpace(code) || code.Length != 2)
    {
      return null;
    }

    try
    {
      return new RegionInfo(code.ToUpperInvariant()).EnglishName;
    }
    catch (ArgumentException)
    {
      return null;
    }
  }

  private static IReadOnlyList<StoryPersonRecord> LoadPeople(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    // Pets are no people of the stories: a pet's birthday or memorial day is no special day and names no day.
    command.CommandText = "SELECT id, name, born, died, hidden, state, merged_into_person_id FROM persons WHERE state IS NOT NULL AND name IS NOT NULL AND kind IS NULL;";
    var people = new List<StoryPersonRecord>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      people.Add(new StoryPersonRecord(
          reader.GetString(0),
          reader.GetString(1),
          FullDate(reader.IsDBNull(2) ? null : reader.GetString(2)),
          FullDate(reader.IsDBNull(3) ? null : reader.GetString(3)),
          !reader.IsDBNull(4) && reader.GetInt64(4) == 1,
          reader.GetString(5) == "removed",
          !reader.IsDBNull(6)));
    }

    return people;
  }

  private static IReadOnlyList<PersonalDate> LoadPersonalDates(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, person_id, with_person_id, date, kind, label FROM person_dates ORDER BY id;";
    var dates = new List<PersonalDate>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (FullDate(reader.GetString(3)) is not { } date)
      {
        continue;
      }

      var kind = reader.GetString(4) switch
      {
        "anniversary" => PersonalDateKind.Anniversary,
        "memorial" => PersonalDateKind.Memorial,
        "met" => PersonalDateKind.FirstMet,
        _ => PersonalDateKind.Other,
      };
      dates.Add(new PersonalDate(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), date, kind, reader.IsDBNull(5) ? null : reader.GetString(5)));
    }

    return dates;
  }

  /// <summary>The active home stays of kind home of the user's own person, with their months.</summary>
  private static IReadOnlyList<HomePeriod> LoadHomes(SqliteConnection connection, string mePersonId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT h.latitude, h.longitude, s.from_month, s.to_month
        FROM home_stays AS s
        INNER JOIN homes AS h ON h.id = s.home_id
        WHERE s.person_id = $me AND s.state = 'active' AND h.state = 'active'
          AND h.kind = 'home' AND h.latitude IS NOT NULL AND h.longitude IS NOT NULL
        ORDER BY s.from_month IS NULL, s.from_month, s.id;
        """;
    command.Parameters.AddWithValue("$me", mePersonId);
    var homes = new List<HomePeriod>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      homes.Add(new HomePeriod(
          new GeoPoint(reader.GetDouble(0), reader.GetDouble(1)),
          Month(Sidecar.People.MonthNumber.Start(reader.IsDBNull(2) ? null : reader.GetString(2))),
          Month(Sidecar.People.MonthNumber.End(reader.IsDBNull(3) ? null : reader.GetString(3)))));
    }

    return homes;
  }

  /// <summary>A full date (YYYY-MM-DD); a year alone gives no day.</summary>
  private static DateOnly? FullDate(string? value) =>
      value is { Length: 10 } && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

  private static DateOnly? Month(string? value) =>
      value is { Length: 7 } && DateOnly.TryParseExact(value + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
}

/// <summary>The rows of <c>calendar_days</c>, by date: days that add to the calendar pack and the computed calendars.</summary>
internal sealed class CalendarDayTable : ICalendarDaySource
{
  private readonly Dictionary<DateOnly, List<CalendarDay>> byDate = new();

  public CalendarDayTable(IEnumerable<CalendarDay> rows)
  {
    foreach (var row in rows)
    {
      if (!byDate.TryGetValue(row.Date, out var list))
      {
        list = new List<CalendarDay>();
        byDate[row.Date] = list;
      }

      list.Add(row);
    }
  }

  public IReadOnlyList<CalendarDay> DaysOn(DateOnly date) =>
      byDate.TryGetValue(date, out var list) ? list.Where(day => day.Country is null).ToArray() : [];

  public IReadOnlyList<CalendarDay> DaysOn(DateOnly date, string country, string? subdivision) =>
      byDate.TryGetValue(date, out var list) ? list.Where(day => string.Equals(day.Country, country, StringComparison.OrdinalIgnoreCase)).ToArray() : [];

  public static IReadOnlyList<CalendarDay> LoadAll(SqliteConnection connection, DateOnly? from = null, DateOnly? to = null)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT date, name, kind, country, religion FROM calendar_days WHERE date >= $from AND date <= $to ORDER BY date, kind, name;";
    command.Parameters.AddWithValue("$from", (from ?? DateOnly.MinValue).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    command.Parameters.AddWithValue("$to", (to ?? DateOnly.MaxValue).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    var rows = new List<CalendarDay>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!DateOnly.TryParseExact(reader.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
      {
        continue;
      }

      var kind = reader.GetString(2) switch
      {
        "public" => CalendarDayKind.Public,
        "observance" => CalendarDayKind.Observance,
        "tradition" => CalendarDayKind.Tradition,
        "flag" => CalendarDayKind.Flag,
        "religious" => CalendarDayKind.Religious,
        "school" => CalendarDayKind.School,
        _ => CalendarDayKind.Season,
      };
      var country = reader.GetString(3);
      var religion = reader.GetString(4);
      rows.Add(new CalendarDay(date, reader.GetString(1), kind, country.Length == 0 ? null : country, religion.Length == 0 ? null : religion));
    }

    return rows;
  }
}
