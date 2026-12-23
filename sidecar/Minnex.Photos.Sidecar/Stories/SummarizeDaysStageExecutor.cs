using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The <c>summarize_days</c> sweep, incremental by day. A pass makes again the days of the minnex items it is given (the
/// day each was counted on before and the day it has now), the days whose trip changed, and the days whose captions read
/// what changed in the library since they were made (<see cref="DayCaptionLibrary"/>): the people in their photos, the
/// people's dates, the user's homes, the calendars and the workouts. Chapters are then planned over every day's stored
/// key, which needs no items. Only the rows that changed are written.
/// </summary>
/// <remarks>
/// A job about a change of the library is seeded with the photos of the days that change reaches
/// (<see cref="PhotosOfChangedDays"/>), which stand for their days, or with one minnex item that stands for the library:
/// either pass makes only what changed in the library. A request of the engine about the whole library (photos an undone
/// import took out) makes every day again from every item. A pass reads the library as one moment
/// (<see cref="PipelineSqlite.ReadSnapshot"/>), so the hash it keeps is that of what it made the days from.
/// </remarks>
internal sealed class SummarizeDaysStageExecutor : IBatchStageExecutor
{
  /// <summary>
  /// The most photos one pass takes. A pass reads what it needs of the library once, whatever the number of its photos, so
  /// a job of many photos (a change of rules, or the days a change about the library reaches) runs in few passes.
  /// </summary>
  public const int ItemsPerPass = 20_000;

  private readonly IStoryItemFacts? facts;
  private readonly ILibraryChangeSink? changes;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly CalendarRegions? regions;

  public SummarizeDaysStageExecutor(IStoryItemFacts? facts = null, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null, CalendarRegions? regions = null)
  {
    this.facts = facts;
    this.regions = regions;
    this.changes = changes;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => StoryStageContracts.SummarizeDaysStageId;

  public StageLaneProfile LaneProfile { get; } = new(ItemsPerPass, 1);

  /// <summary>The days the last pass made again, and of them those whose captions read what changed in the library.</summary>
  internal (int Days, int Retold) LastPass { get; private set; }

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var everyDay = FindTripsStageExecutor.RemakesEveryTrip(context.JobParams);
    var standIn = FindTripsStageExecutor.SeedsStandForTheLibrary(context.JobParams) || SeedsStandForTheirDays(context.JobParams);
    var usersWrite = PipelineJobPlan.IsHighPriority(context.JobParams);
    return new StoryPassLane((items, cancellationToken) => Pass(context.DatabasePath, items, cancellationToken, everyDay, standIn, usersWrite));
  }

  /// <summary>
  /// Whether the job's photos are those of the days a change about the library reaches (<c>work.changedDays</c>, from
  /// <see cref="PhotosOfChangedDays"/>): none of them changed, they stand for their days. Its passes make again what
  /// changed in the library, which the first of them makes for every such day, so a job of many passes makes each day
  /// once and its later passes make none.
  /// </summary>
  internal static bool SeedsStandForTheirDays(JsonElement jobParams) =>
      jobParams.ValueKind == JsonValueKind.Object
      && jobParams.TryGetProperty(IntentDerivationDispatcher.WorkParameter, out var work)
      && work.ValueKind == JsonValueKind.Object
      && work.TryGetProperty("changedDays", out var changedDays)
      && changedDays.ValueKind == JsonValueKind.True;

  /// <summary>One stored day summary.</summary>
  internal sealed record StoredDay(DateOnly Date, string ChapterKind, string ChapterKey, string ChapterId, string? TripId, int? TripDay, int ExactCount, int RoughCount, string DayKey, string? DayTitle);

  /// <summary>The day a minnex item counts on and what the timeline reads of it.</summary>
  internal sealed record ItemDay(DateOnly Date, bool Rough, bool Located, bool Video);

  /// <summary>
  /// The photos on the days whose captions read what changed in the library since a pass last made them, and on the days
  /// whose trip changed: what a job that brings a change of the library up to date works on. Null when much of the
  /// library is to be made again (also when no pass kept what the days were made with yet): a job then makes them from
  /// one minnex item that stands for the library.
  /// </summary>
  public IReadOnlyList<string>? PhotosOfChangedDays(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var snapshot = PipelineSqlite.ReadSnapshot(connection);
    var context = StoryLibraryContext.Load(connection, regions);
    var library = DayCaptionLibrary.Load(connection, context, context.SpecialDays());
    var trips = StoryTripRows.LoadStoryTrips(connection);
    var stored = LoadStoredDays(connection);
    var (days, _) = ChangedDays(connection, DayCaptionLibrary.ReadStored(connection), library, TripsByDay(trips), stored, DayInputs.ReadAll(connection));
    if (days.Count * 2 > stored.Count && days.Count > 0)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id FROM item_days WHERE date IN (SELECT value FROM json_each($days)) ORDER BY minnex_item_id;";
    command.Parameters.AddWithValue("$days", JsonSerializer.Serialize(days.Select(StoryTimes.Day)));
    var photos = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      photos.Add(reader.GetString(0));
    }

    return photos;
  }

  /// <param name="everyDay">
  /// Make every day again from every item, whatever the pass was seeded with, and drop the days no item counts on: a
  /// request of the engine about the whole library (<see cref="FindTripsStageExecutor.RemakesEveryTrip"/>).
  /// </param>
  /// <param name="seedsStandForTheLibrary">
  /// The items stand for the library, or for their days (<see cref="SeedsStandForTheirDays"/>): only what changed in the
  /// library is made again.
  /// </param>
  /// <param name="usersWrite">The pass is of a job the user's writes caused: it takes the library's turn before the passes of other jobs.</param>
  public StageBatchCommit Pass(string databasePath, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken, bool everyDay = false, bool seedsStandForTheLibrary = false, bool usersWrite = false)
  {
    var ids = items.Select(item => item.MinnexItemId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    var seeds = everyDay || seedsStandForTheLibrary ? Array.Empty<string>() : ids;
    long version;
    PassResult pass;
    Dictionary<string, ItemDay>? standingDays = null;

    // One pass of the library at a time, from its read to its commit, so passes of two jobs never refuse each other.
    var turn = StorySweepTurns.Take(databasePath, StageId, usersWrite, cancellationToken);
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var snapshot = PipelineSqlite.ReadSnapshot(connection);
      version = StorySweepVersions.Read(connection, StageId);
      pass = Read(connection, seeds, everyDay, cancellationToken);

      // Items that stand for the library or for their days tell the day they count on, which the pass did not make.
      if (seedsStandForTheLibrary && !everyDay)
      {
        standingDays = LoadItemDays(connection, ids);
      }
    }
    catch
    {
      turn.Dispose();
      throw;
    }

    LastPass = (pass.Summaries.Count, pass.Retold);
    var updatedAt = utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    StageBatchCommit commit = command =>
    {
      if (!StorySweepVersions.TryAdvance(command, StageId, version))
      {
        return Array.Empty<StageItemResult>();
      }

      foreach (var (id, day) in pass.ItemDayChanges)
      {
        command.Parameters.Clear();
        if (day is null)
        {
          command.CommandText = "DELETE FROM item_days WHERE minnex_item_id = $id;";
        }
        else
        {
          command.CommandText = """
              INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ($id, $date, $rough, $located, $video)
              ON CONFLICT (minnex_item_id) DO UPDATE SET date = excluded.date, rough = excluded.rough, located = excluded.located, video = excluded.video;
              """;
          command.Parameters.AddWithValue("$date", StoryTimes.Day(day.Date));
          command.Parameters.AddWithValue("$rough", day.Rough ? 1 : 0);
          command.Parameters.AddWithValue("$located", day.Located ? 1 : 0);
          command.Parameters.AddWithValue("$video", day.Video ? 1 : 0);
        }

        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
      }

      foreach (var (date, summary) in pass.Summaries)
      {
        if (summary.Row is not { Chapter: not null } row)
        {
          command.Parameters.Clear();
          command.CommandText = "DELETE FROM day_summaries WHERE date = $date;";
          command.Parameters.AddWithValue("$date", StoryTimes.Day(date));
          command.ExecuteNonQuery();
          DayInputs.Delete(command, date);
          continue;
        }

        if (summary.RowChanged)
        {
          command.Parameters.Clear();
          command.CommandText = """
              INSERT INTO day_summaries (date, chapter_kind, chapter_key, chapter_id, trip_id, trip_day, exact_count, rough_count, caption, day_key, day_title, updated_at)
              VALUES ($date, $kind, $key, $chapter, $trip, $tripDay, $exact, $rough, $caption, $dayKey, $dayTitle, $updatedAt)
              ON CONFLICT (date) DO UPDATE SET chapter_kind = excluded.chapter_kind, chapter_key = excluded.chapter_key, chapter_id = excluded.chapter_id,
                  trip_id = excluded.trip_id, trip_day = excluded.trip_day, exact_count = excluded.exact_count, rough_count = excluded.rough_count,
                  caption = excluded.caption, day_key = excluded.day_key, day_title = excluded.day_title, updated_at = excluded.updated_at;
              """;
          command.Parameters.AddWithValue("$date", StoryTimes.Day(date));
          command.Parameters.AddWithValue("$kind", KindText(row.Chapter.Kind));
          command.Parameters.AddWithValue("$key", row.Chapter.Key);
          command.Parameters.AddWithValue("$chapter", row.Chapter.ChapterId);
          command.Parameters.AddWithValue("$trip", (object?)row.TripId ?? DBNull.Value);
          command.Parameters.AddWithValue("$tripDay", (object?)row.TripDay ?? DBNull.Value);
          command.Parameters.AddWithValue("$exact", row.ExactCount);
          command.Parameters.AddWithValue("$rough", row.RoughCount);
          command.Parameters.AddWithValue("$caption", row.Caption);
          command.Parameters.AddWithValue("$dayKey", row.DayKey);
          command.Parameters.AddWithValue("$dayTitle", (object?)row.DayTitle ?? DBNull.Value);
          command.Parameters.AddWithValue("$updatedAt", updatedAt);
          command.ExecuteNonQuery();
        }

        if (summary.InputsChanged)
        {
          summary.Inputs!.Write(command, date);
        }
      }

      foreach (var (day, chapter, tripId, tripDay) in pass.ChapterChanges)
      {
        command.Parameters.Clear();
        command.CommandText = """
            UPDATE day_summaries SET chapter_kind = $kind, chapter_key = $key, chapter_id = $chapter, trip_id = $trip, trip_day = $tripDay, updated_at = $updatedAt
            WHERE date = $date;
            """;
        command.Parameters.AddWithValue("$date", StoryTimes.Day(day.Date));
        command.Parameters.AddWithValue("$kind", KindText(chapter.Kind));
        command.Parameters.AddWithValue("$key", chapter.Key);
        command.Parameters.AddWithValue("$chapter", chapter.ChapterId);
        command.Parameters.AddWithValue("$trip", (object?)tripId ?? DBNull.Value);
        command.Parameters.AddWithValue("$tripDay", (object?)tripDay ?? DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", updatedAt);
        command.ExecuteNonQuery();
      }

      foreach (var date in pass.Unread)
      {
        DayInputs.Delete(command, date);
      }

      if (pass.LibraryHash is { } hash)
      {
        DayCaptionLibrary.WriteStored(command, hash);
      }

      return StoryPassLane.Results(
          items,
          StoryStageContracts.DaySummaryField,
          item => item.MinnexItemId is { } id && (pass.ItemDays.GetValueOrDefault(id) ?? standingDays?.GetValueOrDefault(id)) is { } day ? StoryTimes.Day(day.Date) : "none",
          changes,
          pass.Published,
          StoryFacets.DayDimension,
          StoryFacets.EventDimension);
    };
    return StorySweepTurns.GivenBackAfterCommit(commit, turn);
  }

  public static string KindText(ChapterKind kind) => kind switch
  {
    ChapterKind.Trip => "trip",
    ChapterKind.Event => "event",
    ChapterKind.Stay => "stay",
    _ => "everyday",
  };

  /// <summary>
  /// The day a minnex item counts on: the day of an exact or date-only time, or the day of a rough
  /// date's representative moment; null for an undated item.
  /// </summary>
  internal static ItemDay? DayOf(StoryItem item, StoryItemFacts? fact, bool routePlaced)
  {
    DateOnly date;
    bool rough;
    if (item.Time.Day is { } day)
    {
      date = day;
      rough = false;
    }
    else if (item.Time.IsRough)
    {
      date = DateOnly.FromDateTime(item.Time.Local!.Value);
      rough = true;
    }
    else
    {
      return null;
    }

    var located = item.OwnPosition is not null || routePlaced || fact?.Inferred is { ContextOnly: false };
    return new ItemDay(date, rough, located, item.IsVideo);
  }

  /// <summary>An item as a caption reads it.</summary>
  internal static CaptionItem CaptionOf(StoryItem item, StoryItemFacts? fact, DateOnly day, SpecialDays specialDays, string? workoutId, (double? Temperature, string? Sky) weather)
  {
    var own = item.OwnPosition is not null;
    var inferred = own ? null : fact?.Inferred;
    return new CaptionItem(
        item.Ordinal,
        day,
        specialDays.For(day, fact),
        null,
        fact?.WhosePlace,
        fact?.WhosePlaceBaseline ?? false,
        fact?.WhosePlaceInferred,
        own,
        own ? fact?.PlaceIds?.FirstOrDefault() : null,
        own ? fact?.PlaceName : null,
        inferred?.How,
        inferred?.ContextOnly ?? false,
        inferred is null ? null : fact?.InferredLocalName,
        inferred?.VisitName,
        workoutId,
        weather.Temperature,
        weather.Sky,
        fact?.PersonIds,
        fact?.WhosePlaceTarget);
  }

  /// <summary>
  /// What a pass made: the day each of its items counts on now and the rows of item_days that changed, the days made
  /// again (with how many of them the library's changes reached), the chapters that changed on the other days, the
  /// inputs of days no longer summed up, the library's hash to keep when it changed, and the items to announce.
  /// </summary>
  private sealed record PassResult(
      Dictionary<string, ItemDay?> ItemDays,
      IReadOnlyList<(string Id, ItemDay? Day)> ItemDayChanges,
      Dictionary<DateOnly, DaySummary> Summaries,
      int Retold,
      IReadOnlyList<(StoredDay Day, ChapterDay Chapter, string? TripId, int? TripDay)> ChapterChanges,
      IReadOnlyList<DateOnly> Unread,
      string? LibraryHash,
      IReadOnlyCollection<string> Published);

  private PassResult Read(SqliteConnection connection, IReadOnlyCollection<string> seeds, bool everyDay, CancellationToken cancellationToken)
  {
    var context = StoryLibraryContext.Load(connection, regions);
    var library = DayCaptionLibrary.Load(connection, context, context.SpecialDays());
    var trips = StoryTripRows.LoadStoryTrips(connection);
    var tripOf = TripsByDay(trips);
    var stored = LoadStoredDays(connection);
    var storedInputs = DayInputs.ReadAll(connection);
    var storedHash = DayCaptionLibrary.ReadStored(connection);

    // The items whose day is made again, as they are now, and the days they were counted on: the seeds and the items
    // merged into them, or every item.
    IReadOnlyList<StoryItem> dirty;
    Dictionary<string, ItemDay> was;
    HashSet<string> ids;
    if (everyDay)
    {
      dirty = StoryItems.LoadAll(connection, cancellationToken, wholeOnly: true, timeSource: false);
      was = LoadItemDays(connection, null);
      ids = was.Keys.Concat(dirty.Select(item => item.Id)).ToHashSet(StringComparer.Ordinal);
    }
    else
    {
      ids = seeds.Concat(MergedAwayWithDays(connection, seeds)).ToHashSet(StringComparer.Ordinal);
      dirty = ids.Count == 0 ? Array.Empty<StoryItem>() : StoryItems.Load(connection, ids, cancellationToken, wholeOnly: true, timeSource: false);
      was = ids.Count == 0 ? new Dictionary<string, ItemDay>(StringComparer.Ordinal) : LoadItemDays(connection, ids);
    }

    var dirtyFacts = new StoryItemFacts?[dirty.Count];
    facts?.Load(connection, dirty, dirtyFacts, cancellationToken);
    var dirtyIds = dirty.Select(item => item.Id).ToArray();
    var placing = PlacingLinks(connection, everyDay ? null : dirtyIds);
    var itemDays = new Dictionary<string, ItemDay?>(StringComparer.Ordinal);
    for (var index = 0; index < dirty.Count; index++)
    {
      itemDays[dirty[index].Id] = DayOf(dirty[index], dirtyFacts[index], placing.Contains(dirty[index].Id));
    }

    // A minnex item that is no longer active, or not whole yet, leaves its day.
    foreach (var id in ids.Where(id => !itemDays.ContainsKey(id)))
    {
      itemDays[id] = null;
    }

    var affected = new HashSet<DateOnly>(was.Values.Select(day => day.Date));
    affected.UnionWith(itemDays.Values.OfType<ItemDay>().Select(day => day.Date));
    if (everyDay)
    {
      // Every stored day too: a day no item counts on any more (an undone import took out its photos and the rows that
      // counted them) goes.
      affected.UnionWith(stored.Keys);
    }

    var (changed, retold) = ChangedDays(connection, storedHash, library, tripOf, stored, storedInputs);
    affected.UnionWith(changed);
    var summaries = affected.Count == 0
        ? new Dictionary<DateOnly, DaySummary>()
        : Summarize(connection, context, library, trips, tripOf, affected, new Loaded(dirty, dirtyFacts, placing), itemDays, cancellationToken);

    // Plan chapters over every day's own key, with the affected days as they are now.
    var keys = new List<ChapterDayKey>(stored.Count + summaries.Count);
    foreach (var day in stored.Values.Where(day => !summaries.ContainsKey(day.Date)))
    {
      keys.Add(KeyWithTrip(day.Date, day.DayKey, day.DayTitle, day.ExactCount, tripOf));
    }

    foreach (var (date, summary) in summaries)
    {
      if (summary.Row is { } row)
      {
        keys.Add(KeyWithTrip(date, row.DayKey, row.DayTitle, row.ExactCount, tripOf));
      }
    }

    var chapterChanges = new List<(StoredDay, ChapterDay, string?, int?)>();
    foreach (var chapterDay in Chapters.Plan(keys).Days)
    {
      var trip = tripOf.GetValueOrDefault(chapterDay.Date);
      var tripDay = trip is null ? (int?)null : chapterDay.Date.DayNumber - trip.FirstDay.DayNumber + 1;
      if (summaries.TryGetValue(chapterDay.Date, out var fresh))
      {
        fresh.Row!.Chapter = chapterDay;
        fresh.Row.TripId = trip?.Id;
        fresh.Row.TripDay = tripDay;
        continue;
      }

      var old = stored[chapterDay.Date];
      if (old.ChapterId != chapterDay.ChapterId || old.ChapterKey != chapterDay.Key)
      {
        chapterChanges.Add((old, chapterDay, trip?.Id, tripDay));
      }
    }

    // Only the rows that changed are written.
    var storedRows = StoredRows(connection, summaries.Keys);
    foreach (var (date, summary) in summaries)
    {
      summary.RowChanged = summary.Row is { } row && !(storedRows.TryGetValue(date, out var storedRow) && storedRow == row.Text());
      summary.InputsChanged = summary.Inputs is { } inputs && !(storedInputs.TryGetValue(date, out var storedInput) && storedInput.SameAs(inputs));
    }

    var itemDayChanges = itemDays
        .Where(entry => entry.Value is null ? was.ContainsKey(entry.Key) : !(was.TryGetValue(entry.Key, out var before) && before == entry.Value))
        .Select(entry => (entry.Key, entry.Value))
        .ToArray();
    var unread = storedInputs.Keys.Where(date => !stored.ContainsKey(date) && !summaries.ContainsKey(date)).ToArray();

    // The items announced: those of the pass (of a pass over every item, those whose day changed), the photos of days
    // whose summary row or caption changed, and the photos of days whose chapter assignment changed.
    var published = new HashSet<string>(everyDay ? itemDayChanges.Select(change => change.Key) : itemDays.Keys, StringComparer.Ordinal);
    foreach (var date in retold)
    {
      if (summaries.TryGetValue(date, out var summary))
      {
        published.UnionWith(summary.Members);
      }
    }

    foreach (var summary in summaries.Values)
    {
      if (summary.RowChanged)
      {
        published.UnionWith(summary.Members);
      }
    }

    if (chapterChanges.Count > 0)
    {
      using var chapterCommand = connection.CreateCommand();
      chapterCommand.CommandText = "SELECT minnex_item_id FROM item_days WHERE date IN (SELECT value FROM json_each($days));";
      chapterCommand.Parameters.AddWithValue("$days", JsonSerializer.Serialize(chapterChanges.Select(change => StoryTimes.Day(change.Item1.Date)).Distinct(StringComparer.Ordinal)));
      using var reader = chapterCommand.ExecuteReader();
      while (reader.Read())
      {
        published.Add(reader.GetString(0));
      }
    }

    return new PassResult(
        itemDays,
        itemDayChanges,
        summaries,
        retold.Count,
        chapterChanges,
        unread,
        storedHash == library.Hash ? null : library.Hash,
        published);
  }

  /// <summary>
  /// The stored days to make again whatever the items of a pass: those no item is counted on any more (an undone import
  /// took out their photos), those whose trip, trip day or trip title changed, those made before their inputs were kept,
  /// and those whose captions read what changed in the library since they were made (the second set), which are read
  /// only when the library's hash differs from the one the last pass kept.
  /// </summary>
  private static (HashSet<DateOnly> Days, HashSet<DateOnly> Retold) ChangedDays(
      SqliteConnection connection,
      string? storedHash,
      DayCaptionLibrary library,
      IReadOnlyDictionary<DateOnly, StoryTrip> tripOf,
      IReadOnlyDictionary<DateOnly, StoredDay> stored,
      IReadOnlyDictionary<DateOnly, DayInputs> storedInputs)
  {
    var days = new HashSet<DateOnly>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT s.date FROM day_summaries AS s WHERE NOT EXISTS (SELECT 1 FROM item_days AS d WHERE d.date = s.date);";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        days.Add(StoryTimes.ParseDay(reader.GetString(0)));
      }
    }

    foreach (var day in stored.Values)
    {
      var trip = tripOf.GetValueOrDefault(day.Date);
      var tripDay = trip is null ? (int?)null : day.Date.DayNumber - trip.FirstDay.DayNumber + 1;
      if (!storedInputs.TryGetValue(day.Date, out var inputs) || trip?.Id != day.TripId || tripDay != day.TripDay || inputs.TripTitle != trip?.Title)
      {
        days.Add(day.Date);
      }
    }

    var retold = new HashSet<DateOnly>();
    if (storedHash != library.Hash)
    {
      foreach (var (date, inputs) in storedInputs)
      {
        if (stored.ContainsKey(date) && library.DayHash(date, inputs.Places, inputs.People, inputs.Workouts) != inputs.Hash)
        {
          retold.Add(date);
        }
      }
    }

    days.UnionWith(retold);
    return (days, retold);
  }

  /// <summary>The trip that covers each day: of two that share a day, the one with the later first day (<see cref="DayCaptions.TripOn"/>).</summary>
  private static Dictionary<DateOnly, StoryTrip> TripsByDay(IReadOnlyList<StoryTrip> trips)
  {
    var byDay = new Dictionary<DateOnly, StoryTrip>();
    foreach (var trip in trips)
    {
      for (var day = trip.FirstDay; day <= trip.LastDay; day = day.AddDays(1))
      {
        if (!byDay.TryGetValue(day, out var found) || trip.FirstDay > found.FirstDay)
        {
          byDay[day] = trip;
        }
      }
    }

    return byDay;
  }

  /// <summary>A stored day's key, with the trip that covers the day now in its place.</summary>
  private static ChapterDayKey KeyWithTrip(DateOnly date, string dayKey, string? dayTitle, int exactCount, IReadOnlyDictionary<DateOnly, StoryTrip> tripOf)
  {
    if (tripOf.TryGetValue(date, out var trip))
    {
      return new ChapterDayKey(date, ChapterKind.Trip, $"trip:{trip.Id}", trip.Title, trip.Id, null, null, exactCount);
    }

    if (dayKey.StartsWith("ev:", StringComparison.Ordinal))
    {
      return new ChapterDayKey(date, ChapterKind.Event, dayKey, dayTitle, null, dayKey[3..], null, exactCount);
    }

    if (dayKey.StartsWith("stay:", StringComparison.Ordinal))
    {
      return new ChapterDayKey(date, ChapterKind.Stay, dayKey, dayTitle, null, null, dayTitle, exactCount);
    }

    return Chapters.Month(date, exactCount);
  }

  /// <summary>A day summary being written, with its chapter once planned.</summary>
  internal sealed class DaySummaryRow
  {
    public int ExactCount { get; init; }

    public int RoughCount { get; init; }

    public string Caption { get; init; } = "[]";

    public string DayKey { get; init; } = string.Empty;

    public string? DayTitle { get; init; }

    public ChapterDay? Chapter { get; set; }

    public string? TripId { get; set; }

    public int? TripDay { get; set; }

    /// <summary>The row as <see cref="StoredRows"/> reads it, to tell whether it changed.</summary>
    public string Text() => string.Join(
        '\u001f',
        KindText(Chapter!.Kind),
        Chapter.Key,
        Chapter.ChapterId,
        TripId,
        TripDay?.ToString(CultureInfo.InvariantCulture),
        ExactCount.ToString(CultureInfo.InvariantCulture),
        RoughCount.ToString(CultureInfo.InvariantCulture),
        Caption,
        DayKey,
        DayTitle);
  }

  /// <summary>
  /// One day made again: its row, or none when no item counts on it any more, the inputs its caption read, the minnex
  /// items counted on it, and whether its row and its inputs differ from the stored ones.
  /// </summary>
  private sealed class DaySummary(DaySummaryRow? row, DayInputs? inputs, IReadOnlyList<string> members)
  {
    public DaySummaryRow? Row { get; } = row;

    public DayInputs? Inputs { get; } = inputs;

    public IReadOnlyList<string> Members { get; } = members;

    public bool RowChanged { get; set; }

    public bool InputsChanged { get; set; }
  }

  /// <summary>Items a pass loaded already, with their facts and those among them a workout route places.</summary>
  private sealed record Loaded(IReadOnlyList<StoryItem> Items, StoryItemFacts?[] Facts, HashSet<string> Placing);

  private Dictionary<DateOnly, DaySummary> Summarize(
      SqliteConnection connection,
      StoryLibraryContext context,
      DayCaptionLibrary library,
      IReadOnlyList<StoryTrip> trips,
      IReadOnlyDictionary<DateOnly, StoryTrip> tripOf,
      IReadOnlySet<DateOnly> affected,
      Loaded dirty,
      IReadOnlyDictionary<string, ItemDay?> itemDays,
      CancellationToken cancellationToken)
  {
    // The members of the affected days: the items counted there before, less those made again, plus those made again
    // that count there now. The items the pass loaded already are not read again.
    var memberIds = new HashSet<string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT minnex_item_id FROM item_days WHERE date IN (SELECT value FROM json_each($days));";
      command.Parameters.AddWithValue("$days", JsonSerializer.Serialize(affected.Select(StoryTimes.Day)));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        memberIds.Add(reader.GetString(0));
      }
    }

    foreach (var (id, day) in itemDays)
    {
      if (day is not null && affected.Contains(day.Date))
      {
        memberIds.Add(id);
      }
      else
      {
        memberIds.Remove(id);
      }
    }

    var loadedIndex = new Dictionary<string, int>(dirty.Items.Count, StringComparer.Ordinal);
    for (var index = 0; index < dirty.Items.Count; index++)
    {
      loadedIndex[dirty.Items[index].Id] = index;
    }

    var others = memberIds.Where(id => !loadedIndex.ContainsKey(id)).ToArray();
    var otherItems = others.Length == 0 ? Array.Empty<StoryItem>() : StoryItems.Load(connection, others, cancellationToken, wholeOnly: true, timeSource: false);
    var otherFacts = new StoryItemFacts?[otherItems.Count];
    facts?.Load(connection, otherItems, otherFacts, cancellationToken);
    var otherPlacing = otherItems.Count == 0 ? new HashSet<string>(StringComparer.Ordinal) : PlacingLinks(connection, otherItems.Select(item => item.Id).ToArray());
    var members = new List<(StoryItem Item, StoryItemFacts? Fact, bool Placed)>(memberIds.Count);
    foreach (var id in memberIds)
    {
      if (loadedIndex.TryGetValue(id, out var index))
      {
        members.Add((dirty.Items[index], dirty.Facts[index], dirty.Placing.Contains(id)));
      }
    }

    for (var index = 0; index < otherItems.Count; index++)
    {
      members.Add((otherItems[index], otherFacts[index], otherPlacing.Contains(otherItems[index].Id)));
    }

    var memberArray = members.Select(member => member.Item.Id).ToArray();
    var many = memberArray.Length > StoryFacets.WholeLibraryFill;
    var links = many ? WorkoutLinks(connection) : StoryLinkRows.WorkoutOf(connection, memberArray);
    var weather = StoryWeatherRows.CaptionWeather(connection, memberArray);
    var people = PeopleOf(connection, many ? null : memberArray);
    var specialDays = library.SpecialDays;
    var workouts = ActivityRows.LoadSpans(connection, links.Values.Distinct(StringComparer.Ordinal).ToArray(), cancellationToken)
        .ToDictionary(activity => activity.Id, activity => new StoryWorkout(activity.Id, activity.Sport, activity.DistanceMetres), StringComparer.Ordinal);
    var captionContext = new CaptionContext(trips, new Dictionary<string, StoryEvent>(StringComparer.Ordinal), workouts, context.StoryPeople(), context.MePersonId);
    var byDay = new Dictionary<DateOnly, DayMembers>();
    foreach (var date in affected)
    {
      byDay[date] = new DayMembers();
    }

    foreach (var (item, fact, placed) in members)
    {
      if (DayOf(item, fact, placed) is not { } day || !byDay.TryGetValue(day.Date, out var bucket))
      {
        continue;
      }

      bucket.Ids.Add(item.Id);
      if (day.Rough)
      {
        bucket.Rough++;
        continue;
      }

      var workoutId = links.GetValueOrDefault(item.Id);
      bucket.Exact.Add((item, CaptionOf(item, fact, day.Date, specialDays, workoutId, weather.GetValueOrDefault(item.Id))));
      var (country, subdivision) = specialDays.PlaceOf(fact);
      bucket.Places.Add(DayInputs.PlaceKey(country, subdivision));
      bucket.People.UnionWith(people.GetValueOrDefault(item.Id) ?? []);
      if (workoutId is not null)
      {
        bucket.Workouts.Add(workoutId);
      }
    }

    var result = new Dictionary<DateOnly, DaySummary>();
    foreach (var (date, bucket) in byDay)
    {
      if (bucket.Exact.Count == 0 && bucket.Rough == 0)
      {
        result[date] = new DaySummary(null, null, bucket.Ids);
        continue;
      }

      var ordered = bucket.Exact.OrderBy(entry => entry.Item.Time.HasTimeOfDay ? entry.Item.Time.Local!.Value.Ticks : long.MaxValue).ThenBy(entry => entry.Item.Ordinal).ToArray();
      var captionItems = ordered.Select(entry => entry.Caption).ToArray();
      var ownKey = Chapters.KeyOfDay(
          new ChapterDayInput(date, captionItems.Select(item => new ChapterItem(item.EventIds, item.WhosePlace, item.WhosePlaceBaseline, item.WhosePlaceTarget)).ToArray(), bucket.Rough),
          Array.Empty<StoryTrip>(),
          captionContext.Events);
      var places = bucket.Places.Order(StringComparer.Ordinal).ToArray();
      var dayPeople = bucket.People.Order(StringComparer.Ordinal).ToArray();
      var dayWorkouts = bucket.Workouts.Order(StringComparer.Ordinal).ToArray();
      result[date] = new DaySummary(
          new DaySummaryRow
          {
            ExactCount = bucket.Exact.Count,
            RoughCount = bucket.Rough,
            Caption = StoryJson.Caption(DayCaptions.Bits(captionItems, captionContext)),
            DayKey = ownKey.Key,
            DayTitle = ownKey.Title,
          },
          new DayInputs(places, dayPeople, dayWorkouts, tripOf.GetValueOrDefault(date)?.Title, library.DayHash(date, places, dayPeople, dayWorkouts)),
          bucket.Ids);
    }

    return result;
  }

  /// <summary>The items of one day as a pass sums them up, with the places, people and workouts its caption reads.</summary>
  private sealed class DayMembers
  {
    public List<(StoryItem Item, CaptionItem Caption)> Exact { get; } = new();

    public int Rough { get; set; }

    public List<string> Ids { get; } = new();

    public HashSet<string> Places { get; } = new(StringComparer.Ordinal);

    public HashSet<string> People { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Workouts { get; } = new(StringComparer.Ordinal);
  }

  private static Dictionary<DateOnly, StoredDay> LoadStoredDays(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT date, chapter_kind, chapter_key, chapter_id, trip_id, trip_day, exact_count, rough_count, day_key, day_title FROM day_summaries;";
    var days = new Dictionary<DateOnly, StoredDay>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var date = StoryTimes.ParseDay(reader.GetString(0));
      days[date] = new StoredDay(
          date,
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetString(4),
          reader.IsDBNull(5) ? null : reader.GetInt32(5),
          reader.GetInt32(6),
          reader.GetInt32(7),
          reader.GetString(8),
          reader.IsDBNull(9) ? null : reader.GetString(9));
    }

    return days;
  }

  /// <summary>The stored rows of these days as <see cref="DaySummaryRow.Text"/> gives them.</summary>
  private static Dictionary<DateOnly, string> StoredRows(SqliteConnection connection, IReadOnlyCollection<DateOnly> dates)
  {
    var rows = new Dictionary<DateOnly, string>();
    if (dates.Count == 0)
    {
      return rows;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT date, chapter_kind, chapter_key, chapter_id, trip_id, trip_day, exact_count, rough_count, caption, day_key, day_title
        FROM day_summaries WHERE date IN (SELECT value FROM json_each($days));
        """;
    command.Parameters.AddWithValue("$days", JsonSerializer.Serialize(dates.Select(StoryTimes.Day)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[StoryTimes.ParseDay(reader.GetString(0))] = string.Join(
          '\u001f',
          Enumerable.Range(1, 10).Select(ordinal => reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture)));
    }

    return rows;
  }

  /// <summary>The day each of these minnex items was counted on (every item's with null), by id.</summary>
  private static Dictionary<string, ItemDay> LoadItemDays(SqliteConnection connection, IReadOnlyCollection<string>? ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = ids is null
        ? "SELECT minnex_item_id, date, rough, located, video FROM item_days;"
        : "SELECT minnex_item_id, date, rough, located, video FROM item_days WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    if (ids is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    }

    var days = new Dictionary<string, ItemDay>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      days[reader.GetString(0)] = new ItemDay(StoryTimes.ParseDay(reader.GetString(1)), reader.GetInt64(2) != 0, reader.GetInt64(3) != 0, reader.GetInt64(4) != 0);
    }

    return days;
  }

  /// <summary>The ids merged away into these minnex items that are still counted on a day.</summary>
  private static IEnumerable<string> MergedAwayWithDays(SqliteConnection connection, IReadOnlyCollection<string> ids)
  {
    if (ids.Count == 0)
    {
      return Array.Empty<string>();
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT a.alias_id FROM minnex_item_aliases AS a JOIN item_days AS d ON d.minnex_item_id = a.alias_id
        WHERE a.minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var merged = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      merged.Add(reader.GetString(0));
    }

    return merged;
  }

  /// <summary>The items among these (every item with null) whose workout route places them.</summary>
  private static HashSet<string> PlacingLinks(SqliteConnection connection, IReadOnlyCollection<string>? ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = ids is null
        ? "SELECT minnex_item_id FROM activity_links WHERE places_item = 1;"
        : "SELECT minnex_item_id FROM activity_links WHERE places_item = 1 AND minnex_item_id IN (SELECT value FROM json_each($ids));";
    if (ids is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    }

    var placed = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      placed.Add(reader.GetString(0));
    }

    return placed;
  }

  /// <summary>The workout every item was taken during, leaving out the ones the user left out (<see cref="StoryLinkRows.WorkoutOf"/>).</summary>
  private static Dictionary<string, string> WorkoutLinks(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, activity_id FROM activity_links WHERE left_out = 0;";
    var links = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      links[reader.GetString(0)] = reader.GetString(1);
    }

    return links;
  }

  /// <summary>Every person in these items (every item with null), hidden, removed and merged ones too: what a day's caption reads them by.</summary>
  private static Dictionary<string, List<string>> PeopleOf(SqliteConnection connection, IReadOnlyCollection<string>? ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = ids is null
        ? "SELECT minnex_item_id, person_id FROM item_people;"
        : "SELECT minnex_item_id, person_id FROM item_people WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    if (ids is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    }

    var people = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!people.TryGetValue(id, out var list))
      {
        list = new List<string>();
        people[id] = list;
      }

      list.Add(reader.GetString(1));
    }

    return people;
  }
}
