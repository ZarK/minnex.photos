using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>What a chapters read asks for besides the view.</summary>
/// <param name="OpenChapterIds">The chapters open in the Chapters layout, whose days get their captions.</param>
/// <param name="Kinds">Only chapters of these kinds (trip, event, stay, everyday); all when null.</param>
/// <param name="OnlyOpen">Only the open chapters, for a read that wants their captions and not the list.</param>
/// <param name="CaptionDays">
/// Days (YYYY-MM-DD) whose captions are wanted: the chapters that hold them are open, and their captions
/// cover only these days.
/// </param>
/// <param name="WithDays">Each chapter's days and a trip's path; a list that needs neither leaves them out.</param>
internal sealed record TimelineChapterOptions(
    IReadOnlyCollection<string>? OpenChapterIds = null,
    int PeoplePerChapter = 6,
    IReadOnlyCollection<string>? Kinds = null,
    bool OnlyOpen = false,
    IReadOnlyCollection<string>? CaptionDays = null,
    bool WithDays = true);

/// <summary>
/// <c>timeline.chapters</c> over a view: the query layer gives the ordinals of the view in display
/// order (and, with stacks, where each tile starts); the chapters come from the day summaries, and
/// each chapter's counts, days, people and map flag from the minnex items in view. A day block whose
/// items are all in view takes its stored caption; a narrowed day's caption is worked out from the
/// items in view.
///
/// The timeline index behind it is read once and kept until the stories or the people change. Then
/// one new index is read in the background; a read waits a moment for it and is otherwise answered
/// from the last one, so only the very first read waits for the whole library. A change that comes
/// while the index was just read is read once the pause ends, and when a newer index answers after
/// some read had the older one, that is told as a library change so the older chapters are read again.
/// </summary>
internal sealed class TimelineChapters
{
  private readonly string databasePath;
  private readonly IStoryItemFacts? facts;
  private readonly CalendarRegions? regions;
  private readonly ShownTrips shownTrips;
  private readonly object gate = new();
  private TimelineIndex? index;
  private Task<TimelineIndex>? loading;
  private long loadedAt;
  private bool answeredOld;
  private (string Key, (SpecialDays, CaptionContext) Value)? shared;
  private int loads;

  /// <param name="shownTrips">The trips as the photos the library shows tell them.</param>
  public TimelineChapters(string databasePath, IStoryItemFacts? facts = null, CalendarRegions? regions = null, ShownTrips? shownTrips = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.facts = facts;
    this.regions = regions;
    this.shownTrips = shownTrips ?? new ShownTrips(databasePath, facts);
  }

  /// <summary>
  /// The least time from the end of one index read to the start of the next while an index is held:
  /// changes that come in a burst are read together.
  /// </summary>
  public TimeSpan ReloadPause { get; init; } = TimeSpan.FromSeconds(2);

  /// <summary>The longest a read that has an older index waits for the newer one being read.</summary>
  public TimeSpan ReloadWait { get; init; } = TimeSpan.FromMilliseconds(250);

  /// <summary>
  /// Called when a newer index answers after some read was answered from an older one (or from none),
  /// so what showed the older chapters reads them again.
  /// </summary>
  public Action? Reloaded { get; init; }

  /// <summary>
  /// The library change a newer timeline index is told with: the whole library's chapters, captions
  /// and event counts may have changed, no minnex item's values did.
  /// </summary>
  public static JsonObject ReloadedChange() => new()
  {
    ["scope"] = "library",
    ["minnexItemIds"] = new JsonArray(),
    ["dimensions"] = new JsonArray(),
    ["causes"] = new JsonArray("timeline"),
  };

  /// <summary>How many times the timeline index was read.</summary>
  internal int Loads => Volatile.Read(ref loads);

  /// <summary>The index read running now, if any.</summary>
  internal Task? Loading
  {
    get
    {
      lock (gate)
      {
        return loading;
      }
    }
  }

  /// <summary>
  /// The chapters of a view. <paramref name="members"/> are the ordinals in display order;
  /// <paramref name="tileStarts"/> (optional) holds where each tile starts in them, with one more
  /// entry for the end, so a stack counts once.
  /// </summary>
  public JsonObject Query(IReadOnlyList<int> members, IReadOnlyList<int>? tileStarts = null, TimelineChapterOptions? options = null, CancellationToken cancellationToken = default) =>
      Query(Current(cancellationToken), members, tileStarts, options, cancellationToken);

