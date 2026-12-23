// library.summary (GET /api/app/library/summary): the numbers beside the sections, without reading the
// lists they count. itemCount is what the Library shows with nothing chosen, tripCount the trips with a
// photo that may show, workoutCount the workouts, eventCount the titled events with a day in the
// Library (the Events tab shows tripCount + eventCount cards), peopleCount the active named people
// that are not hidden or merged, and albumCount the active albums. The version changes whenever one of
// them does.
//
// Every number comes from what the engine already keeps: the library view's default set, two small
// table counts and the timeline index the chapters hold. The summary is kept with a stamp of what it
// was counted from. The events are counted from the timeline index that is loaded, waiting only a
// moment for a newer one: while the first index is still read eventCount is null, and when a newer
// index answers the chapters tell it as a library change, so the summary is asked for again.

using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.Stories;

namespace Minnex.Photos.Sidecar;

/// <summary>The library's numbers for the navigation.</summary>
internal sealed class LibrarySummaries
{
  private readonly string databasePath;
  private readonly LibraryQueries queries;
  private readonly TimelineChapters chapters;
  private readonly object gate = new();
  private (string Stamp, string Json, (int Items, int Trips, int Workouts, int? Events, int People, int Albums) Counts)? last;
  private (string Key, int Count)? events;
  private Task? counting;
  private long version;

  /// <summary>How long a warm request waits for a fast refresh before returning the cached summary immediately.</summary>
  internal TimeSpan WarmWaitBudget { get; init; } = TimeSpan.FromMilliseconds(50);

  /// <summary>How long a cold request waits before returning a fast header-derived fallback while counting in the background.</summary>
  internal TimeSpan ColdWaitBudget { get; init; } = TimeSpan.FromMilliseconds(150);

  /// <summary>Optional test hook invoked at the start of a background refresh before reading SQLite.</summary>
  internal Action? OnBackgroundRefreshStart { get; init; }

  public LibrarySummaries(string databasePath, LibraryQueries queries, TimelineChapters chapters)
  {
    this.databasePath = databasePath;
    this.queries = queries;
    this.chapters = chapters;
  }

  /// <summary>How many times the summary was counted.</summary>
  internal int Counts { get; private set; }

  /// <summary>The background refresh currently running, if any.</summary>
  internal Task? Refreshing
  {
    get
    {
      lock (gate)
      {
        return counting;
      }
    }
  }

  /// <summary>
  /// The summary as JSON: never blocks HTTP handlers on slow background SQLite scans. When a refresh is already
  /// running and a cached summary exists, returns the cached summary immediately; otherwise starts one coalesced
  /// background refresh, awaits it up to a short bounded budget, and falls back to the cached or fast header-derived
  /// summary while the refresh finishes off the request thread.
  /// </summary>
  public async Task<string> GetAsync(CancellationToken cancellationToken)
  {
    await queries.Feed.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
    Task task;
    string? cachedJson;
    lock (gate)
    {
      cachedJson = last?.Json;
      if (counting is { IsCompleted: false })
      {
        if (cachedJson is not null)
        {
          return cachedJson;
        }

        task = counting;
      }
      else
      {
        counting = Task.Run(() =>
        {
          using var _ = PipelineSqlite.BeginBackgroundScope();
          Refresh();
        }, CancellationToken.None);
        task = counting;
      }
    }

    var budget = cachedJson is not null ? WarmWaitBudget : ColdWaitBudget;
    if (budget > TimeSpan.Zero)
    {
      try
      {
        await task.WaitAsync(budget, cancellationToken).ConfigureAwait(false);
      }
      catch (TimeoutException)
      {
        // Background refresh continues off the request thread; return cached or fast fallback below.
      }
      catch when (cachedJson is not null)
      {
        return cachedJson;
      }
    }

    lock (gate)
    {
      if (last is { } updated)
      {
        return updated.Json;
      }

      return new JsonObject
      {
        ["itemCount"] = queries.Feed.View.Index.ItemCount,
        ["tripCount"] = 0,
        ["workoutCount"] = 0,
        ["eventCount"] = null,
        ["peopleCount"] = 0,
        ["albumCount"] = 0,
        ["version"] = version,
        ["computing"] = true,
      }.ToJsonString();
    }
  }

