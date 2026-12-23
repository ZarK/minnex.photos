using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>The library event stream: cursors, the ring and its reset, coalescing, readers of some names, kept payloads, and waiting readers.</summary>
internal static class LibraryEventTests
{
  public static async Task RunAsync()
  {
    ReadsEventsAfterACursor();
    TellsAReaderThatFellBehindToReset();
    CoalescesTalliesPerJobAndPeopleChanges();
    ReadsOnlyTheNamedEvents();
    KeepsThePayloadAsItWasEmitted();
    await WakesAWaitingReaderAsync();
    await AWaitingReaderOfSomeNamesSleepsThroughTheOthersAsync();
    await AWaitThatRunsOutBeforeItStartsReadsAtOnceAsync();
    await BootIdSignalsResetAcrossProcessRestartsAsync();
  }

  private static void ReadsOnlyTheNamedEvents()
  {
    using var events = new LibraryEvents();
    var start = events.Cursor;
    events.Emit(LibraryEventNames.Changed, new JsonObject { ["scope"] = "items" });
    events.Emit(LibraryEventNames.Arrivals, new JsonObject { ["jobId"] = "job-1" });
    events.Emit(LibraryEventNames.IntentApplied, new JsonObject { ["changeSetIds"] = new JsonArray("cs1") });
    events.Emit(LibraryEventNames.Arrivals, new JsonObject { ["jobId"] = "job-1" });
    var names = LibraryEventNames.Parse("library.changed, intent.applied");
    Require(names is { Count: 2 } && LibraryEventNames.Parse("") is null && LibraryEventNames.Parse(null) is null, "A comma list names the events; an empty one names every event.");
    var page = events.Read(start, 10, names);
    Require(page.Events.Select(entry => entry.Name).SequenceEqual(new[] { LibraryEventNames.Changed, LibraryEventNames.IntentApplied }), "A reader of some names gets only those events.");
    Require(page.Cursor == start + 4 && !page.Reset, "The cursor moves past the events of other names.");
    var first = events.Read(start, 1, names);
    Require(first.Events.Count == 1 && first.Cursor == start + 1, "A limit counts only the named events and the cursor stops at the last one read.");
    Require(events.Read(start + 1, 10, names).Events.Single().Sequence == start + 3, "The next read goes on after the cursor.");
    Require(events.Read(start, 10).Events.Count == 4, "A reader without names gets every event.");
  }

  private static void KeepsThePayloadAsItWasEmitted()
  {
    using var events = new LibraryEvents();
    var start = events.Cursor;
    var payload = new JsonObject { ["scope"] = "items", ["minnexItemIds"] = new JsonArray("a", "b") };
    events.Emit(LibraryEventNames.Changed, payload, "trace-k");
    payload["scope"] = "library";
    var page = events.Read(start, 10);
    Require(page.Events[0].Payload["scope"]!.GetValue<string>() == "items", "A payload changed after it was emitted is kept as it was.");
    var answer = JsonNode.Parse(page.ToJsonUtf8())!.AsObject();
    var entry = answer["events"]!.AsArray().Single()!;
    Require(answer["cursor"]!.GetValue<long>() == start + 1 && !answer["reset"]!.GetValue<bool>(), "The answer holds the cursor and whether to reset.");
    Require(
        entry["event"]!.GetValue<string>() == LibraryEventNames.Changed && entry["priority"]!.GetValue<string>() == "NORMAL" && entry["traceId"]!.GetValue<string>() == "trace-k"
            && entry["payload"]!.ToJsonString() == """{"scope":"items","minnexItemIds":["a","b"]}""",
        "The answer writes each event with its payload as it was emitted.");
  }

  private static async Task AWaitingReaderOfSomeNamesSleepsThroughTheOthersAsync()
  {
    using var events = new LibraryEvents();
    var cursor = events.Cursor;
    var waiting = events.WaitAsync(cursor, 10, TimeSpan.FromSeconds(10), CancellationToken.None, LibraryEventNames.Parse(LibraryEventNames.IntentApplied));
    await TestWait.UntilAsync(() => events.Waiters == 1, "The reader of some names should be parked waiting.");
    events.Emit(LibraryEventNames.Arrivals, new JsonObject { ["jobId"] = "job-1" });
    await TestWait.UntilAsync(() => events.Waiters == 1, "After an event of another name, the reader should park again.");
    await Task.Delay(50);
    Require(!waiting.IsCompleted, "An event of another name does not wake a reader of some names.");
    events.Emit(LibraryEventNames.IntentApplied, new JsonObject { ["changeSetIds"] = new JsonArray("cs1") });
    var page = await waiting.WaitAsync(TestWait.Limit);
    Require(page.Events.Count == 1 && page.Events[0].Name == LibraryEventNames.IntentApplied && page.Cursor == cursor + 2, "An event of its names wakes it at once.");
    events.Emit(LibraryEventNames.Arrivals, new JsonObject { ["jobId"] = "job-1" });
    var empty = await events.WaitAsync(page.Cursor, 10, TimeSpan.FromMilliseconds(30), CancellationToken.None, LibraryEventNames.Parse(LibraryEventNames.IntentApplied));
    Require(empty.Events.Count == 0 && empty.Cursor == page.Cursor + 1, "A wait that saw only other events ends after its time with the cursor past them.");
  }