  /// <summary>The trips the chapters tell: the same answer while nothing about them changed.</summary>
  public IReadOnlyDictionary<string, ShownTrip> ShownTrips() => shownTrips.Read();

  /// <summary>The chapters of a view over a timeline index that <see cref="Current"/> gave.</summary>
  public JsonObject Query(TimelineIndex current, IReadOnlyList<int> members, IReadOnlyList<int>? tileStarts = null, TimelineChapterOptions? options = null, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(current);
    ArgumentNullException.ThrowIfNull(members);
    options ??= new TimelineChapterOptions();
    var chapters = new Dictionary<string, ChapterView>(StringComparer.Ordinal);
    var order = new List<ChapterView>();
    var open = options.OpenChapterIds?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
    var kinds = options.Kinds?.ToHashSet(StringComparer.Ordinal);
    HashSet<int>? captionDays = null;
    if (options.CaptionDays is { } wantedDays)
    {
      captionDays = new HashSet<int>();
      foreach (var text in wantedDays)
      {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
          captionDays.Add(date.DayNumber);
          if (current.Days.TryGetValue(date.DayNumber, out var summary))
          {
            open.Add(summary.ChapterId);
          }
        }
      }
    }

    for (var position = 0; position < members.Count; position++)
    {
      if ((position & 65535) == 0)
      {
        cancellationToken.ThrowIfCancellationRequested();
      }

      var ordinal = members[position];
      if (!current.TryDay(ordinal, out var dayNumber, out var flags) || !current.Days.TryGetValue(dayNumber, out var day))
      {
        continue;
      }

      if (!chapters.TryGetValue(day.ChapterId, out var chapter))
      {
        if (kinds is not null && !kinds.Contains(day.ChapterKind))
        {
          continue;
        }

        chapter = new ChapterView(day.ChapterId, day.ChapterKind, day.ChapterKey, open.Contains(day.ChapterId), current);
        chapters[day.ChapterId] = chapter;
        order.Add(chapter);
      }

      chapter.Add(ordinal, dayNumber, flags);
    }

    if (tileStarts is not null)
    {
      for (var tile = 0; tile + 1 < tileStarts.Count; tile++)
      {
        var cover = members[tileStarts[tile]];
        if (current.TryDay(cover, out var dayNumber, out _) && current.Days.TryGetValue(dayNumber, out var day) && chapters.TryGetValue(day.ChapterId, out var chapter))
        {
          chapter.Stacks++;
        }
      }
    }

    var result = new JsonArray();
    CaptionReader? captions = null;
    // Every story of a chapter is told by the photos in view; a trip's own facts by the photos the library shows.
    var trips = order.Any(chapter => chapter.Kind == "trip") || open.Count > 0 ? shownTrips.Read() : new Dictionary<string, ShownTrip>();
    var places = PlaceLabels(current);
    foreach (var chapter in order)
    {
      var isOpen = open.Contains(chapter.Id);
      if (options.OnlyOpen && !isOpen)
      {
        continue;
      }

      var node = chapter.ToJson(current, tileStarts is not null, options.PeoplePerChapter, options.WithDays, trips, places);
      if (isOpen)
      {
        captions ??= new CaptionReader(databasePath, facts, () => Shared(current), trips, places, cancellationToken);
        node["captions"] = captions.For(chapter, current, captionDays);
      }

      result.Add(node);
    }

