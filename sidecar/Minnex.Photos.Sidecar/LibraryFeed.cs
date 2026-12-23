// The library feed keeps the library view current: the facet index that every library query reads
// and the list rows of the minnex items in it. It is the engine's one change sink. Stages, sweeps
// and the intent service publish the minnex items whose values changed; the feed refreshes them on
// its own thread, off the request path, in coalesced cycles: it reads the items from the library
// records, asks every facet source and row source for their values, applies one batch, and then
// announces library.changed with the dimensions the batch touched.
//
// The view is kept in its own SQLite file next to the library database, saved incrementally while
// the library is idle and at shutdown, and loaded at start, so the library opens without a rebuild.
// A view that may have missed changes (the sidecar stopped without saving, another build of the
// sidecar or other sources, a library changed by another process) is rebuilt in the background
// while the loaded one answers. Before it answers, the minnex items it would show more clearly than
// the library's records allow (kept out of sight or blurred since it was saved) are refreshed in it;
// when there are too many of them it is not used. A library without a usable saved view is built
// in chunks, so its grid fills as the chunks land.
//
// Besides publications, the feed notices on its own: new minnex items (a higher ordinal), user
// intent change sets (the change log), and imports that ended while minnex items waited for their
// thumbnails.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A facet index and the list rows of the minnex items in it: what the library queries read.</summary>
internal sealed class LibraryView
{
  public LibraryView(FacetIndex index, LibraryListRows rows)
  {
    Index = index;
    Rows = rows;
  }

  public FacetIndex Index { get; }

  public LibraryListRows Rows { get; }
}

/// <summary>Settings of the library feed.</summary>
/// <param name="FollowIntentChanges">
/// Whether the feed follows the user intent change log itself: refreshes the minnex items of each
/// change set and announces it as intent.applied. Off by default: the derivation dispatcher
/// publishes the change sets with <see cref="LibraryChange.Applied"/>, which is then their one
/// refresh and their one announcement, and the feed only moves its place in the log. On only for
/// a feed that runs without a dispatcher.
/// </param>
internal sealed record LibraryFeedOptions(
    TimeSpan CoalescingWindow,
    TimeSpan PollInterval,
    TimeSpan IdleSaveDelay,
    int RefreshChunk,
    int BuildChunk,
    bool FollowIntentChanges)
{
  /// <summary>
  /// The first chunk of a build that queries see growing (a library without a saved view that can be read): small, so
  /// the Library answers with its first photos at once whatever the size of the library; each next chunk is
  /// <see cref="BuildChunkGrowth"/> times larger, up to <see cref="BuildChunk"/>.
  /// </summary>
  public int FirstBuildChunk { get; init; } = 512;

  /// <summary>How many times larger each chunk of a build that queries see growing is than the one before.</summary>
  public const int BuildChunkGrowth = 4;

  public static LibraryFeedOptions Default { get; } = new(
      TimeSpan.FromMilliseconds(100),
      TimeSpan.FromMilliseconds(500),
      TimeSpan.FromSeconds(5),
      RefreshChunk: 8_192,
      BuildChunk: 65_536,
      FollowIntentChanges: false);
}

/// <summary>The library feed: the engine's change sink and the owner of the library view.</summary>
internal sealed class LibraryFeed : ILibraryChangeSink, IAsyncDisposable
{
  /// <summary>A library.changed event about more minnex items than this is about the whole library.</summary>
  public const int MaxAnnouncedItems = 2_000;

  /// <summary>
  /// An event lists its minnex items when there are at most this many; above it the list is empty and
  /// minnexItemCount alone says how many, so a reader that looks for one item treats it as maybe changed.
  /// </summary>
  public const int MaxListedItems = 200;

  /// <summary>An intent.applied lists at most this many log entries; logCount says how many there are.</summary>
  public const int MaxListedLogIds = 200;

  /// <summary>A refresh of at most <see cref="SlowRefreshItems"/> tiles that takes longer than this logs how long each facet source took.</summary>
  private static readonly TimeSpan SlowRefresh = TimeSpan.FromMilliseconds(250);

  /// <summary>A refresh of more tiles than this is an import or sweep chunk, which may take its time without a log.</summary>
  private const int SlowRefreshItems = 256;

  private const string StateSchema = """
      CREATE TABLE IF NOT EXISTS library_feed_state (
        id INTEGER PRIMARY KEY CHECK (id = 1),
        lineage TEXT NOT NULL,
        clean INTEGER NOT NULL CHECK (clean IN (0, 1)),
        fingerprint TEXT NOT NULL,
        max_ordinal INTEGER NOT NULL,
        item_rows INTEGER NOT NULL,
        intent_cursor INTEGER NOT NULL,
        saved_at TEXT NOT NULL
      );
      """;

  private readonly string databasePath;
  private string viewPath;
  private readonly LibraryEvents events;
  private readonly LibraryFeedOptions options;
  private readonly ConcurrentQueue<LibraryChange> queue = new();
  private readonly SemaphoreSlim signal = new(0);
  private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly HashSet<int> waitingForThumbnails = new();
  private readonly object idleGate = new();
  private readonly object fileSortGate = new();
  private readonly Dictionary<FileSort, TaskCompletionSource> pendingFileSorts = new();
  private volatile bool skipSaveOnStop;
  private bool feedStopped;
  private IReadOnlyList<IFacetSource> facetSources = Array.Empty<IFacetSource>();
  private IReadOnlyList<ILibraryRowSource> rowSources = Array.Empty<ILibraryRowSource>();
  private volatile LibraryView view = new(new FacetIndex(), new LibraryListRows());
  private CancellationTokenSource? stopping;
  private Task? loop;
  private SqliteConnection? store;
  private long knownMaxOrdinal;
  private long intentCursor;
  private HashSet<string> runningJobs = new(StringComparer.Ordinal);
  private long savedVersion = -1;
  private long lastChangeAt;
  private volatile bool buildComplete;
  private volatile bool pollRequested;
  private int inFlight;
  private long cyclesCompleted;
  private TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public LibraryFeed(string databasePath, LibraryEvents events, LibraryFeedOptions? options = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.events = events;
    this.options = options ?? LibraryFeedOptions.Default;
    viewPath = ViewPathFor(databasePath);
  }

  /// <summary>The view queries read now. It is replaced whole when a rebuild finishes.</summary>
  public LibraryView View => view;

  /// <summary>Completes once the view can answer queries: loaded, or the first chunk of a first build applied.</summary>
  public Task Ready => ready.Task;

