// The events the library sends to the UI (engine contract 3.7): library.changed, library.arrivals,
// jobs.tallies, people.changed and intent.applied. Producers emit them here; the desktop app reads
// them with a cursor through GET /api/app/events (a long poll) and routes them onto the IPC event
// channel next to the job events, where they are coalesced by priority.
//
// The stream keeps the most recent events in a ring, each payload as its JSON text, written once. A
// reader whose cursor fell out of the ring is told to reset, so it refreshes what it shows instead of
// missing changes. A reader may ask for some event names only: the others are passed over, and its
// cursor still moves past them. Events of the same kind that arrive in quick bursts are coalesced
// before they enter the ring: tallies per job and people changes are merged over a short window, and
// every library.changed of one feed cycle is one event.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>The event names and priorities of the library event stream.</summary>
internal static class LibraryEventNames
{
  public const string Changed = "library.changed";
  public const string Arrivals = "library.arrivals";
  public const string JobTallies = "jobs.tallies";
  public const string PeopleChanged = "people.changed";
  public const string IntentApplied = "intent.applied";

  public static IReadOnlyList<string> All { get; } = new[] { Changed, Arrivals, JobTallies, PeopleChanged, IntentApplied };

  /// <summary>The priority the UI routes an event with: intent.applied is HIGH, the rest NORMAL.</summary>
  public static string PriorityOf(string name) => name == IntentApplied ? "HIGH" : "NORMAL";

  /// <summary>The event names a reader asked for as a comma list; null (every event) when it named none.</summary>
  public static IReadOnlySet<string>? Parse(string? list)
  {
    var names = (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return names.Length == 0 ? null : names.ToHashSet(StringComparer.Ordinal);
  }
}

/// <summary>One event: its place in the stream, name, priority, payload (as JSON text) and trace id.</summary>
internal sealed record LibraryEvent(long Sequence, string Name, string Priority, string PayloadJson, string TraceId, string At)
{
  /// <summary>The payload, read from its JSON text.</summary>
  public JsonObject Payload => JsonNode.Parse(PayloadJson)!.AsObject();
}

/// <summary>
/// Events after a cursor. <see cref="Reset"/> is true when events the reader had not seen left the
/// ring or the sidecar restarted with a new <see cref="BootId"/>, so the reader refreshes everything it shows.
/// </summary>
internal sealed record LibraryEventPage(long Cursor, bool Reset, IReadOnlyList<LibraryEvent> Events, string BootId = "")
{
  /// <summary>The page as the event stream answers it, each payload written from its kept JSON text.</summary>
  public byte[] ToJsonUtf8()
  {
    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      writer.WriteStartObject();
      writer.WriteNumber("cursor", Cursor);
      writer.WriteBoolean("reset", Reset);
      if (!string.IsNullOrEmpty(BootId))
      {
        writer.WriteString("bootId", BootId);
      }

      writer.WriteStartArray("events");
      foreach (var item in Events)
      {
        writer.WriteStartObject();
        writer.WriteNumber("sequence", item.Sequence);
        writer.WriteString("event", item.Name);
        writer.WriteString("priority", item.Priority);
        writer.WritePropertyName("payload");
        writer.WriteRawValue(item.PayloadJson, skipInputValidation: true);
        writer.WriteString("traceId", item.TraceId);
        writer.WriteString("at", item.At);
        writer.WriteEndObject();
      }

      writer.WriteEndArray();
      writer.WriteEndObject();
    }

    return buffer.ToArray();
  }
}

/// <summary>The stream of library events for the UI.</summary>
internal sealed class LibraryEvents : IDisposable
{
  /// <summary>How many events the ring keeps.</summary>
  public const int Capacity = 4096;

  /// <summary>How long tallies and people changes are merged before they enter the stream.</summary>
  public static readonly TimeSpan CoalescingWindow = TimeSpan.FromMilliseconds(250);

  private readonly object gate = new();
  private readonly LibraryEvent?[] ring = new LibraryEvent?[Capacity];
  private readonly Dictionary<string, (JsonObject Payload, string TraceId)> pendingTallies = new(StringComparer.Ordinal);
  private readonly Func<DateTimeOffset> utcNow;
  private readonly TimeProvider time;
  private readonly Timer flushTimer;
  private (JsonObject Payload, string TraceId)? pendingPeople;
  private long nextSequence = 1;
  private bool flushScheduled;
  private TaskCompletionSource arrived = NewSignal();