    return new JsonObject { ["chapters"] = result, ["itemCount"] = members.Count };
  }

  /// <summary>Whose place each record is now: a label names people, and they may have been hidden since the days were made.</summary>
  private IReadOnlyDictionary<string, WhosePlaceEntry> PlaceLabels(TimelineIndex current)
  {
    if (current.WhosePlace is not { Count: > 0 })
    {
      return new Dictionary<string, WhosePlaceEntry>(StringComparer.Ordinal);
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    return WhosePlaceLabels.Load(connection);
  }

  /// <summary>
  /// The timeline index to answer from: the loaded one while it is current. When the stories or the
  /// people changed, one new read starts (once the pause ends) and this read waits a moment for it,
  /// then answers from the loaded one. Only a read before any index was loaded waits for one.
  /// </summary>
  public TimelineIndex Current(CancellationToken cancellationToken) => Answer(waitForFirst: true, cancellationToken)!;

  /// <summary>
  /// The same as <see cref="Current"/>, but a read before any index was loaded waits only a moment too
  /// and may get none. <see cref="Reloaded"/> tells when a newer index answers.
  /// </summary>
  public TimelineIndex? Held(CancellationToken cancellationToken) => Answer(waitForFirst: false, cancellationToken);

  private TimelineIndex? Answer(bool waitForFirst, CancellationToken cancellationToken)
  {
    var version = ReadVersion();
    Task<TimelineIndex> task;
    TimelineIndex? held;
    lock (gate)
    {
      held = index;
      if (held is not null && held.VersionKey == version)
      {
        return held;
      }

      task = loading ??= StartLoad(held is null ? TimeSpan.Zero : PauseLeft());
    }

    if (held is null && waitForFirst)
    {
      return task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
    }

    try
    {
      if (task.Wait(ReloadWait, cancellationToken))
      {
        return task.Result;
      }
    }
    catch (AggregateException)
    {
      // The next read tries again; the loaded index still answers.
    }

    lock (gate)
    {
      if (!ReferenceEquals(index, held))
      {
        return index;
      }

      answeredOld = true;
      return held;
    }
  }

  /// <summary>
  /// How many titled events have a day with a minnex item of <paramref name="shown"/>: the events the
  /// Events tab names, each once however many chapters it spans.
  /// </summary>
  public static int CountEvents(TimelineIndex current, OrdinalBitmap shown)
  {
    ArgumentNullException.ThrowIfNull(current);
    ArgumentNullException.ThrowIfNull(shown);
    var titled = new Dictionary<int, string>();
    foreach (var (dayNumber, day) in current.Days)
    {
      if (day.ChapterKind == "event" && day.DayTitle is not null)
      {
        titled[dayNumber] = day.ChapterKey;
      }
    }

    if (titled.Count == 0)
    {
      return 0;
    }

    var keys = new HashSet<string>(StringComparer.Ordinal);
    var seen = new HashSet<int>();
    foreach (var ordinal in shown.ToArray())
    {
      if (current.TryDay(ordinal, out var dayNumber, out _) && titled.TryGetValue(dayNumber, out var key) && seen.Add(dayNumber))
      {
        keys.Add(key);
      }
    }

    return keys.Count;
  }

  private string ReadVersion()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return TimelineIndex.Version(connection);
  }

  /// <summary>How long until the pause after the last read ends. Called under the gate.</summary>
  private TimeSpan PauseLeft()
  {
    var left = (long)ReloadPause.TotalMilliseconds - (Environment.TickCount64 - loadedAt);
    return left > 0 ? TimeSpan.FromMilliseconds(left) : TimeSpan.Zero;
  }

  /// <summary>Starts one read of the index after <paramref name="delay"/>. Called under the gate.</summary>
  private Task<TimelineIndex> StartLoad(TimeSpan delay) => Task.Run(async () =>
  {
    using var _ = PipelineSqlite.BeginBackgroundScope();
    if (delay > TimeSpan.Zero)
    {
      await Task.Delay(delay).ConfigureAwait(false);
    }

    return Load();
  });

  private TimelineIndex Load()
  {
    TimelineIndex? fresh = null;
    try
    {
      Interlocked.Increment(ref loads);
      using var connection = PipelineSqlite.OpenRead(databasePath);
      fresh = TimelineIndex.Load(connection, TimelineIndex.Version(connection), facts, CancellationToken.None);
      return fresh;
    }
    finally
    {
      // A change that came while the index was read is read next, once the pause ends.
      string? latest = null;
      if (fresh is not null)
      {
        try
        {
          latest = ReadVersion();
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
          Console.Error.WriteLine($"The timeline version could not be read: {ex.Message}");
        }
      }

      var tell = false;
      lock (gate)
      {
        if (fresh is not null)
        {
          index = fresh;
          tell = answeredOld;
          answeredOld = false;
        }

        loading = null;
        loadedAt = Environment.TickCount64;
        if (fresh is not null && latest is not null && latest != fresh.VersionKey)
        {
          loading = StartLoad(ReloadPause);
        }
      }

      if (tell)
      {
        Reloaded?.Invoke();
      }
    }
  }

  /// <summary>
  /// What every narrowed caption shares, kept while the timeline index, the user's intent (settings,
  /// homes and dates), the calendar days and the workouts are the same.
  /// </summary>
  /// <summary>
  /// What the captions' shared context is read from besides the timeline index: the user's changes, the calendar and
  /// the workouts. The calendar table has no row ids, so it is stamped by its size and newest day.
  /// </summary>
  internal static string SharedStamp(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COALESCE((SELECT MAX(rowid) FROM intent_changes), 0)
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(date), '') FROM calendar_days)
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM activities);
        """;
    return command.ExecuteScalar() as string ?? string.Empty;
  }

  private (SpecialDays, CaptionContext) Shared(TimelineIndex current)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var key = current.VersionKey + "|" + SharedStamp(connection);

    lock (gate)
    {
      if (shared is { } known && known.Key == key)
      {
        return known.Value;
      }
    }

    var value = CaptionReader.Shared(connection, regions);
    lock (gate)
    {
      shared = (key, value);
    }

    return value;
  }


  /// <summary>One chapter in view, as the items of the view fill it.</summary>
  private sealed class ChapterView
  {
    private static readonly List<int> NoItems = new();

    private readonly List<int> dayOrder = new();
    private readonly Dictionary<int, DayView> days = new();
    private readonly bool keepItems;
    private readonly TimelineIndex index;
    private readonly Dictionary<string, int>? people;
    private readonly bool countPlaces;

    /// <param name="keepItems">Keep each day's ordinals: an open chapter's captions need them.</param>
    public ChapterView(string id, string kind, string key, bool keepItems, TimelineIndex index)
    {
      Id = id;
      Kind = kind;
      Key = key;
      this.keepItems = keepItems;
      this.index = index;
      people = index.People is null ? null : new Dictionary<string, int>(StringComparer.Ordinal);
      countPlaces = kind is "everyday" or "stay" && index.WhosePlace is not null;
    }

    public string Id { get; }

    public string Kind { get; }

    public string Key { get; }

    public int Photos { get; private set; }

    public int Videos { get; private set; }

    public int Stacks { get; set; }

    public bool HasMap { get; private set; }

    public IEnumerable<(int DayNumber, int Exact, int Rough, List<int> Items)> Days =>
        dayOrder.Select(day => (day, days[day].Exact, days[day].Rough, days[day].Items));

    public void Add(int ordinal, int dayNumber, byte flags)
    {
      if (!days.TryGetValue(dayNumber, out var day))
      {
        day = new DayView(keepItems ? new List<int>() : NoItems);
        days[dayNumber] = day;
        dayOrder.Add(dayNumber);
      }

      if ((flags & TimelineIndex.RoughFlag) != 0)
      {
        day.Rough++;
      }
      else
      {
        day.Exact++;
      }

      if (keepItems)
      {
        day.Items.Add(ordinal);
      }

      if ((flags & TimelineIndex.VideoFlag) != 0)
      {
        Videos++;
      }
      else
      {
        Photos++;
      }

      HasMap |= (flags & TimelineIndex.LocatedFlag) != 0;

      // People and whose place are counted as the items come, so no chapter keeps its items for them.
      if (people is not null && index.People!.TryGetValue(ordinal, out var persons))
      {
        for (var position = 0; position < persons.Count; position++)
        {
          var person = persons[position];
          if (person != index.MePersonId && index.PersonNames.ContainsKey(person) && !Earlier(persons, position))
          {
            people[person] = people.GetValueOrDefault(person) + 1;
          }
        }
      }

      if (countPlaces && index.WhosePlace!.TryGetValue(ordinal, out var place) && place is not null)
      {
        day.Place(place);
      }
    }

    public JsonObject ToJson(TimelineIndex index, bool withStacks, int peopleCount, bool withDays, IReadOnlyDictionary<string, ShownTrip> trips, IReadOnlyDictionary<string, WhosePlaceEntry> places)
    {
      var dayNumbers = dayOrder.ToArray();
      var first = DateOnly.FromDayNumber(dayNumbers.Min());
      var last = DateOnly.FromDayNumber(dayNumbers.Max());
      var summary = index.Days[dayNumbers[0]];
      var told = summary.TripId is { } shownId ? trips.GetValueOrDefault(shownId)?.Told : null;
      var node = new JsonObject
      {
        ["id"] = Id,
        ["kind"] = Kind,
        ["key"] = Key,
        ["firstDay"] = StoryTimes.Day(first),
        ["lastDay"] = StoryTimes.Day(last),
        ["title"] = Kind == "everyday" ? null : Kind == "trip" && summary.TripId is { } tripId && index.Trips.TryGetValue(tripId, out var trip) ? ShownTrip.Title(trips.GetValueOrDefault(tripId), trip.Title, first, last) : Named(summary, first, last, places),
        ["dayCount"] = dayNumbers.Length,
        ["photos"] = Photos,
        ["videos"] = Videos,
        ["stacks"] = withStacks ? Stacks : Photos + Videos,
        ["hasMap"] = HasMap,
      };
      if (Kind == "trip" && summary.TripId is { } id && index.Trips.TryGetValue(id, out var facts))
      {
        node["trip"] = new JsonObject
        {
          ["id"] = id,
          ["days"] = facts.Days,
          ["tempMin"] = told is null ? facts.TemperatureMin : told.TemperatureMin,
          ["tempMax"] = told is null ? facts.TemperatureMax : told.TemperatureMax,
          ["workouts"] = facts.Workouts,
        };
        if (withDays)
        {
          node["trip"]!["path"] = StoryQueries.PathJson(told?.Path ?? facts.Path);
        }
      }

      if (Kind == "everyday")
      {
        node["mostly"] = index.WhosePlace is null ? null : Chapters.Mostly(WhosePlaces(places));
      }

      node["people"] = People(peopleCount);
      if (withDays)
      {
        node["days"] = new JsonArray(Days.Select(day => (JsonNode)new JsonObject
        {
          ["date"] = StoryTimes.Day(DateOnly.FromDayNumber(day.DayNumber)),
          ["exact"] = day.Exact,
          ["rough"] = day.Rough,
        }).ToArray());
      }

      return node;
    }

    /// <summary>The chapter's own title; a stay says whose place it was as of now, or only its days when none of its photos in view were taken there.</summary>
    private string? Named(TimelineIndex.DaySummaryView summary, DateOnly first, DateOnly last, IReadOnlyDictionary<string, WhosePlaceEntry> places)
    {
      if (Kind != "stay" || index.WhosePlace is null)
      {
        return summary.DayTitle;
      }

      var place = Key["stay:".Length..];
      return days.Values.Any(day => day.Places.Any(entry => entry.Target == place)) && places.TryGetValue(place, out var entry)
          ? entry.Resolve(Sidecar.People.MonthNumber.Of(first.Year, first.Month)).Label
          : Chapters.SpanText(first, last);
    }

    /// <summary>Whether a person is named before a position in an item's list, so each item counts a person once.</summary>
    private static bool Earlier(IReadOnlyList<string> persons, int position)
    {
      for (var earlier = 0; earlier < position; earlier++)
      {
        if (string.Equals(persons[earlier], persons[position], StringComparison.Ordinal))
        {
          return true;
        }
      }

      return false;
    }

    /// <summary>
    /// The whose-place label of each item in view, in the days' order with each day's labels in the
    /// order the day first met them, and none for the items without one: the counts and first places
    /// the "mostly" rule reads.
    /// </summary>
    private string?[] WhosePlaces(IReadOnlyDictionary<string, WhosePlaceEntry> places)
    {
      var labels = new List<string?>(Photos + Videos);
      foreach (var dayNumber in dayOrder)
      {
        var date = DateOnly.FromDayNumber(dayNumber);
        var month = Sidecar.People.MonthNumber.Of(date.Year, date.Month);
        foreach (var (target, count) in days[dayNumber].Places)
        {
          labels.AddRange(Enumerable.Repeat(places.GetValueOrDefault(target)?.Resolve(month).Label, count));
        }
      }

      labels.AddRange(Enumerable.Repeat<string?>(null, Photos + Videos - labels.Count));
      return labels.ToArray();
    }

    private JsonArray People(int count)
    {
      if (people is null)
      {
        return new JsonArray();
      }

      return new JsonArray(people.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal).Take(count)
          .Select(entry => (JsonNode)new JsonObject { ["personId"] = entry.Key, ["name"] = index.PersonNames[entry.Key], ["count"] = entry.Value })
          .ToArray());
    }

    /// <summary>One day of a chapter in view: its exact and rough counts, its items when kept, and the whose-place records of its items with their counts.</summary>
    private sealed class DayView(List<int> items)
    {
      private List<(string Target, int Count)>? places;

      public int Exact { get; set; }

      public int Rough { get; set; }

      public List<int> Items { get; } = items;

      public IReadOnlyList<(string Target, int Count)> Places => (IReadOnlyList<(string Target, int Count)>?)places ?? Array.Empty<(string, int)>();

      public void Place(string target)
      {
        places ??= new List<(string Target, int Count)>(2);
        for (var position = 0; position < places.Count; position++)
        {
          if (string.Equals(places[position].Target, target, StringComparison.Ordinal))
          {
            places[position] = (target, places[position].Count + 1);
            return;
          }
        }

        places.Add((target, 1));
      }
    }
  }

  /// <summary>Captions of the days of an open chapter: stored when every item of the day is in view, else from the items in view.</summary>
  private sealed class CaptionReader
  {
    private readonly string databasePath;
    private readonly IStoryItemFacts? facts;
    private readonly Func<(SpecialDays, CaptionContext)> shared;
    private readonly IReadOnlyDictionary<string, ShownTrip> trips;
    private readonly IReadOnlyDictionary<string, WhosePlaceEntry> places;
    private readonly CancellationToken cancellationToken;

    public CaptionReader(string databasePath, IStoryItemFacts? facts, Func<(SpecialDays, CaptionContext)> shared, IReadOnlyDictionary<string, ShownTrip> trips, IReadOnlyDictionary<string, WhosePlaceEntry> places, CancellationToken cancellationToken)
    {
      this.databasePath = databasePath;
      this.facts = facts;
      this.shared = shared;
      this.trips = trips;
      this.places = places;
      this.cancellationToken = cancellationToken;
    }

    /// <param name="only">The days whose captions are wanted; every day of the chapter when null.</param>
    public JsonArray For(ChapterView chapter, TimelineIndex index, IReadOnlySet<int>? only)
    {
      var result = new JsonArray();
      var wanted = chapter.Days.Where(day => only is null || only.Contains(day.DayNumber)).ToArray();
      var narrowed = wanted.Where(day => index.Days[day.DayNumber].ExactCount != day.Exact).ToArray();
      Dictionary<int, JsonArray> computed = narrowed.Length == 0 ? new() : Compute(narrowed, index, chapter);
      foreach (var day in wanted)
      {
        var summary = index.Days[day.DayNumber];
        var date = DateOnly.FromDayNumber(day.DayNumber);
        result.Add(new JsonObject
        {
          ["date"] = StoryTimes.Day(date),
          ["label"] = Chapters.DayLabel(date, chapter.Kind == "trip" && summary.TripId is { } trip && index.Trips.TryGetValue(trip, out var facts) ? facts.FirstDay : null),
          ["bits"] = AsShown(computed.TryGetValue(day.DayNumber, out var bits) ? bits : JsonNode.Parse(summary.Caption)!.AsArray(), date),
        });
      }

      return result;
    }

    /// <summary>
    /// A caption as it reads now: a stored or worked out caption has the title of a trip as all its photos told it, and
    /// says whose place by the people as they were. A trip's day takes the title of its shown photos, and a place its
    /// label of now.
    /// </summary>
    private JsonArray AsShown(JsonArray bits, DateOnly date)
    {
      foreach (var bit in bits.ToArray())
      {
        if (bit?["kind"]?.GetValue<string>() == "trip_day" && bit["target"]?["id"]?.GetValue<string>() is { } id && trips.GetValueOrDefault(id)?.Told is { } told)
        {
          bit["text"] = DayCaptions.TripDayText(date, told.FirstDay, told.Title);
        }
        else if (bit?["whose"]?.GetValue<string>() is { } whose)
        {
          bit.AsObject().Remove("whose");
          if (places.TryGetValue(whose, out var place))
          {
            bit["text"] = place.Resolve(Sidecar.People.MonthNumber.Of(date.Year, date.Month)).Label;
          }
          else
          {
            bits.Remove(bit);
          }
        }
      }

      return bits;
    }

    private Dictionary<int, JsonArray> Compute(IReadOnlyList<(int DayNumber, int Exact, int Rough, List<int> Items)> days, TimelineIndex index, ChapterView chapter)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var ids = IdsOf(connection, days.SelectMany(day => day.Items).ToArray());
      var items = StoryItems.Load(connection, ids, cancellationToken);
      var known = new StoryItemFacts?[items.Count];
      facts?.Load(connection, items, known, cancellationToken);
      var (specialDays, captionContext) = shared();
      var links = StoryLinkRows.WorkoutOf(connection, ids);
      var weather = StoryWeatherRows.CaptionWeather(connection, ids);
      var byOrdinal = new Dictionary<int, CaptionItem>();
      for (var position = 0; position < items.Count; position++)
      {
        var item = items[position];
        if (item.Time.Day is { } day)
        {
          byOrdinal[item.Ordinal] = SummarizeDaysStageExecutor.CaptionOf(item, known[position], day, specialDays, links.GetValueOrDefault(item.Id), weather.GetValueOrDefault(item.Id));
        }
      }

      var chapterCaption = new CaptionChapter(
          chapter.Kind switch { "trip" => ChapterKind.Trip, "event" => ChapterKind.Event, "stay" => ChapterKind.Stay, _ => ChapterKind.Everyday },
          null,
          chapter.Key.StartsWith("ev:", StringComparison.Ordinal) ? chapter.Key[3..] : null,
          chapter.Key.StartsWith("stay:", StringComparison.Ordinal) ? places.GetValueOrDefault(chapter.Key[5..])?.Label : null);
      var result = new Dictionary<int, JsonArray>();
      foreach (var day in days)
      {
        var captionItems = day.Items.Where(byOrdinal.ContainsKey).Select(ordinal => byOrdinal[ordinal]).ToArray();
        result[day.DayNumber] = StoryJson.CaptionNode(DayCaptions.Bits(captionItems, captionContext, chapterCaption));
      }

      return result;
    }

    /// <summary>What every narrowed caption shares: the special days, workouts, trips and people.</summary>
    internal static (SpecialDays, CaptionContext) Shared(SqliteConnection connection, CalendarRegions? regions)
    {
      var context = StoryLibraryContext.Load(connection, regions);
      var workouts = new Dictionary<string, StoryWorkout>(StringComparer.Ordinal);
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "SELECT id, sport, distance_m FROM activities;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          workouts[reader.GetString(0)] = new StoryWorkout(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2));
        }
      }

      var trips = StoryTripRows.LoadStoryTrips(connection);
      return (context.SpecialDays(), new CaptionContext(trips, new Dictionary<string, StoryEvent>(StringComparer.Ordinal), workouts, context.StoryPeople(), context.MePersonId));
    }

    private static string[] IdsOf(SqliteConnection connection, IReadOnlyList<int> ordinals)
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT id FROM minnex_items WHERE ordinal IN (SELECT value FROM json_each($ordinals));";
      command.Parameters.AddWithValue("$ordinals", System.Text.Json.JsonSerializer.Serialize(ordinals));
      var ids = new List<string>(ordinals.Count);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }

      return ids.ToArray();
    }
  }
}

/// <summary>The timeline in memory: each minnex item's day and flags by ordinal, the day summaries, the trips and, when known, people and whose place records.</summary>
internal sealed class TimelineIndex
{
  public const byte RoughFlag = 1;
  public const byte LocatedFlag = 2;
  public const byte VideoFlag = 4;
  public const byte DatedFlag = 8;

  private int[] dayNumbers = Array.Empty<int>();
  private byte[] flags = Array.Empty<byte>();

  public required string VersionKey { get; init; }

  public Dictionary<int, DaySummaryView> Days { get; } = new();

  public Dictionary<string, TripView> Trips { get; } = new(StringComparer.Ordinal);

  public Dictionary<int, IReadOnlyList<string>>? People { get; private set; }

  /// <summary>The home or workplace record each item was taken at; its label is read when a page is read.</summary>
  public Dictionary<int, string?>? WhosePlace { get; private set; }

  public Dictionary<string, string> PersonNames { get; } = new(StringComparer.Ordinal);

  public string? MePersonId { get; private set; }

  internal sealed record DaySummaryView(string ChapterId, string ChapterKind, string ChapterKey, string? TripId, int ExactCount, int RoughCount, string Caption, string? DayTitle);

  internal sealed record TripView(string Title, DateOnly FirstDay, int Days, double? TemperatureMin, double? TemperatureMax, int Workouts, IReadOnlyList<GeoPoint> Path);

  public bool TryDay(int ordinal, out int dayNumber, out byte itemFlags)
  {
    if ((uint)ordinal < (uint)flags.Length && (flags[ordinal] & DatedFlag) != 0)
    {
      dayNumber = dayNumbers[ordinal];
      itemFlags = flags[ordinal];
      return true;
    }

    dayNumber = 0;
    itemFlags = 0;
    return false;
  }

  /// <summary>
  /// What decides whether the loaded index is current: every committed pass of summarize_days
  /// (item days and day summaries) and find_trips raises its version; persons and the user's own
  /// person give the names.
  /// </summary>
  public static string Version(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COALESCE((SELECT group_concat(stage_id || ':' || version, ',') FROM story_sweep_versions WHERE stage_id IN ('summarize_days', 'find_trips')), '')
            || '|' || COALESCE((SELECT MAX(updated_at) FROM persons), '') || '|' || COALESCE((SELECT value FROM library_settings WHERE key = 'people.me'), '');
        """;
    return (string)command.ExecuteScalar()!;
  }

  public static TimelineIndex Load(SqliteConnection connection, string version, IStoryItemFacts? facts, CancellationToken cancellationToken)
  {
    var index = new TimelineIndex { VersionKey = version };
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT COALESCE(MAX(ordinal), 0) FROM minnex_items;";
      var size = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) + 1;
      index.dayNumbers = new int[size];
      index.flags = new byte[size];
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal, d.date, d.rough, d.located, d.video FROM item_days d JOIN minnex_items m ON m.id = d.minnex_item_id WHERE m.state = 'active';
          """;
      using var reader = command.ExecuteReader();
      var rows = 0;
      while (reader.Read())
      {
        if ((++rows & 65535) == 0)
        {
          cancellationToken.ThrowIfCancellationRequested();
        }

        var ordinal = reader.GetInt32(0);
        if (ordinal >= index.flags.Length)
        {
          continue;
        }

        index.dayNumbers[ordinal] = StoryTimes.ParseDay(reader.GetString(1)).DayNumber;
        index.flags[ordinal] = (byte)(DatedFlag
            | (reader.GetInt64(2) == 1 ? RoughFlag : 0)
            | (reader.GetInt64(3) == 1 ? LocatedFlag : 0)
            | (reader.GetInt64(4) == 1 ? VideoFlag : 0));
      }
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT date, chapter_id, chapter_kind, chapter_key, trip_id, exact_count, rough_count, caption, day_title FROM day_summaries;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        index.Days[StoryTimes.ParseDay(reader.GetString(0)).DayNumber] = new DaySummaryView(
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8));
      }
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, title, first_day, days, temperature_min, temperature_max, workout_ids, path FROM trips;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        index.Trips[reader.GetString(0)] = new TripView(
            reader.GetString(1),
            StoryTimes.ParseDay(reader.GetString(2)),
            reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetDouble(4),
            reader.IsDBNull(5) ? null : reader.GetDouble(5),
            JsonNode.Parse(reader.GetString(6))!.AsArray().Count,
            FindTripsStageExecutor.ReadPath((byte[])reader[7]));
      }
    }

    var context = StoryLibraryContext.Load(connection);
    index.MePersonId = context.MePersonId;
    foreach (var (id, person) in context.StoryPeople())
    {
      if (!person.Hidden)
      {
        index.PersonNames[id] = person.Name;
      }
    }

    if (facts is not null)
    {
      var items = StoryItems.LoadAll(connection, cancellationToken);
      var known = new StoryItemFacts?[items.Count];
      facts.Load(connection, items, known, cancellationToken);
      index.People = new Dictionary<int, IReadOnlyList<string>>();
      index.WhosePlace = new Dictionary<int, string?>();
      for (var position = 0; position < items.Count; position++)
      {
        if (known[position]?.PersonIds is { Count: > 0 } people)
        {
          index.People[items[position].Ordinal] = people;
        }

        if (known[position]?.WhosePlaceTarget is { } place)
        {
          index.WhosePlace[items[position].Ordinal] = place;
        }
      }
    }

    return index;
  }
}
