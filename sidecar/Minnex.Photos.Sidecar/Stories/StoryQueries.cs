using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The read queries of the time and place stories: calendars and special days, trips, workouts and
/// visits. Each answer is JSON ready for the REST routes and their JSON-RPC mirrors.
/// </summary>
internal sealed class StoryQueries
{
  public const int OnThisDayItems = 24;

  /// <summary>The longest range <c>calendar.schoolHolidays</c> answers for: ten school years.</summary>
  public const int SchoolHolidayRangeDays = 3_660;

  private readonly string databasePath;
  private readonly CalendarRegions? regions;
  private readonly ShownTrips shownTrips;

  /// <param name="databasePath">The library database.</param>
  /// <param name="regions">Finds the subdivision and the school region of the user's homes for the home calendars.</param>
  /// <param name="shownTrips">The trips as the photos the library shows tell them.</param>
  public StoryQueries(string databasePath, CalendarRegions? regions = null, ShownTrips? shownTrips = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.regions = regions;
    this.shownTrips = shownTrips ?? new ShownTrips(databasePath);
  }

  /// <summary>
  /// <c>calendar.days</c>: the named days between two dates: the home country's holidays, observances, flag days and
  /// traditions (of the home subdivision on each date), the days of every religious calendar, and the seasons.
  /// </summary>
  public JsonObject CalendarDays(DateOnly from, DateOnly to)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var context = StoryLibraryContext.Load(connection, regions);
    var pack = regions?.Pack ?? CalendarPack.Shipped;
    ICalendarDaySource[] sources = [pack, ReligiousCalendar.Shared, new SeasonCalendar(), new CalendarDayTable(CalendarDayTable.LoadAll(connection, from, to))];
    var home = context.Calendar.HomeCountry;
    var rows = new List<CalendarDay>();
    for (var date = from; date <= to; date = date.AddDays(1))
    {
      foreach (var source in sources)
      {
        if (home is not null)
        {
          rows.AddRange(source.DaysOn(date, home, context.CalendarRegions.HomeSubdivision(date)));
        }

        rows.AddRange(source.DaysOn(date));
      }
    }