  /// <summary>The registered facet sources, in registration order.</summary>
  public IReadOnlyList<IFacetSource> FacetSources => facetSources;

  /// <summary>Raised on the feed thread after items were refreshed in the view, with the items that are tiles now.</summary>
  public event Action<LibraryView, IReadOnlyList<FacetItem>>? ItemsRefreshed;

  /// <summary>Raised on the feed thread after a rebuilt view replaced the previous one.</summary>
  public event Action<LibraryView>? ViewReplaced;

  /// <summary>
  /// The file that keeps the library view of a library database: <c>&lt;name&gt;.facets&lt;extension&gt;</c> in the
  /// library's part of the cache folder (<see cref="LibraryFiles.CacheFolder"/>), since it is made again when it is gone.
  /// </summary>
  public static string ViewPathFor(string databasePath)
  {
    var full = Path.GetFullPath(databasePath);
    var directory = LibraryFiles.CacheFolder(full);
    var extension = Path.GetExtension(full);
    return Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(full)}.facets{(extension.Length == 0 ? ".sqlite" : extension)}");
  }

  /// <summary>Raised synchronously after a post-commit library change is published to the feed.</summary>
  public event Action<LibraryChange>? Published;

  /// <summary>
  /// Queues a change. It never blocks: the feed thread refreshes the items in its next cycle, and a
  /// change that announces intent derivations becomes intent.applied at once.
  /// </summary>
  public void Publish(LibraryChange change)
  {
    ArgumentNullException.ThrowIfNull(change);
    Published?.Invoke(change);
    if (change.Applied is { } applied)
    {
      events.Emit(LibraryEventNames.IntentApplied, IntentAppliedPayload(applied, change.MinnexItemIds), applied.TraceId);
    }

    if (change.MinnexItemIds.Count == 0 && !change.WholeLibrary)
    {
      // An album write changes no item leaves, so no index refresh is needed, but a view scoped
      // to a fixed album still needs library.changed so its grid and filter panel follow.
      if (change.Applied is { Derivations: { Count: > 0 } derivations }
          && derivations.Any(status => string.Equals(status.Derivation, "album_aggregates", StringComparison.Ordinal)))
      {
        events.Emit(LibraryEventNames.Changed, ChangedPayload(Array.Empty<string>(), 0, wholeLibrary: true, Array.Empty<string>(), new[] { CauseName(change.Cause) }));
      }

      return;
    }

    Interlocked.Increment(ref inFlight);
    queue.Enqueue(change);
    signal.Release();
  }

  /// <summary>
  /// Marks the library as not readable, for a sidecar whose library database did not open: queries
  /// answer at once that the library is not ready, and the feed never writes its file.
  /// </summary>
  public void Unavailable(string reason) =>
      ready.TrySetException(new LibraryQueryUnavailableException("library_not_ready", reason));

  /// <summary>
  /// Ensures the lazy column for <paramref name="sort"/> is loaded in the current view and returns that view.
  /// Returns immediately when already loaded; otherwise queues the load on the feed loop and awaits it.
  /// Cancelling <paramref name="cancellationToken"/> stops only this caller's wait while the load continues.
  /// </summary>
  public async Task<LibraryView> EnsureFileSortAsync(FileSort sort, CancellationToken cancellationToken)
  {
    await ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    while (true)
    {
      var current = view;
      if (current.Index.HasFileSort(sort))
      {
        return current;
      }

      TaskCompletionSource pending;
      lock (fileSortGate)
      {
        if (feedStopped)
        {
          throw new OperationCanceledException("The library feed has stopped.");
        }

        current = view;
        if (current.Index.HasFileSort(sort))
        {
          return current;
        }

        if (!pendingFileSorts.TryGetValue(sort, out pending!))
        {
          pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          pendingFileSorts[sort] = pending;
          signal.Release();
        }
      }

      await pending.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>Starts the feed with the registered sources: loads or builds the view, then follows changes.</summary>
  public void Start(IReadOnlyList<IFacetSource> facets, IReadOnlyList<ILibraryRowSource> rows)
  {
    if (loop is not null)
    {
      throw new InvalidOperationException("The library feed is already running.");
    }

    facetSources = facets.ToArray();
    rowSources = rows.ToArray();
    stopping = new CancellationTokenSource();
    var token = stopping.Token;
    loop = Task.Factory.StartNew(
        () =>
        {
          using var _ = PipelineSqlite.BeginBackgroundScope();
          return Run(token);
        },
        token,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default).Unwrap();
  }

  /// <summary>
  /// Waits until every change published before the call is in the view, the feed has looked for
  /// new minnex items and intent change sets once after the call, and no build is running.
  /// </summary>
  public async Task WaitUntilCurrentAsync(TimeSpan timeout)
  {
    var deadline = Stopwatch.StartNew();
    var after = Interlocked.Read(ref cyclesCompleted);
    pollRequested = true;
    signal.Release();
    while (true)
    {
      Task waitFor;
      lock (idleGate)
      {
        if (Volatile.Read(ref inFlight) == 0 && buildComplete && queue.IsEmpty && Interlocked.Read(ref cyclesCompleted) > after + 1)
        {
          return;
        }

        waitFor = idle.Task;
      }

      var left = timeout - deadline.Elapsed;
      if (left <= TimeSpan.Zero)
      {
        throw new TimeoutException("The library feed did not catch up in time.");
      }

      pollRequested = true;
      signal.Release();
      await Task.WhenAny(waitFor, Task.Delay(TimeSpan.FromMilliseconds(Math.Min(left.TotalMilliseconds, 50)))).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Stops the feed without writing back the old snapshot and closes the view store so a library reset can wipe
  /// the database and cache safely, then call <see cref="ResumeAfterReset"/>.
  /// </summary>
  public async Task PauseForResetAsync()
  {
    skipSaveOnStop = true;
    await StopAsync().ConfigureAwait(false);
    store?.Dispose();
    store = null;
    stopping?.Dispose();
    stopping = null;
    while (queue.TryDequeue(out _))
    {
    }

    waitingForThumbnails.Clear();
    runningJobs.Clear();
    knownMaxOrdinal = 0;
    intentCursor = 0;
    savedVersion = -1;
    buildComplete = false;
    view = new LibraryView(new FacetIndex(), new LibraryListRows());
    skipSaveOnStop = false;
  }

  /// <summary>Restarts the feed on the newly reset database and cache folder and emits a whole-library reset event.</summary>
  public void ResumeAfterReset()
  {
    if (loop is not null)
    {
      return;
    }

    viewPath = ViewPathFor(databasePath);
    stopping = new CancellationTokenSource();
    var token = stopping.Token;
    loop = Task.Factory.StartNew(
        () =>
        {
          using var _ = PipelineSqlite.BeginBackgroundScope();
          return Run(token);
        },
        token,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default).Unwrap();
    events.Emit(LibraryEventNames.Changed, ChangedPayload(Array.Empty<string>(), 0, wholeLibrary: true, Array.Empty<string>(), new[] { "reset" }));
  }

  /// <summary>Applies what is queued, saves the view and marks it complete, then stops.</summary>
  public async Task StopAsync()
  {
    if (loop is null || stopping is null)
    {
      return;
    }

    stopping.Cancel();
    signal.Release();
    try
    {
      await loop.ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
    }

    loop = null;
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync().ConfigureAwait(false);
    store?.Dispose();
    store = null;
    signal.Dispose();
    stopping?.Dispose();
  }

  private async Task Run(CancellationToken token)
  {
    try
    {
      OpenStore();
      LoadOrBuild(token);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      Console.Error.WriteLine($"The library view could not be loaded: {ex}");
      ready.TrySetResult();
      buildComplete = true;
    }

    var lastPoll = Stopwatch.StartNew();
    try
    {
      while (!token.IsCancellationRequested)
      {
        if (!HasPendingFileSorts())
        {
          try
          {
            await signal.WaitAsync(options.PollInterval, token).ConfigureAwait(false);
          }
          catch (OperationCanceledException)
          {
            break;
          }
        }

        try
        {
          // Let a burst of publications gather before the cycle takes them, unless a query is waiting on a sort load.
          if (!queue.IsEmpty && !HasPendingFileSorts() && options.CoalescingWindow > TimeSpan.Zero)
          {
            await Task.Delay(options.CoalescingWindow, token).ConfigureAwait(false);
          }

          LoadPendingFileSorts(token);

          var polled = pollRequested || lastPoll.Elapsed >= options.PollInterval;
          if (polled)
          {
            pollRequested = false;
            lastPoll.Restart();
          }

          Cycle(polled, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
          break;
        }
        catch (Exception ex)
        {
          Console.Error.WriteLine($"The library feed could not apply changes: {ex}");
        }
      }
    }
    finally
    {
      FailPendingFileSorts(new OperationCanceledException("The library feed has stopped."));
    }

    // The last changes go into the view, and the view is saved as complete.
    if (!skipSaveOnStop)
    {
      try
      {
        Cycle(polled: true, CancellationToken.None);
        Save(clean: true);
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"The library view could not be saved: {ex}");
      }
    }
  }

  private bool HasPendingFileSorts()
  {
    lock (fileSortGate)
    {
      return pendingFileSorts.Count > 0;
    }
  }

  private void LoadPendingFileSorts(CancellationToken token)
  {
    List<(FileSort Sort, TaskCompletionSource Pending)> requested;
    lock (fileSortGate)
    {
      if (pendingFileSorts.Count == 0)
      {
        return;
      }

      requested = pendingFileSorts.Select(entry => (entry.Key, entry.Value)).ToList();
      pendingFileSorts.Clear();
    }

    var current = view;
    SqliteConnection? connection = null;
    try
    {
      foreach (var (sort, pending) in requested)
      {
        try
        {
          if (!current.Index.HasFileSort(sort))
          {
            connection ??= PipelineSqlite.OpenRead(databasePath);
            var values = FileSorts.ReadAll(connection, sort, token);
            current.Index.LoadFileSort(sort, values);
          }

          pending.TrySetResult();
        }
        catch (Exception ex)
        {
          pending.TrySetException(ex);
        }
      }
    }
    finally
    {
      connection?.Dispose();
    }
  }

  private void InheritLoadedFileSorts(LibraryView source, LibraryView destination, CancellationToken token)
  {
    var inherited = source.Index.LoadedFileSorts;
    if (inherited.Count == 0)
    {
      return;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    foreach (var sort in inherited)
    {
      token.ThrowIfCancellationRequested();
      if (destination.Index.HasFileSort(sort))
      {
        continue;
      }

      var values = FileSorts.ReadAll(connection, sort, token);
      destination.Index.LoadFileSort(sort, values);
    }
  }

  private void FailPendingFileSorts(Exception exception)
  {
    List<TaskCompletionSource> pending;
    lock (fileSortGate)
    {
      feedStopped = true;
      pending = pendingFileSorts.Values.ToList();
      pendingFileSorts.Clear();
    }

    foreach (var waiter in pending)
    {
      waiter.TrySetException(exception);
    }
  }

  private void OpenStore()
  {
    viewPath = ViewPathFor(databasePath);
    var directory = Path.GetDirectoryName(viewPath);
    if (!string.IsNullOrEmpty(directory))
    {
      Directory.CreateDirectory(directory);
    }

    store = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = viewPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    store.Open();
    using var command = store.CreateCommand();
    command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
    command.ExecuteNonQuery();
    command.CommandText = StateSchema;
    command.ExecuteNonQuery();
  }

  private void LoadOrBuild(CancellationToken token)
  {
    var loaded = FacetIndexSnapshotStore.Load(store!);
    var rows = loaded is null ? null : LibraryListRows.Load(store!, loaded.Lineage);
    var marks = ReadLibraryMarks();
    var state = ReadState();
    var fingerprint = Fingerprint();
    var current = loaded is not null
        && state is { } saved
        && saved.Clean
        && saved.Lineage == loaded.Lineage
        && saved.Fingerprint == fingerprint
        && saved.MaxOrdinal == marks.MaxOrdinal
        && saved.ItemRows == marks.ItemRows
        && saved.IntentCursor == marks.IntentCursor;
    var opened = loaded is not null && rows is not null ? new LibraryView(loaded, rows) : null;
    if (opened is not null && !current && !CoverChangedItems(opened, token))
    {
      opened = null;
    }

    if (opened is not null)
    {
      view = opened;
      knownMaxOrdinal = marks.MaxOrdinal;
      intentCursor = marks.IntentCursor;
      runningJobs = ReadRunningJobs();
      ready.TrySetResult();
      _ = Task.Run(() =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        opened.Index.PrepareSubtrees(token);
      }, token);
      WriteState(opened.Index.Lineage, clean: false, fingerprint, marks);
      if (current)
      {
        savedVersion = opened.Index.Version;
        buildComplete = true;
        NotifyIdle();
        return;
      }

      // The saved view may have missed changes: build a new one while the loaded one answers.
      var rebuilt = Build(null, token);
      InheritLoadedFileSorts(opened, rebuilt, token);
      view = rebuilt;
      LoadPendingFileSorts(token);
      ViewReplaced?.Invoke(rebuilt);
      events.Emit(LibraryEventNames.Changed, ChangedPayload(Array.Empty<string>(), rebuilt.Index.ItemCount, wholeLibrary: true, rebuilt.Index.Dimensions.Select(dimension => dimension.Key), new[] { "sweep" }));
      LoadPendingFileSorts(token);
      Save(clean: false);
    }
    else
    {
      var built = Build(view, token);
      view = built;
      LoadPendingFileSorts(token);
      Save(clean: false);
    }

    buildComplete = true;
    NotifyIdle();
  }

  /// <summary>
  /// Before a saved view that may have missed changes answers: refreshes in it the minnex items it would show more
  /// clearly than the library's records allow (<see cref="SavedViewVeils"/>), so none is drawn clear or shown while
  /// the new view is built. False when it holds more of them than one refresh takes, or they cannot be read or
  /// refreshed: then the saved view is not used, and the view is built as a first one is.
  /// </summary>
  private bool CoverChangedItems(LibraryView saved, CancellationToken token)
  {
    var clock = Stopwatch.StartNew();
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var changed = SavedViewVeils.ShownTooClear(connection, saved, options.RefreshChunk, token);
      var covered = changed.Count <= options.RefreshChunk;
      if (covered && changed.Count > 0)
      {
        Refresh(saved, connection, LibraryItemRecords.ReadOrdinals(connection, changed), Array.Empty<int>(), dimensions: null, parallelSources: false, token);
      }

      Console.WriteLine(JsonSerializer.Serialize(new { @event = "library.view.checked", items = changed.Count, used = covered, milliseconds = clock.ElapsedMilliseconds }));
      return covered;
    }
    catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
    {
      // The records could not be read, or the saved view does not take the values of this build's sources.
      Console.Error.WriteLine($"The saved library view could not be brought up to the library's records, and is not used: {ex.Message}");
      return false;
    }
  }

  /// <summary>
  /// Builds the view of every minnex item in chunks of ordinals. Into <paramref name="target"/> when
  /// given (a first build that queries see growing), else into a new view that replaces the
  /// current one when complete.
  /// </summary>
  private LibraryView Build(LibraryView? target, CancellationToken token)
  {
    var built = target ?? new LibraryView(new FacetIndex(), new LibraryListRows());
    var marks = ReadLibraryMarks();
    knownMaxOrdinal = marks.MaxOrdinal;
    intentCursor = marks.IntentCursor;
    runningJobs = ReadRunningJobs();
    var definitions = new FacetIndexBatch();
    foreach (var source in facetSources)
    {
      foreach (var definition in source.Dimensions)
      {
        definitions.DefineDimension(definition);
      }
    }

    built.Index.Apply(definitions);
    var clock = Stopwatch.StartNew();
    var items = 0;
    // A build that queries see growing starts with a small chunk and answers as soon as it holds a photo; each chunk
    // after the first is told as a library change, so the Library draws what has landed.
    var growing = target is not null;
    var chunk = growing ? Math.Clamp(options.FirstBuildChunk, 1, options.BuildChunk) : options.BuildChunk;
    for (long first = 0; first <= knownMaxOrdinal; first += chunk, chunk = NextBuildChunk(chunk))
    {
      token.ThrowIfCancellationRequested();
      LoadPendingFileSorts(token);
      var end = (int)Math.Min(first + chunk, int.MaxValue);
      int landed;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        var records = LibraryItemRecords.ReadRange(connection, (int)first, end);
        landed = Refresh(built, connection, records, Array.Empty<int>(), dimensions: null, parallelSources: true, token).Tiles.Count;
      }

      if (landed == 0)
      {
        continue;
      }

      items += landed;
      if (growing && !ready.Task.IsCompleted)
      {
        ready.TrySetResult();
        Console.WriteLine(JsonSerializer.Serialize(new { @event = "library.view.first", items, milliseconds = clock.ElapsedMilliseconds }));
      }
      else if (growing)
      {
        events.Emit(LibraryEventNames.Changed, ChangedPayload(Array.Empty<string>(), built.Index.ItemCount, wholeLibrary: true, built.Index.Dimensions.Select(dimension => dimension.Key), new[] { "sweep" }));
      }
    }

    ready.TrySetResult();
    built.Index.SourceMark = marks.IntentCursor.ToString(CultureInfo.InvariantCulture);
    Console.WriteLine(JsonSerializer.Serialize(new { @event = "library.view.built", items, milliseconds = clock.ElapsedMilliseconds }));
    return built;
  }

  /// <summary>The size of the chunk after one of <paramref name="chunk"/> ordinals in a build.</summary>
  private int NextBuildChunk(int chunk) => (int)Math.Min((long)chunk * LibraryFeedOptions.BuildChunkGrowth, options.BuildChunk);

  /// <summary>One cycle: what was published and what the polls found, refreshed in chunks.</summary>
  private void Cycle(bool polled, CancellationToken token)
  {
    var ids = new HashSet<string>(StringComparer.Ordinal);
    var quietIds = new HashSet<string>(StringComparer.Ordinal);
    var ordinals = new HashSet<int>();
    var dimensions = new HashSet<string>(StringComparer.Ordinal);
    var named = new HashSet<string>(StringComparer.Ordinal);
    var causes = new SortedSet<string>(StringComparer.Ordinal);
    var quietCauses = new SortedSet<string>(StringComparer.Ordinal);
    var touched = new HashSet<string>(StringComparer.Ordinal);
    var anyDimension = false;
    var wholeLibrary = false;
    var taken = 0;
    while (queue.TryDequeue(out var change))
    {
      taken++;
      var quiet = change.ChangedOnly && !change.WholeLibrary;
      wholeLibrary |= change.WholeLibrary;
      (quiet ? quietCauses : causes).Add(CauseName(change.Cause));
      (quiet ? quietIds : ids).UnionWith(change.MinnexItemIds);
      if (change.Dimensions is null)
      {
        anyDimension = true;
      }
      else
      {
        dimensions.UnionWith(change.Dimensions);
        if (!quiet)
        {
          named.UnionWith(change.Dimensions);
        }
      }
    }

    // An item a change names outright is announced whatever its refresh finds.
    quietIds.ExceptWith(ids);

    try
    {
      if (polled)
      {
        using var pollConnection = PipelineSqlite.OpenRead(databasePath);
        Poll(pollConnection, ids, ordinals, causes, ref anyDimension);
      }

      if (wholeLibrary)
      {
        // Only this thread changes the view, so its item set can be read without the lock here.
        var inView = view.Index.Items.ToArray();
        var position = 0;
        for (var first = 0; first <= knownMaxOrdinal; first += options.BuildChunk)
        {
          token.ThrowIfCancellationRequested();
          LoadPendingFileSorts(token);
          var end = first + options.BuildChunk;
          using var chunkConnection = PipelineSqlite.OpenRead(databasePath);
          var records = LibraryItemRecords.ReadRange(chunkConnection, first, end);
          var found = records.Select(record => record.Ordinal).ToHashSet();
          var gone = new List<int>();
          for (; position < inView.Length && inView[position] < end; position++)
          {
            if (!found.Contains(inView[position]))
            {
              gone.Add(inView[position]);
            }
          }

          touched.UnionWith(Refresh(view, chunkConnection, records, gone, anyDimension ? null : dimensions, parallelSources: true, token).Dimensions);
        }

        touched.UnionWith(named);
        causes.UnionWith(quietCauses);
        events.Emit(LibraryEventNames.Changed, ChangedPayload(Array.Empty<string>(), view.Index.ItemCount, wholeLibrary: true, touched, causes));
        lastChangeAt = Environment.TickCount64;
      }
      else if (ids.Count > 0 || quietIds.Count > 0 || ordinals.Count > 0)
      {
        var announced = RefreshItems(ids, quietIds, ordinals, anyDimension ? null : dimensions, token);
        if (announced.Items.Count > 0 || announced.Removed > 0)
        {
          // One library.changed for the cycle, with the dimensions the sources changed and the ones the publishers
          // named; it counts the items it is about, never the library.
          touched.UnionWith(announced.Dimensions);
          touched.UnionWith(named);
          if (announced.QuietChanged)
          {
            causes.UnionWith(quietCauses);
          }

          var items = announced.Items.Distinct(StringComparer.Ordinal).ToArray();
          var many = items.Length > MaxAnnouncedItems;
          events.Emit(LibraryEventNames.Changed, ChangedPayload(items, items.Length, many, touched, causes));
        }

        lastChangeAt = Environment.TickCount64;
      }

      if (Environment.TickCount64 - lastChangeAt >= options.IdleSaveDelay.TotalMilliseconds && view.Index.Version != savedVersion && buildComplete)
      {
        LoadPendingFileSorts(token);
        Save(clean: false);
      }
    }
    finally
    {
      Interlocked.Add(ref inFlight, -taken);
      Interlocked.Increment(ref cyclesCompleted);
      NotifyIdle();
    }
  }

  /// <summary>
  /// What the feed notices without publications: new minnex items, intent change sets, and imports
  /// that ended while minnex items waited for their thumbnails.
  /// </summary>
  private void Poll(SqliteConnection connection, HashSet<string> ids, HashSet<int> ordinals, SortedSet<string> causes, ref bool anyDimension)
  {
    var maxOrdinal = LibraryItemRecords.MaxOrdinal(connection);
    if (maxOrdinal > knownMaxOrdinal)
    {
      for (var ordinal = (int)knownMaxOrdinal + 1; ordinal <= maxOrdinal; ordinal++)
      {
        ordinals.Add(ordinal);
      }

      knownMaxOrdinal = maxOrdinal;
      causes.Add("import");
      anyDimension = true;
    }

    if (!options.FollowIntentChanges)
    {
      // The derivation dispatcher refreshes and announces the change sets; the feed only keeps its place in the log.
      intentCursor = LatestIntentChange(connection);
    }
    else
    {
      foreach (var set in ReadIntentChanges(connection))
      {
        ids.UnionWith(set.MinnexItemIds);
        causes.Add("write");
        anyDimension = true;
        events.Emit(
            LibraryEventNames.IntentApplied,
            IntentAppliedPayload(new IntentApplied(new[] { set.ChangeSetId }, set.Derivations.Select(name => new IntentDerivationStatus(name, "queued", Array.Empty<string>())).ToArray(), set.Command, set.PersonIds), set.MinnexItemIds, set.LogIds),
            set.TraceId);
        if (set.MinnexItemIds.Count == 0 && set.Derivations.Contains("album_aggregates", StringComparer.Ordinal))
        {
          events.Emit(LibraryEventNames.Changed, ChangedPayload(Array.Empty<string>(), 0, wholeLibrary: true, Array.Empty<string>(), new[] { "write" }));
        }
      }
    }

    if (waitingForThumbnails.Count > 0)
    {
      var running = ReadRunningJobs(connection);
      if (runningJobs.Except(running).Any())
      {
        ordinals.UnionWith(waitingForThumbnails);
        causes.Add("import");
        anyDimension = true;
      }

      runningJobs = running;
    }
    else
    {
      runningJobs = ReadRunningJobs(connection);
    }
  }

  /// <summary>
  /// Refreshes items named by id or ordinal, in chunks; returns the ids of the items to announce, how many left the
  /// view, the dimensions whose values changed, and whether any of the quiet items changed. The quiet items are
  /// refreshed like the others but announced only when their values in the view changed (or they are gone).
  /// </summary>
  private (List<string> Items, int Removed, HashSet<string> Dimensions, bool QuietChanged) RefreshItems(
      HashSet<string> ids,
      HashSet<string> quietIds,
      HashSet<int> ordinals,
      IReadOnlyCollection<string>? dimensions,
      CancellationToken token)
  {
    var announced = new List<string>();
    var touched = new HashSet<string>(StringComparer.Ordinal);
    var removed = 0;
    var quietChanged = false;
    var current = view;
    foreach (var (set, quiet) in new[] { (ids, false), (quietIds, true) })
    {
      foreach (var chunk in set.Chunk(options.RefreshChunk))
      {
        token.ThrowIfCancellationRequested();
        LoadPendingFileSorts(token);
        using var connection = PipelineSqlite.OpenRead(databasePath);
        var records = LibraryItemRecords.ReadIds(connection, chunk);
        var found = new HashSet<string>(records.Select(record => record.MinnexItemId), StringComparer.Ordinal);
        var missing = chunk.Where(id => !found.Contains(id)).ToList();
        var retired = missing.Concat(AliasesOf(connection, found)).Distinct(StringComparer.Ordinal).ToArray();
        var gone = OrdinalsOfRetired(current, retired, connection);
        var result = Refresh(current, connection, records, gone, dimensions, parallelSources: false, token, reportItems: true);
        var before = announced.Count;
        announced.AddRange(records.Where(record => !quiet || result.Changed.Contains(record.Ordinal)).Select(record => record.MinnexItemId));
        announced.AddRange(missing);
        quietChanged |= quiet && (announced.Count > before || result.Removed > 0);
        touched.UnionWith(result.Dimensions);
        removed += result.Removed;
      }
    }

    foreach (var chunk in ordinals.Order().Chunk(options.RefreshChunk))
    {
      token.ThrowIfCancellationRequested();
      LoadPendingFileSorts(token);
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var records = LibraryItemRecords.ReadOrdinals(connection, chunk);
      var found = new HashSet<int>(records.Select(record => record.Ordinal));
      var gone = chunk.Where(ordinal => !found.Contains(ordinal)).ToArray();
      var result = Refresh(current, connection, records, gone, dimensions, parallelSources: false, token, reportItems: true);
      announced.AddRange(records.Select(record => record.MinnexItemId));
      touched.UnionWith(result.Dimensions);
      removed += result.Removed;
    }

    return (announced, removed, touched, quietChanged);
  }

  /// <summary>
  /// Puts the records into the view: tiles are added or kept with their capture order, rows and
  /// the values of the sources; items that are no longer tiles, and <paramref name="gone"/>, leave.
  /// With <paramref name="dimensions"/> only the sources of those dimensions are asked again, except
  /// for items new to the view, which get every source. Returns the tiles, how many items left, the
  /// dimensions whose values changed and, with <paramref name="reportItems"/>, the items that changed (values, row,
  /// order, or in or out of the view).
  /// </summary>
  private (IReadOnlyList<FacetItem> Tiles, int Removed, IReadOnlyList<string> Dimensions, IReadOnlySet<int> Changed) Refresh(
      LibraryView target,
      SqliteConnection connection,
      IReadOnlyList<LibraryItemRecord> records,
      IReadOnlyCollection<int> gone,
      IReadOnlyCollection<string>? dimensions,
      bool parallelSources,
      CancellationToken token,
      bool reportItems = false)
  {
    var batch = new FacetIndexBatch();
    var rowBatch = new LibraryRowBatch();
    var tiles = new List<FacetItem>(records.Count);
    var added = new List<FacetItem>();
    var leaving = new List<int>();
    foreach (var record in records)
    {
      var inView = target.Index.ContainsItem(record.Ordinal);
      if (record.WaitsForThumbnail)
      {
        waitingForThumbnails.Add(record.Ordinal);
      }
      else
      {
        waitingForThumbnails.Remove(record.Ordinal);
      }

      if (!record.IsTile)
      {
        if (inView)
        {
          batch.RemoveItem(record.Ordinal);
          leaving.Add(record.Ordinal);
        }

        continue;
      }

      var item = new FacetItem(record.MinnexItemId, record.Ordinal);
      tiles.Add(item);
      if (!inView)
      {
        batch.AddItem(record.Ordinal);
        added.Add(item);
      }

      batch.SetCaptureOrder(record.Ordinal, record.Capture.SortKey, LibraryItemRecords.IdOrder(record.MinnexItemId));
      batch.SetFileSortValues(record.Ordinal, record.FileSort);
      rowBatch.Row(record.Ordinal) = record.Row;
    }

    foreach (var ordinal in gone)
    {
      waitingForThumbnails.Remove(ordinal);
      if (target.Index.ContainsItem(ordinal))
      {
        batch.RemoveItem(ordinal);
        leaving.Add(ordinal);
      }
    }

    if (tiles.Count > 0)
    {
      var clock = Stopwatch.StartNew();
      var timings = FillSources(batch, connection, tiles, added, dimensions, parallelSources, token);
      foreach (var source in rowSources)
      {
        var started = clock.ElapsedMilliseconds;
        source.Fill(rowBatch, connection, tiles, token);
        timings.Add((source.GetType().Name, clock.ElapsedMilliseconds - started));
      }

      // A few changed items should refresh in milliseconds: a slow one names the sources that took the time.
      if (!parallelSources && tiles.Count <= SlowRefreshItems && clock.Elapsed >= SlowRefresh)
      {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
          @event = "library.view.refresh",
          items = tiles.Count,
          milliseconds = clock.ElapsedMilliseconds,
          sources = timings.Where(timing => timing.Milliseconds > 0).GroupBy(timing => timing.Source).ToDictionary(group => group.Key, group => group.Sum(timing => timing.Milliseconds)),
        }));
      }

      foreach (var (ordinal, (stackId, coverScore)) in rowBatch.Stacks)
      {
        batch.SetStack(ordinal, stackId, coverScore);
      }
    }

    // Rows land before the index names the items, so a query never finds an item without its row.
    var changed = new HashSet<int>();
    target.Rows.Apply(rowBatch, reportItems ? changed : null);
    var changes = target.Index.Apply(batch, reportItems);
    target.Rows.Clear(leaving);
    if (tiles.Count > 0)
    {
      ItemsRefreshed?.Invoke(target, tiles);
    }

    if (reportItems)
    {
      changed.UnionWith(changes.ChangedItems);
      changed.UnionWith(leaving);
    }

    return (tiles, leaving.Count, changes.Dimensions, changed);
  }

  /// <summary>Asks the facet sources for the values of the items; returns how long each source took.</summary>
  private List<(string Source, long Milliseconds)> FillSources(FacetIndexBatch batch, SqliteConnection connection, List<FacetItem> tiles, List<FacetItem> added, IReadOnlyCollection<string>? dimensions, bool parallel, CancellationToken token)
  {
    var jobs = new List<(IFacetSource Source, IReadOnlyList<FacetItem> Items)>();
    foreach (var source in facetSources)
    {
      var owns = dimensions is null || source.Dimensions.Any(dimension => dimensions.Contains(dimension.Key));
      if (owns)
      {
        jobs.Add((source, tiles));
      }
      else if (added.Count > 0)
      {
        jobs.Add((source, added));
      }
    }

    var took = new long[jobs.Count];
    if (!parallel || jobs.Count < 2)
    {
      for (var position = 0; position < jobs.Count; position++)
      {
        var clock = Stopwatch.StartNew();
        jobs[position].Source.Fill(batch, connection, jobs[position].Items, token);
        took[position] = clock.ElapsedMilliseconds;
      }
    }
    else
    {
      // Each source reads on its own connection into its own batch; the batches merge in source order.
      var batches = new FacetIndexBatch[jobs.Count];
      Parallel.For(0, jobs.Count, new ParallelOptions { CancellationToken = token }, position =>
      {
        var clock = Stopwatch.StartNew();
        using var own = PipelineSqlite.OpenRead(databasePath);
        var sourceBatch = new FacetIndexBatch();
        jobs[position].Source.Fill(sourceBatch, own, jobs[position].Items, token);
        batches[position] = sourceBatch;
        took[position] = clock.ElapsedMilliseconds;
      });
      foreach (var sourceBatch in batches)
      {
        FacetBatches.MergeInto(batch, sourceBatch);
      }
    }

    return jobs.Select((job, position) => (job.Source.GetType().Name, took[position])).ToList();
  }

  /// <summary>
  /// The ordinals of minnex items that no longer exist (merged into another, or removed): found by
  /// their id order key among the items in the view, and confirmed gone from the library records.
  /// </summary>
  private static IReadOnlyCollection<int> OrdinalsOfRetired(LibraryView current, IReadOnlyList<string> retiredIds, SqliteConnection connection)
  {
    if (retiredIds.Count == 0)
    {
      return Array.Empty<int>();
    }

    var keys = new HashSet<ulong>(retiredIds.Select(LibraryItemRecords.IdOrder));
    var candidates = new List<int>();
    using (current.Index.EnterRead())
    {
      var idOrders = current.Index.IdOrders;
      foreach (var ordinal in current.Index.Items.ToArray())
      {
        if (keys.Contains(idOrders[ordinal]))
        {
          candidates.Add(ordinal);
        }
      }
    }

    if (candidates.Count == 0)
    {
      return Array.Empty<int>();
    }

    var existing = LibraryItemRecords.ReadOrdinals(connection, candidates).Select(record => record.Ordinal).ToHashSet();
    return candidates.Where(ordinal => !existing.Contains(ordinal)).ToArray();
  }

  /// <summary>Retired alias ids that now resolve to any of <paramref name="survivors"/>, so the view drops them when a join refreshes only the survivor.</summary>
  private static IReadOnlyList<string> AliasesOf(SqliteConnection connection, IReadOnlyCollection<string> survivors)
  {
    if (survivors.Count == 0)
    {
      return Array.Empty<string>();
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT alias_id FROM minnex_item_aliases
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(survivors));
    var aliases = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      aliases.Add(reader.GetString(0));
    }

    return aliases;
  }

  private static long LatestIntentChange(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM intent_change_sets;";
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private IReadOnlyList<IntentChangeSetRead> ReadIntentChanges(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT s.rowid, s.id, s.command, s.derivations, s.trace_id,
               (SELECT json_group_array(DISTINCT c.minnex_item_id) FROM intent_changes AS c WHERE c.change_set_id = s.id AND c.minnex_item_id IS NOT NULL),
               (SELECT json_group_array(DISTINCT c.person_id) FROM intent_changes AS c WHERE c.change_set_id = s.id AND c.person_id IS NOT NULL),
               (SELECT json_group_array(c.id) FROM intent_changes AS c WHERE c.change_set_id = s.id)
        FROM intent_change_sets AS s
        WHERE s.rowid > $cursor
        ORDER BY s.rowid
        LIMIT 500;
        """;
    command.Parameters.AddWithValue("$cursor", intentCursor);
    var sets = new List<IntentChangeSetRead>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      intentCursor = reader.GetInt64(0);
      sets.Add(new IntentChangeSetRead(
          reader.GetString(1),
          reader.GetString(2),
          JsonSerializer.Deserialize<string[]>(reader.GetString(3)) ?? Array.Empty<string>(),
          reader.IsDBNull(4) ? null : reader.GetString(4),
          JsonSerializer.Deserialize<string[]>(reader.GetString(5)) ?? Array.Empty<string>(),
          JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? Array.Empty<string>(),
          JsonSerializer.Deserialize<string[]>(reader.GetString(7)) ?? Array.Empty<string>()));
    }

    return sets;
  }

  private HashSet<string> ReadRunningJobs()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return ReadRunningJobs(connection);
  }

  private static HashSet<string> ReadRunningJobs(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM jobs WHERE state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled');";
    var running = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      running.Add(reader.GetString(0));
    }

    return running;
  }

  private LibraryMarks ReadLibraryMarks()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COALESCE((SELECT MAX(ordinal) FROM minnex_items), 0),
               (SELECT count(*) FROM minnex_items),
               COALESCE((SELECT MAX(rowid) FROM intent_change_sets), 0);
        """;
    using var reader = command.ExecuteReader();
    reader.Read();
    return new LibraryMarks(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
  }

  private FeedState? ReadState()
  {
    using var command = store!.CreateCommand();
    command.CommandText = "SELECT lineage, clean, fingerprint, max_ordinal, item_rows, intent_cursor FROM library_feed_state WHERE id = 1;";
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new FeedState(reader.GetString(0), reader.GetInt32(1) == 1, reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5))
        : null;
  }

  private void WriteState(string lineage, bool clean, string fingerprint, LibraryMarks marks)
  {
    using var command = store!.CreateCommand();
    command.CommandText = """
        INSERT INTO library_feed_state (id, lineage, clean, fingerprint, max_ordinal, item_rows, intent_cursor, saved_at)
        VALUES (1, $lineage, $clean, $fingerprint, $maxOrdinal, $itemRows, $intentCursor, $savedAt)
        ON CONFLICT (id) DO UPDATE SET lineage = excluded.lineage, clean = excluded.clean, fingerprint = excluded.fingerprint,
          max_ordinal = excluded.max_ordinal, item_rows = excluded.item_rows, intent_cursor = excluded.intent_cursor, saved_at = excluded.saved_at;
        """;
    command.Parameters.AddWithValue("$lineage", lineage);
    command.Parameters.AddWithValue("$clean", clean ? 1 : 0);
    command.Parameters.AddWithValue("$fingerprint", fingerprint);
    command.Parameters.AddWithValue("$maxOrdinal", marks.MaxOrdinal);
    command.Parameters.AddWithValue("$itemRows", marks.ItemRows);
    command.Parameters.AddWithValue("$intentCursor", marks.IntentCursor);
    command.Parameters.AddWithValue("$savedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Saves the view: only what changed when the file holds this view's last save. A clean save
  /// records the library's marks, so the next start can trust the view as it is.
  /// </summary>
  private void Save(bool clean)
  {
    if (store is null)
    {
      return;
    }

    var current = view;
    var clock = Stopwatch.StartNew();
    var saved = FacetIndexSnapshotStore.Save(store, current.Index);
    current.Rows.Save(store, current.Index.Lineage);
    savedVersion = saved.Version;
    var marks = clean ? ReadLibraryMarks() with { IntentCursor = intentCursor } : new LibraryMarks(knownMaxOrdinal, -1, intentCursor);
    WriteState(current.Index.Lineage, clean, Fingerprint(), marks);
    if (clean || saved.Full)
    {
      Console.WriteLine(JsonSerializer.Serialize(new { @event = "library.view.saved", clean, saved.Full, saved.Nodes, saved.ItemChunks, milliseconds = clock.ElapsedMilliseconds }));
    }
  }

  /// <summary>What the saved view depends on besides the library: this build of the sidecar and the registered sources.</summary>
  private string Fingerprint()
  {
    var parts = new List<string> { typeof(LibraryFeed).Assembly.ManifestModule.ModuleVersionId.ToString("N") };
    parts.AddRange(facetSources.Select(source => source.GetType().FullName ?? source.GetType().Name));
    parts.AddRange(rowSources.Select(source => source.GetType().FullName ?? source.GetType().Name));
    parts.AddRange(facetSources.SelectMany(source => source.Dimensions).Select(definition => definition.ToString()));
    return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', parts))));
  }

  private void NotifyIdle()
  {
    lock (idleGate)
    {
      var previous = idle;
      idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      previous.TrySetResult();
    }
  }

  /// <summary>
  /// The library.changed payload: the scope ("items" or "library"), the minnex items when there are at most
  /// <see cref="MaxListedItems"/> and how many there are, the dimensions whose values the change changed and the ones
  /// its publishers named (empty when it changed none), and its causes.
  /// </summary>
  private static JsonObject ChangedPayload(IReadOnlyList<string> minnexItemIds, int minnexItemCount, bool wholeLibrary, IEnumerable<string> dimensions, IEnumerable<string> causes) => new()
  {
    ["scope"] = wholeLibrary ? "library" : "items",
    ["minnexItemIds"] = Listed(wholeLibrary ? Array.Empty<string>() : minnexItemIds),
    ["minnexItemCount"] = minnexItemCount,
    ["dimensions"] = Strings(dimensions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)),
    ["causes"] = Strings(causes.Distinct(StringComparer.Ordinal)),
  };

  /// <summary>The minnex items of an event: all of them when there are at most <see cref="MaxListedItems"/>, else none.</summary>
  private static JsonArray Listed(IReadOnlyList<string> minnexItemIds) =>
      minnexItemIds.Count <= MaxListedItems ? Strings(minnexItemIds) : new JsonArray();

  private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)value).ToArray());

  private static JsonObject IntentAppliedPayload(IntentApplied applied, IReadOnlyList<string> minnexItemIds, IReadOnlyList<string>? logIds = null)
  {
    var payload = new JsonObject
    {
      ["changeSetIds"] = new JsonArray(applied.ChangeSetIds.Select(id => (JsonNode?)id).ToArray()),
      ["derivations"] = new JsonArray(applied.Derivations.Select(status => (JsonNode?)new JsonObject
      {
        ["derivation"] = status.Derivation,
        ["state"] = status.State,
        ["stageIds"] = new JsonArray(status.StageIds.Select(id => (JsonNode?)id).ToArray()),
        ["jobId"] = status.JobId,
        ["reason"] = status.Reason,
      }).ToArray()),
      ["minnexItemIds"] = Listed(minnexItemIds),
      ["minnexItemCount"] = minnexItemIds.Count,
    };
    if (applied.Command is { } command)
    {
      payload["command"] = command;
    }

    if (logIds is not null)
    {
      payload["logIds"] = Strings(logIds.Take(MaxListedLogIds));
      payload["logCount"] = logIds.Count;
    }

    if (applied.PersonIds is { } personIds)
    {
      payload["personIds"] = Strings(personIds);
    }

    return payload;
  }

  private static string CauseName(LibraryChangeCause cause) => cause switch
  {
    LibraryChangeCause.Import => "import",
    LibraryChangeCause.Sweep => "sweep",
    _ => "write",
  };

  private sealed record IntentChangeSetRead(string ChangeSetId, string Command, IReadOnlyList<string> Derivations, string? TraceId, IReadOnlyList<string> MinnexItemIds, IReadOnlyList<string> PersonIds, IReadOnlyList<string> LogIds);

  /// <summary>Where the library records stood: the highest ordinal, the minnex item rows and the intent change log.</summary>
  private sealed record LibraryMarks(long MaxOrdinal, long ItemRows, long IntentCursor);

  private sealed record FeedState(string Lineage, bool Clean, string Fingerprint, long MaxOrdinal, long ItemRows, long IntentCursor);
}

