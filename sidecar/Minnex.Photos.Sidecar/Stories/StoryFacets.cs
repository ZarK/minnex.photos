using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The filter dimensions of the time and place stories: trips, workouts, special days, weather and
/// sun and season. Node ids are semantic and stable (<c>trip:&lt;trip id&gt;</c>,
/// <c>workout:&lt;workout id&gt;</c>, <c>day:holiday:NO:Christmas Day</c>,
/// <c>weather:temperature:warm</c>, <c>sun:season:summer</c>), so saved smart albums keep them.
/// </summary>
internal static class StoryFacets
{
  public const string TripDimension = "trip";
  public const string EventDimension = "event";
  public const string WorkoutDimension = "workout";
  public const string DayDimension = "day";
  public const string WeatherDimension = "weather";
  public const string SunDimension = "sun";

  /// <summary>Above this many items a fill reads the whole library at once instead of by id.</summary>
  internal const int WholeLibraryFill = 50_000;

  /// <summary>Every story facet source, for the library facet feed.</summary>
  /// <param name="shownTrips">The owner of the titles of the trips.</param>
  /// <param name="regions">Finds the subdivision and the school region of the user's homes, and the subdivisions of places.</param>
  public static IReadOnlyList<IFacetSource> Sources(ShownTrips shownTrips, IStoryItemFacts? facts = null, CalendarRegions? regions = null) => new IFacetSource[]
  {
    new TripFacetSource(shownTrips),
    new EventFacetSource(shownTrips),
    new WorkoutFacetSource(),
    new SpecialDayFacetSource(facts, regions),
    new WeatherFacetSource(),
    new SunFacetSource(),
  };

  /// <summary>
  /// A trip's value: its shown title, and hidden from every filter and suggestion when none of its photos show. Every
  /// fill writes every trip, so a fill of one photo is enough to bring a changed title in.
  /// </summary>
  internal static (string Label, FacetNodeFlags Flags) TripValue(IReadOnlyDictionary<string, ShownTrip> shown, string id, string title, DateOnly first, DateOnly last)
  {
    var trip = shown.GetValueOrDefault(id);
    return (ShownTrip.Title(trip, title, first, last), trip is null ? FacetNodeFlags.Hidden : FacetNodeFlags.None);
  }

  /// <summary>The ids of the fill's items as a JSON array, for <c>json_each</c>.</summary>
  internal static string IdsJson(IReadOnlyList<FacetItem> items) => JsonSerializer.Serialize(items.Select(item => item.MinnexItemId));

  /// <summary>Runs <paramref name="read"/> over the rows for the fill's items: all rows for a large fill, else only the items' rows.</summary>
  internal static void ReadRows(SqliteConnection connection, string select, string idColumn, IReadOnlyList<FacetItem> items, Action<SqliteDataReader> read)
  {
    using var command = connection.CreateCommand();
    if (items.Count > WholeLibraryFill)
    {
      command.CommandText = select + ";";
    }
    else
    {
      command.CommandText = $"{select} {(select.Contains(" WHERE ", StringComparison.Ordinal) ? "AND" : "WHERE")} {idColumn} IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", IdsJson(items));
    }

    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      read(reader);
    }
  }

  /// <summary>The fill's items as story items (effective time and position), by minnex item id.</summary>
  internal static Dictionary<string, StoryItem> StoryItemsOf(SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var loaded = items.Count > WholeLibraryFill
        ? StoryItems.LoadAll(connection, cancellationToken)
        : StoryItems.Load(connection, items.Select(item => item.MinnexItemId).ToArray(), cancellationToken);
    return loaded.ToDictionary(item => item.Id, StringComparer.Ordinal);
  }

  internal static string Slug(string text)
  {
    var builder = new System.Text.StringBuilder(text.Length);
    foreach (var character in text.ToLowerInvariant())
    {
      if (char.IsLetterOrDigit(character))
      {
        builder.Append(character);
      }
      else if (builder.Length > 0 && builder[^1] != '-')
      {
        builder.Append('-');
      }
    }

    return builder.ToString().TrimEnd('-');
  }
}

/// <summary>Trips: year, trip, then its days; "Not on a trip" for every minnex item outside one.</summary>
internal sealed class TripFacetSource(ShownTrips shownTrips) : IFacetSource
{
  public const string NoneId = "trip:none";

  public static FacetDimensionDefinition Definition { get; } = new(
      StoryFacets.TripDimension,
      "Trips",
      "Trip",
      FacetDimensionKind.Hierarchy,
      FacetDimensionOptions.NaturalOrder);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string YearId(int year) => string.Create(CultureInfo.InvariantCulture, $"trip:year:{year}");