  private static async Task AWaitThatRunsOutBeforeItStartsReadsAtOnceAsync()
  {
    // Each look at the clock finds 4 ms gone: the wait is still on at the check and over by the time it would start.
    using var events = new LibraryEvents(time: new SteppingClock(TimeSpan.FromMilliseconds(4)));
    var cursor = events.Cursor;
    var page = await events.WaitAsync(cursor, 10, TimeSpan.FromMilliseconds(5), CancellationToken.None, LibraryEventNames.Parse(LibraryEventNames.IntentApplied))
        .WaitAsync(TestWait.Limit);
    Require(page.Events.Count == 0 && page.Cursor == cursor && !page.Reset, "A wait that runs out before it starts reads at once instead of failing.");
  }

  /// <summary>A clock that moves on by a step each time it is read.</summary>
  private sealed class SteppingClock(TimeSpan step) : TimeProvider
  {
    private long ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Add(ref ticks, step.Ticks) - step.Ticks;
  }

  private static void ReadsEventsAfterACursor()
  {
    using var events = new LibraryEvents(() => new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero));
    var start = events.Cursor;
    events.Emit(LibraryEventNames.Changed, new JsonObject { ["scope"] = "items" }, "trace-a");
    events.Emit(LibraryEventNames.IntentApplied, new JsonObject { ["changeSetIds"] = new JsonArray("cs1") });
    var page = events.Read(start, 10);
    Require(!page.Reset && page.Events.Count == 2 && page.Cursor == start + 2, "A reader gets the events after its cursor and the new cursor.");
    Require(page.Events[0].Name == LibraryEventNames.Changed && page.Events[0].Priority == "NORMAL" && page.Events[0].TraceId == "trace-a" && page.Events[0].At == "2026-09-29T12:00:00.000Z", "An event keeps its name, priority, trace id and time.");
    Require(page.Events[1].Priority == "HIGH", "intent.applied is a high-priority event.");
    Require(events.Read(page.Cursor, 10).Events.Count == 0, "Nothing is read twice.");
    Require(events.Read(start, 1).Events.Count == 1 && events.Read(start, 1).Cursor == start + 1, "A limit reads the oldest events first.");
    try
    {
      events.Emit("library.unknown", new JsonObject());
      throw new InvalidOperationException("An unknown event name should be refused.");
    }
    catch (ArgumentException)
    {
    }
  }

  private static void TellsAReaderThatFellBehindToReset()
  {
    using var events = new LibraryEvents();
    for (var index = 0; index < LibraryEvents.Capacity + 10; index++)
    {
      events.Emit(LibraryEventNames.Changed, new JsonObject { ["index"] = index });
    }

    var behind = events.Read(0, 5);
    Require(behind.Reset && behind.Events[0].Sequence == 11, "A reader whose events left the ring resets and reads on from the oldest kept one.");
    var ahead = events.Read(events.Cursor + 100, 5);
    Require(ahead.Reset && ahead.Events.Count == 0 && ahead.Cursor == events.Cursor, "A cursor from another run resets to now.");
  }

  private static void CoalescesTalliesPerJobAndPeopleChanges()
  {
    using var events = new LibraryEvents();
    var start = events.Cursor;
    events.Emit(LibraryEventNames.JobTallies, new JsonObject { ["jobId"] = "job-1", ["found"] = 10, ["years"] = new JsonArray(2023) });
    events.Emit(LibraryEventNames.JobTallies, new JsonObject { ["jobId"] = "job-1", ["found"] = 25, ["years"] = new JsonArray(2023, 2024) });
    events.Emit(LibraryEventNames.JobTallies, new JsonObject { ["jobId"] = "job-2", ["found"] = 1 });
    events.Emit(LibraryEventNames.PeopleChanged, new JsonObject { ["automaticNames"] = 3, ["personIds"] = new JsonArray("p1") });
    events.Emit(LibraryEventNames.PeopleChanged, new JsonObject { ["automaticNames"] = 5, ["personIds"] = new JsonArray("p2") });
    Require(events.Read(start, 10).Events.Count == 0, "Tallies and people changes wait for the coalescing window.");
    events.FlushPending();
    var page = events.Read(start, 10).Events;
    var tallies = page.Where(entry => entry.Name == LibraryEventNames.JobTallies).ToArray();
    Require(tallies.Length == 2, "Tallies coalesce per job.");
    var first = tallies.Single(entry => entry.Payload["jobId"]!.GetValue<string>() == "job-1").Payload;
    Require(first["found"]!.GetValue<int>() == 25 && first["years"]!.AsArray().Count == 2, "The newer tally wins and lists are joined.");
    var people = page.Single(entry => entry.Name == LibraryEventNames.PeopleChanged).Payload;
    Require(people["automaticNames"]!.GetValue<int>() == 5 && people["personIds"]!.AsArray().Count == 2, "People changes coalesce into one.");
  }

  private static async Task WakesAWaitingReaderAsync()
  {
    using var events = new LibraryEvents();
    var cursor = events.Cursor;
    var waiting = events.WaitAsync(cursor, 10, TimeSpan.FromSeconds(10), CancellationToken.None);
    await TestWait.UntilAsync(() => events.Waiters == 1, "The waiting reader should be parked.");
    await Task.Delay(50);
    Require(!waiting.IsCompleted, "A reader without events waits.");
    events.Emit(LibraryEventNames.Arrivals, new JsonObject { ["jobId"] = "job-1" });
    var page = await waiting.WaitAsync(TestWait.Limit);
    Require(page.Events.Count == 1 && page.Events[0].Name == LibraryEventNames.Arrivals, "A new event wakes the waiting reader at once.");
    var empty = await events.WaitAsync(page.Cursor, 10, TimeSpan.FromMilliseconds(30), CancellationToken.None);
    Require(empty.Events.Count == 0 && empty.Cursor == page.Cursor, "A wait without events ends after its time with the same cursor.");
  }

  private static async Task BootIdSignalsResetAcrossProcessRestartsAsync()
  {
    using var previousRun = new LibraryEvents();
    using var restartedRun = new LibraryEvents();
    Require(!string.IsNullOrWhiteSpace(previousRun.BootId) && !string.IsNullOrWhiteSpace(restartedRun.BootId), "Each process run generates a non-empty bootId.");
    Require(!string.Equals(previousRun.BootId, restartedRun.BootId, StringComparison.Ordinal), "Distinct process runs generate distinct bootIds.");

    // Matching bootId on a quiet library (cursor == 0 && newest == 0) does NOT reset.
    var matching = restartedRun.Read(0, 10, clientBootId: restartedRun.BootId);
    Require(!matching.Reset && matching.Cursor == 0 && matching.BootId == restartedRun.BootId, "Matching bootId on a quiet library does not request a reset.");
    var matchingJson = JsonNode.Parse(matching.ToJsonUtf8())!.AsObject();
    Require(matchingJson["bootId"]?.GetValue<string>() == restartedRun.BootId && !matchingJson["reset"]!.GetValue<bool>(), "JSON response emits bootId and reset: false for matching bootId.");

    // Older bootId on a quiet library (cursor == 0 && newest == 0) MUST reset immediately.
    var staleRead = restartedRun.Read(0, 10, clientBootId: previousRun.BootId);
    Require(staleRead.Reset && staleRead.Cursor == 0 && staleRead.BootId == restartedRun.BootId, "An older bootId resets even on a quiet library where cursor == 0.");
    var staleJson = JsonNode.Parse(staleRead.ToJsonUtf8())!.AsObject();
    Require(staleJson["bootId"]?.GetValue<string>() == restartedRun.BootId && staleJson["reset"]!.GetValue<bool>(), "JSON response emits the new bootId and reset: true on restart.");

    // WaitAsync must return immediately on bootId mismatch rather than parking for waitMs.
    var started = DateTimeOffset.UtcNow;
    var staleWait = await restartedRun
        .WaitAsync(0, 10, TimeSpan.FromSeconds(10), CancellationToken.None, clientBootId: previousRun.BootId)
        .WaitAsync(TestWait.Limit);
    var elapsed = DateTimeOffset.UtcNow - started;
    Require(staleWait.Reset && staleWait.BootId == restartedRun.BootId && elapsed < TimeSpan.FromSeconds(2),
        $"WaitAsync must return immediately with reset: true when client bootId is stale (elapsed {elapsed.TotalMilliseconds:F0} ms).");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