    return new JsonObject
    {
      ["from"] = StoryTimes.Day(from),
      ["to"] = StoryTimes.Day(to),
      ["source"] = pack.SourceLine,
      ["days"] = new JsonArray(rows.OrderBy(day => day.Date).ThenBy(day => day.Kind).ThenBy(day => day.Name, StringComparer.Ordinal).Select(day => (JsonNode)new JsonObject
      {
        ["date"] = StoryTimes.Day(day.Date),
        ["name"] = day.Name,
        ["localName"] = day.LocalName,
        ["kind"] = day.Kind.ToString().ToLowerInvariant(),
        ["country"] = day.Country,
        ["subdivision"] = day.Subdivision,
        ["religion"] = day.Religion,
      }).ToArray()),
    };
  }

  /// <summary>
  /// <c>calendar.regions</c>: the subdivisions of a country in the calendar data (default: the home country), its
  /// default subdivision, the home region chosen in Settings and the home subdivision today, and the data sources.
  /// </summary>
  public JsonObject CalendarRegions(string? country)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var context = StoryLibraryContext.Load(connection, regions);
    var pack = regions?.Pack ?? CalendarPack.Shipped;
    using var ctx = new IntentSqlContext(connection);
    var chosen = IntentSettings.LibraryValue(ctx, IntentSettings.HomeRegion)?.GetValue<string>();
    var code = country ?? context.Calendar.HomeCountry;
    var isHome = code is not null && code == context.Calendar.HomeCountry;
    return new JsonObject
    {
      ["country"] = code,
      ["known"] = code is not null && pack.Knows(code),
      ["default"] = code is null ? null : pack.DefaultSubdivision(code),
      ["chosen"] = isHome ? LibraryCalendarRegions.ChosenCode(chosen, code!) : null,
      ["home"] = isHome ? context.CalendarRegions.HomeSubdivision(DateOnly.FromDateTime(DateTime.Now)) : null,
      ["subdivisions"] = new JsonArray((code is null ? [] : pack.Subdivisions(code)).Select(subdivision => (JsonNode)new JsonObject
      {
        ["code"] = subdivision.Code,
        ["value"] = $"{code}-{subdivision.Code}",
        ["name"] = subdivision.Name,
      }).ToArray()),
      ["sources"] = new JsonObject
      {
        ["holidays"] = pack.SourceLine,
        ["traditions"] = code is null ? null : pack.RuleSource(code),
        ["religious"] = ".NET calendars (Gregorian and Julian Easter, Hebrew, Umm al-Qura, Chinese lunisolar); Hindu and Buddhist days from " + pack.SourceLine,
        ["regions"] = pack.Admin1Source,
      },
    };
  }

  /// <summary>
  /// <c>calendar.onThisDay</c>: the earlier years with minnex items on this month and day, newest
  /// first, each with its count and its items in capture order (the renderer asks
  /// <c>library.representatives</c> for the one to show). Only items the library shows count: a day
  /// whose photos are all veiled is no day to remember here.
  /// </summary>
  public JsonObject OnThisDay(DateOnly date)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = OnThisDaySql;
    command.Parameters.AddWithValue("$dates", JsonSerializer.Serialize(SameDayEarlier(connection, date)));
    var years = new List<(string Date, int Count)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        years.Add((reader.GetString(0), reader.GetInt32(1)));
      }
    }

    var result = new JsonArray();
    foreach (var (day, count) in years)
    {
      result.Add(new JsonObject
      {
        ["year"] = int.Parse(day[..4], CultureInfo.InvariantCulture),
        ["date"] = day,
        ["yearsAgo"] = date.Year - int.Parse(day[..4], CultureInfo.InvariantCulture),
        ["count"] = count,
        ["minnexItemIds"] = ItemsOfDay(connection, day, OnThisDayItems),
      });
    }

    return new JsonObject { ["date"] = StoryTimes.Day(date), ["years"] = result };
  }

  /// <summary>
  /// The days of <c>calendar.onThisDay</c> with their counts: the day is looked up in each earlier year since the first
  /// day with photos (<c>$dates</c>), so the date index finds its rows.
  /// </summary>
  internal static readonly string OnThisDaySql = $"""
      SELECT d.date, COUNT(*) FROM item_days d
      WHERE d.date IN (SELECT value FROM json_each($dates)) AND d.rough = 0 AND {ShownItems.Where("d.minnex_item_id")}
      GROUP BY d.date
      ORDER BY d.date DESC;
      """;

  /// <summary>The same month and day in every year from the first day with photos to the year before <paramref name="date"/>.</summary>
  private static List<string> SameDayEarlier(SqliteConnection connection, DateOnly date)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT MIN(date) FROM item_days;";
    var dates = new List<string>();
    if (command.ExecuteScalar() is not string first || !int.TryParse(first.AsSpan(0, Math.Min(4, first.Length)), NumberStyles.None, CultureInfo.InvariantCulture, out var firstYear))
    {
      return dates;
    }

    var monthDay = date.ToString("-MM-dd", CultureInfo.InvariantCulture);
    for (var year = Math.Max(1, firstYear); year < date.Year; year++)
    {
      // A day that a year does not have (29 February) is asked for all the same and matches no row.
      dates.Add(year.ToString("D4", CultureInfo.InvariantCulture) + monthDay);
    }

    return dates;
  }

  /// <summary>
  /// <c>calendar.comingUp</c>: the special days of the next days that have minnex items in the
  /// library, and every birthday. Observances of the holiday source are left out.
  /// </summary>
  public JsonObject ComingUp(DateOnly today, int days)
  {
    var (specialDays, stats) = Specials();
    var entries = new JsonArray();
    for (var offset = 1; offset <= days; offset++)
    {
      var date = today.AddDays(offset);
      foreach (var special in specialDays.For(date, null))
      {
        // School holidays are not days coming up (08 section 2.5).
        var known = stats.GetValueOrDefault(special.Id);
        var alwaysShow = special.Id.StartsWith(SpecialDays.BirthdayPrefix, StringComparison.Ordinal)
            || special.Id.StartsWith(SpecialDays.MemorialPrefix, StringComparison.Ordinal);
        if (special.Observance || special.Group == SpecialDayGroup.School || (known is null && !alwaysShow))
        {
          continue;
        }

        entries.Add(SpecialDayJson(special, date, known));
      }
    }

    return new JsonObject { ["from"] = StoryTimes.Day(today.AddDays(1)), ["days"] = days, ["specialDays"] = entries };
  }

  /// <summary>
  /// <c>calendar.yearAfterYear</c>: the special days with minnex items in two or more years, most years first, school
  /// holidays among them when they are followed.
  /// </summary>
  public JsonObject YearAfterYear()
  {
    var (_, stats) = Specials();
    var entries = stats.Values
        .Where(stat => stat.Years.Count >= 2)
        .OrderByDescending(stat => stat.Years.Count)
        .ThenByDescending(stat => stat.Count)
        .ThenBy(stat => stat.Day.Id, StringComparer.Ordinal)
        .Select(stat => (JsonNode)new JsonObject
        {
          ["id"] = stat.Day.Id,
          ["group"] = stat.Day.Group.ToString().ToLowerInvariant(),
          ["label"] = stat.Day.Label,
          ["count"] = stat.Count,
          ["years"] = new JsonArray(stat.Years.Order().Select(year => (JsonNode)JsonValue.Create(year)).ToArray()),
          ["dates"] = new JsonArray(stat.Dates.Order().Select(day => (JsonNode)JsonValue.Create(StoryTimes.Day(day))).ToArray()),
        })
        .ToArray();
    return new JsonObject { ["specialDays"] = new JsonArray(entries) };
  }

  /// <summary>
  /// <c>calendar.schoolHolidays</c>: the school holidays at home between two dates, where they come
  /// from, and per school year whether any calendar covers the home region ("none known" when none
  /// does). The home region is the one the user chose, else the region of the user's home at each
  /// date, else the home country's default (Oslo for Norway).
  /// </summary>
  public JsonObject SchoolHolidays(DateOnly from, DateOnly to)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var context = StoryLibraryContext.Load(connection, regions);
    var school = context.School;
    var pack = SchoolHolidayPack.Shipped;
    var seen = new HashSet<(string Name, DateOnly First, string Source)>();
    var breaks = new JsonArray();
    var datasets = new SortedSet<string>(StringComparer.Ordinal);
    for (var date = from; date <= to; date = date.AddDays(1))
    {
      foreach (var entry in school.On(date).Breaks)
      {
        if (seen.Add((entry.Name, entry.First, entry.Source)))
        {
          breaks.Add(new JsonObject
          {
            ["name"] = entry.Name,
            ["kind"] = SchoolBreakKinds.Id(entry.Kind),
            ["first"] = StoryTimes.Day(entry.First),
            ["last"] = StoryTimes.Day(entry.Last),
            ["schoolYear"] = entry.SchoolYear,
            ["country"] = entry.Country,
            ["region"] = entry.Region,
            ["source"] = entry.Source,
          });
          if (entry.Dataset is { } dataset)
          {
            datasets.Add(dataset);
          }
        }
      }
    }

    var years = new JsonArray();
    foreach (var year in school.Coverage(from, to))
    {
      var sources = new JsonArray();
      foreach (var id in year.Sources)
      {
        if (id == Stories.SchoolHolidays.OwnSource)
        {
          sources.Add(new JsonObject { ["id"] = id, ["publisher"] = "Your own school calendar" });
          continue;
        }

        var dataset = pack.Datasets.FirstOrDefault(entry => entry.Sources.ContainsKey(id));
        if (dataset?.Sources[id] is { } source)
        {
          datasets.Add(dataset.Id);
          sources.Add(new JsonObject
          {
            ["id"] = source.Id,
            ["publisher"] = source.Publisher,
            ["title"] = source.Title,
            ["url"] = source.Url,
            ["level"] = source.Level,
            ["retrieved"] = source.Retrieved,
          });
        }
      }

      years.Add(new JsonObject
      {
        ["schoolYear"] = year.SchoolYear,
        ["known"] = year.Known,
        ["status"] = year.Known ? "known" : "none known",
        ["region"] = RegionJson(pack, year.Region),
        ["kinds"] = new JsonArray(year.Kinds.Select(kind => (JsonNode?)kind).ToArray()),
        ["sources"] = sources,
      });
    }

    var own = school.Own;
    return new JsonObject
    {
      ["from"] = StoryTimes.Day(from),
      ["to"] = StoryTimes.Day(to),
      ["enabled"] = context.Calendar.SchoolHolidays,
      ["schoolYears"] = years,
      ["breaks"] = breaks,
      ["ownCalendar"] = own.Breaks.Count == 0 ? null : new JsonObject { ["name"] = own.Name, ["breaks"] = own.Breaks.Count, ["schoolYears"] = new JsonArray(own.SchoolYears.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) },
      ["attribution"] = new JsonArray(pack.Datasets.Where(dataset => datasets.Contains(dataset.Id)).Select(dataset => (JsonNode?)dataset.Attribution).ToArray()),
    };
  }

  private static JsonObject? RegionJson(SchoolHolidayPack pack, HomeSchoolRegion? region) => region is null
      ? null
      : new JsonObject
      {
        ["code"] = region.Code,
        ["name"] = pack.Region(region.Code)?.Name ?? (region.Code.Length == 2 ? StoryLibraryContext.CountryName(region.Code) : null) ?? region.Code,
        ["country"] = region.Country,
        ["how"] = region.How,
      };

  /// <summary>
  /// The longest a counted answer of the special days is given without counting again although nothing it is keyed on
  /// changed: a photo removed changes what the library shows without changing the key. The last answer is given while
  /// it is counted again.
  /// </summary>
  internal TimeSpan SpecialDaysMaxAge { get; init; } = TimeSpan.FromMinutes(10);

  private sealed record SpecialDaysAnswer(SpecialDays Days, Dictionary<string, SpecialDayStat> Stats);

  private sealed record SpecialDaysEntry(string Key, long MadeAt, Task<SpecialDaysAnswer> Answer);

  private readonly object specialDaysGate = new();
  private SpecialDaysEntry? specialDaysCache;
  private SpecialDaysEntry? specialDaysLast;
  private int specialDaysMade;

  /// <summary>How many times the special days were counted, for tests.</summary>
  internal int SpecialDaysMade => Volatile.Read(ref specialDaysMade);

  /// <summary>The count of the special days on its way or made last, for tests.</summary>
  internal Task SpecialDaysCounted()
  {
    lock (specialDaysGate)
    {
      return specialDaysCache?.Answer ?? Task.CompletedTask;
    }
  }

  /// <summary>
  /// The special days of the library's calendars with the photos the library shows on each, for Coming up and Year
  /// after year. Counting reads every day of the library, so the answer is kept until the days, the people, the
  /// settings, the personal dates, the homes, the photos checked for sensitive content or what is out of sight change;
  /// requests that come while it is counted wait for that one count. An answer only grown old is given again while it
  /// is counted again.
  /// </summary>
  private (SpecialDays Days, Dictionary<string, SpecialDayStat> Stats) Specials()
  {
    string key;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      key = SpecialDaysKey(connection);
    }

    var now = Environment.TickCount64;
    SpecialDaysEntry entry;
    lock (specialDaysGate)
    {
      var current = specialDaysCache;
      if (current is null || current.Key != key || (current.Answer.IsCompleted && now - current.MadeAt >= (long)SpecialDaysMaxAge.TotalMilliseconds))
      {
        if (current is { } previous && previous.Key == key && previous.Answer.IsCompletedSuccessfully)
        {
          specialDaysLast = previous;
        }

        current = CountSpecialDays(key, now);
        specialDaysCache = current;
      }

      entry = !current.Answer.IsCompleted && specialDaysLast is { } last && last.Key == key ? last : current;
    }

    try
    {
      var answer = entry.Answer.GetAwaiter().GetResult();
      return (answer.Days, answer.Stats);
    }
    catch
    {
      // A count that failed is not kept: the next request counts again.
      Forget(entry);
      throw;
    }
  }

  private SpecialDaysEntry CountSpecialDays(string key, long now)
  {
    var entry = new SpecialDaysEntry(key, now, Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      return CountSpecialDays();
    }));
    entry.Answer.ContinueWith(failed => Forget(entry), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    return entry;
  }

  private void Forget(SpecialDaysEntry entry)
  {
    lock (specialDaysGate)
    {
      if (ReferenceEquals(specialDaysCache, entry))
      {
        specialDaysCache = null;
      }
    }
  }

  private SpecialDaysAnswer CountSpecialDays()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var days = StoryLibraryContext.Load(connection, regions).SpecialDays(regions?.Pack);
    var stats = SpecialDayStats(connection, days);
    Interlocked.Increment(ref specialDaysMade);
    return new SpecialDaysAnswer(days, stats);
  }

  /// <summary>
  /// What the counted special days are made of: the days of the photos (every pass of summarize_days raises its
  /// version), the people and who is hidden, the library settings, the personal dates, the homes, the calendar rows,
  /// the last check for sensitive content, the user's own choices for photos (one made for a photo without a check
  /// applies at once), the photos kept out of sight and the photos of hidden people and pets. Each part is read from a
  /// small table or an index.
  /// </summary>
  private static string SpecialDaysKey(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT COALESCE((SELECT group_concat(stage_id || ':' || version, ',') FROM story_sweep_versions WHERE stage_id = 'summarize_days'), '')
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') || '/' || COALESCE(SUM(COALESCE(hidden, 0)), 0) FROM persons)
            || '|' || COALESCE((SELECT group_concat(key || '=' || change_id || '=' || value, ',') FROM library_settings), '')
            || '|' || COALESCE((SELECT group_concat(id || '=' || change_id || '=' || date || '=' || kind, ',') FROM person_dates), '')
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM homes)
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM home_stays)
            || '|' || (SELECT COUNT(*) FROM calendar_days)
            || '|' || COALESCE((SELECT MAX(assessed_at) FROM item_sensitivity), '')
            || '|' || (SELECT COUNT(*) FROM item_sensitivity WHERE out_of_sight = 1)
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM sensitive_content_overrides)
            || '|' || (SELECT COUNT(*) FROM left_out_photos)
            || '|' || (SELECT COUNT(*) FROM ({ShownItems.AppleHiddenPhotos}))
            || '|' || {ShownItems.HiddenPeopleStamp};
        """;
    return command.ExecuteScalar() as string ?? string.Empty;
  }

  /// <summary>A special day with its items, per id: how many items, in which years and on which dates.</summary>
  internal sealed record SpecialDayStat(SpecialDay Day, int Count, HashSet<int> Years, List<DateOnly> Dates);

  /// <summary>
  /// The special days of the library's days with items the library shows, counted per day; holidays
  /// where you were need an item's country and are counted per item by the Special days dimension instead.
  /// </summary>
  internal static Dictionary<string, SpecialDayStat> SpecialDayStats(SqliteConnection connection, SpecialDays specialDays)
  {
    using var command = connection.CreateCommand();
    var (joins, condition) = ShownItems.Joined("d.minnex_item_id");
    command.CommandText = $"""
        WITH kept_out(id) AS MATERIALIZED ({ShownItems.KeptOutSet})
        SELECT d.date, COUNT(*) FROM item_days d {joins} WHERE d.rough = 0 AND {condition} GROUP BY d.date;
        """;
    var stats = new Dictionary<string, SpecialDayStat>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var date = StoryTimes.ParseDay(reader.GetString(0));
      var count = reader.GetInt32(1);
      foreach (var special in specialDays.For(date, null))
      {
        if (!stats.TryGetValue(special.Id, out var stat))
        {
          stat = new SpecialDayStat(special, 0, new HashSet<int>(), new List<DateOnly>());
        }

        stat.Years.Add(date.Year);
        stat.Dates.Add(date);
        stats[special.Id] = stat with { Count = stat.Count + count };
      }
    }

    return stats;
  }

  private static JsonObject SpecialDayJson(SpecialDay special, DateOnly date, SpecialDayStat? stat) => new()
  {
    ["id"] = special.Id,
    ["date"] = StoryTimes.Day(date),
    ["group"] = special.Group.ToString().ToLowerInvariant(),
    ["label"] = special.Label,
    ["text"] = special.Text,
    ["count"] = stat?.Count ?? 0,
    ["years"] = stat?.Years.Count ?? 0,
  };

  private static JsonArray ItemsOfDay(SqliteConnection connection, string day, int limit)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT d.minnex_item_id FROM item_days d JOIN minnex_items m ON m.id = d.minnex_item_id
        WHERE d.date = $date AND d.rough = 0 AND {ShownItems.Where("d.minnex_item_id")}
        ORDER BY m.captured_at, m.ordinal LIMIT $limit;
        """;
    command.Parameters.AddWithValue("$date", day);
    command.Parameters.AddWithValue("$limit", limit);
    var ids = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>
  /// <c>trips.list</c>: every trip, newest first, with its facts and path. A trip is told by the photos
  /// the library shows (<see cref="ShownTrips"/>): a veiled photo adds no count, name, place or temperature,
  /// and a trip whose photos are all veiled is not listed. With <paramref name="cards"/> each trip carries
  /// only what a list of trips draws: no path, places, home or countries.
  /// </summary>
  public JsonObject Trips(bool cards = false) => JsonNode.Parse(TripsText(cards))!.AsObject();

  /// <summary><see cref="Trips"/> as the JSON text the route answers with.</summary>
  public string TripsText(bool cards = false)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    // The list is made again only when what it shows changed: the shown trips stay the same answer until then, so a
    // person working through faces does not make it again. Every page asks for it, so the rest are answered from the
    // last list, and requests that come while it is made wait for that one list.
    var shown = shownTrips.Read(connection);
    if (tripsCache is { } cached && ReferenceEquals(cached.Shown, shown))
    {
      return cards ? cached.Cards : cached.Full;
    }

    lock (tripsBuild)
    {
      shown = shownTrips.Read(connection);
      var current = tripsCache;
      if (current is null || !ReferenceEquals(current.Shown, shown))
      {
        current = TripsList(connection, shown);
        tripsCache = current;
        Interlocked.Increment(ref tripsBuilt);
      }

      return cards ? current.Cards : current.Full;
    }
  }

  /// <summary>How many times the trips list was made, for tests.</summary>
  internal int TripsBuilt => Volatile.Read(ref tripsBuilt);

  private sealed record TripsAnswer(IReadOnlyDictionary<string, ShownTrip> Shown, string Full, string Cards);

  private readonly object tripsBuild = new();
  private volatile TripsAnswer? tripsCache;
  private int tripsBuilt;

  private static TripsAnswer TripsList(SqliteConnection connection, IReadOnlyDictionary<string, ShownTrip> shown)
  {
    var hidden = HiddenPersons(connection);
    using var command = connection.CreateCommand();
    command.CommandText = $"{TripColumns} FROM trips ORDER BY first_day DESC, id;";
    var trips = new JsonArray();
    var cards = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (shown.TryGetValue(reader.GetString(0), out var one))
      {
        var trip = TripJson(reader, one, hidden);
        cards.Add(TripCard(trip));
        trips.Add(trip);
      }
    }

    return new TripsAnswer(shown, new JsonObject { ["trips"] = trips }.ToJsonString(), new JsonObject { ["trips"] = cards }.ToJsonString());
  }

  /// <summary>A trip as a list draws it: its title, span, counts, how far it went and who was along.</summary>
  private static JsonObject TripCard(JsonObject trip) => new()
  {
    ["id"] = trip["id"]!.DeepClone(),
    ["title"] = trip["title"]!.DeepClone(),
    ["firstDay"] = trip["firstDay"]!.DeepClone(),
    ["lastDay"] = trip["lastDay"]!.DeepClone(),
    ["days"] = trip["days"]!.DeepClone(),
    ["itemCount"] = trip["itemCount"]!.DeepClone(),
    ["farthestMetres"] = trip["farthestMetres"]!.DeepClone(),
    ["workoutCount"] = trip["workoutIds"] is JsonArray workouts ? workouts.Count : 0,
    ["people"] = trip["people"]!.DeepClone(),
  };

  /// <summary>
  /// <c>trips.get</c>: one trip with its facts and its photo count per day, veiled photos left out; with
  /// <paramref name="includeItems"/> also its minnex items in capture order. Null for an unknown trip and for a trip
  /// whose photos are all veiled.
  /// </summary>
  public JsonObject? Trip(string tripId, bool includeItems = false)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    // The photos the library shows, per day, in one pass: the trip's count, its days with photos and each day's count.
    var days = new SortedDictionary<string, int>(StringComparer.Ordinal);
    var items = 0;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"""
          SELECT d.date, COUNT(*) FROM trip_items t LEFT JOIN item_days d ON d.minnex_item_id = t.minnex_item_id
          WHERE t.trip_id = $id AND {ShownItems.Where("t.minnex_item_id")}
          GROUP BY d.date;
          """;
      command.Parameters.AddWithValue("$id", tripId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var count = reader.GetInt32(1);
        items += count;
        if (!reader.IsDBNull(0))
        {
          days[reader.GetString(0)] = count;
        }
      }
    }

    if (items == 0)
    {
      return null;
    }

    JsonObject trip;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"{TripColumns} FROM trips WHERE id = $id;";
      command.Parameters.AddWithValue("$id", tripId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return null;
      }

      if (!shownTrips.Read(connection).TryGetValue(tripId, out var shown))
      {
        return null;
      }

      trip = TripJson(reader, shown with { Items = items }, HiddenPersons(connection));
    }

    trip["dayCounts"] = new JsonArray(days.Select(day => (JsonNode)new JsonObject { ["date"] = day.Key, ["count"] = day.Value }).ToArray());
    if (includeItems)
    {
      var ids = new JsonArray();
      foreach (var (id, _) in TripPhotos(connection, tripId))
      {
        ids.Add(id);
      }

      trip["minnexItemIds"] = ids;
    }

    return trip;
  }

  /// <summary>How many of a trip's days <c>trips.days</c> answers for at once.</summary>
  public const int MaxTripDays = 120;

  /// <summary>
  /// <c>trips.days</c>: a page of a trip's days with photos the library shows, in date order: each day's date, its
  /// photo count and the weather of its first photo with a temperature among its first three. Null for an unknown trip.
  /// </summary>
  public JsonObject? TripDays(string tripId, int offset, int limit)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT 1 FROM trips WHERE id = $id;";
      command.Parameters.AddWithValue("$id", tripId);
      if (command.ExecuteScalar() is null)
      {
        return null;
      }
    }

    var days = new List<(string Date, int Count, List<string> First)>();
    foreach (var (id, date) in TripPhotos(connection, tripId))
    {
      if (date is null)
      {
        continue;
      }

      if (days.Count == 0 || days[^1].Date != date)
      {
        days.Add((date, 0, new List<string>(3)));
      }

      var (_, count, first) = days[^1];
      if (first.Count < 3)
      {
        first.Add(id);
      }

      days[^1] = (date, count + 1, first);
    }

    var page = days.Skip(offset).Take(limit).ToArray();
    var readings = WeatherReadings(connection, page.SelectMany(day => day.First));
    return new JsonObject
    {
      ["tripId"] = tripId,
      ["total"] = days.Count,
      ["offset"] = offset,
      ["days"] = new JsonArray(page.Select(day => (JsonNode)new JsonObject
      {
        ["date"] = day.Date,
        ["count"] = day.Count,
        ["weather"] = day.First.Select(id => readings.GetValueOrDefault(id)).FirstOrDefault(reading => reading is not null)?.DeepClone(),
      }).ToArray()),
    };
  }

  /// <summary>The photos of a trip the library shows, with their days, in date and capture order (undated ones first).</summary>
  private static IEnumerable<(string Id, string? Date)> TripPhotos(SqliteConnection connection, string tripId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT t.minnex_item_id, d.date FROM trip_items t JOIN minnex_items m ON m.id = t.minnex_item_id LEFT JOIN item_days d ON d.minnex_item_id = t.minnex_item_id
        WHERE t.trip_id = $id AND {ShownItems.Where("t.minnex_item_id")}
        ORDER BY d.date, m.captured_at, m.ordinal;
        """;
    command.Parameters.AddWithValue("$id", tripId);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      yield return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }
  }

  /// <summary>The weather readings of these minnex items that have a temperature, by id.</summary>
  private static Dictionary<string, JsonNode> WeatherReadings(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    var readings = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
    var ids = minnexItemIds.ToArray();
    if (ids.Length == 0)
    {
      return readings;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT w.minnex_item_id, w.reading FROM item_weather w
        WHERE w.minnex_item_id IN (SELECT value FROM json_each($ids)) AND w.reading IS NOT NULL AND json_type(w.reading, '$.temperature') IN ('integer', 'real');
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (JsonNode.Parse(reader.GetString(1)) is { } reading)
      {
        readings[reader.GetString(0)] = reading;
      }
    }

    return readings;
  }

  /// <summary>
  /// <c>trips.legs</c>: the way a trip went, day by day: its home, and per day the stops its photos with a position
  /// reached, in order, with the metres between them (<see cref="TripLegs"/>), each stop with how many photos it holds
  /// and the place stored for them (<see cref="TripStopPlaces"/>, null when none of them has one); null for an unknown trip.
  /// </summary>
  public JsonObject? TripLegsOf(string tripId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    JsonObject home;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT home_latitude, home_longitude FROM trips WHERE id = $id;";
      command.Parameters.AddWithValue("$id", tripId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return null;
      }

      home = new JsonObject { ["lat"] = reader.GetDouble(0), ["lon"] = reader.GetDouble(1) };
    }

    // The way is drawn through the photos the library shows only, so a veiled photo never marks a stop.
    var dayOf = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"""
          SELECT t.minnex_item_id, d.date FROM trip_items t JOIN item_days d ON d.minnex_item_id = t.minnex_item_id
          WHERE t.trip_id = $id AND {ShownItems.Where("t.minnex_item_id")};
          """;
      command.Parameters.AddWithValue("$id", tripId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (DateOnly.TryParseExact(reader.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
          dayOf[reader.GetString(0)] = date;
        }
      }
    }

    var photos = StoryItems.Load(connection, dayOf.Keys)
        .Where(item => item.OwnPosition is not null)
        .Select(item => (item.Id, dayOf[item.Id], item.Time.Local, item.OwnPosition!.Value))
        .ToArray();
    var days = TripLegs.Days(photos);
    var places = TripStopPlaces.Read(connection, photos.Select(photo => photo.Id));
    return new JsonObject
    {
      ["tripId"] = tripId,
      ["home"] = home,
      ["days"] = new JsonArray(days.Select(day => (JsonNode)new JsonObject
      {
        ["date"] = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["metres"] = Math.Round(day.Metres),
        ["stops"] = new JsonArray(day.Stops.Select(stop => (JsonNode)new JsonObject
        {
          ["lat"] = Math.Round(stop.Position.Latitude, 5),
          ["lon"] = Math.Round(stop.Position.Longitude, 5),
          ["count"] = stop.Count,
          ["place"] = TripStopPlaces.Of(stop.Photos, places),
        }).ToArray()),
      }).ToArray()),
    };
  }

  private const string TripColumns = """
      SELECT id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
             farthest_latitude, farthest_longitude, countries, places, people, temperature_min, temperature_max, workout_ids, event_id, item_count
      """;

  private static HashSet<string> HiddenPersons(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM persons WHERE COALESCE(hidden, 0) = 1;";
    var hidden = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      hidden.Add(reader.GetString(0));
    }

    return hidden;
  }

  private static JsonObject TripJson(SqliteDataReader reader, ShownTrip shown, IReadOnlySet<string> hiddenPersons)
  {
    var told = shown.Told;
    var trip = new JsonObject
    {
      ["id"] = reader.GetString(0),
      ["title"] = told?.Title ?? reader.GetString(1),
      ["firstDay"] = reader.GetString(2),
      ["lastDay"] = reader.GetString(3),
      ["days"] = reader.GetInt32(4),
      ["photoDays"] = told?.PhotoDays ?? reader.GetInt32(5),
      ["home"] = new JsonObject { ["lat"] = reader.GetDouble(6), ["lon"] = reader.GetDouble(7), ["fromRecord"] = reader.GetInt64(8) == 1 },
      ["path"] = PathJson(told?.Path ?? FindTripsStageExecutor.ReadPath((byte[])reader[9])),
      ["pathMetres"] = told is null ? reader.GetDouble(10) : Math.Round(told.PathMetres, 1),
      ["farthestMetres"] = told is null ? reader.GetDouble(11) : Math.Round(told.FarthestMetres, 1),
      ["farthest"] = told is null
          ? new JsonObject { ["lat"] = reader.GetDouble(12), ["lon"] = reader.GetDouble(13) }
          : new JsonObject { ["lat"] = told.FarthestPoint.Latitude, ["lon"] = told.FarthestPoint.Longitude },
      ["countries"] = told is null ? JsonNode.Parse(reader.GetString(14)) : new JsonArray(told.Countries.Select(country => (JsonNode)country).ToArray()),
      ["places"] = told is null ? JsonNode.Parse(reader.GetString(15)) : new JsonArray(told.Places.Select(place => (JsonNode)place).ToArray()),
      ["people"] = new JsonArray((told?.People ?? JsonSerializer.Deserialize<string[]>(reader.GetString(16))!)
          .Where(id => !hiddenPersons.Contains(id))
          .Select(id => (JsonNode)id).ToArray()),
      ["temperatureMin"] = told is null ? (reader.IsDBNull(17) ? null : reader.GetDouble(17)) : told.TemperatureMin,
      ["temperatureMax"] = told is null ? (reader.IsDBNull(18) ? null : reader.GetDouble(18)) : told.TemperatureMax,
      ["workoutIds"] = JsonNode.Parse(reader.GetString(19)),
      ["eventId"] = reader.IsDBNull(20) ? null : reader.GetString(20),
      ["itemCount"] = shown.Items,
    };
    return trip;
  }

  internal static JsonArray PathJson(IReadOnlyList<GeoPoint> path) =>
      new(path.Select(point => (JsonNode)new JsonArray(Math.Round(point.Latitude, 5), Math.Round(point.Longitude, 5))).ToArray());

  /// <summary>
  /// <c>activities.list</c>: workouts newest first, optionally of one sport, only those with photos or only those
  /// named by <paramref name="ids"/>, with their simplified route and photo count, and (unless
  /// <paramref name="withTotals"/> is false, for the next page of a list that has them) the totals of the Workouts
  /// tab. Photos count only when the library shows them. A page goes on <paramref name="after"/> the workout an
  /// earlier page ended with, and its <c>next</c> names the workout it ends with while more follow, so workouts added
  /// or taken out while a list is read a page at a time neither come twice nor push one out.
  /// </summary>
  public JsonObject Activities(string? sport, bool withPhotosOnly, int limit, WorkoutsAfter? after = null, IReadOnlyCollection<string>? ids = null, bool withTotals = true)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT a.id, a.sport, a.name, a.app_label, a.start_utc, a.end_utc, a.utc_offset_minutes, a.local_date, a.duration_s, a.distance_m,
               a.ascent_m, a.has_route, a.route_simplified, a.source_count,
               (SELECT COUNT(*) FROM activity_links l WHERE l.activity_id = a.id AND {LinkedPhoto}) AS photos
        FROM activities a
        WHERE ($sport IS NULL OR a.sport = $sport)
          AND ($ids IS NULL OR a.id IN (SELECT value FROM json_each($ids)))
          AND ($withPhotos = 0 OR EXISTS (SELECT 1 FROM activity_links l WHERE l.activity_id = a.id AND {LinkedPhoto}))
          AND ($afterStart IS NULL OR a.start_utc < $afterStart OR (a.start_utc = $afterStart AND a.id > $afterId))
        ORDER BY a.start_utc DESC, a.id
        LIMIT $limit;
        """;
    command.Parameters.AddWithValue("$sport", (object?)sport ?? DBNull.Value);
    command.Parameters.AddWithValue("$ids", ids is null ? DBNull.Value : JsonSerializer.Serialize(ids));
    command.Parameters.AddWithValue("$withPhotos", withPhotosOnly ? 1 : 0);
    command.Parameters.AddWithValue("$afterStart", (object?)after?.StartUtc ?? DBNull.Value);
    command.Parameters.AddWithValue("$afterId", (object?)after?.Id ?? DBNull.Value);
    // One more than the page says whether more follow.
    command.Parameters.AddWithValue("$limit", limit + 1);
    var workouts = new JsonArray();
    WorkoutsAfter? next = null;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        if (workouts.Count == limit)
        {
          var last = workouts[^1]!;
          next = new WorkoutsAfter(last["startUtc"]!.GetValue<string>(), last["id"]!.GetValue<string>());
          break;
        }

        workouts.Add(new JsonObject
        {
          ["id"] = reader.GetString(0),
          ["sport"] = reader.GetString(1),
          ["name"] = reader.GetString(2),
          ["app"] = reader.GetString(3),
          ["startUtc"] = reader.GetString(4),
          ["endUtc"] = reader.GetString(5),
          ["utcOffsetMinutes"] = reader.GetInt32(6),
          ["localDate"] = reader.GetString(7),
          ["durationSeconds"] = reader.GetInt32(8),
          ["distanceMetres"] = reader.IsDBNull(9) ? null : reader.GetInt32(9),
          ["ascentMetres"] = reader.IsDBNull(10) ? null : reader.GetInt32(10),
          ["hasRoute"] = reader.GetInt64(11) == 1,
          ["route"] = reader.IsDBNull(12) ? null : RouteJson(WorkoutRouteBlob.Decode((byte[])reader[12]), full: false),
          ["sourceCount"] = reader.GetInt32(13),
          ["photoCount"] = reader.GetInt32(14),
        });
      }
    }

    var answer = new JsonObject
    {
      ["workouts"] = workouts,
      ["limit"] = limit,
      ["next"] = next?.ToString(),
    };
    if (withTotals)
    {
      answer["totals"] = ActivityTotals(connection);
    }

    return answer;
  }

  /// <summary>Where a page of <c>activities.list</c> ended: the start and the id of its last workout, the list's order.</summary>
  public sealed record WorkoutsAfter(string StartUtc, string Id)
  {
    /// <summary>The page's <c>next</c>: the start and the id with a bar between them.</summary>
    public override string ToString() => $"{StartUtc}|{Id}";

    /// <summary>A <c>next</c> an earlier page gave; null for text that is not one.</summary>
    public static WorkoutsAfter? Parse(string text) =>
        text.IndexOf('|') is var bar and > 0 && bar < text.Length - 1 ? new(text[..bar], text[(bar + 1)..]) : null;
  }

  /// <summary>A photo a workout shows: linked, not left out by the user, and shown by the library (<c>l</c> is the link).</summary>
  private static readonly string LinkedPhoto = $"l.left_out = 0 AND {ShownItems.Where("l.minnex_item_id")}";

  /// <summary>The totals of the Workouts tab: count, years, distance, the top apps, distance per year and sport, count per sport and with photos.</summary>
  private static JsonObject ActivityTotals(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT COUNT(*), MIN(substr(local_date, 1, 4)), MAX(substr(local_date, 1, 4)), COALESCE(SUM(distance_m), 0),
               (SELECT COUNT(DISTINCT l.activity_id) FROM activity_links l WHERE {LinkedPhoto})
        FROM activities;
        """;
    var totals = new JsonObject();
    using (var reader = command.ExecuteReader())
    {
      reader.Read();
      totals["count"] = reader.GetInt32(0);
      totals["firstYear"] = reader.IsDBNull(1) ? null : int.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
      totals["lastYear"] = reader.IsDBNull(2) ? null : int.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
      totals["distanceMetres"] = reader.GetInt64(3);
      totals["withPhotos"] = reader.GetInt32(4);
    }

    totals["apps"] = Rows(connection, "SELECT app_label, COUNT(*) FROM activities GROUP BY app_label ORDER BY COUNT(*) DESC, app_label LIMIT 6;", reader => new JsonObject { ["app"] = reader.GetString(0), ["count"] = reader.GetInt32(1) });
    totals["sports"] = Rows(connection, "SELECT sport, COUNT(*) FROM activities GROUP BY sport ORDER BY COUNT(*) DESC, sport;", reader => new JsonObject { ["sport"] = reader.GetString(0), ["count"] = reader.GetInt32(1) });
    totals["distancePerYear"] = Rows(
        connection,
        "SELECT substr(local_date, 1, 4), sport, COALESCE(SUM(distance_m), 0) FROM activities GROUP BY 1, 2 ORDER BY 1, 2;",
        reader => new JsonObject { ["year"] = int.Parse(reader.GetString(0), CultureInfo.InvariantCulture), ["sport"] = reader.GetString(1), ["distanceMetres"] = reader.GetInt64(2) });
    return totals;
  }

  private static JsonArray Rows(SqliteConnection connection, string sql, Func<SqliteDataReader, JsonObject> row)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var rows = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(row(reader));
    }

    return rows;
  }

  /// <summary>
  /// <c>activities.get</c>: one workout with its numbers, its route (and with <paramref name="includeRouteFull"/> the
  /// full tier as the route BLOB, base64), its sources, weather, clock corrections and linked minnex items with where
  /// each sits; null for an unknown workout.
  /// </summary>
  public JsonObject? Activity(string activityId, bool includeRouteFull = false)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    JsonObject activity;
    IReadOnlyList<RoutePoint> fullRoute;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT id, sport, name, app_label, start_utc, end_utc, utc_offset_minutes, local_date, duration_s, distance_m, ascent_m, descent_m, moving_s,
                 best_speed_mps, ground_low_m, ground_high_m, heart_rate_avg, heart_rate_max, energy_kcal, point_count, has_route, route_full,
                 route_simplified, source_count, provenance
          FROM activities WHERE id = $id;
          """;
      command.Parameters.AddWithValue("$id", activityId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return null;
      }

      int? Int(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
      fullRoute = reader.IsDBNull(21) ? Array.Empty<RoutePoint>() : WorkoutRouteBlob.Decode((byte[])reader[21]);
      activity = new JsonObject
      {
        ["id"] = reader.GetString(0),
        ["sport"] = reader.GetString(1),
        ["name"] = reader.GetString(2),
        ["app"] = reader.GetString(3),
        ["startUtc"] = reader.GetString(4),
        ["endUtc"] = reader.GetString(5),
        ["utcOffsetMinutes"] = reader.GetInt32(6),
        ["localDate"] = reader.GetString(7),
        ["numbers"] = new JsonObject
        {
          ["durationSeconds"] = reader.GetInt32(8),
          ["distanceMetres"] = Int(9),
          ["ascentMetres"] = Int(10),
          ["descentMetres"] = Int(11),
          ["movingSeconds"] = Int(12),
          ["bestSpeedMetresPerSecond"] = reader.IsDBNull(13) ? null : reader.GetDouble(13),
          ["groundLowMetres"] = Int(14),
          ["groundHighMetres"] = Int(15),
          ["heartRateAverage"] = Int(16),
          ["heartRateMaximum"] = Int(17),
          ["energyKcal"] = Int(18),
          ["pointCount"] = reader.GetInt32(19),
        },
        ["hasRoute"] = reader.GetInt64(20) == 1,
        ["route"] = reader.IsDBNull(22) ? null : RouteJson(WorkoutRouteBlob.Decode((byte[])reader[22]), full: true),
        ["sourceCount"] = reader.GetInt32(23),
        ["provenance"] = JsonNode.Parse(reader.GetString(24)),
      };
      if (includeRouteFull)
      {
        activity["routeFull"] = reader.IsDBNull(21) ? null : new JsonObject { ["format"] = WorkoutRouteBlob.FormatVersion, ["data"] = Convert.ToBase64String((byte[])reader[21]) };
      }
    }

    // Each source with where it comes from, how its offset was found and the ids other exports carry.
    activity["sources"] = RowsWithId(
        connection,
        """
        SELECT source_key, format, name, app_label, point_count, origin, sport, start_utc, end_utc, offset_source, external_ids
        FROM activity_sources WHERE activity_id = $id ORDER BY source_key;
        """,
        activityId,
        reader =>
        {
          return new JsonObject
          {
            ["sourceKey"] = reader.GetString(0),
            ["format"] = reader.GetString(1),
            ["name"] = reader.GetString(2),
            ["app"] = reader.GetString(3),
            ["pointCount"] = reader.GetInt32(4),
            ["origin"] = reader.GetString(5),
            ["sport"] = reader.GetString(6),
            ["startUtc"] = reader.GetString(7),
            ["endUtc"] = reader.GetString(8),
            ["offsetSource"] = reader.GetString(9),
            ["externalIds"] = JsonNode.Parse(reader.GetString(10)),
          };
        });
    activity["weather"] = Scalar(connection, "SELECT reading FROM activity_weather WHERE activity_id = $id;", activityId) is string weather ? JsonNode.Parse(weather) : null;
    activity["clockCorrections"] = RowsWithId(connection, "SELECT camera_model, shift_minutes, median_at_zero_m, median_at_shift_m, gps_items, placed_items FROM clock_corrections WHERE activity_id = $id ORDER BY camera_model;", activityId, reader => new JsonObject
    {
      ["cameraModel"] = reader.GetString(0),
      ["shiftMinutes"] = reader.GetInt32(1),
      ["medianMetresAtZero"] = reader.GetDouble(2),
      ["medianMetresAtShift"] = reader.GetDouble(3),
      ["gpsItems"] = reader.GetInt32(4),
      ["placedItems"] = reader.GetInt32(5),
    });
    activity["items"] = LinkedItems(connection, activityId, fullRoute);
    activity["movedByHand"] = Convert.ToInt32(Scalar(connection, $"SELECT COUNT(*) FROM item_route_intent WHERE activity_id = $id AND kind = 'placed' AND {ShownItems.Where("minnex_item_id")};", activityId), CultureInfo.InvariantCulture);
    activity["leftOut"] = Convert.ToInt32(Scalar(connection, $"SELECT COUNT(*) FROM item_route_intent WHERE activity_id = $id AND kind = 'excluded' AND {ShownItems.Where("minnex_item_id")};", activityId), CultureInfo.InvariantCulture);
    return activity;
  }

  /// <summary>
  /// The minnex items linked to a workout in time order, each with where it sits: the place the user
  /// gave, its own GPS, the spot the user moved it to along the route, or the route position at its
  /// time (inside the recording only); otherwise no spot. Veiled photos are left out.
  /// </summary>
  private static JsonArray LinkedItems(SqliteConnection connection, string activityId, IReadOnlyList<RoutePoint> fullRoute)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT l.minnex_item_id, l.seconds_from_start, l.route_latitude, l.route_longitude, l.elevation_m, l.km_along, l.edge, l.clock_shift_minutes, l.off_m,
               l.left_out, l.places_item, m.latitude, m.longitude, p.latitude, p.longitude,
               r.route_seconds, r.latitude, r.longitude, r.distance_km, r.elevation_m
        FROM activity_links l
        JOIN minnex_items m ON m.id = l.minnex_item_id AND m.state = 'active'
        LEFT JOIN item_place_intent p ON p.minnex_item_id = l.minnex_item_id AND {OwnEvidence.Spot("p")}
        LEFT JOIN item_route_intent r ON r.minnex_item_id = l.minnex_item_id AND r.kind = 'placed' AND r.activity_id = l.activity_id
        WHERE l.activity_id = $id AND {ShownItems.Where("l.minnex_item_id")}
        ORDER BY l.seconds_from_start, m.ordinal;
        """;
    command.Parameters.AddWithValue("$id", activityId);
    var route = fullRoute.Count >= 2 ? new WorkoutRoute(fullRoute) : null;
    var items = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      double? Real(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
      JsonObject? spot = null;
      if (Real(13) is { } userLat && Real(14) is { } userLon)
      {
        spot = new JsonObject { ["kind"] = "user", ["lat"] = userLat, ["lon"] = userLon };
      }
      else if (Real(11) is { } gpsLat && Real(12) is { } gpsLon && !(gpsLat == 0 && gpsLon == 0))
      {
        spot = new JsonObject { ["kind"] = "gps", ["lat"] = gpsLat, ["lon"] = gpsLon };
      }
      else if (Real(15) is { } routeSeconds)
      {
        // A hand placement keeps its route time; its position follows the route as it is now.
        var at = route?.At(routeSeconds);
        spot = new JsonObject
        {
          ["kind"] = "hand",
          ["lat"] = at is { } position ? Math.Round(position.Position.Latitude, 5) : Real(16),
          ["lon"] = at is { } positionLon ? Math.Round(positionLon.Position.Longitude, 5) : Real(17),
          ["kmAlong"] = at is { } along ? Math.Round(along.KmAlong, 2) : Real(18),
          ["routeSeconds"] = routeSeconds,
        };
      }
      else if (reader.GetInt64(10) == 1)
      {
        spot = new JsonObject { ["kind"] = "route", ["lat"] = Real(2), ["lon"] = Real(3) };
      }

      items.Add(new JsonObject
      {
        ["minnexItemId"] = reader.GetString(0),
        ["secondsFromStart"] = reader.GetDouble(1),
        ["routePosition"] = Real(2) is { } lat ? new JsonObject { ["lat"] = lat, ["lon"] = Real(3) } : null,
        ["elevation"] = reader.IsDBNull(4) ? null : reader.GetInt32(4),
        ["kmAlong"] = Real(5),
        ["edge"] = reader.GetInt64(6) == 1,
        ["clockShiftMinutes"] = reader.GetInt32(7),
        ["offMetres"] = reader.IsDBNull(8) ? null : reader.GetInt32(8),
        ["leftOut"] = reader.GetInt64(9) == 1,
        ["spot"] = spot,
      });
    }

    return items;
  }

  /// <summary><c>visits</c>: the visits whose arrival lies between two UTC times.</summary>
  public JsonObject Visits(DateTime fromUtc, DateTime toUtc)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, name, kind, arrival_utc, departure_utc, utc_offset_minutes, zone_name, latitude, longitude, accuracy_m, source_app
        FROM visits WHERE arrival_utc >= $from AND arrival_utc < $to ORDER BY arrival_utc, id;
        """;
    command.Parameters.AddWithValue("$from", StoryTimes.Utc(fromUtc));
    command.Parameters.AddWithValue("$to", StoryTimes.Utc(toUtc));
    var visits = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      visits.Add(new JsonObject
      {
        ["id"] = reader.GetString(0),
        ["name"] = reader.IsDBNull(1) ? null : reader.GetString(1),
        ["kind"] = reader.IsDBNull(2) ? null : reader.GetString(2),
        ["arrivalUtc"] = reader.GetString(3),
        ["departureUtc"] = reader.GetString(4),
        ["utcOffsetMinutes"] = reader.IsDBNull(5) ? null : reader.GetInt32(5),
        ["zoneName"] = reader.IsDBNull(6) ? null : reader.GetString(6),
        ["lat"] = reader.GetDouble(7),
        ["lon"] = reader.GetDouble(8),
        ["accuracyMetres"] = reader.IsDBNull(9) ? null : reader.GetInt32(9),
        ["app"] = reader.GetString(10),
      });
    }

    return new JsonObject { ["visits"] = visits };
  }

  /// <summary>Route points as arrays: [lat, lon] for drawing, or [lat, lon, seconds, elevation, heart rate, metres along] for the charts.</summary>
  internal static JsonArray RouteJson(IReadOnlyList<RoutePoint> points, bool full) => new(points.Select(point => (JsonNode)(full
      ? new JsonArray(Math.Round(point.Latitude, 5), Math.Round(point.Longitude, 5), point.Seconds, point.Elevation, point.HeartRate, point.MetresAlong)
      : new JsonArray(Math.Round(point.Latitude, 5), Math.Round(point.Longitude, 5)))).ToArray());

  private static JsonArray RowsWithId(SqliteConnection connection, string sql, string id, Func<SqliteDataReader, JsonObject> row)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    var rows = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(row(reader));
    }

    return rows;
  }

  private static object? Scalar(SqliteConnection connection, string sql, string id)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    return command.ExecuteScalar();
  }
}