  /// <param name="utcNow">The time events are stamped with.</param>
  /// <param name="time">The clock a waiting reader measures its wait with.</param>
  /// <param name="bootId">Per-process identifier emitted with every page; defaults to a fresh GUID.</param>
  public LibraryEvents(Func<DateTimeOffset>? utcNow = null, TimeProvider? time = null, string? bootId = null)
  {
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.time = time ?? TimeProvider.System;
    BootId = string.IsNullOrWhiteSpace(bootId) ? Guid.NewGuid().ToString("N") : bootId.Trim();
    flushTimer = new Timer(_ => FlushPending(), null, Timeout.Infinite, Timeout.Infinite);
  }

  /// <summary>Per-process identifier generated once at startup so clients detect restarts even on a quiet library.</summary>
  public string BootId { get; }

  /// <summary>The cursor of the newest event; a reader that starts now reads after it.</summary>
  public long Cursor
  {
    get
    {
      lock (gate)
      {
        return nextSequence - 1;
      }
    }
  }

  /// <summary>
  /// Adds an event. Tallies of a job and people changes are merged with the ones still waiting in
  /// the coalescing window; every other event enters the stream at once.
  /// </summary>
  public void Emit(string name, JsonObject payload, string? traceId = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    ArgumentNullException.ThrowIfNull(payload);
    if (!LibraryEventNames.All.Contains(name, StringComparer.Ordinal))
    {
      throw new ArgumentException($"'{name}' is not a library event.", nameof(name));
    }

    traceId ??= Guid.NewGuid().ToString("N");
    lock (gate)
    {
      switch (name)
      {
        case LibraryEventNames.JobTallies:
          var jobId = payload["jobId"]?.GetValue<string>() ?? string.Empty;
          pendingTallies[jobId] = pendingTallies.TryGetValue(jobId, out var waiting)
              ? (Merge(waiting.Payload, payload), traceId)
              : (payload.DeepClone().AsObject(), traceId);
          ScheduleFlush();
          return;
        case LibraryEventNames.PeopleChanged:
          pendingPeople = pendingPeople is { } people ? (Merge(people.Payload, payload), traceId) : (payload.DeepClone().AsObject(), traceId);
          ScheduleFlush();
          return;
        default:
          Append(name, payload, traceId);
          break;
      }
    }
  }

  /// <summary>
  /// The events after <paramref name="after"/>, oldest first, at most <paramref name="limit"/>; with
  /// <paramref name="names"/>, only events of those names. When <paramref name="clientBootId"/> names
  /// an earlier process boot, returns <see cref="LibraryEventPage.Reset"/> immediately.
  /// </summary>
  public LibraryEventPage Read(long after, int limit, IReadOnlySet<string>? names = null, string? clientBootId = null)
  {
    lock (gate)
    {
      return ReadLocked(after, limit, names, clientBootId);
    }
  }

  private int waiters;

  /// <summary>Number of readers currently parked inside <see cref="WaitAsync"/>.</summary>
  internal int Waiters
  {
    get
    {
      lock (gate)
      {
        return waiters;
      }
    }
  }

