using System.Collections.Concurrent;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The filter group of a special day, in the rank order of a day's headline (personal first).</summary>
public enum SpecialDayGroup
{
  Personal = 0,
  Holiday = 1,
  Abroad = 2,
  Tradition = 3,
  Flag = 4,
  Religious = 5,
  Season = 6,
  School = 7,
}

/// <summary>
/// A special day of a minnex item. <see cref="Id"/> is semantic and stable across recomputation (saved smart
/// albums store it); <see cref="Label"/> is the filter row, <see cref="Text"/> the words on the item.
/// <see cref="Observance"/> marks a tradition that is an observance of the holiday source (optional, de facto,
/// unofficial and half days), not one of the built-in tables.
/// </summary>
public sealed record SpecialDay(string Id, SpecialDayGroup Group, string Label, string Text, string? Country = null, string? Religion = null, bool Observance = false);

/// <summary>A person as special days read them: full birth and death dates only (a year alone gives no day).</summary>
public sealed record CalendarPerson(string Id, string Name, DateOnly? Born = null, DateOnly? Died = null, bool MergedAway = false, bool Removed = false)
{
  public bool Counts => !MergedAway && !Removed;

  public string FirstName => Name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Name;
}

public enum PersonalDateKind
{
  Anniversary,
  Memorial,
  FirstMet,
  Other,
}

/// <summary>A dated day of one person or between two people, entered on a person page, with the user's own wording when given.</summary>
public sealed record PersonalDate(string Id, string PersonId, string? WithPersonId, DateOnly Date, PersonalDateKind Kind, string? Wording = null);

/// <summary>
/// The calendar settings: the home country (ISO 3166-1 alpha-2), the religions followed, whether school holidays show,
/// whether the home country's holidays, flag days and traditions do, whether the birthdays, memorials and other
/// dates of the people in the library do, whether the equinoxes and solstices do, and how people who have passed
/// are remembered (on their birthday by default, and optionally on the anniversary of their death).
/// </summary>
public sealed record CalendarSettings(
    string? HomeCountry,
    IReadOnlySet<string> Religions,
    bool SchoolHolidays,
    bool National = true,
    bool Family = true,
    bool Seasons = true,
    bool RememberOnBirthday = true,
    bool RememberOnDeathDay = false);

/// <summary>
/// Works out the special days of a minnex item's local date: personal dates, the home country's holidays,
/// traditions and flag days (of the home subdivision on that date), holidays where the item was taken (of its
/// country and admin-1 region), religious days, school holidays and seasons, with no name twice, sorted by rank.
/// Results are cached per date, country and subdivision.
/// </summary>
public sealed class SpecialDays
{
  private static readonly Dictionary<string, string> ReligionLabels = new(StringComparer.Ordinal)
  {
    ["christian"] = "Christian",
    ["orthodox"] = "Orthodox Christian",
    ["jewish"] = "Jewish",
    ["islamic"] = "Islamic",
    ["hindu"] = "Hindu",
    ["chinese"] = "Chinese",
    ["buddhist"] = "Buddhist",
  };

  private readonly IReadOnlyList<ICalendarDaySource> sources;
  private readonly CalendarSettings settings;
  private readonly Func<string, string?> countryName;
  private readonly ICalendarRegions? regions;
  private readonly ISchoolHolidayDays? school;
  private readonly Dictionary<(int Month, int Day), List<Personal>> personal = [];
  private readonly ConcurrentDictionary<(DateOnly Date, string Country, string Subdivision), IReadOnlyList<SpecialDay>> cache = new();