  public static string TripId(string tripId) => $"trip:{tripId}";

  public static string DayId(string tripId, DateOnly day) => $"trip:{tripId}/{StoryTimes.Day(day)}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var trips = new Dictionary<string, (string Title, DateOnly First, DateOnly Last)>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, title, first_day, last_day FROM trips;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        trips[reader.GetString(0)] = (reader.GetString(1), StoryTimes.ParseDay(reader.GetString(2)), StoryTimes.ParseDay(reader.GetString(3)));
      }
    }

    batch.UpsertNode(StoryFacets.TripDimension, new FacetNodeSpec(NoneId, "Not on a trip", null, long.MaxValue, Flags: FacetNodeFlags.Missing));
    if (trips.Count > 0)
    {
      var shown = shownTrips.Now(connection);
      foreach (var (id, trip) in trips)
      {
        var (label, flags) = StoryFacets.TripValue(shown, id, trip.Title, trip.First, trip.Last);
        batch.UpsertNode(StoryFacets.TripDimension, new FacetNodeSpec(YearId(trip.First.Year), trip.First.Year.ToString(CultureInfo.InvariantCulture), null, -trip.First.Year));
        batch.UpsertNode(StoryFacets.TripDimension, new FacetNodeSpec(TripId(id), label, YearId(trip.First.Year), -trip.First.DayNumber, Chapters.SpanText(trip.First, trip.Last), Flags: flags));
      }
    }

    var membership = new Dictionary<string, (string TripId, DateOnly? Day)>(StringComparer.Ordinal);
    StoryFacets.ReadRows(
        connection,
        "SELECT t.minnex_item_id, t.trip_id, d.date FROM trip_items t LEFT JOIN item_days d ON d.minnex_item_id = t.minnex_item_id",
        "t.minnex_item_id",
        items,
        reader => membership[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : StoryTimes.ParseDay(reader.GetString(2))));
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!membership.TryGetValue(item.MinnexItemId, out var member) || !trips.TryGetValue(member.TripId, out var trip))
      {
        batch.SetLeaves(item.Ordinal, StoryFacets.TripDimension, new[] { NoneId });
        continue;
      }

      if (member.Day is { } day && day >= trip.First && day <= trip.Last)
      {
        var dayId = DayId(member.TripId, day);
        batch.UpsertNode(StoryFacets.TripDimension, new FacetNodeSpec(dayId, Chapters.DayLabel(day, trip.First), TripId(member.TripId), day.DayNumber));
        batch.SetLeaves(item.Ordinal, StoryFacets.TripDimension, new[] { dayId });
      }
      else
      {
        batch.SetLeaves(item.Ordinal, StoryFacets.TripDimension, new[] { TripId(member.TripId) });
      }
    }
  }
}

/// <summary>
/// Events, as the Events section counts them: each trip, and each event of the timeline that is not a trip; "Not at
/// an event" for every minnex item outside them. It has no section of its own (the trips have theirs); the Library
/// groups by it.
/// </summary>
internal sealed class EventFacetSource(ShownTrips shownTrips) : IFacetSource
{
  public const string NoneId = "event:none";

  public static FacetDimensionDefinition Definition { get; } = new(
      StoryFacets.EventDimension,
      "Events",
      "Event",
      FacetDimensionKind.Flat,
      FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.Hidden);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string TripId(string tripId) => $"event:trip:{tripId}";