  /// <summary>
  /// Waits until events after <paramref name="after"/> (of <paramref name="names"/>, when given) exist
  /// or <paramref name="wait"/> passes, then reads them. A cancelled wait returns what exists.
  /// </summary>
  public async Task<LibraryEventPage> WaitAsync(long after, int limit, TimeSpan wait, CancellationToken cancellationToken, IReadOnlySet<string>? names = null, string? clientBootId = null)
  {
    var started = time.GetTimestamp();
    while (true)
    {
      Task signal;
      lock (gate)
      {
        var page = ReadLocked(after, limit, names, clientBootId);
        if (page.Events.Count > 0 || page.Reset || time.GetElapsedTime(started) >= wait)
        {
          return page;
        }

        // Events of other names were passed over: wait after them, so they never make this reader fall behind.
        after = page.Cursor;
        signal = arrived.Task;
        waiters++;
      }

      try
      {
        // Time passes between the check above and here: a wait that ran out meanwhile reads at once.
        var left = wait - time.GetElapsedTime(started);
        if (left <= TimeSpan.Zero)
        {
          return Read(after, limit, names, clientBootId);
        }

        try
        {
          await signal.WaitAsync(left, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
          return Read(after, limit, names, clientBootId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
          return Read(after, limit, names, clientBootId);
        }
      }
      finally
      {
        lock (gate)
        {
          waiters--;
        }
      }
    }
  }

  /// <summary>Moves the coalesced tallies and people changes into the stream now.</summary>
  public void FlushPending()
  {
    lock (gate)
    {
      flushScheduled = false;
      foreach (var (_, (payload, traceId)) in pendingTallies)
      {
        Append(LibraryEventNames.JobTallies, payload, traceId);
      }

      pendingTallies.Clear();
      if (pendingPeople is { } people)
      {
        Append(LibraryEventNames.PeopleChanged, people.Payload, people.TraceId);
        pendingPeople = null;
      }
    }
  }

  public void Dispose() => flushTimer.Dispose();

  private void ScheduleFlush()
  {
    if (!flushScheduled)
    {
      flushScheduled = true;
      flushTimer.Change(CoalescingWindow, Timeout.InfiniteTimeSpan);
    }
  }

  private void Append(string name, JsonObject payload, string traceId)
  {
    var sequence = nextSequence++;
    ring[sequence % Capacity] = new LibraryEvent(
        sequence,
        name,
        LibraryEventNames.PriorityOf(name),
        payload.ToJsonString(),
        traceId,
        utcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
    var signal = arrived;
    arrived = NewSignal();
    signal.TrySetResult();
  }

  private LibraryEventPage ReadLocked(long after, int limit, IReadOnlySet<string>? names, string? clientBootId)
  {
    var newest = nextSequence - 1;
    var oldest = Math.Max(1, nextSequence - Capacity);
    if (!string.IsNullOrWhiteSpace(clientBootId) && !string.Equals(clientBootId.Trim(), BootId, StringComparison.Ordinal))
    {
      // The sidecar restarted since the client's previous poll (even on a quiet library where cursor == 0 && newest == 0).
      return new LibraryEventPage(newest, true, Array.Empty<LibraryEvent>(), BootId);
    }

    if (after > newest)
    {
      // A cursor from another run of the sidecar: start again from now.
      return new LibraryEventPage(newest, true, Array.Empty<LibraryEvent>(), BootId);
    }

    var reset = after < oldest - 1;
    var start = reset ? oldest : after + 1;
    var cursor = Math.Max(after, start - 1);
    var events = new List<LibraryEvent>();
    for (var sequence = start; sequence <= newest && events.Count < limit; sequence++)
    {
      var entry = ring[sequence % Capacity]!;
      cursor = sequence;
      if (names is null || names.Contains(entry.Name))
      {
        events.Add(entry);
      }
    }

    return new LibraryEventPage(cursor, reset, events, BootId);
  }

  /// <summary>
  /// Merges a newer payload into an older one of the same kind: numbers of the same name are taken
  /// from the newer payload, lists of ids are joined, and nested objects merge the same way.
  /// </summary>
  private static JsonObject Merge(JsonObject older, JsonObject newer)
  {
    var merged = older.DeepClone().AsObject();
    foreach (var (key, value) in newer)
    {
      if (value is JsonObject newerObject && merged[key] is JsonObject olderObject)
      {
        merged[key] = Merge(olderObject, newerObject);
      }
      else if (value is JsonArray newerArray && merged[key] is JsonArray olderArray)
      {
        var seen = new HashSet<string>(olderArray.Select(node => node?.ToJsonString() ?? "null"), StringComparer.Ordinal);
        foreach (var node in newerArray)
        {
          if (seen.Add(node?.ToJsonString() ?? "null"))
          {
            olderArray.Add(node?.DeepClone());
          }
        }
      }
      else
      {
        merged[key] = value?.DeepClone();
      }
    }

    return merged;
  }

  private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