  /// <param name="regions">The home subdivision by date, and the subdivisions of places.</param>
  /// <param name="school">
  /// The school holidays at home by date, from the home region's school calendars and the user's own; without it there
  /// are no school holidays. The school rows of the calendar sources count only on days it knows nothing of.
  /// </param>
  public SpecialDays(
      IReadOnlyList<ICalendarDaySource> sources,
      CalendarSettings settings,
      IReadOnlyList<CalendarPerson> people,
      IReadOnlyList<PersonalDate> personalDates,
      Func<string, string?> countryName,
      ICalendarRegions? regions = null,
      ISchoolHolidayDays? school = null)
  {
    ArgumentNullException.ThrowIfNull(sources);
    ArgumentNullException.ThrowIfNull(settings);
    ArgumentNullException.ThrowIfNull(people);
    ArgumentNullException.ThrowIfNull(personalDates);
    ArgumentNullException.ThrowIfNull(countryName);
    this.sources = sources;
    this.settings = settings;
    this.countryName = countryName;
    this.regions = regions;
    this.school = school;

    var byId = people.Where(person => person.Counts).ToDictionary(person => person.Id, StringComparer.Ordinal);
    foreach (var person in byId.Values)
    {
      if (person.Died is { } died)
      {
        var sameMonthDay = person.Born is { } birth && birth.Month == died.Month && birth.Day == died.Day;
        if (settings.RememberOnBirthday && person.Born is { } born)
        {
          Add(born, new Personal($"{MemorialPrefix}birthday:{person.Id}", born.Year, $"Remembering {person.FirstName}", PersonalKind.Memorial, person.FirstName));
        }

        if (settings.RememberOnDeathDay && !(settings.RememberOnBirthday && sameMonthDay))
        {
          Add(died, new Personal($"{MemorialPrefix}{person.Id}", died.Year + 1, $"Remembering {person.FirstName}", PersonalKind.Memorial, person.FirstName));
        }
      }
      else if (person.Born is { } born)
      {
        Add(born, new Personal($"{BirthdayPrefix}{person.Id}", born.Year, $"{Possessive(person.FirstName)} birthday", PersonalKind.Birthday, person.FirstName));
      }
    }

    foreach (var date in personalDates)
    {
      if (!byId.TryGetValue(date.PersonId, out var person))
      {
        continue;
      }

      var who = date.WithPersonId is { } other && byId.TryGetValue(other, out var with) ? $"{person.FirstName} and {with.FirstName}" : person.FirstName;
      var what = string.IsNullOrWhiteSpace(date.Wording)
          ? date.Kind switch
          {
            PersonalDateKind.Anniversary => "anniversary",
            PersonalDateKind.Memorial => "memorial",
            PersonalDateKind.FirstMet => "first met",
            _ => "day",
          }
          : date.Wording.Trim();
      Add(date.Date, new Personal($"personal:{date.Id}", date.Date.Year, $"{who}: {what}", date.Kind == PersonalDateKind.Memorial ? PersonalKind.Memorial : PersonalKind.Dated, person.FirstName));
    }
  }

  private enum PersonalKind
  {
    Birthday,
    Memorial,
    Dated,
  }

  /// <summary>
  /// The special days of a local date for a minnex item taken in <paramref name="itemCountry"/> and its subdivision
  /// <paramref name="itemSubdivision"/> (null when not known). Only exact and date-only items have special days;
  /// rough dates get none.
  /// </summary>
  public IReadOnlyList<SpecialDay> For(DateOnly date, string? itemCountry, string? itemSubdivision = null) =>
      cache.GetOrAdd((date, itemCountry ?? string.Empty, itemCountry is null ? string.Empty : itemSubdivision ?? string.Empty), key => Compute(key.Date, itemCountry, key.Subdivision.Length == 0 ? null : key.Subdivision));

  /// <summary>The special days of a local date for a minnex item with these facts: its country and the admin-1 region of its places.</summary>
  internal IReadOnlyList<SpecialDay> For(DateOnly date, StoryItemFacts? fact)
  {
    var (country, subdivision) = PlaceOf(fact);
    return For(date, country, subdivision);
  }

  /// <summary>The country and the subdivision a minnex item with these facts counts its special days by: its country and the admin-1 region of its places.</summary>
  internal (string? Country, string? Subdivision) PlaceOf(StoryItemFacts? fact) =>
      (fact?.CountryCode, fact?.CountryCode is { } country ? regions?.SubdivisionOfPlaces(fact.PlaceIds, country) : null);