  public static string ChapterId(string chapterKey) => $"event:{chapterKey}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    batch.UpsertNode(StoryFacets.EventDimension, new FacetNodeSpec(NoneId, "Not at an event", null, long.MaxValue, Flags: FacetNodeFlags.Missing));
    var shown = shownTrips.Now(connection);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, title, first_day, last_day FROM trips;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var first = StoryTimes.ParseDay(reader.GetString(2));
        var last = StoryTimes.ParseDay(reader.GetString(3));
        var (label, flags) = StoryFacets.TripValue(shown, reader.GetString(0), reader.GetString(1), first, last);
        batch.UpsertNode(StoryFacets.EventDimension, new FacetNodeSpec(TripId(reader.GetString(0)), label, null, -first.DayNumber, Chapters.SpanText(first, last), Flags: flags));
      }
    }

    // The days that are an event of their own, and the trip of each item.
    var eventOfDay = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT date, chapter_key, COALESCE(day_title, chapter_key) FROM day_summaries WHERE chapter_kind = 'event' AND chapter_key IS NOT NULL;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var id = ChapterId(reader.GetString(1));
        eventOfDay[reader.GetString(0)] = id;
        batch.UpsertNode(StoryFacets.EventDimension, new FacetNodeSpec(id, reader.GetString(2), null, -StoryTimes.ParseDay(reader.GetString(0)).DayNumber));
      }
    }

    var tripOf = new Dictionary<string, string>(StringComparer.Ordinal);
    StoryFacets.ReadRows(connection, "SELECT t.minnex_item_id, t.trip_id FROM trip_items t", "t.minnex_item_id", items, reader => tripOf[reader.GetString(0)] = reader.GetString(1));
    var dayOf = new Dictionary<string, string>(StringComparer.Ordinal);
    if (eventOfDay.Count > 0)
    {
      StoryFacets.ReadRows(connection, "SELECT d.minnex_item_id, d.date FROM item_days d", "d.minnex_item_id", items, reader => dayOf[reader.GetString(0)] = reader.GetString(1));
    }

    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var leaf = tripOf.TryGetValue(item.MinnexItemId, out var trip) ? TripId(trip)
          : dayOf.TryGetValue(item.MinnexItemId, out var day) && eventOfDay.TryGetValue(day, out var ev) ? ev
          : NoneId;
      batch.SetLeaves(item.Ordinal, StoryFacets.EventDimension, new[] { leaf });
    }
  }
}

/// <summary>Workouts: sport, then each workout with its distance or duration.</summary>
internal sealed class WorkoutFacetSource : IFacetSource
{
  public static FacetDimensionDefinition Definition { get; } = new(
      StoryFacets.WorkoutDimension,
      "Workouts",
      "Workout",
      FacetDimensionKind.Hierarchy);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string SportId(string sport) => $"workout:sport:{StoryFacets.Slug(sport)}";

  public static string WorkoutId(string activityId) => $"workout:{activityId}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var workouts = ActivityRows.LoadAll(connection, withRoutes: false, cancellationToken).ToDictionary(activity => activity.Id, StringComparer.Ordinal);
    var linked = new Dictionary<string, string>(StringComparer.Ordinal);
    StoryFacets.ReadRows(
        connection,
        "SELECT minnex_item_id, activity_id FROM activity_links WHERE left_out = 0",
        "minnex_item_id",
        items,
        reader => linked[reader.GetString(0)] = reader.GetString(1));
    var added = new HashSet<string>(StringComparer.Ordinal);
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!linked.TryGetValue(item.MinnexItemId, out var activityId) || !workouts.TryGetValue(activityId, out var workout))
      {
        batch.SetLeaves(item.Ordinal, StoryFacets.WorkoutDimension, Array.Empty<string>());
        continue;
      }

      if (added.Add(activityId))
      {
        var sport = workout.Sport.Length == 0 ? "Workout" : char.ToUpperInvariant(workout.Sport[0]) + workout.Sport[1..];
        batch.UpsertNode(StoryFacets.WorkoutDimension, new FacetNodeSpec(SportId(workout.Sport), sport));
        batch.UpsertNode(StoryFacets.WorkoutDimension, new FacetNodeSpec(WorkoutId(activityId), Label(workout), SportId(workout.Sport), -workout.StartUtc.Ticks / TimeSpan.TicksPerSecond, Size(workout)));
      }

      batch.SetLeaves(item.Ordinal, StoryFacets.WorkoutDimension, new[] { WorkoutId(activityId) });
    }
  }

  private static string Label(StoredActivity workout) => Chapters.SpanText(workout.LocalDate, workout.LocalDate);

  /// <summary>"12.3 km", or the duration for a workout without a distance: "45 min", "1 h 5 min".</summary>
  public static string Size(StoredActivity workout)
  {
    if (workout.DistanceMetres is > 0 and { } metres)
    {
      return $"{(metres / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)} km";
    }

    var minutes = (int)Math.Round(workout.DurationSeconds / 60.0);
    return minutes < 60
        ? string.Create(CultureInfo.InvariantCulture, $"{minutes} min")
        : string.Create(CultureInfo.InvariantCulture, $"{minutes / 60} h {minutes % 60} min");
  }
}

/// <summary>
/// Special days: personal days, holidays, traditions, flag days, holidays where you were (by
/// country), religious days (by religion), school holidays and seasons; "An ordinary day" for a
/// dated minnex item with none. Rough dates have no special days.
/// </summary>
internal sealed class SpecialDayFacetSource : IFacetSource
{
  public const string OrdinaryId = "day:none";

