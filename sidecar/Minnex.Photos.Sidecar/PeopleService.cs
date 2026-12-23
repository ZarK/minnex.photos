using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A change of what the engine learned about faces and people: <c>people.changed</c> (engine
/// contract 3.7). <paramref name="MinnexItemIds"/> are the minnex items whose people changed.
/// </summary>
internal sealed record PeopleChangeNotice(long Version, string Cause, IReadOnlyCollection<string> MinnexItemIds, IReadOnlyCollection<string> PersonIds, int AutomaticNames);

/// <summary>The nearest-face lists a match pass stores, each with the embedding model of its learning set, and how to mark them stored.</summary>
internal sealed class NeighbourWrites
{
  private readonly IReadOnlyList<(int Row, long Change, long Ordinal, byte[] List, string Model)> lists;

  public NeighbourWrites(IReadOnlyList<(int Row, long Change, long Ordinal, byte[] List, string Model)> lists, FaceLibraryChanges changes)
  {
    this.lists = lists;
    Changes = changes;
  }

  public FaceLibraryChanges Changes { get; }

  public int Count => lists.Count;

  public IEnumerable<(int Row, long Change)> Rows => lists.Select(list => (list.Row, list.Change));

  public IEnumerable<(int Row, long Change)> RowsIn(int start, int count) =>
      lists.Skip(start).Take(count).Select(list => (list.Row, list.Change));

  /// <summary>Stores the lists of faces that are still current, on the caller's command.</summary>
  public void Apply(SqliteCommand command) => Apply(command, 0, lists.Count);

  /// <summary>Stores a slice of the lists of faces that are still current, on the caller's command.</summary>
  public void Apply(SqliteCommand command, int start, int count)
  {
    var end = Math.Min(lists.Count, start + count);
    for (var index = start; index < end; index++)
    {
      var (_, _, ordinal, list, model) = lists[index];
      FaceRecords.Execute(
          command,
          """
          INSERT INTO face_neighbors (face_ordinal, model, neighbors)
          SELECT $ordinal, $model, $neighbors WHERE EXISTS (SELECT 1 FROM faces WHERE ordinal = $ordinal AND state = 'current')
          ON CONFLICT (face_ordinal) DO UPDATE SET model = excluded.model, neighbors = excluded.neighbors;
          """,
          ("$ordinal", ordinal),
          ("$model", model),
          ("$neighbors", list));
    }
  }
}

/// <summary>
/// Face learning for the whole library, kept in memory: the <see cref="FaceLibrary"/> that the
/// match sweep keeps current, and the learning state (<see cref="PeopleGeneration"/>) that the
/// learn sweep builds and that the people queries read.
/// </summary>
/// <remarks>
/// The service follows the intent change feed. A face answer, a rejection, a kept-apart pair, a
/// drawn face, a person's record or the automatic naming setting is applied at once
/// (<see cref="FaceLearningSession.Relearn(IReadOnlyCollection{int})"/>) before any people query
/// reads, so a query always sees the answers written before it. Unknown groups are formed again,
/// and automatic naming runs, once no answer has come for 1.5 seconds. What changed is written to
/// the derived face tables in the background, and published as library changes and
/// <c>people.changed</c>. The sweeps write their results through the engine writer.
/// </remarks>
internal sealed class PeopleService : IDisposable
{
  /// <summary>How long answers must pause before unknown groups are formed again (05 3.13).</summary>
  public static readonly TimeSpan RegroupPause = TimeSpan.FromSeconds(1.5);

  private static readonly TimeSpan WorkerInterval = TimeSpan.FromMilliseconds(250);

  /// <summary>How long a read waits to apply answers before it reads the state as it is; the worker applies them soon after.</summary>
  private static readonly TimeSpan CatchUpWait = TimeSpan.FromMilliseconds(50);

  /// <summary>How often, at most, what the queries keep is worked out ahead after the state changed.</summary>
  private static readonly TimeSpan WarmInterval = TimeSpan.FromMilliseconds(500);

  /// <summary>How many rows one background write transaction holds before it lets other writers in.</summary>
  private const int WriteChunk = 2_000;

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly object libraryGate = new();
  private readonly object loadGate = new();
  private readonly SemaphoreSlim learnGate = new(1, 1);
  private readonly ReaderWriterLockSlim stateLock = new(LockRecursionPolicy.SupportsRecursion);
  private readonly OrdinalTable items = new();
  private readonly OrdinalTable persons = new();
  private readonly AutoResetEvent wake = new(false);
  private readonly object checkedGate = new();
  private readonly object forgetGate = new();
  private readonly HashSet<string> pendingForget = new(StringComparer.Ordinal);
  private readonly HashSet<string> forgottenForRebuild = new(StringComparer.Ordinal);
  private readonly HashSet<string> forgottenToPublish = new(StringComparer.Ordinal);
  private readonly CancellationTokenSource stop = new();
  private readonly Thread worker;
  private FaceLibrary? library;
  private PeopleBaseline? baseline;
  private PeopleGeneration? current;
  private long version;
  private long lastAnswerTicks;
  private long lastWarmTicks;
  private volatile bool warmPending;
  private volatile bool regroupPending;
  private volatile bool writesPending;
  private volatile bool rebuildPending;
  private bool namesFilled;
  private bool namesSwept;
  private volatile Exception? loadError;
  private int libraryLoadCount;
  private int learnCount;

  // The persons whose automatic names the current state checked while a new state was being learned.
  private HashSet<int>? namesCheckedDuringLearn;

  // The persons whose automatic names a check forgot and whose writes have not committed since: the stored names
  // may still hold names the check took back, so a new state that reads them checks these persons too.
  private readonly HashSet<int> namesCheckedUnwritten = [];

  public PeopleService(string databasePath, ILibraryChangeSink? changeSink = null, Func<DateTimeOffset>? utcNow = null, bool startWorker = true)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    ChangeSink = changeSink;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    worker = new Thread(Work) { IsBackground = true, Name = "minnex-people" };
    if (startWorker)
    {
      worker.Start();
    }
  }

  /// <summary>Where the minnex items whose people changed are published; the engine's one sink, set once the application is built.</summary>
  public ILibraryChangeSink? ChangeSink { get; set; }

  /// <summary>
  /// Where the persons that names in files call for are created, as the engine; without it such names
  /// wait for a person of that name.
  /// </summary>
  public IntentService? Intent { get; set; }

  /// <summary>Raised after a change of what the engine learned was written.</summary>
  public event Action<PeopleChangeNotice>? Changed;

  /// <summary>
  /// Works out ahead what the people queries keep, after the learning state changed; run by the worker, at most
  /// every half second, so the first read after an answer does not pay for it.
  /// </summary>
  public Action? Warming { get; set; }

  public string EmbeddingModel => DetectFacesStageExecutor.EmbeddingModelId;

  /// <summary>The version of the learning state; every change raises it.</summary>
  public long Version => Interlocked.Read(ref version);

  /// <summary>Whether the library is open and learned; until then people queries wait for it.</summary>
  public bool Loaded => current is not null;

  /// <summary>Loads the library and learns, once; later calls return at once.</summary>
  public void EnsureLoaded()
  {
    if (current is not null)
    {
      return;
    }

    lock (loadGate)
    {
      if (current is not null)
      {
        return;
      }

      var watch = Stopwatch.StartNew();
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var loaded = FaceLibrary.Load(connection, EmbeddingModel);
      Interlocked.Increment(ref libraryLoadCount);
      LibraryLoadTime = watch.Elapsed;
      lock (libraryGate)
      {
        library = loaded;
      }

      baseline = PeopleBaseline.Load(connection, EmbeddingModel);
      var generation = Learn(connection);
      lock (checkedGate)
      {
        namesCheckedDuringLearn = null;
      }

      LibraryLoaded?.Invoke();

      stateLock.EnterWriteLock();
      try
      {
        CatchUp(generation, connection);
        current = generation;
        Bump();
      }
      finally
      {
        stateLock.ExitWriteLock();
      }

      writesPending = true;
      wake.Set();
      LoadTime = watch.Elapsed;
    }
  }

  /// <summary>How long the last load took, learning included, for measurements.</summary>
  public TimeSpan LoadTime { get; private set; }

  /// <summary>How long the last load took to open the faces and their nearest faces, before learning.</summary>
  public TimeSpan LibraryLoadTime { get; private set; }

  /// <summary>
  /// Runs a read over the current learning state, after applying every intent change written
  /// before it. Reads run beside each other and never beside an answer being applied. When reads
  /// already running keep the answers from being applied for a moment, the read sees the state as it
  /// is (its version says which) and the worker applies them.
  /// </summary>
  public T Read<T>(Func<PeopleGeneration, T> read)
  {
    EnsureLoaded();
    CatchUp();
    stateLock.EnterReadLock();
    try
    {
      return read(current!);
    }
    finally
    {
      stateLock.ExitReadLock();
    }
  }

  /// <summary>
  /// The match sweep's pass: brings the faces of the minnex items up to date in the library and
  /// returns the nearest-face lists to store.
  /// </summary>
  public NeighbourWrites Match(IReadOnlyCollection<string> minnexItemIds)
  {
    EnsureLoaded();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    lock (libraryGate)
    {
      var changes = library!.Reconcile(connection, minnexItemIds);
      return new NeighbourWrites(library.ListsToStore(), changes);
    }
  }

  /// <summary>Marks nearest-face lists stored once their write committed.</summary>
  public void MatchStored(NeighbourWrites writes)
  {
    lock (libraryGate)
    {
      library?.Stored(writes.Rows);
    }
  }

  /// <summary>
  /// Queues minnex item ids whose faces left the library (or changed on a photo that stays) and wakes
  /// the people worker to reconcile them out of the in-memory face library, rebuild the learning state,
  /// and publish <c>people.changed</c>. Returns at once without waiting for the worker or a load.
  /// </summary>
  public void ForgetRemoved(IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var added = false;
    lock (forgetGate)
    {
      foreach (var id in minnexItemIds)
      {
        if (!string.IsNullOrWhiteSpace(id))
        {
          added |= pendingForget.Add(id);
        }
      }
    }

    if (added)
    {
      WakeWorker();
    }
  }

  /// <summary>
  /// The learn sweep's pass: learns from the whole library again (suggestions, set-asides, unknown
  /// groups, automatic names, twins and fits), makes it the current state and returns the writes
  /// that bring the derived tables to it.
  /// </summary>
  public PeopleWrites LearnPass(CancellationToken cancellationToken)
  {
    EnsureLoaded();
    learnGate.Wait(cancellationToken);
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var generation = Learn(connection);
      LearnPassBuilt?.Invoke();
      Swap(generation, connection);
      return Writes(generation);
    }
    finally
    {
      learnGate.Release();
      if (rebuildPending)
      {
        WakeWorker();
      }
    }
  }

  /// <summary>
  /// Takes the first <paramref name="count"/> of a sweep's writes, committed, into the baseline and
  /// publishes what changed. Writes the sweep left out follow in the background, in short
  /// transactions of their own; so do rows that answers changed, or the background wrote, while the
  /// sweep's writes waited for the writer, since the sweep's values of them are older.
  /// </summary>
  public void Committed(PeopleWrites writes, string cause, int count)
  {
    var clean = writes.Committed(baseline!, 0, count);
    if (count < writes.Count || !clean || writes.StateVersion != Version)
    {
      writesPending = true;
      wake.Set();
    }

    Publish(writes, cause);
  }

  /// <summary>
  /// Applies the intent changes written since the current state last read intent: answers,
  /// rejections, kept-apart pairs, drawn faces, persons and the automatic naming setting.
  /// </summary>
  public void CatchUp()
  {
    var generation = current;
    if (generation is null)
    {
      return;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (PeopleInputs.ReadIntentCursor(connection) <= generation.IntentCursor)
    {
      return;
    }

    // A writer waiting for the lock holds back every new read, so a read waits only a moment.
    if (!stateLock.TryEnterWriteLock(CatchUpWait))
    {
      wake.Set();
      return;
    }

    try
    {
      if (ReferenceEquals(generation, current))
      {
        CatchUp(generation, connection);
      }
    }
    finally
    {
      stateLock.ExitWriteLock();
    }
  }

  public void Dispose()
  {
    stop.Cancel();
    wake.Set();
    if (worker.IsAlive && !worker.Join(TimeSpan.FromSeconds(5)))
    {
      // The worker is still in a load or a write and stops after it; it keeps what it uses, and
      // as a background thread it ends with the process.
      return;
    }

    wake.Dispose();
    stop.Dispose();
    stateLock.Dispose();
    learnGate.Dispose();
  }

  /// <summary>
  /// Runs what the background owes now: the load, reading the names in the files stored before they
  /// were kept (a batch at a time, then a new learning state), forming groups again after a pause in
  /// the answers, a new learning state when an answer needs one, and the writes of what changed.
  /// </summary>
  public void RunPending()
  {
    EnsureLoaded();
    ForgetPending();
    CatchUp();
    if (!namesFilled)
    {
      var (done, read) = EmbeddedNameSweep.FillNext(databasePath);
      namesSwept |= read > 0;
      namesFilled = done;
      if (done && namesSwept)
      {
        rebuildPending = true;
      }
      else if (!done)
      {
        wake.Set();
      }
    }

    if (rebuildPending)
    {
      Rebuild();
    }

    if (regroupPending && Stopwatch.GetTimestamp() - Interlocked.Read(ref lastAnswerTicks) >= RegroupPause.TotalSeconds * Stopwatch.Frequency)
    {
      Regroup();
    }

    if (writesPending)
    {
      WritePending();
    }

    if (warmPending && Warming is { } warm && Stopwatch.GetElapsedTime(Interlocked.Read(ref lastWarmTicks)) >= WarmInterval)
    {
      warmPending = false;
      Interlocked.Exchange(ref lastWarmTicks, Stopwatch.GetTimestamp());
      warm();
    }

    var moreToForget = false;
    lock (forgetGate)
    {
      moreToForget = pendingForget.Count > 0;
    }

    if (moreToForget)
    {
      WakeWorker();
    }
  }

  private void WakeWorker()
  {
    if (stop.IsCancellationRequested)
    {
      return;
    }

    try
    {
      wake.Set();
    }
    catch (ObjectDisposedException)
    {
    }
  }

  /// <summary>Whether answers wait for groups to be formed again.</summary>
  public bool RegroupPending => regroupPending;

  /// <summary>How many times <see cref="FaceLibrary.Load"/> ran in this service.</summary>
  internal int LibraryLoadCount => Volatile.Read(ref libraryLoadCount);

  /// <summary>How many full learns ran in this service.</summary>
  internal int LearnCount => Volatile.Read(ref learnCount);

  /// <summary>The face library row number of a face, or null when it is not in the loaded library.</summary>
  internal int? LibraryRowOf(string faceId)
  {
    lock (libraryGate)
    {
      return library is not null && library.TryGetRow(faceId, out var row) ? row : null;
    }
  }

  /// <summary>Whether the loaded face library holds any non-removed face with this id.</summary>
  internal bool LibraryHasFace(string faceId) => LibraryRowOf(faceId) is not null;

  /// <summary>
  /// Runs in the background pass that forms the groups again, after the groups are formed and before the automatic
  /// names are found, with no lock held: an answer given here overtakes the pass.
  /// </summary>
  internal Action? Regrouped { get; set; }

  /// <summary>Runs during <see cref="EnsureLoaded"/> after <see cref="FaceLibrary.Load"/> and learning, before the state is set.</summary>
  internal Action? LibraryLoaded { get; set; }

  /// <summary>Runs during <see cref="LearnPass"/> after its state is built and before it swaps in.</summary>
  internal Action? LearnPassBuilt { get; set; }

  private void Work()
  {
    while (!stop.IsCancellationRequested)
    {
      wake.WaitOne(WorkerInterval);
      if (stop.IsCancellationRequested)
      {
        return;
      }

      try
      {
        RunPending();
        loadError = null;
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        // The next round tries again; a library that cannot be read shows in the people queries.
        if (loadError?.Message != ex.Message)
        {
          Console.Error.WriteLine($"People learning failed: {ex}");
        }

        loadError = ex;
      }
    }
  }

  /// <summary>
  /// Builds a learning state and learns from scratch, calibrating again when the reference faces changed
  /// enough. Names in files that no person stands for get a person first.
  /// </summary>
  private PeopleGeneration Learn(SqliteConnection connection)
  {
    Interlocked.Increment(ref learnCount);
    HashSet<int> stale;
    lock (checkedGate)
    {
      namesCheckedDuringLearn = new HashSet<int>();
      stale = [.. namesCheckedUnwritten];
    }

    var embedded = EmbeddedPersonNames.ReadItems(connection);
    CreateNamedPersons(connection, embedded);
    var stored = PeopleInputs.ReadCalibration(connection, EmbeddingModel);
    var calibration = stored?.Result ?? FaceCalibrationResult.FromLink(FaceCalibrationResult.DefaultLink);
    var generation = PeopleGeneration.Build(connection, library!, libraryGate, items, persons, calibration, embedded);
    var session = generation.Session;
    var references = new List<int>();
    var referencePersons = new List<int>();
    for (var row = 0; row < session.Owner.Length; row++)
    {
      // The calibration is the face model's: only reference faces of people count.
      if (session.IsReference(row) && session.Faces.SetOf(row) == FaceSetKind.Person)
      {
        references.Add(row);
        referencePersons.Add(session.Owner[row]);
      }
    }

    var storedReferences = stored?.ReferenceFaces ?? 0;
    if (references.Count > 0 && (stored is null || Math.Abs(references.Count - storedReferences) >= Math.Max(20, storedReferences / 10)))
    {
      var computed = FaceCalibration.Compute(session.Faces, references.ToArray(), referencePersons.ToArray());
      CalibrationReferences = references.Count;
      if (computed.Link != calibration.Link)
      {
        generation = PeopleGeneration.Build(connection, library!, libraryGate, items, persons, computed, embedded);
      }

      PendingCalibration = computed;
    }

    // The stored names this state read may still hold names a check took back: the persons checked before the
    // learn started whose writes had not committed, and those checked since. The learn checks them again; persons
    // checked from here on are handed over when the state takes over (see CarryNamesToCheck).
    lock (checkedGate)
    {
      stale.UnionWith(namesCheckedDuringLearn ?? []);
      namesCheckedDuringLearn = new HashSet<int>();
    }

    generation.Session.CheckNamesOf(stale);
    generation.Session.Learn();
    generation.FindTwins();
    generation.UpdateFits();
    return generation;
  }

  /// <summary>
  /// Creates a person, as the engine (<c>created_by = embedded_name</c>), for each name in files that no
  /// person's name, other name or name found in files stands for. Each is one change set in the
  /// person's history. A name that only pet regions (Apple Photos or XMP) carry makes a pet instead, the pet
  /// takes the species of most faces its name regions cover while only the engine set it (<see cref="NamedPetSpecies"/>),
  /// and the photos that name it are associated with the pet (one change set per pet) unless removed manually.
  /// </summary>
  private void CreateNamedPersons(SqliteConnection connection, IReadOnlyDictionary<string, EmbeddedItemNames> embedded)
  {
    if (Intent is not { } intent)
    {
      return;
    }

    var byName = EmbeddedPersonNames.PersonsByName(connection, PeopleInputs.ReadPersons(connection));
    foreach (var name in EmbeddedPersonNames.Unknown(embedded.Values, byName))
    {
      intent.Execute(new IntentCommandRequest(
          "people.create",
          Array.Empty<string>(),
          System.Text.Json.JsonSerializer.SerializeToElement(new { name }),
          IntentSurface.Engine,
          Origin: IntentActor.Engine));
    }

    var pets = EmbeddedPersonNames.UnknownPets(embedded.Values, byName);
    foreach (var name in pets)
    {
      intent.Execute(new IntentCommandRequest(
          "pets.create",
          Array.Empty<string>(),
          System.Text.Json.JsonSerializer.SerializeToElement(new { name }),
          IntentSurface.Engine,
          Origin: IntentActor.Engine));
    }

    NamedPetSpecies.Update(connection, intent, embedded, AnimalFacesOf);
    PutPhotosWithNamedPets(connection, intent, embedded);
  }

  /// <summary>The current detected animal faces of these minnex items, by minnex item id.</summary>
  private IReadOnlyDictionary<string, List<DetectedAnimalFace>> AnimalFacesOf(IReadOnlySet<string> minnexItemIds)
  {
    var faces = new Dictionary<string, List<DetectedAnimalFace>>(StringComparer.Ordinal);
    lock (libraryGate)
    {
      foreach (var entry in library?.Rows ?? [])
      {
        if (!entry.Removed && FaceSets.SpeciesOf((FaceSetKind)entry.Set) is { } species && minnexItemIds.Contains(entry.MinnexItemId))
        {
          var list = faces.TryGetValue(entry.MinnexItemId, out var found) ? found : faces[entry.MinnexItemId] = [];
          list.Add(new DetectedAnimalFace(entry.Box[0], entry.Box[1], entry.Box[2], entry.Box[3], species));
        }
      }
    }

    return faces;
  }

  /// <summary>
  /// Associates each photo whose Apple Photos or XMP metadata has a pet region with that pet, as the engine,
  /// unless it is with the pet already or was associated with it before: a photo removed manually stays removed.
  /// </summary>
  private static void PutPhotosWithNamedPets(SqliteConnection connection, IntentService intent, IReadOnlyDictionary<string, EmbeddedItemNames> embedded)
  {
    if (embedded.Count == 0)
    {
      return;
    }

    var persons = PeopleInputs.ReadPersons(connection);
    var byName = EmbeddedPersonNames.PersonsByName(connection, persons);
    var photos = EmbeddedPersonNames.PetItems(embedded, byName, id => persons.TryGetValue(id, out var person) && person.IsPet && person.Exists);
    if (photos.Count == 0)
    {
      return;
    }
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (SELECT 1 FROM pet_photo_members WHERE pet_id = $pet AND minnex_item_id = $item)
            OR EXISTS (SELECT 1 FROM intent_changes WHERE target_kind = 'person' AND target_id = $pet AND target_id2 = $item AND field = 'photo');
        """;
    var petParameter = command.Parameters.Add("$pet", Microsoft.Data.Sqlite.SqliteType.Text);
    var itemParameter = command.Parameters.Add("$item", Microsoft.Data.Sqlite.SqliteType.Text);
    foreach (var (petId, itemIds) in photos)
    {
      var wanted = new List<string>();
      foreach (var itemId in itemIds)
      {
        petParameter.Value = petId;
        itemParameter.Value = itemId;
        if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
        {
          wanted.Add(itemId);
        }
      }

      if (wanted.Count > 0)
      {
        intent.Execute(new IntentCommandRequest(
            "pets.addPhotos",
            wanted,
            System.Text.Json.JsonSerializer.SerializeToElement(new { petId }),
            IntentSurface.Engine,
            Origin: IntentActor.Engine));
      }
    }
  }

  /// <summary>A calibration computed but not written yet, and the reference faces it came from.</summary>
  private FaceCalibrationResult? PendingCalibration { get; set; }

  private int CalibrationReferences { get; set; }

  private void Swap(PeopleGeneration generation, SqliteConnection connection)
  {
    stateLock.EnterWriteLock();
    try
    {
      CatchUp(generation, connection);
      if (current is { } previous)
      {
        CarryNamesToCheck(previous.Session, generation.Session);
      }

      current = generation;
      Bump();
    }
    finally
    {
      stateLock.ExitWriteLock();
    }
  }

  /// <summary>
  /// Hands the new state the persons whose automatic names need checking: the new state read the stored names, which
  /// may still hold names given with references these persons lost. They are the persons the old state had still to
  /// check, those it checked while the new state was learned, and those with fewer reference faces in the new state
  /// than in the old one (a change the old state had not caught up with). Call it under the write lock.
  /// </summary>
  private void CarryNamesToCheck(FaceLearningSession previous, FaceLearningSession next)
  {
    next.CheckNamesOf(previous.PersonsToCheck);
    lock (checkedGate)
    {
      if (namesCheckedDuringLearn is { } during)
      {
        next.CheckNamesOf(during);
      }

      namesCheckedDuringLearn = null;
    }

    var count = Math.Min(previous.Persons.Count, next.Persons.Count);
    for (var person = 0; person < count; person++)
    {
      if (next.Averages.ReferenceCount(person) < previous.Averages.ReferenceCount(person))
      {
        next.CheckNamesOf([person]);
      }
    }

    if (next.PersonsToCheck.Count > 0)
    {
      regroupPending = true;
    }
  }

  /// <summary>
  /// Records persons whose names the current state checked, for a new state being learned beside it, and until the
  /// writes that follow the check have committed.
  /// </summary>
  private void NoteNamesChecked(IReadOnlyList<int> checkedPersons)
  {
    if (checkedPersons.Count == 0)
    {
      return;
    }

    lock (checkedGate)
    {
      namesCheckedDuringLearn?.UnionWith(checkedPersons);
      namesCheckedUnwritten.UnionWith(checkedPersons);
    }
  }

  /// <summary>
  /// Reconciles minnex items queued by <see cref="ForgetRemoved"/> out of the loaded face library in
  /// bounded chunks, writes any changed nearest-face lists in their own write turns, and schedules a
  /// rebuild that publishes <c>people.changed</c> with the forgotten ids.
  /// </summary>
  private void ForgetPending()
  {
    string[] toForget;
    lock (loadGate)
    {
      if (library is null)
      {
        return;
      }

      lock (forgetGate)
      {
        if (pendingForget.Count == 0)
        {
          return;
        }

        toForget = pendingForget.ToArray();
        pendingForget.Clear();
      }
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    foreach (var chunk in toForget.Chunk(WriteChunk))
    {
      NeighbourWrites neighbourWrites;
      lock (libraryGate)
      {
        var changes = library!.Reconcile(connection, chunk);
        neighbourWrites = new NeighbourWrites(library.ListsToStore(), changes);
      }

      if (neighbourWrites.Count > 0)
      {
        for (var start = 0; start < neighbourWrites.Count; start += WriteChunk)
        {
          var count = Math.Min(WriteChunk, neighbourWrites.Count - start);
          using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Pipeline))
          using (var writeConnection = PipelineSqlite.OpenInteractiveWriter(databasePath))
          using (var transaction = writeConnection.BeginTransaction(deferred: false))
          using (var command = writeConnection.CreateCommand())
          {
            command.Transaction = transaction;
            neighbourWrites.Apply(command, start, count);
            transaction.Commit();
            PipelineSqlite.NoteCommit(writeConnection, databasePath);
          }

          lock (libraryGate)
          {
            library?.Stored(neighbourWrites.RowsIn(start, count));
          }

          PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
        }
      }
    }

    lock (forgetGate)
    {
      forgottenForRebuild.UnionWith(toForget);
    }

    rebuildPending = true;
  }

  private void Rebuild()
  {
    if (!learnGate.Wait(0))
    {
      return;
    }

    try
    {
      rebuildPending = false;
      string[] rebuiltForgotten;
      lock (forgetGate)
      {
        rebuiltForgotten = forgottenForRebuild.Count == 0 ? Array.Empty<string>() : forgottenForRebuild.ToArray();
        forgottenForRebuild.Clear();
      }

      using var connection = PipelineSqlite.OpenRead(databasePath);
      Swap(Learn(connection), connection);
      if (rebuiltForgotten.Length > 0)
      {
        lock (forgetGate)
        {
          forgottenToPublish.UnionWith(rebuiltForgotten);
        }
      }

      writesPending = true;
    }
    finally
    {
      learnGate.Release();
    }
  }

  /// <summary>
  /// Forms the unknown groups again and names automatically, unless a newer answer overtakes the pass. The names of
  /// persons who lost reference faces are forgotten first, so the pass names those faces again from the references
  /// the persons have now; the names that hold come back before anything is written. A pass that does not get to
  /// store its names puts the forgotten ones back and leaves the persons to the next pass, so no name is written as
  /// gone that was only waiting to be named again.
  /// </summary>
  private void Regroup()
  {
    var generation = current!;
    var session = generation.Session;
    ForgottenNames? forgotten = null;
    if (session.PersonsToCheck.Count > 0)
    {
      stateLock.EnterWriteLock();
      try
      {
        if (ReferenceEquals(generation, current))
        {
          forgotten = session.ForgetNamesToCheck();
          NoteNamesChecked(forgotten.Persons);
          if (forgotten.Relearned is { } relearned)
          {
            generation.UpdateFits();
            generation.Touch(relearned.Faces);
            Bump();
          }
        }
      }
      finally
      {
        stateLock.ExitWriteLock();
      }
    }

    var stored = false;
    try
    {
      var pass = session.LearningPass;
      if (session.Regroup(pass) is null)
      {
        return;
      }

      Regrouped?.Invoke();
      IReadOnlyDictionary<int, AutomaticFaceName> found;
      stateLock.EnterReadLock();
      try
      {
        found = pass == session.LearningPass ? session.FindAutomaticNames(pass) : new Dictionary<int, AutomaticFaceName>();
      }
      finally
      {
        stateLock.ExitReadLock();
      }

      stateLock.EnterWriteLock();
      try
      {
        if (pass != session.LearningPass || !ReferenceEquals(generation, current))
        {
          return;
        }

        session.StoreAutomaticNames(found, pass);
        stored = true;
        generation.UpdateFits();
        generation.Touch(null);
        regroupPending = false;
        writesPending = true;
        Bump();
      }
      finally
      {
        stateLock.ExitWriteLock();
      }
    }
    finally
    {
      if (!stored && forgotten is { Persons.Count: > 0 })
      {
        RestoreNames(generation, forgotten);
      }
    }
  }

  /// <summary>
  /// Puts back the names a check forgot when its naming pass was overtaken, and has the persons checked again by the
  /// next pass. When a new state took over meanwhile, it read the stored names, which still hold these, and checks the
  /// persons itself.
  /// </summary>
  private void RestoreNames(PeopleGeneration generation, ForgottenNames forgotten)
  {
    stateLock.EnterWriteLock();
    try
    {
      if (ReferenceEquals(generation, current))
      {
        if (generation.Session.RestoreNames(forgotten) is { } relearned)
        {
          generation.UpdateFits();
          generation.Touch(relearned.Faces);
          Bump();
        }
      }
      else
      {
        current!.Session.CheckNamesOf(forgotten.Persons);
      }

      regroupPending = true;
    }
    finally
    {
      stateLock.ExitWriteLock();
    }
  }

  /// <summary>Writes what changed since the derived tables were last written, in short transactions, and publishes it.</summary>
  private void WritePending()
  {
    writesPending = false;

    // Checks run on this thread too, so every check noted here has stored its names or put them back.
    int[] checkedPersons;
    lock (checkedGate)
    {
      checkedPersons = [.. namesCheckedUnwritten];
    }

    string[] forgotten;
    lock (forgetGate)
    {
      forgotten = forgottenToPublish.Count == 0 ? Array.Empty<string>() : forgottenToPublish.ToArray();
      forgottenToPublish.Clear();
    }

    var writes = Writes(current!);
    if (writes.Count == 0)
    {
      NamesWritten(checkedPersons);
      if (forgotten.Length > 0)
      {
        Publish(writes, "write", forgotten);
      }

      return;
    }

    var clean = true;
    for (var start = 0; start < writes.Count; start += WriteChunk)
    {
      var count = Math.Min(WriteChunk, writes.Count - start);
      using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, count <= 200 ? WriteTurnPriority.Interactive : WriteTurnPriority.Pipeline))
      using (var connection = PipelineSqlite.OpenInteractiveWriter(databasePath))
      using (var transaction = connection.BeginTransaction(deferred: false))
      using (var command = connection.CreateCommand())
      {
        command.Transaction = transaction;
        writes.Apply(command, start, count);
        transaction.Commit();
        PipelineSqlite.NoteCommit(connection, databasePath);
      }

      if (!writes.Committed(baseline!, start, count))
      {
        // A sweep's write of the same rows committed beside this one: write them once more.
        writesPending = true;
        clean = false;
      }

      PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
    }

    if (clean)
    {
      NamesWritten(checkedPersons);
    }

    Publish(writes, "write", forgotten);
  }

  /// <summary>The stored names of these persons are the checked ones now.</summary>
  private void NamesWritten(int[] checkedPersons)
  {
    if (checkedPersons.Length == 0)
    {
      return;
    }

    lock (checkedGate)
    {
      namesCheckedUnwritten.ExceptWith(checkedPersons);
    }
  }

  private PeopleWrites Writes(PeopleGeneration generation)
  {
    var now = MinnexItems.FormatTimestamp(utcNow());
    lock (baseline!)
    {
      stateLock.EnterReadLock();
      try
      {
        var calibration = PendingCalibration;
        return PeopleWrites.Between(generation, baseline, calibration, calibration is null ? baseline.CalibrationReferences : CalibrationReferences, now, Version);
      }
      finally
      {
        stateLock.ExitReadLock();
      }
    }
  }

  private void Publish(PeopleWrites writes, string cause, IReadOnlyCollection<string>? forgotten = null)
  {
    var hasForgotten = forgotten is { Count: > 0 };
    if (writes.Count == 0 && !hasForgotten)
    {
      return;
    }

    IReadOnlyCollection<string> changedItems = !hasForgotten
        ? writes.ChangedItems
        : writes.ChangedItems.Count == 0
            ? forgotten!
            : writes.ChangedItems.Concat(forgotten!).Distinct(StringComparer.Ordinal).ToArray();
    if (changedItems.Count > 0)
    {
      ChangeSink?.Publish(new LibraryChange(changedItems.ToArray(), cause == "sweep" ? LibraryChangeCause.Sweep : LibraryChangeCause.Write, new[] { PersonFacetSource.DimensionKey, FaceAgeFacetSource.DimensionKey, PetFacetSource.DimensionKey, DetailsFacetSource.Detail }));
    }

    Changed?.Invoke(new PeopleChangeNotice(Version, cause, changedItems, writes.ChangedPersons, writes.AutomaticNamesAdded));
  }

  private void Bump()
  {
    Interlocked.Increment(ref version);
    warmPending = true;
  }

  /// <summary>
  /// Applies the intent changes after the state's cursor to it, under the write lock. Answers,
  /// rejections and kept-apart pairs change the intent state learning reads; drawn faces and their
  /// answers change the names of their minnex items; persons change their learning records; the
  /// setting switches automatic naming; a collage mark changes how the faces of its photo are learnt. Then the
  /// affected faces are learned again at once.
  /// </summary>
  private void CatchUp(PeopleGeneration generation, SqliteConnection connection)
  {
    var head = PeopleInputs.ReadIntentCursor(connection);
    if (head <= generation.IntentCursor)
    {
      return;
    }

    var keys = ChangedKeys(connection, generation.IntentCursor, head);
    generation.IntentCursor = head;
    if (keys.Count == 0)
    {
      return;
    }

    var session = generation.Session;
    var intents = session.Intents;
    var faces = new HashSet<int>();
    var namedItems = new HashSet<int>();
    var touched = new HashSet<int>();
    bool? naming = null;

    // Persons first, so answers that name a person created in the same changes find them.
    foreach (var personId in keys.Where(key => key.TargetKind == IntentTargetKind.Person).Select(key => key.TargetId).Distinct(StringComparer.Ordinal))
    {
      if (PeopleInputs.ReadPerson(connection, personId) is not { } record)
      {
        continue;
      }

      generation.PersonRecords[personId] = record;
      var ordinal = persons.OrdinalOf(personId);
      while (session.Persons.Count <= ordinal)
      {
        var added = generation.Person(session.Persons.Count);
        session.AddPerson(added?.Learning ?? new LearningPerson(false));
      }

      if (session.Persons[ordinal] != record.Learning)
      {
        touched.UnionWith(session.UpdatePerson(ordinal, record.Learning).Faces);
      }
    }

    foreach (var key in keys)
    {
      switch (key.TargetKind)
      {
        case IntentTargetKind.LibrarySetting when key.TargetId == IntentSettings.AutoNaming:
          naming = PeopleInputs.ReadAutomaticNaming(connection);
          break;
        case IntentTargetKind.FacePair when generation.RowOfFace.TryGetValue(key.TargetId, out var a) && key.TargetId2 is { } secondId && generation.RowOfFace.TryGetValue(secondId, out var b):
          if (PeopleInputs.Exists(connection, "SELECT 1 FROM face_pairs_apart WHERE face_a_id = $a AND face_b_id = $b;", ("$a", key.TargetId), ("$b", secondId)))
          {
            intents.KeepApart(a, b);
          }
          else
          {
            intents.RemoveKeptApart(a, b);
          }

          faces.Add(a);
          faces.Add(b);
          break;
        case IntentTargetKind.Face:
          ApplyFaceKey(generation, connection, key, faces, namedItems);
          break;
        case IntentTargetKind.Person when key.Field == "photo" && key.TargetId2 is { } photoId:
          // A photo put with a pet or taken out: the pet is in it, or no longer, and its one animal of the species is the
          // pet's reference face, or no longer.
          if (generation.ItemOrdinal(photoId) is var petItem and > 0 && petItem < generation.ItemCount)
          {
            generation.ReadPetPhotosOf(connection, petItem);
            namedItems.Add(petItem);
          }
          else
          {
            rebuildPending = true;
          }

          break;
        case IntentTargetKind.MinnexItem when key.Field is "collage" or "scan" or "scan_rejection" or "capture_time" && generation.ItemOrdinal(key.TargetId) is var item and > 0:
          if (PeopleInputs.ReadItemFacts(connection, new[] { key.TargetId }).TryGetValue(key.TargetId, out var updatedFact) && updatedFact.Active)
          {
            session.SetItemFacts(item, updatedFact.CaptureTime, updatedFact.CaptureSecond, updatedFact.Surface);
            foreach (var face in session.ItemFaces.FacesOf(item))
            {
              faces.Add(face);
            }
          }

          break;
      }
    }

    if (naming is { } on && on != intents.AutomaticNaming)
    {
      touched.UnionWith(session.SetAutomaticNaming(on).Faces);
    }

    foreach (var item in namedItems)
    {
      generation.Names[item] = generation.NamesOf(item, DrawnAnswers(connection, generation, item));
    }

    if (faces.Count > 0 || namedItems.Count > 0)
    {
      touched.UnionWith(session.Relearn(faces, namedItems).Faces);
    }

    generation.UpdateFits();
    generation.Touch(touched);
    Bump();
    Interlocked.Exchange(ref lastAnswerTicks, Stopwatch.GetTimestamp());
    regroupPending = true;
    writesPending = true;
  }

  private void ApplyFaceKey(PeopleGeneration generation, SqliteConnection connection, IntentKey key, HashSet<int> faces, HashSet<int> namedItems)
  {
    var intents = generation.Session.Intents;
    var detected = generation.RowOfFace.TryGetValue(key.TargetId, out var row);
    if (key.Field == "drawn")
    {
      MoveDrawnFace(generation, connection, key.TargetId, namedItems);
      return;
    }

    if (key.Field == "answer")
    {
      var answer = PeopleInputs.ReadAnswer(connection, key.TargetId);
      if (detected)
      {
        generation.ApplyAnswer(intents, row, answer);
        faces.Add(row);
      }

      // The answer of a drawn face names the person the face puts in its minnex item.
      foreach (var (item, drawn) in generation.DrawnFaces)
      {
        if (drawn.Any(face => face.FaceId == key.TargetId) && item < generation.ItemCount)
        {
          namedItems.Add(item);
        }
      }

      return;
    }

    if (key.FieldName == "rejection" && detected)
    {
      var person = generation.PersonOrdinal(key.FieldElement);
      if (person < 0)
      {
        return;
      }

      if (PeopleInputs.Exists(connection, "SELECT 1 FROM face_person_rejections WHERE face_id = $face AND person_id = $person;", ("$face", key.TargetId), ("$person", key.FieldElement)))
      {
        intents.Reject(row, person);
      }
      else
      {
        intents.RemoveRejection(row, person);
      }

      faces.Add(row);
    }
  }

  /// <summary>Moves a drawn face to where the database has it now: added, removed, or in another minnex item.</summary>
  private void MoveDrawnFace(PeopleGeneration generation, SqliteConnection connection, string faceId, HashSet<int> namedItems)
  {
    foreach (var (item, list) in generation.DrawnFaces)
    {
      if (list.RemoveAll(face => face.FaceId == faceId) > 0)
      {
        namedItems.Add(item);
      }
    }

    foreach (var face in PeopleInputs.ReadDrawnFaces(connection, faceId))
    {
      var item = items.OrdinalOf(face.MinnexItemId);
      if (item >= generation.ItemCount)
      {
        // A minnex item the state has no number for waits for the next state.
        rebuildPending = true;
        continue;
      }

      if (!generation.DrawnFaces.TryGetValue(item, out var list))
      {
        list = new List<DrawnFaceRow>();
        generation.DrawnFaces[item] = list;
      }

      list.Add(face);
      namedItems.Add(item);
    }

    namedItems.RemoveWhere(item => item >= generation.ItemCount);
  }

  private static Dictionary<string, FaceAnswerRow> DrawnAnswers(SqliteConnection connection, PeopleGeneration generation, int item)
  {
    var answers = new Dictionary<string, FaceAnswerRow>(StringComparer.Ordinal);
    foreach (var face in generation.DrawnFaces.GetValueOrDefault(item) ?? new List<DrawnFaceRow>())
    {
      if (PeopleInputs.ReadAnswer(connection, face.FaceId) is { } answer)
      {
        answers[face.FaceId] = answer;
      }
    }

    return answers;
  }

  /// <summary>The keys the change sets after a cursor changed, each once.</summary>
  private static List<IntentKey> ChangedKeys(SqliteConnection connection, long after, long upTo)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT DISTINCT c.target_kind, c.target_id, c.target_id2, c.field
        FROM intent_change_sets AS s
        JOIN intent_changes AS c ON c.change_set_id = s.id
        WHERE s.rowid > $after AND s.rowid <= $upTo
          AND (c.target_kind IN ('face', 'face_pair', 'person')
               OR (c.target_kind = 'minnex_item' AND c.field = 'collage')
               OR (c.target_kind = 'library_setting' AND c.target_id = $autoNaming));
        """;
    command.Parameters.AddWithValue("$after", after);
    command.Parameters.AddWithValue("$upTo", upTo);
    command.Parameters.AddWithValue("$autoNaming", IntentSettings.AutoNaming);
    var keys = new List<IntentKey>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(new IntentKey(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3)));
    }

    return keys;
  }

  public override string ToString() =>
      string.Create(CultureInfo.InvariantCulture, $"people learning version {Version}: {library}");
}