  /// <summary>
  /// The headline special day of a block of minnex items: the highest-ranked among them, leaving out school
  /// holidays and seasons. Equal ranks keep the order of one item's list; of two holidays where you were, the one
  /// carried by more of the block's items wins.
  /// </summary>
  public static SpecialDay? Headline(IEnumerable<IReadOnlyList<SpecialDay>> itemLists)
  {
    ArgumentNullException.ThrowIfNull(itemLists);
    var lists = itemLists.ToArray();
    var candidates = lists.SelectMany(list => list).Where(day => day.Group is not SpecialDayGroup.School and not SpecialDayGroup.Season).ToArray();
    if (candidates.Length == 0)
    {
      return null;
    }

    var best = candidates.Min(day => day.Group);
    if (best == SpecialDayGroup.Abroad)
    {
      return candidates.Where(day => day.Group == best)
          .GroupBy(day => day.Id, StringComparer.Ordinal)
          .Select((group, order) => (Day: group.First(), Count: group.Count(), Order: order))
          .OrderByDescending(entry => entry.Count)
          .ThenBy(entry => entry.Order)
          .First().Day;
    }

    return lists.SelectMany(list => list.Where(day => day.Group == best)).First();
  }

  /// <summary>An English ordinal: 1st, 2nd, 3rd, 4th, 11th, 12th, 13th, 21st.</summary>
  public static string Ordinal(int number)
  {
    var tens = number % 100;
    if (tens is >= 11 and <= 13)
    {
      return $"{number}th";
    }

    return (number % 10) switch
    {
      1 => $"{number}st",
      2 => $"{number}nd",
      3 => $"{number}rd",
      _ => $"{number}th",
    };
  }

  /// <summary>The start of the id of a person's birthday; the person's id follows it.</summary>
  public const string BirthdayPrefix = "birthday:";

  /// <summary>The start of the id of a remembrance day for a person who has passed.</summary>
  public const string MemorialPrefix = "memorial:";

  /// <summary>
  /// Whether a special day belongs with photos of these people: a birthday only when the person whose birthday it is
  /// is among them (photos of a day without them say nothing about their birthday); every other day always.
  /// </summary>
  public static bool BelongsWith(SpecialDay day, IReadOnlyCollection<string>? personIds) =>
      !day.Id.StartsWith(BirthdayPrefix, StringComparison.Ordinal) || (personIds?.Contains(day.Id[BirthdayPrefix.Length..]) ?? false);

  /// <summary>"Anna’s", and "James’" for a name ending in s.</summary>
  public static string Possessive(string name) =>
      name.EndsWith('s') || name.EndsWith('S') ? $"{name}’" : $"{name}’s";