  private void Refresh()
  {
    try
    {
      OnBackgroundRefreshStart?.Invoke();
      var timeline = chapters.Held(CancellationToken.None);
      var (stamp, hiding) = Stamp(timeline);
      lock (gate)
      {
        if (last is { } held && held.Stamp == stamp)
        {
          return;
        }
      }

      Count(stamp, hiding, timeline);
    }
    finally
    {
      lock (gate)
      {
        counting = null;
      }
    }
  }

  /// <summary>
  /// What the summary is counted from: the library view, the timeline index it counts events in, the
  /// trips, the workouts and what hides photos (the user's intent, sensitivity and hidden persons).
  /// </summary>
  private (string Stamp, string Hiding) Stamp(TimelineIndex? timeline)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM trips)
            || '|' || (SELECT COUNT(*) FROM activities)
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM persons)
            || '|' || (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM albums),
            COALESCE((SELECT MAX(rowid) FROM intent_changes), 0)
            || '|' || (SELECT COUNT(*) FROM item_sensitivity WHERE out_of_sight = 1)
            || '|' || COALESCE((SELECT n FROM item_sight_stamp WHERE id = 1), 0)
            || '|' || (SELECT COUNT(*) FROM left_out_photos)
            || '|' || (SELECT COUNT(*) FROM ({ShownItems.AppleHiddenPhotos}))
            || '|' || {ShownItems.HiddenPeopleStamp};
        """;
    using var reader = command.ExecuteReader();
    reader.Read();
    var tables = reader.GetString(0);
    var hiding = reader.GetString(1);
    var index = queries.Feed.View.Index;
    return (string.Join('|', index.Version.ToString(CultureInfo.InvariantCulture), timeline?.VersionKey ?? "-", tables, hiding), hiding);
  }

  private void Count(string stamp, string hiding, TimelineIndex? timeline)
  {
    var shown = queries.LibrarySet(queries.Feed.View, CancellationToken.None);
    int trips;
    int workouts;
    int peopleCount;
    int albumCount;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      using var command = connection.CreateCommand();
      var (joins, condition) = ShownItems.Joined("t.minnex_item_id");
      command.CommandText = $"""
          WITH kept_out(id) AS MATERIALIZED ({ShownItems.KeptOutSet})
          SELECT (SELECT COUNT(DISTINCT t.trip_id) FROM trip_items AS t {joins} JOIN trips AS trip ON trip.id = t.trip_id WHERE {condition}),
                 (SELECT COUNT(*) FROM activities),
                 (SELECT COUNT(*) FROM persons WHERE state = 'active' AND merged_into_person_id IS NULL AND COALESCE(hidden, 0) = 0 AND kind IS NULL AND name IS NOT NULL AND trim(name) <> ''),
                 (SELECT COUNT(*) FROM albums WHERE state = 'active');
          """;
      using var reader = command.ExecuteReader();
      reader.Read();
      trips = reader.GetInt32(0);
      workouts = reader.GetInt32(1);
      peopleCount = reader.GetInt32(2);
      albumCount = reader.GetInt32(3);
    }

    // The events change only with the timeline index and with what hides photos: new photos have no
    // day in an index until it is read again.
    int? eventCount = null;
    if (timeline is not null)
    {
      var key = timeline.VersionKey + "|" + hiding;
      lock (gate)
      {
        if (events is { } known && known.Key == key)
        {
          eventCount = known.Count;
        }
      }

      if (eventCount is null)
      {
        eventCount = TimelineChapters.CountEvents(timeline, shown);
        lock (gate)
        {
          events = (key, eventCount.Value);
        }
      }
    }

    var counts = (shown.Cardinality, trips, workouts, eventCount, peopleCount, albumCount);
    lock (gate)
    {
      Counts++;
      if (last is not { } held || held.Counts != counts)
      {
        version++;
      }

      var json = new JsonObject
      {
        ["itemCount"] = counts.Cardinality,
        ["tripCount"] = trips,
        ["workoutCount"] = workouts,
        ["eventCount"] = eventCount,
        ["peopleCount"] = peopleCount,
        ["albumCount"] = albumCount,
        ["version"] = version,
      }.ToJsonString();
      last = (stamp, json, counts);
    }
  }
}