/// <summary>Merges the batches of facet sources that filled in parallel.</summary>
internal static class FacetBatches
{
  /// <summary>Adds everything <paramref name="source"/> holds to <paramref name="target"/>, in order.</summary>
  public static void MergeInto(FacetIndexBatch target, FacetIndexBatch source)
  {
    foreach (var definition in source.Definitions)
    {
      target.DefineDimension(definition);
    }

    foreach (var (dimension, specs) in source.NodeUpserts)
    {
      foreach (var spec in specs)
      {
        target.UpsertNode(dimension, spec);
      }
    }

    foreach (var (dimension, ids) in source.NodeRemovals)
    {
      foreach (var id in ids)
      {
        target.RemoveNode(dimension, id);
      }
    }

    foreach (var (dimension, ids) in source.NodeRemovalsIfPresent)
    {
      foreach (var id in ids)
      {
        target.RemoveNodeIfPresent(dimension, id);
      }
    }

    foreach (var (dimension, ids) in source.DefaultExclusions)
    {
      target.SetDefaultExclusions(dimension, ids);
    }

    foreach (var (dimension, leaves) in source.Leaves)
    {
      var start = 0;
      for (var entry = 0; entry < leaves.Ordinals.Count; entry++)
      {
        var end = leaves.Ends[entry];
        target.SetLeaves(leaves.Ordinals[entry], dimension, leaves.Ids.GetRange(start, end - start));
        start = end;
      }
    }

    foreach (var (ordinal, (sortKey, idOrder)) in source.CaptureOrders)
    {
      target.SetCaptureOrder(ordinal, sortKey, idOrder);
    }

    foreach (var (ordinal, (stackId, coverScore)) in source.Stacks)
    {
      target.SetStack(ordinal, stackId, coverScore);
    }

    foreach (var (ordinal, cells) in source.LevelStacks)
    {
      target.SetStackLevels(ordinal, cells);
    }
  }
}