  private IReadOnlyList<SpecialDay> Compute(DateOnly date, string? itemCountry, string? itemSubdivision)
  {
    var days = new List<SpecialDay>();
    var names = new HashSet<string>(StringComparer.Ordinal);
    if (settings.Family && personal.TryGetValue((date.Month, date.Day), out var dated))
    {
      foreach (var entry in dated)
      {
        if (date.Year < entry.FromYear)
        {
          continue;
        }

        var years = date.Year - entry.FromYear;
        var text = entry.Kind switch
        {
          PersonalKind.Birthday => years == 0 ? $"The day {entry.FirstName} was born" : $"{Possessive(entry.FirstName)} {Ordinal(years)} birthday",
          PersonalKind.Dated when years > 0 => $"{entry.Label} ({years} {(years == 1 ? "year" : "years")})",
          _ => entry.Label,
        };
        days.Add(new SpecialDay(entry.Id, SpecialDayGroup.Personal, entry.Label, text));
      }
    }

    var home = settings.HomeCountry;
    var homeSubdivision = home is null ? null : regions?.HomeSubdivision(date);
    var homeDays = home is null ? [] : sources.SelectMany(source => source.DaysOn(date, home, homeSubdivision)).ToArray();
    var away = itemCountry is not null
        && (home is null || !string.Equals(itemCountry, home, StringComparison.OrdinalIgnoreCase) || (itemSubdivision is not null && itemSubdivision != homeSubdivision));
    var whereDays = away ? sources.SelectMany(source => source.DaysOn(date, itemCountry!, itemSubdivision)).ToArray() : [];
    var otherDays = sources.SelectMany(source => source.DaysOn(date)).ToArray();
    foreach (var entry in settings.National ? homeDays : [])
    {
      if (entry.Kind is CalendarDayKind.School or CalendarDayKind.Religious or CalendarDayKind.Season || !names.Add(entry.Name))
      {
        continue;
      }

      var (group, prefix) = entry.Kind switch
      {
        CalendarDayKind.Public => (SpecialDayGroup.Holiday, "holiday"),
        CalendarDayKind.Flag => (SpecialDayGroup.Flag, "flag"),
        _ => (SpecialDayGroup.Tradition, "tradition"),
      };
      days.Add(new SpecialDay($"{prefix}:{home}:{entry.Name}", group, entry.Name, entry.Name, home, Observance: entry.Kind == CalendarDayKind.Observance));
    }

    if (settings.SchoolHolidays && school is not null)
    {
      foreach (var entry in school.BreaksOn(date))
      {
        if (names.Add($"school:{entry.Name}"))
        {
          days.Add(new SpecialDay($"school:{entry.Country}:{entry.Name}", SpecialDayGroup.School, entry.Name, $"{entry.Name}, school", entry.Country));
        }
      }
    }

    // School rows of a calendar source cover a whole country or subdivision; they count only where the school
    // calendar, which knows the home region and the user's own calendar, knows nothing of the day (a country it has
    // no data for).
    if (settings.SchoolHolidays && school is not null && !school.Knows(date))
    {
      foreach (var entry in homeDays)
      {
        if (entry.Kind == CalendarDayKind.School && names.Add($"school:{entry.Name}"))
        {
          days.Add(new SpecialDay($"school:{home}:{entry.Name}", SpecialDayGroup.School, entry.Name, $"{entry.Name}, school", home));
        }
      }
    }

    foreach (var entry in whereDays)
    {
      if (entry.Kind == CalendarDayKind.Public && names.Add(entry.Name))
      {
        var country = itemCountry!;
        var where = string.Equals(country, home, StringComparison.OrdinalIgnoreCase) && entry.Subdivision is { } region
            ? regions?.SubdivisionName(country, region) ?? region
            : countryName(country) ?? country;
        days.Add(new SpecialDay($"abroad:{country}:{entry.Name}", SpecialDayGroup.Abroad, entry.Name, $"{entry.Name}, a holiday in {where}", country));
      }
    }

    foreach (var entry in otherDays)
    {
      if (entry.Kind == CalendarDayKind.Season)
      {
        if (!settings.Seasons)
        {
          continue;
        }

        days.Add(new SpecialDay($"season:{entry.Name}", SpecialDayGroup.Season, entry.Name, entry.Name));
      }
      else if (entry.Religion is { } religion && settings.Religions.Contains(religion) && names.Add(entry.Name))
      {
        var label = ReligionLabels.GetValueOrDefault(religion, religion);
        days.Add(new SpecialDay($"religious:{religion}:{entry.Name}", SpecialDayGroup.Religious, entry.Name, $"{entry.Name}, {label}", Religion: religion));
      }
    }

    return [.. days.OrderBy(day => day.Group)];
  }

  private void Add(DateOnly date, Personal entry)
  {
    if (!personal.TryGetValue((date.Month, date.Day), out var list))
    {
      list = [];
      personal[(date.Month, date.Day)] = list;
    }

    list.Add(entry);
  }

  private sealed record Personal(string Id, int FromYear, string Label, PersonalKind Kind, string FirstName);
}