  private static readonly (SpecialDayGroup Group, string Id, string Label)[] Groups =
  {
    (SpecialDayGroup.Personal, "day:group:personal", "Birthdays and anniversaries"),
    (SpecialDayGroup.Holiday, "day:group:holiday", "Holidays"),
    (SpecialDayGroup.Tradition, "day:group:tradition", "Traditions"),
    (SpecialDayGroup.Flag, "day:group:flag", "Flag days"),
    (SpecialDayGroup.Abroad, "day:group:abroad", "Holidays where you were"),
    (SpecialDayGroup.Religious, "day:group:religious", "Religious days"),
    (SpecialDayGroup.School, "day:group:school", "School holidays"),
    (SpecialDayGroup.Season, "day:group:season", "Seasons"),
  };

  private readonly IStoryItemFacts? facts;
  private readonly CalendarRegions? regions;

  public SpecialDayFacetSource(IStoryItemFacts? facts, CalendarRegions? regions = null)
  {
    this.facts = facts;
    this.regions = regions;
  }

  public static FacetDimensionDefinition Definition { get; } = new(
      StoryFacets.DayDimension,
      "Special days",
      "Special day",
      FacetDimensionKind.Hierarchy,
      FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string LeafId(SpecialDay day) => $"day:{day.Id}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var context = StoryLibraryContext.Load(connection, regions);
    var specialDays = context.SpecialDays();
    var byId = StoryFacets.StoryItemsOf(connection, items, cancellationToken);
    var ordered = items.Where(item => byId.ContainsKey(item.MinnexItemId)).Select(item => byId[item.MinnexItemId]).ToArray();
    var known = new StoryItemFacts?[ordered.Length];
    facts?.Load(connection, ordered, known, cancellationToken);
    var itemFacts = new Dictionary<string, StoryItemFacts?>(StringComparer.Ordinal);
    for (var index = 0; index < ordered.Length; index++)
    {
      itemFacts[ordered[index].Id] = known[index];
    }

    for (var index = 0; index < Groups.Length; index++)
    {
      batch.UpsertNode(StoryFacets.DayDimension, new FacetNodeSpec(Groups[index].Id, Groups[index].Label, null, index));
    }

    batch.UpsertNode(StoryFacets.DayDimension, new FacetNodeSpec(OrdinaryId, "An ordinary day", null, long.MaxValue, Flags: FacetNodeFlags.Missing));
    var added = new HashSet<string>(StringComparer.Ordinal);
    var leaves = new List<string>();
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      leaves.Clear();
      if (byId.TryGetValue(item.MinnexItemId, out var story) && story.Time.Day is { } day)
      {
        var fact = itemFacts.GetValueOrDefault(item.MinnexItemId);
        // A photo is of a birthday only when the person whose birthday it is is in it.
        foreach (var special in specialDays.For(day, fact).Where(special => SpecialDays.BelongsWith(special, fact?.PersonIds)))
        {
          var id = LeafId(special);
          if (added.Add(id))
          {
            batch.UpsertNode(StoryFacets.DayDimension, new FacetNodeSpec(id, special.Label, ParentOf(batch, special), OrderOf(special)));
          }

          leaves.Add(id);
        }

        if (leaves.Count == 0)
        {
          leaves.Add(OrdinaryId);
        }
      }

      batch.SetLeaves(item.Ordinal, StoryFacets.DayDimension, leaves.Distinct(StringComparer.Ordinal).ToArray());
    }
  }

  private static string GroupId(SpecialDayGroup group) => Groups.First(entry => entry.Group == group).Id;

  /// <summary>The parent of a special day: its group, or under "Holidays where you were" its country and under "Religious days" its religion.</summary>
  private static string ParentOf(FacetIndexBatch batch, SpecialDay day)
  {
    if (day.Group == SpecialDayGroup.Abroad && day.Country is { } country)
    {
      var id = $"day:abroad:{country}";
      batch.UpsertNode(StoryFacets.DayDimension, new FacetNodeSpec(id, StoryLibraryContext.CountryName(country) ?? country, GroupId(SpecialDayGroup.Abroad)));
      return id;
    }

    if (day.Group == SpecialDayGroup.Religious && day.Religion is { } religion)
    {
      var id = $"day:religion:{religion}";
      batch.UpsertNode(StoryFacets.DayDimension, new FacetNodeSpec(id, CultureInfo.InvariantCulture.TextInfo.ToTitleCase(religion), GroupId(SpecialDayGroup.Religious)));
      return id;
    }

    return GroupId(day.Group);
  }

  private static long OrderOf(SpecialDay day) => day.Group == SpecialDayGroup.Season
      ? Array.IndexOf(new[] { SeasonCalendar.SpringEquinox, SeasonCalendar.Midsummer, SeasonCalendar.AutumnEquinox, SeasonCalendar.Midwinter }, day.Label)
      : 0;
}
