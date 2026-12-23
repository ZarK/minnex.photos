using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The derivations each user intent change set queued, with the enrichment job that runs their
/// stages. A change set has one row once the dispatcher took it; the row is done when its job
/// ended or when nothing had to run.
/// </summary>
internal static class IntentDerivationSchema
{
  public static LibrarySchemaPart Part { get; } = new("intent_derivations", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS intent_derivation_runs (
        change_set_id TEXT PRIMARY KEY,
        cursor INTEGER NOT NULL,                      -- The change set's position in the change feed (intent_change_sets rowid)
        job_id TEXT,                                  -- The enrichment job that runs the stages; null when no stage runs
        state TEXT NOT NULL CHECK (state IN ('running', 'done')),
        report TEXT NOT NULL CHECK (json_valid(report)),  -- Each derivation with what runs it (intent.applied)
        queued_at TEXT NOT NULL,
        done_at TEXT
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_intent_derivation_runs_cursor ON intent_derivation_runs(cursor);",
    "CREATE INDEX IF NOT EXISTS idx_intent_derivation_runs_running ON intent_derivation_runs(job_id) WHERE state = 'running';",
  });
}

/// <summary>What one dispatch pass did.</summary>
internal sealed record IntentDerivationPass(int ChangeSets, IReadOnlyList<string> JobIds, int FinishedJobs);

/// <summary>
/// Follows the user intent change feed and brings derived data up to date (engine contract 2.1
/// rule 7, 4.1 step 4, 4.4). For the change sets that arrived, it maps each queued derivation to
/// the registered stages that compute it, in the order the plan lists them, and creates one
/// enrichment job per set of stages, seeded with the affected minnex items, at high priority. The
/// engine runs those stages with its own lanes and streaming; a stage's scope policy
/// (<c>selected-plus-neighbors</c> for the sweeps) takes in the neighbours. A change set without
/// minnex items (people records, homes, settings) seeds every active minnex item, but for a change of
/// place records (<see cref="PlaceChangeScope"/>): it seeds the photos within reach of the records it
/// changed. Derivations whose stage is not registered are reported as skipped. It publishes
/// <c>intent.applied</c> when it queued a change set, and the changed dimensions once the job ended.
/// </summary>
/// <remarks>
/// Change sets are taken in feed order. One that touches a minnex item an unfinished derivation
/// job still works on waits until that job ended, so an older job never writes over the values of
/// a newer write; the change sets that waited then run together in one job. A job over the whole
/// library (after a setting or a people record changed) holds no item back: a write to an item
/// then gets its own job at once, and the item's stages run in both.
/// <para>
/// Every job it makes says why in its parameters (<see cref="WorkParameter"/>): the work it belongs to and the
/// reasons (<see cref="EngineReason"/>) it runs for, one for each command and origin of its change sets, or the reason
/// of the engine's request. The phases of one change about the library, and the jobs made for one reason while an
/// earlier one of it has not ended, are one work, which the Activity shows as one line (<see cref="EngineWork"/>).
/// </para>
/// </remarks>
internal sealed class IntentDerivationDispatcher : IAsyncDisposable
{
  public const int ChangeSetsPerPass = 500;
  public const string JobParameter = "derivations";

  /// <summary>
  /// The job parameter that tells the work a job belongs to: <c>{ workId, wholeLibrary, marker, changedDays, reasons }</c>,
  /// where <c>wholeLibrary</c> says the job is a phase of a change about the whole library, <c>marker</c> that it is
  /// seeded with one minnex item that stands for the library, so its stages count no photos, and <c>changedDays</c> that it
  /// is seeded with the photos of the days whose captions read a change, which stand for their days
  /// (<see cref="Stories.SummarizeDaysStageExecutor.SeedsStandForTheirDays"/>).
  /// </summary>
  public const string WorkParameter = "work";

  /// <summary>
  /// The flag in a job's <see cref="JobParameter"/> that tells a job the engine made for its own request, not for a
  /// change the user made: a follow-up, whose steps run on the turns no other job waits for.
  /// </summary>
  public const string EngineParameter = "engine";

  private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(1);
  private static readonly TimeSpan RunningPoll = TimeSpan.FromMilliseconds(50);

  /// <summary>
  /// How long the engine's requests for a derivation gather before they become a job: a sweep asks in many small
  /// batches, and one job for all of them is far cheaper than a job for each.
  /// </summary>
  public static readonly TimeSpan EngineRequestGathering = TimeSpan.FromMilliseconds(300);

  /// <summary>
  /// How long requests that a running job's stage asks for batch by batch (<see cref="EngineDerivationRequests.AskingJobs"/>)
  /// gather at most while it runs: turning weather on or off asks for the days and trips of the photos it told in one job
  /// once it ended, and a job that looks the weather up for hours still has them made every few minutes.
  /// </summary>
  public static readonly TimeSpan AskingJobGathering = TimeSpan.FromMinutes(5);

  /// <summary>
  /// The derivations that run for the photos the change set's people are in, after the change set's own job ended
  /// (so the people are learnt again first), never for every photo of the library.
  /// </summary>
  private static readonly HashSet<string> PeopleFollowUps = new(StringComparer.Ordinal) { EngineDerivationRequests.PeopleStories, EngineDerivationRequests.HiddenPersonDays };

  private const string FollowUpReason = "Runs for the photos the people are in once the change is applied.";

  /// <summary>The command that changes a setting (<see cref="IntentSettings.Set"/>): its reason names the setting.</summary>
  private const string SettingsCommand = "settings.set";

  /// <summary>
  /// How long the feed gathers user changes after it made a job for some: a burst of edits becomes a job every so
  /// often, not a job for each edit. A single edit is taken at once.
  /// </summary>
  public static readonly TimeSpan IntentGathering = TimeSpan.FromMilliseconds(250);

  /// <summary>
  /// Stages that work over the whole library whatever they are seeded with: the first phase of a change about the
  /// library. In such a change the sensitivity assessment only brings every stored state to the settings, in one write.
  /// </summary>
  private static readonly HashSet<string> LibraryLearningStages = new(StringComparer.Ordinal) { "learn_people", "find_circles", "assess_sensitivity" };

  /// <summary>
  /// The stages that read who is in the photos: the trips, the days and the best photos. In a job that also learns the
  /// people they wait for it item by item, so they read who is in the photos after the change.
  /// </summary>
  private static readonly HashSet<string> PeopleReadingStages = new(StringComparer.Ordinal) { "find_trips", "summarize_days", "score_items" };

  /// <summary>
  /// The days and trips: the last phases of a change about the library, after the values of the items they read. The
  /// trips are found again where the homes changed (<see cref="Stories.FindTripsStageExecutor"/>), then the days whose
  /// captions read what changed are made again, in a job over their photos (<see cref="photosOfChangedDays"/>).
  /// </summary>
  private static readonly HashSet<string> LibraryStoryStages = new(StringComparer.Ordinal) { SummarizeDaysStage, FindTripsStage };

  private const string SummarizeDaysStage = "summarize_days";
  private const string FindTripsStage = "find_trips";

  /// <summary>Why a change of place records that names no photo finds no trip again.</summary>
  private const string TripsReadNoWhosePlace = "The trips never read whose place a photo was taken at; only the user's own homes and the places that name photos change them.";

  private readonly string databasePath;
  private readonly IntentService intent;
  private readonly PipelineJobCreationService jobs;
  private readonly IStageRegistry registry;
  private readonly IStageAvailabilityProvider? availability;
  private readonly Action wakeScheduler;
  private readonly ILibraryChangeSink? sink;
  private readonly EngineDerivationRequests? engineRequests;

  /// <summary>
  /// The photos on the days whose captions read what changed in the library since they were made
  /// (<see cref="Stories.SummarizeDaysStageExecutor.PhotosOfChangedDays"/>), or null when much of the library is to be made
  /// again: what the days of a change about the library are made from. Without it they are made from one minnex item that
  /// stands for the library.
  /// </summary>
  private readonly Func<IReadOnlyList<string>?>? photosOfChangedDays;
  private readonly Func<bool>? isAllPaused;

  private readonly Func<DateTimeOffset> utcNow;
  private readonly object passLock = new();
  private readonly SemaphoreSlim signal = new(0, 1);
  private readonly CancellationTokenSource stop = new();
  private volatile bool resetPaused;
  private readonly Dictionary<string, OpenJob> openJobs = new(StringComparer.Ordinal);
  private readonly ImportFollowUpHolds importHolds = new();

  // The keys of pending requests whose photos an import held back until it ended: they are taken on the next pass.
  private readonly HashSet<string> releasedKeys = new(StringComparer.Ordinal);

  // By the key of the pending requests: their derivation and reason.
  private readonly Dictionary<string, DateTimeOffset> engineRequestsSince = new(StringComparer.Ordinal);
  private readonly Dictionary<string, string> lastEngineJobs = new(StringComparer.Ordinal);
  private long? cursor;
  private long announcedUpTo;
  private Task? loop;
  private bool madeIntentJob;

  // A look-up of the photos the follow-ups name failed: the next pass looks up all of them.
  private bool lookUpAll;

  public IntentDerivationDispatcher(
      string databasePath,
      IntentService intent,
      PipelineJobCreationService jobs,
      IStageRegistry registry,
      Action wakeScheduler,
      ILibraryChangeSink? sink = null,
      IStageAvailabilityProvider? availability = null,
      Func<DateTimeOffset>? utcNow = null,
      EngineDerivationRequests? engineRequests = null,
      Func<IReadOnlyList<string>?>? photosOfChangedDays = null,
      Func<bool>? isAllPaused = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.intent = intent ?? throw new ArgumentNullException(nameof(intent));
    this.jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
    this.wakeScheduler = wakeScheduler ?? throw new ArgumentNullException(nameof(wakeScheduler));
    this.sink = sink;
    this.availability = availability;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.engineRequests = engineRequests;
    this.photosOfChangedDays = photosOfChangedDays;
    this.isAllPaused = isAllPaused;
    if (engineRequests is not null)
    {
      engineRequests.Requested += Notify;
    }
  }

  /// <summary>Errors of background passes; a pass that fails is tried again on the next signal.</summary>
  public event Action<Exception>? PassFailed;

  /// <summary>Starts following the change feed on a background task.</summary>
  public void Start()
  {
    loop ??= Task.Run(async () =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      await LoopAsync(stop.Token).ConfigureAwait(false);
    });
  }

  /// <summary>Asks for a pass now: a change set was committed.</summary>
  public void Notify()
  {
    try
    {
      if (signal.CurrentCount == 0)
      {
        signal.Release();
      }
    }
    catch (SemaphoreFullException)
    {
      // A pass is already requested.
    }
  }

  public async Task StopAsync()
  {
    stop.Cancel();
    if (loop is not null)
    {
      try
      {
        await loop.ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
      }
    }
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync().ConfigureAwait(false);
    stop.Dispose();
    signal.Dispose();
  }

  /// <summary>
  /// One pass: ends the rows of derivation jobs that ended and publishes what changed, then
  /// dispatches the change sets that arrived since the last pass.
  /// </summary>
  /// <summary>Pauses derivation passes and clears cached cursor state during a library reset.</summary>
  public void PauseForReset()
  {
    lock (passLock)
    {
      resetPaused = true;
      cursor = null;
    }
  }

  /// <summary>Resumes derivation passes after a library reset completed.</summary>
  public void ResumeAfterReset()
  {
    lock (passLock)
    {
      resetPaused = false;
      cursor = null;
    }

    Notify();
  }

  public IntentDerivationPass RunPass()
  {
    lock (passLock)
    {
      if (resetPaused)
      {
        return new IntentDerivationPass(0, Array.Empty<string>(), 0);
      }

      cursor ??= Recover();
      var finished = FinishEndedJobs();
      if (isAllPaused?.Invoke() == true)
      {
        return new IntentDerivationPass(0, Array.Empty<string>(), finished);
      }

      var (changeSets, jobIds) = DispatchArrived();
      var engineJobIds = DispatchEngineRequests();
      return new IntentDerivationPass(changeSets, engineJobIds.Count == 0 ? jobIds : jobIds.Concat(engineJobIds).ToArray(), finished);
    }
  }

  private async Task LoopAsync(CancellationToken token)
  {
    while (!token.IsCancellationRequested)
    {
      try
      {
        RunPass();
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        PassFailed?.Invoke(ex);
      }

      bool gather;
      lock (passLock)
      {
        gather = madeIntentJob;
        madeIntentJob = false;
      }

      if (gather)
      {
        // The changes that arrive meanwhile run together in the next job.
        await Task.Delay(IntentGathering, token).ConfigureAwait(false);
        continue;
      }

      bool anyOpen;
      lock (passLock)
      {
        anyOpen = openJobs.Count > 0 || engineRequests?.AnyPending == true;
      }

      await signal.WaitAsync(anyOpen ? RunningPoll : IdlePoll, token).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// Reads the open derivation jobs and the feed position after a restart, and the engine's requests the library
  /// kept: those still waiting are pending again, and the jobs that run the others are followed to their end.
  /// </summary>
  private long Recover()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT r.job_id, r.change_set_id, r.report, s.command, s.origin, json_extract(j.job_params, '$.work')
        FROM intent_derivation_runs AS r
        JOIN intent_change_sets AS s ON s.id = r.change_set_id
        LEFT JOIN jobs AS j ON j.id = r.job_id
        WHERE r.state = 'running' AND r.job_id IS NOT NULL;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var jobId = reader.GetString(0);
        if (!openJobs.TryGetValue(jobId, out var open))
        {
          var (workId, reasons, _) = ReadWork(reader.IsDBNull(5) ? null : reader.GetString(5));
          open = new OpenJob(jobId, LibraryChangeCause.Write, workId, reasons);
          openJobs[jobId] = open;
        }

        var changeSetId = reader.GetString(1);
        open.ChangeSetIds.Add(changeSetId);
        var report = JsonNode.Parse(reader.GetString(2))!.AsObject();
        var personIds = ReadStrings(report["personIds"]);
        open.Add(ReadStrings(report["minnexItemIds"]), report["wholeLibrary"]?.GetValue<bool>() == true, ReadStrings(report["dimensions"]));
        var reason = EngineReason.ForChanges(reader.GetString(3), reader.GetString(4), new[] { changeSetId }, personIds, null);
        open.AddFollowUps(ReadStrings(report["followUps"]), ReadStrings(report["minnexItemIds"]), personIds, reason);
        if (open.Phases.Count == 0)
        {
          open.Phases.AddRange(ReadPhases(report["phases"]));
        }
      }
    }

    if (engineRequests?.Restore() is { Count: > 0 } taken)
    {
      command.CommandText = "SELECT id, json_extract(job_params, '$.work') FROM jobs WHERE id IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(taken.Select(request => request.JobId).Distinct(StringComparer.Ordinal)));
      var works = new Dictionary<string, string?>(StringComparer.Ordinal);
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          works[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
      }

      command.Parameters.Clear();
      foreach (var (jobId, key, reason, minnexItemIds) in taken)
      {
        var (workId, reasons, wholeLibrary) = ReadWork(works.GetValueOrDefault(jobId));
        if (!openJobs.TryGetValue(jobId, out var open))
        {
          // A job that is gone ends on the first pass, which lets its requests go.
          open = new OpenJob(jobId, LibraryChangeCause.Sweep, workId, reasons.Count > 0 ? reasons : new[] { reason });
          openJobs[jobId] = open;
        }

        // A job about the whole library publishes the whole library when it ended, as before the stop.
        open.Add(minnexItemIds, wholeLibrary, Array.Empty<string>());

        // Later requests of the same derivation and reason gather until it ended, as before the stop.
        lastEngineJobs[key] = jobId;
      }
    }

    // Every change set before the first one without a row was dispatched.
    command.CommandText = """
        SELECT COALESCE((
            SELECT MIN(s.rowid) - 1 FROM intent_change_sets AS s
            WHERE s.rowid > COALESCE((SELECT MIN(cursor) - 1 FROM intent_derivation_runs WHERE state = 'running'), (SELECT MAX(cursor) FROM intent_derivation_runs), 0)
              AND NOT EXISTS (SELECT 1 FROM intent_derivation_runs AS r WHERE r.change_set_id = s.id)),
          (SELECT MAX(rowid) FROM intent_change_sets),
          0);
        """;
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private int FinishEndedJobs()
  {
    if (openJobs.Count == 0)
    {
      return 0;
    }

    var ended = new List<(OpenJob Job, string State)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, state FROM jobs WHERE id IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(openJobs.Keys));
      var states = new Dictionary<string, string>(StringComparer.Ordinal);
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          states[reader.GetString(0)] = reader.GetString(1);
        }
      }

      foreach (var open in openJobs.Values)
      {
        // A job that is gone (deleted with its rows) has ended too.
        var state = states.GetValueOrDefault(open.JobId, "cancelled");
        if (PipelineJobStateValues.IsTerminal(state))
        {
          ended.Add((open, state));
        }
      }
    }

    if (ended.Count == 0)
    {
      return 0;
    }

    // A change about the library that has a phase left goes on with it; it is done once its last phase ended.
    var advanced = new List<(OpenJob Job, string NextJobId)>();
    foreach (var (job, _) in ended.Where(entry => entry.Job.Phases.Count > 0).ToArray())
    {
      if (NextPhase(job) is { } next)
      {
        advanced.Add((job, next));
        ended.RemoveAll(entry => entry.Job == job);
      }
    }

    if (advanced.Count > 0)
    {
      WriteRuns(command =>
      {
        command.CommandText = "UPDATE intent_derivation_runs SET job_id = $next, report = json_set(report, '$.phases', json($phases)) WHERE job_id = $jobId AND state = 'running';";
        var jobId = command.Parameters.Add("$jobId", SqliteType.Text);
        var nextId = command.Parameters.Add("$next", SqliteType.Text);
        var phases = command.Parameters.Add("$phases", SqliteType.Text);
        foreach (var (job, next) in advanced)
        {
          jobId.Value = job.JobId;
          nextId.Value = next;
          phases.Value = PhasesJson(job.Phases).ToJsonString();
          command.ExecuteNonQuery();
        }
      });
      foreach (var (job, next) in advanced)
      {
        openJobs.Remove(job.JobId);
        openJobs[next] = job.Continued(next);
      }

      wakeScheduler();
    }

    if (ended.Count == 0)
    {
      return 0;
    }

    var now = Format(utcNow());
    // What follows a change for the photos of its people is asked for in the write that ends its runs, so a stop
    // between the two never loses it; it goes on with the work of the change's job.
    var followUps = ended.SelectMany(entry => FollowUpRequests(entry.Job.FollowUps).Select(request => request with { WorkId = entry.Job.WorkId })).ToArray();
    var requested = new List<Action>();
    WriteRuns(command =>
    {
      // The engine's requests a job ran are done with it.
      command.CommandText = """
          UPDATE intent_derivation_runs SET state = 'done', done_at = $now WHERE job_id = $jobId AND state = 'running';
          DELETE FROM engine_requests WHERE job_id = $jobId;
          """;
      var jobId = command.Parameters.Add("$jobId", SqliteType.Text);
      command.Parameters.AddWithValue("$now", now);
      foreach (var (job, _) in ended)
      {
        jobId.Value = job.JobId;
        command.ExecuteNonQuery();
      }

      requested.AddRange(SaveFollowUps(command, followUps));
    });

    foreach (var (job, _) in ended)
    {
      openJobs.Remove(job.JobId);

      // The write was announced when it was taken, and the job's stages announce what they change: the job's items are
      // refreshed, and only those whose values changed are announced, with the dimensions that changed, never every
      // item and dimension the job was made for.
      sink?.Publish(new LibraryChange(job.MinnexItemIds.ToArray(), job.Cause, job.Dimensions.ToArray(), job.WholeLibrary, ChangedOnly: true));
    }

    foreach (var request in requested)
    {
      request();
    }

    return ended.Count;
  }

  private (int ChangeSets, IReadOnlyList<string> JobIds) DispatchArrived()
  {
    var page = intent.ChangesAfter(cursor!.Value, ChangeSetsPerPass);
    var sets = page["changeSets"]!.AsArray().Select(node => ChangeSet.From(node!.AsObject())).ToList();
    if (sets.Count == 0)
    {
      return (0, Array.Empty<string>());
    }

    // Feed order; the first change set that touches an item an open job works on waits, and so
    // does everything after it.
    var busyItems = new HashSet<string>(openJobs.Values.Where(job => !job.WholeLibrary).SelectMany(job => job.MinnexItemIds), StringComparer.Ordinal);
    var taken = new List<Dispatch>();
    foreach (var set in sets)
    {
      var dispatch = Plan(set);
      if (dispatch.Items.Any(busyItems.Contains))
      {
        break;
      }

      taken.Add(dispatch);
    }

    // A change set that waits is announced at once all the same, with its items refreshed: the grid and the
    // filters follow the owner's write while its derivations wait for the job before it.
    var waiting = sets.Skip(taken.Count).Where(set => set.Cursor > announcedUpTo).ToArray();
    var traceIds = TraceIds(taken.Select(dispatch => dispatch.Set).Concat(waiting).Where(set => set.Cursor > announcedUpTo).Select(set => set.ChangeSetId));
    if (taken.Count == 0)
    {
      AnnounceWaiting(waiting, traceIds);
      return (0, Array.Empty<string>());
    }

    var jobIds = new List<string>();
    var now = Format(utcNow());
    var settings = SettingsOf(taken.Select(dispatch => dispatch.Set));
    var runs = new List<(Dispatch Dispatch, string? JobId, IReadOnlyList<IntentDerivationStatus> Statuses)>();
    var works = new Dictionary<string, (string WorkId, IReadOnlyList<EngineReason> Reasons)>(StringComparer.Ordinal);
    // One job for the change sets about minnex items and one for those about the library. A job
    // runs the stages of all its change sets; they are idempotent, and one job per item keeps two
    // jobs from deriving the same item at once.
    foreach (var group in taken.GroupBy(dispatch => (dispatch.WholeLibrary, dispatch.StageIds.Count > 0)))
    {
      var members = group.ToArray();
      var stageIds = members.SelectMany(member => member.StageIds).Distinct().ToArray();
      string? jobId = null;
      string? failure = null;
      IReadOnlyList<Phase> phases = Array.Empty<Phase>();
      if (stageIds.Length > 0)
      {
        try
        {
          var reasons = ReasonsOf(members, settings);
          var workId = OpenWorkId(WorkKey(reasons)) ?? NewWorkId();
          (jobId, phases) = CreateJob(members, stageIds, workId, reasons);
          works[jobId] = (workId, reasons);
          jobIds.Add(jobId);
        }
        catch (Exception ex) when (ex is PipelineJobCreationException or SqliteException)
        {
          failure = ex.Message;
        }
      }

      foreach (var member in members)
      {
        runs.Add((member with { Phases = phases }, jobId, member.Statuses(jobId, failure)));
      }
    }

    // A change set that ran no job asks for what follows it at once, in the write that records its run.
    var followUps = FollowUpRequests(runs
        .Where(run => run.JobId is null)
        .SelectMany(run => run.Dispatch.FollowUps.Select(derivation => new FollowUp(derivation, run.Dispatch.Set.MinnexItemIds, run.Dispatch.Set.PersonIds, ReasonOf(run.Dispatch.Set))))
        .ToArray());
    var requested = new List<Action>();
    WriteRuns(command =>
    {
      command.CommandText = """
          INSERT INTO intent_derivation_runs (change_set_id, cursor, job_id, state, report, queued_at, done_at)
          VALUES ($changeSetId, $cursor, $jobId, $state, $report, $now, CASE WHEN $state = 'done' THEN $now END)
          ON CONFLICT (change_set_id) DO NOTHING;
          """;
      var changeSetId = command.Parameters.Add("$changeSetId", SqliteType.Text);
      var position = command.Parameters.Add("$cursor", SqliteType.Integer);
      var jobIdParameter = command.Parameters.Add("$jobId", SqliteType.Text);
      var state = command.Parameters.Add("$state", SqliteType.Text);
      var report = command.Parameters.Add("$report", SqliteType.Text);
      command.Parameters.AddWithValue("$now", now);
      foreach (var (dispatch, jobId, statuses) in runs)
      {
        changeSetId.Value = dispatch.Set.ChangeSetId;
        position.Value = dispatch.Set.Cursor;
        jobIdParameter.Value = jobId is null ? DBNull.Value : jobId;
        state.Value = jobId is null ? "done" : "running";
        report.Value = Report(dispatch, statuses).ToJsonString();
        command.ExecuteNonQuery();
      }

      requested.AddRange(SaveFollowUps(command, followUps));
    });

    cursor = taken[^1].Set.Cursor;
    if (jobIds.Count > 0)
    {
      madeIntentJob = true;
      wakeScheduler();
    }

    foreach (var request in requested)
    {
      request();
    }

    foreach (var (dispatch, jobId, statuses) in runs)
    {
      if (jobId is not null)
      {
        if (!openJobs.TryGetValue(jobId, out var open))
        {
          open = new OpenJob(jobId, LibraryChangeCause.Write, works[jobId].WorkId, works[jobId].Reasons);
          openJobs[jobId] = open;
        }

        open.ChangeSetIds.Add(dispatch.Set.ChangeSetId);
        open.Add(dispatch.Items, dispatch.WholeLibrary, dispatch.Dimensions);
        open.AddFollowUps(dispatch.FollowUps, dispatch.Set.MinnexItemIds, dispatch.Set.PersonIds, ReasonOf(dispatch.Set));
        if (open.Phases.Count == 0)
        {
          open.Phases.AddRange(dispatch.Phases);
        }
      }

      // intent.applied, the one announcement of the change set (unless it was announced while it waited), with the
      // dimensions at once when nothing has to run first. A change about the whole library that names the dimensions
      // it touches (a calendar setting: the special days) refreshes only those, at once: every dimension of every item
      // would take seconds per thousand items.
      sink?.Publish(new LibraryChange(
          jobId is null ? ItemsTouched(dispatch) : dispatch.Set.MinnexItemIds,
          LibraryChangeCause.Write,
          jobId is null || (dispatch.WholeLibrary && dispatch.Dimensions.Count > 0) ? dispatch.Dimensions : null,
          dispatch.WholeLibrary,
          dispatch.Set.Cursor > announcedUpTo
              ? new IntentApplied(new[] { dispatch.Set.ChangeSetId }, statuses, dispatch.Set.Command, dispatch.Set.PersonIds, traceIds.GetValueOrDefault(dispatch.Set.ChangeSetId))
              : null));
    }

    announcedUpTo = Math.Max(announcedUpTo, taken[^1].Set.Cursor);
    AnnounceWaiting(waiting, traceIds);
    return (taken.Count, jobIds);
  }

  /// <summary>
  /// Announces change sets that wait for an open job, once each: their items are refreshed with every
  /// dimension and their derivations are <c>waiting</c>. Their derivations run, and their dimensions
  /// follow, once they are taken.
  /// </summary>
  private void AnnounceWaiting(IReadOnlyList<ChangeSet> waiting, IReadOnlyDictionary<string, string> traceIds)
  {
    foreach (var set in waiting)
    {
      sink?.Publish(new LibraryChange(
          set.MinnexItemIds,
          LibraryChangeCause.Write,
          null,
          false,
          new IntentApplied(
              new[] { set.ChangeSetId },
              set.Derivations.Select(derivation => new IntentDerivationStatus(derivation, "waiting", Array.Empty<string>())).ToArray(),
              set.Command,
              set.PersonIds,
              traceIds.GetValueOrDefault(set.ChangeSetId))));
      announcedUpTo = Math.Max(announcedUpTo, set.Cursor);
    }
  }

  /// <summary>The trace ids of the writes that made the change sets, by change set id.</summary>
  private Dictionary<string, string> TraceIds(IEnumerable<string> changeSetIds)
  {
    var traceIds = new Dictionary<string, string>(StringComparer.Ordinal);
    if (sink is null)
    {
      return traceIds;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, trace_id FROM intent_change_sets WHERE id IN (SELECT value FROM json_each($ids)) AND trace_id IS NOT NULL;";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(changeSetIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      traceIds[reader.GetString(0)] = reader.GetString(1);
    }

    return traceIds;
  }

  /// <summary>
  /// The name of the job that runs one derivation the engine asked for: a plain sentence from counts only, for job
  /// lists and for a reader that does not read the job's reasons. A null count is the whole library.
  /// </summary>
  private static string EngineJobName(string derivation, int? count)
  {
    var photos = count is { } photoCount ? Photos(photoCount) : "the library";
    return derivation switch
    {
      EngineDerivationRequests.FileNameTimes => $"Reading dates from filenames for {photos}",
      EngineDerivationRequests.CaptureProfile => $"Checking camera metadata for {photos}",
      EngineDerivationRequests.PlaceNames => $"Updating place names for {photos}",
      EngineDerivationRequests.ImageTags => $"Adding search tags to {photos}",
      EngineDerivationRequests.ImageReadings => $"Reading image keywords for {photos}",
      EngineDerivationRequests.FaceAttributes => $"Reading face ages and attributes for {photos}",
      EngineDerivationRequests.ImportUndone => $"Cleaning up {photos} after undo",
      EngineDerivationRequests.StoryRules => $"Updating days and trips for {photos}",
      EngineDerivationRequests.WorkoutStories => $"Adding workouts to days and trips for {photos}",
      EngineDerivationRequests.TracksUndone => $"Updating days and trips for {photos} after removing tracks",
      EngineDerivationRequests.TimeZone => $"Setting time zones for {photos}",
      EngineDerivationRequests.TimelinePlaces => $"Placing {photos} from location history",
      EngineDerivationRequests.PixelProducts => $"Refreshing previews for updated {photos}",
      EngineDerivationRequests.NeighbourPlaces => $"Inferring places and weather for {photos}",
      EngineDerivationRequests.PeopleStories => $"Updating best photos, days and trips for {photos}",
      EngineDerivationRequests.HiddenPersonDays => $"Hiding selected people from days for {photos}",
      EngineDerivationRequests.DaysAndTrips => $"Updating days and trips for {photos}",
      EngineDerivationRequests.StackLevels => $"Grouping look-alikes in {photos}",
      EngineDerivationRequests.CopyRules => $"Finishing duplicate detection for {photos}",
      EngineDerivationRequests.CopyTimes => $"Dating {photos} from earliest file timestamp",
      EngineDerivationRequests.CopyTimeRules => $"Checking dates on grouped copies for {photos}",
      EngineDerivationRequests.ItemFolders => $"Updating folder metadata for {photos}",
      EngineDerivationRequests.FoldedFaces => $"Updating faces on grouped copies for {photos}",
      EngineDerivationRequests.LibraryPaths => "Updating preview path references",
      EngineDerivationRequests.Previews => $"Rebuilding missing previews for {photos}",
      EngineDerivationRequests.SensitivityCheck => $"Finishing sensitivity checks for {photos}",
      Stories.WeatherRetry.Derivation => $"Retrying weather lookups for {photos}",
      _ => $"Updating {photos}",
    };
  }

  private static string Photos(int count) => count == 1 ? "1 photo" : string.Create(CultureInfo.InvariantCulture, $"{count:N0} photos");

  /// <summary>
  /// Runs the derivations the engine asked for (<see cref="EngineDerivationRequests"/>): one
  /// enrichment job per derivation and reason with its registered stages, seeded with the minnex
  /// items the requested ids resolve to (or, for a request about the whole library, with one that
  /// stands for them all, in a job about the whole library), as a follow-up that runs on the turns no
  /// other job needs. An item an unfinished derivation job works on, or a job made earlier in the
  /// pass, stays pending until that job ended, and a photo an unfinished import still works on until
  /// the import is done with it (<see cref="ImportFollowUpHolds"/>). The items, or the whole library,
  /// are published when the job ended. A request whose stages are not available here waits, without
  /// keeping the loop busy, and runs once they are; one whose job cannot be made waits until the
  /// engine starts again. None is lost.
  /// </summary>
  private IReadOnlyList<string> DispatchEngineRequests()
  {
    if (engineRequests is null)
    {
      return Array.Empty<string>();
    }

    if (engineRequests.AnyPending)
    {
      // Photos set aside for an import come back once it is done with them; those of an import that ended go at once.
      // A pass looks only at the photos that are new or took in another photo's files, or all of them when another
      // import or job of one started.
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var change = importHolds.Refresh(connection);
      engineRequests.Unpark(change.Released);
      releasedKeys.UnionWith(engineRequests.KeysNaming(change.Ended));
      var fresh = engineRequests.TakeFresh();
      var all = change.ImportStarted || lookUpAll;

      // Until the look-ups succeed, and while some are left for a later pass, the next pass looks up every photo that
      // is not known: those taken as fresh are not fresh again.
      lookUpAll = true;
      lookUpAll = !importHolds.Check(connection, all ? engineRequests.PendingItems() : fresh.Concat(change.Merged).ToArray());
    }

    // The registered stages that can run each derivation here; none for a derivation no stage computes.
    var stagesOf = new Dictionary<string, StageId[]?>(StringComparer.Ordinal);
    foreach (var derivation in engineRequests.PendingDerivations)
    {
      if (IntentDerivationRoutes.For(derivation) is not { Kind: DerivationRouteKind.Stages } route)
      {
        stagesOf[derivation] = Array.Empty<StageId>();
        continue;
      }

      var available = route.StageIds.Where(stageId => UnavailableReason(stageId) is null).ToArray();
      stagesOf[derivation] = available.Length > 0 ? available : null;
      engineRequests.Wait(derivation, available.Length > 0 ? null : route.StageIds.Select(stageId => stageId.Value).ToArray());
    }

    engineRequests.AssignWorks(reason => OpenWorkId(reason.Key) ?? NewWorkId());
    // The items of the open jobs, and of each job this pass makes: an item asked for by two reasons is one job's.
    var busyItems = new HashSet<string>(openJobs.Values.Where(job => !job.WholeLibrary).SelectMany(job => job.MinnexItemIds), StringComparer.Ordinal);
    var jobIds = new List<string>();
    // A photo named since the look-ups waits for the next pass, which looks it up.
    var batches = engineRequests.Take(id => busyItems.Contains(id) || !importHolds.Known(id), DueRequests(), importHolds.Holds);
    for (var at = 0; at < batches.Count; at++)
    {
      try
      {
        if (DispatchEngineRequest(batches[at], stagesOf, busyItems) is { } jobId)
        {
          jobIds.Add(jobId);
        }
      }
      catch
      {
        // A request the pass could not finish, and those it had not come to, are given back for the next pass.
        foreach (var batch in batches.Skip(at))
        {
          engineRequests.Return(batch);
        }

        // The jobs made before it run all the same.
        wakeScheduler();
        throw;
      }
    }

    if (jobIds.Count > 0)
    {
      wakeScheduler();
    }

    return jobIds;
  }

  /// <summary>
  /// Makes the job of one taken request, or settles or gives it back; returns the job made, if any. The items of the
  /// job made join <paramref name="busyItems"/>, so a later request of the pass leaves them pending until it ended.
  /// </summary>
  private string? DispatchEngineRequest(EngineRequestBatch batch, IReadOnlyDictionary<string, StageId[]?> stagesOf, HashSet<string> busyItems)
  {
    if (!stagesOf.TryGetValue(batch.Derivation, out var stageIds))
    {
      // Asked for while this pass looked at the stages: the next pass takes it.
      engineRequests!.Return(batch);
      return null;
    }

    if (stageIds is null)
    {
      engineRequests!.Return(batch, new EngineRequestWaiting(IntentDerivationRoutes.For(batch.Derivation)!.StageIds.Select(stageId => stageId.Value).ToArray(), null));
      return null;
    }

    // An id merged away into an item a job works on waits for that job too; an id that is gone needs nothing.
    var resolved = ActiveResolved(batch.MinnexItemIds);
    var items = resolved.Where(id => !busyItems.Contains(id)).ToArray();
    var keep = resolved.Where(busyItems.Contains).ToArray();
    // An item that waited for another job may no longer need the derivation: that job did the work it asked for.
    if (items.Length > 0 && !batch.WholeLibrary && engineRequests!.StillNeeded is { } stillNeeded)
    {
      items = stillNeeded(batch.Derivation, batch.Reason, items).ToArray();
    }

    // A request about the whole library with no item of its own to work on is seeded with one that stands for them all;
    // its job says it is about the whole library, so the days and trips are made again from every item.
    var marker = batch.WholeLibrary && items.Length == 0;
    var seeds = marker ? MarkerItem() : items;
    if (stageIds.Length == 0 || seeds.Count == 0)
    {
      engineRequests!.Settle(batch, null, stageIds.Length == 0 ? Array.Empty<string>() : keep);
      return null;
    }

    var reason = batch.Reason with { Items = marker ? null : items.Length };
    var workId = batch.WorkId ?? OpenWorkId(reason.Key) ?? NewWorkId();
    var work = Work(workId, batch.WholeLibrary, new[] { reason });
    work["marker"] = marker;
    var parameters = new JsonObject
    {
      [JobParameter] = new JsonObject
      {
        ["derivations"] = Strings(new[] { batch.Derivation }),
        [EngineParameter] = true,
        ["wholeLibrary"] = batch.WholeLibrary,
      },
      [WorkParameter] = work,
    };
    using var document = JsonDocument.Parse(WithStageOrder(parameters, stageIds).ToJsonString());
    string jobId;
    try
    {
      jobId = jobs.Create(new PipelineJobCreationRequest(
          PipelineJobType.Enrichment,
          EngineJobName(batch.Derivation, marker ? null : items.Length),
          stageIds,
          JobParams: document.RootElement.Clone(),
          SeedItems: seeds.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray())).JobId;
    }
    catch (Exception ex) when (ex is SqliteException or PipelineJobCreationException { InnerException: SqliteException })
    {
      // The library was busy: the items wait for the next pass.
      engineRequests!.Return(batch);
      return null;
    }
    catch (PipelineJobCreationException ex)
    {
      engineRequests!.Return(batch, new EngineRequestWaiting(stageIds.Select(stageId => stageId.Value).ToArray(), ex.Rule));
      PassFailed?.Invoke(ex);
      return null;
    }

    var open = new OpenJob(jobId, LibraryChangeCause.Sweep, workId, new[] { reason });
    open.Add(items, batch.WholeLibrary, Array.Empty<string>());
    openJobs[jobId] = open;
    lastEngineJobs[batch.Key] = jobId;
    busyItems.UnionWith(items);

    // Should the rows not go with the job, the request is given back and runs again once the job ended.
    engineRequests!.Settle(batch, jobId, keep);
    return jobId;
  }

  /// <summary>
  /// The test of which of the engine's pending requests (by derivation and reason) are taken on this pass. They
  /// gather for <see cref="EngineRequestGathering"/> after the first one arrived, and while the job made for earlier
  /// requests of the same derivation and reason has not ended they keep gathering into the next job, so a sweep that
  /// asks in many small batches, or a burst of the user's changes, makes one job at a time, not dozens. A job that
  /// ended, is gone or was paused lets the next one be made. Requests that a running job's stage asks for batch by
  /// batch gather until that job ended, for at most <see cref="AskingJobGathering"/>. Requests that waited for an import
  /// that ended (<see cref="releasedKeys"/>) go at once: they waited for the import, not for the job of their key.
  /// </summary>
  private Func<string, bool> DueRequests()
  {
    var now = utcNow();
    var pendingNow = engineRequests!.PendingKeys;
    foreach (var key in pendingNow)
    {
      engineRequestsSince.TryAdd(key, now);
    }

    foreach (var key in engineRequestsSince.Keys.Except(pendingNow, StringComparer.Ordinal).ToArray())
    {
      engineRequestsSince.Remove(key);
    }

    releasedKeys.IntersectWith(pendingNow);

    // Only a job that has not ended and is not paused holds the next requests back: the others are forgotten, so the
    // reasons of imports and changes long done do not pile up.
    var asking = engineRequests.AskingJobs();
    var gathering = Gathering(lastEngineJobs.Values.Concat(asking.Values.SelectMany(jobs => jobs)));
    foreach (var ended in lastEngineJobs.Where(last => !gathering.Contains(last.Value)).Select(last => last.Key).ToArray())
    {
      lastEngineJobs.Remove(ended);
    }

    return key =>
    {
      var waited = now - engineRequestsSince.GetValueOrDefault(key, now);
      if (!releasedKeys.Remove(key)
          && (waited < EngineRequestGathering
              || lastEngineJobs.ContainsKey(key)
              || (waited < AskingJobGathering && asking.TryGetValue(key, out var jobs) && jobs.Any(gathering.Contains))))
      {
        return false;
      }

      engineRequestsSince.Remove(key);
      return true;
    };
  }

  /// <summary>The work the open jobs of these reasons belong to, so a job made while they run goes on with it.</summary>
  private string? OpenWorkId(string workKey) => openJobs.Values.FirstOrDefault(job => job.WorkKey == workKey)?.WorkId;

  private static string NewWorkId() => $"work_{Guid.CreateVersion7():N}";

  /// <summary>What makes the reasons of two jobs one work: the keys of their reasons.</summary>
  private static string WorkKey(IEnumerable<EngineReason> reasons) => string.Join('\n', reasons.Select(reason => reason.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

  /// <summary>The work a job belongs to (<see cref="WorkParameter"/>); the job of a phase says whether it is seeded with one minnex item.</summary>
  private static JsonObject Work(string workId, bool wholeLibrary, IEnumerable<EngineReason> reasons) => new()
  {
    ["workId"] = workId,
    ["wholeLibrary"] = wholeLibrary,
    ["marker"] = false,
    ["reasons"] = new JsonArray(reasons.Select(reason => (JsonNode?)reason.ToJson()).ToArray()),
  };

  /// <summary>
  /// The work and reasons a job's parameters tell, and whether the job is about the whole library; a new work for a job
  /// made before jobs told theirs.
  /// </summary>
  private static (string WorkId, IReadOnlyList<EngineReason> Reasons, bool WholeLibrary) ReadWork(string? workJson)
  {
    if (workJson is null || JsonNode.Parse(workJson) is not JsonObject work || work["workId"]?.GetValue<string>() is not { } workId)
    {
      return (NewWorkId(), Array.Empty<EngineReason>(), false);
    }

    return (
        workId,
        work["reasons"] is JsonArray reasons ? reasons.OfType<JsonObject>().Select(EngineReason.FromJson).ToArray() : Array.Empty<EngineReason>(),
        work["wholeLibrary"]?.GetValue<bool>() == true);
  }

  /// <summary>
  /// The reasons of a job's change sets: one for each command and origin (the engine's own changes about copies are
  /// one), and for each setting a change of settings set, with its change sets, its people and how many photos they name.
  /// </summary>
  private static IReadOnlyList<EngineReason> ReasonsOf(IReadOnlyList<Dispatch> members, IReadOnlyDictionary<string, (string Key, bool? On)> settings)
  {
    EngineReason Of(ChangeSet set, IEnumerable<string> changeSetIds, IEnumerable<string> personIds, int? items) =>
        settings.TryGetValue(set.ChangeSetId, out var setting)
            ? EngineReason.ForChanges(set.Command, set.Origin, changeSetIds, personIds, items, setting.Key, setting.On)
            : EngineReason.ForChanges(set.Command, set.Origin, changeSetIds, personIds, items);
    return members
        .GroupBy(member => Of(member.Set, Array.Empty<string>(), Array.Empty<string>(), null).Key, StringComparer.Ordinal)
        .Select(group => Of(
            group.First().Set,
            group.Select(member => member.Set.ChangeSetId),
            group.SelectMany(member => member.Set.PersonIds),
            group.Any(member => member.WholeLibrary) ? null : group.SelectMany(member => member.Items).Distinct(StringComparer.Ordinal).Count()))
        .ToArray();
  }

  /// <summary>
  /// The library setting each change of settings among these set, with whether it is on now for a setting that is on or
  /// off, by change set id: one read of their entries. A setting's key and on or off are codes; no value that could name
  /// someone is read.
  /// </summary>
  private Dictionary<string, (string Key, bool? On)> SettingsOf(IEnumerable<ChangeSet> sets)
  {
    var settings = new Dictionary<string, (string Key, bool? On)>(StringComparer.Ordinal);
    var ids = sets.Where(set => set.Command == SettingsCommand).Select(set => set.ChangeSetId).ToArray();
    if (ids.Length == 0)
    {
      return settings;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT change_set_id, target_id, CASE WHEN after IN ('true', 'false') THEN after = 'true' END FROM intent_changes WHERE change_set_id IN (SELECT value FROM json_each($ids)) AND target_kind = $kind;";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    command.Parameters.AddWithValue("$kind", IntentTargetKind.LibrarySetting);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      settings[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2) != 0);
    }

    return settings;
  }

  /// <summary>
  /// The jobs among these that have not ended (including paused jobs): pausing an import or background job must not
  /// release gathered follow-ups into duplicate running jobs while the paused job is still open.
  /// </summary>
  private HashSet<string> Gathering(IEnumerable<string> jobIds)
  {
    var ids = jobIds.Distinct(StringComparer.Ordinal).ToArray();
    var gathering = new HashSet<string>(StringComparer.Ordinal);
    if (ids.Length == 0)
    {
      return gathering;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM jobs WHERE id IN (SELECT value FROM json_each($ids)) AND state IN ('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling');";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      gathering.Add(reader.GetString(0));
    }

    return gathering;
  }

  /// <summary>
  /// The requests for the derivations that follow a change about people, for the minnex items the change named and
  /// the photos its people are in now: the items that show them or were put with a pet, the members of the trips that list them, the photos
  /// of the days that tell their dates (a birthday's caption names the person, on the day in every year), and the
  /// photos taken at the homes they have or live in, whose days say whose place it was ("At Anna’s place", which a
  /// hidden person's name never is). Only reads: the caller keeps them with <see cref="SaveFollowUps"/> in its own write.
  /// </summary>
  private IReadOnlyList<FollowUpRequest> FollowUpRequests(IReadOnlyList<FollowUp> followUps)
  {
    var requests = new List<FollowUpRequest>();
    if (engineRequests is null || followUps.Count == 0)
    {
      return requests;
    }

    foreach (var group in followUps.GroupBy(followUp => followUp.Derivation + "\n" + followUp.Reason.Key, StringComparer.Ordinal))
    {
      var items = new HashSet<string>(group.SelectMany(followUp => followUp.MinnexItemIds), StringComparer.Ordinal);
      var personIds = group.SelectMany(followUp => followUp.PersonIds).Distinct(StringComparer.Ordinal).ToArray();
      if (personIds.Length > 0)
      {
        using var connection = PipelineSqlite.OpenRead(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = group.First().Derivation == EngineDerivationRequests.HiddenPersonDays
            ? "SELECT minnex_item_id FROM item_days WHERE date IN (SELECT value FROM json_each($days));"
            : """
            SELECT minnex_item_id FROM item_people WHERE person_id IN (SELECT value FROM json_each($people))
            UNION
            SELECT minnex_item_id FROM pet_photo_members WHERE pet_id IN (SELECT value FROM json_each($people))
            UNION
            SELECT t.minnex_item_id FROM trips AS trip JOIN trip_items AS t ON t.trip_id = trip.id
            WHERE EXISTS (SELECT 1 FROM json_each(trip.people) AS p WHERE p.value IN (SELECT value FROM json_each($people)))
            UNION
            SELECT minnex_item_id FROM item_days WHERE date IN (SELECT value FROM json_each($days))
            UNION
            SELECT minnex_item_id FROM item_at_places WHERE target_id IN (
                SELECT DISTINCT home_id FROM home_stays WHERE person_id IN (SELECT value FROM json_each($people)) AND home_id IS NOT NULL);
            """;
        command.Parameters.AddWithValue("$people", JsonSerializer.Serialize(personIds));
        command.Parameters.AddWithValue("$days", JsonSerializer.Serialize(DaysOfDates(connection, personIds)));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          items.Add(reader.GetString(0));
        }
      }

      if (items.Count > 0)
      {
        requests.Add(new FollowUpRequest(group.First().Derivation, items, group.Select(followUp => followUp.Reason).Aggregate((first, next) => first.Merge(next)), null));
      }
    }

    return requests;
  }

  /// <summary>Writes the follow-up requests with the caller's command; the actions make them pending once it committed.</summary>
  private IEnumerable<Action> SaveFollowUps(SqliteCommand command, IReadOnlyList<FollowUpRequest> requests) =>
      requests.Select(request => engineRequests!.Save(command, request.Derivation, request.MinnexItemIds, request.Reason, request.WorkId)).ToArray();

  /// <summary>The reason of one change set: the owner's change, or the library's own when the engine made it.</summary>
  private static EngineReason ReasonOf(ChangeSet set) => EngineReason.ForChanges(set.Command, set.Origin, new[] { set.ChangeSetId }, set.PersonIds, null);

  /// <summary>
  /// The days that tell the people's dates (born, died, their personal dates and those they share): the same month and
  /// day in every year the library has days in. A date the user gave without its day tells no day.
  /// </summary>
  private static IReadOnlyList<string> DaysOfDates(SqliteConnection connection, IReadOnlyList<string> personIds)
  {
    var monthDays = new SortedSet<string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT born FROM persons WHERE id IN (SELECT value FROM json_each($people)) AND length(born) = 10
          UNION SELECT died FROM persons WHERE id IN (SELECT value FROM json_each($people)) AND length(died) = 10
          UNION SELECT date FROM person_dates
          WHERE person_id IN (SELECT value FROM json_each($people)) OR with_person_id IN (SELECT value FROM json_each($people));
          """;
      command.Parameters.AddWithValue("$people", JsonSerializer.Serialize(personIds));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        monthDays.Add(reader.GetString(0)[4..]);
      }
    }

    var days = new List<string>();
    if (monthDays.Count == 0)
    {
      return days;
    }

    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT MIN(date), MAX(date) FROM item_days;";
      using var reader = command.ExecuteReader();
      if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)
          || !int.TryParse(reader.GetString(0).AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var first)
          || !int.TryParse(reader.GetString(1).AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var last))
      {
        return days;
      }

      for (var year = first; year <= last; year++)
      {
        days.AddRange(monthDays.Select(monthDay => year.ToString("D4", CultureInfo.InvariantCulture) + monthDay));
      }
    }

    return days;
  }

  /// <summary>The active minnex items the ids name, an id merged away read as its surviving item.</summary>
  private IReadOnlyList<string> ActiveResolved(IReadOnlyList<string> minnexItemIds)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var resolved = minnexItemIds.Select(id => MinnexItems.ResolveId(connection, id)).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM minnex_items WHERE id IN (SELECT value FROM json_each($ids)) AND state = 'active' ORDER BY id;";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(resolved));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>What runs the derivations of one change set.</summary>
  private Dispatch Plan(ChangeSet set)
  {
    var stageIds = new List<StageId>();
    var dimensions = new List<string>();
    var routes = new List<(string Derivation, DerivationRoute? Route, IReadOnlyList<StageId> Registered, string? Reason)>();
    var followUps = new List<string>();
    foreach (var derivation in set.Derivations)
    {
      var route = IntentDerivationRoutes.For(derivation);
      if (route is null)
      {
        routes.Add((derivation, null, Array.Empty<StageId>(), "No stage or query computes this derivation."));
        continue;
      }

      if (engineRequests is not null && PeopleFollowUps.Contains(derivation))
      {
        // Asked for once the change set's job ended, for the photos its people are in.
        followUps.Add(derivation);
        routes.Add((derivation, route, route.StageIds.Where(stageId => UnavailableReason(stageId) is null).ToArray(), FollowUpReason));
        continue;
      }

      switch (route.Kind)
      {
        case DerivationRouteKind.Stages:
          var registered = new List<StageId>();
          var missing = new List<string>();
          foreach (var stageId in route.StageIds)
          {
            var reason = UnavailableReason(stageId);
            if (reason is null)
            {
              registered.Add(stageId);
              if (!stageIds.Contains(stageId))
              {
                stageIds.Add(stageId);
              }
            }
            else
            {
              missing.Add(reason);
            }
          }

          routes.Add((derivation, route, registered, missing.Count == 0 ? null : string.Join(" ", missing)));
          break;
        case DerivationRouteKind.Leaves:
          if (!dimensions.Contains(route.Dimension!, StringComparer.Ordinal))
          {
            dimensions.Add(route.Dimension!);
          }

          routes.Add((derivation, route, Array.Empty<StageId>(), null));
          break;
        default:
          routes.Add((derivation, route, Array.Empty<StageId>(), null));
          break;
      }
    }

    // A change set without minnex items (people records, homes, settings) derives over the library, and so does the setting
    // for the photos hidden in Apple Photos, which only moves what one dimension holds; but for a change of
    // place records: it reaches the photos within reach of them.
    var wholeLibrary = set.MinnexItemIds.Count == 0 && (stageIds.Count > 0 || dimensions.Contains(AppleHiddenFacetSource.DimensionKey, StringComparer.Ordinal));
    if (!wholeLibrary || PlaceScope(set) is not { } scope)
    {
      return new Dispatch(set, stageIds, dimensions, routes, wholeLibrary, followUps);
    }

    if (scope.UserHomes)
    {
      // The user's own homes move the trips, the school holidays and the special days of every day.
      return new Dispatch(set, stageIds, dimensions, routes, true, followUps) { PlaceScope = scope.MinnexItemIds };
    }

    // The days of the photos within reach say whose place they were taken at; their trips do not.
    if (!scope.NamesPlaces)
    {
      stageIds.RemoveAll(stage => stage.Value == FindTripsStage);
      routes = routes.Select(route => route.Registered.Count > 0 && route.Registered.All(stage => stage.Value == FindTripsStage)
          ? (route.Derivation, route.Route, (IReadOnlyList<StageId>)Array.Empty<StageId>(), TripsReadNoWhosePlace)
          : (route.Derivation, route.Route, route.Registered.Where(stage => stage.Value != FindTripsStage).ToArray(), route.Reason)).ToList();
    }

    return new Dispatch(set, stageIds, dimensions, routes, false, followUps) { Items = scope.MinnexItemIds, PlaceRecords = true };
  }

  /// <summary>
  /// The minnex items a change set that runs no job changes the leaves of: those it names, or for a change about people
  /// that names no item (a person or a pet hidden or shown, a pet renamed or made a person) the photos they are in, the
  /// photos put with a pet, and one taken at each of their homes: a fill writes every home and every pet, so one is
  /// enough for the filters to name them as they are named now.
  /// </summary>
  private IReadOnlyList<string> ItemsTouched(Dispatch dispatch)
  {
    if (dispatch.Set.MinnexItemIds.Count > 0 || dispatch.Set.PersonIds.Count == 0 || dispatch.Dimensions.Count == 0)
    {
      return dispatch.Set.MinnexItemIds;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id FROM item_people WHERE person_id IN (SELECT value FROM json_each($people))
        UNION
        SELECT minnex_item_id FROM pet_photo_members WHERE pet_id IN (SELECT value FROM json_each($people))
        UNION
        SELECT (SELECT minnex_item_id FROM item_at_places WHERE target_id = home.home_id LIMIT 1) FROM (
            SELECT DISTINCT home_id FROM home_stays WHERE person_id IN (SELECT value FROM json_each($people)) AND home_id IS NOT NULL) AS home
        WHERE true;
        """;
    command.Parameters.AddWithValue("$people", JsonSerializer.Serialize(dispatch.Set.PersonIds));
    var items = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!reader.IsDBNull(0))
      {
        items.Add(reader.GetString(0));
      }
    }

    return items;
  }

  /// <summary>The photos a change set of place records reaches; null for any other change set.</summary>
  private PlaceChangeScope.Scope? PlaceScope(ChangeSet set)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return PlaceChangeScope.Of(connection, set.ChangeSetId);
  }

  private string? UnavailableReason(StageId stageId)
  {
    if (registry.FindStage(stageId) is null)
    {
      return $"Stage '{stageId.Value}' is not registered.";
    }

    if (availability?.GetAvailability(stageId) is { Available: false } unavailable)
    {
      return unavailable.Reason ?? $"Stage '{stageId.Value}' is not available on this system.";
    }

    return null;
  }

  /// <summary>
  /// The job of a group of change sets, with the phases that follow it. A change of photos is one job, whose stages that
  /// read who is in the photos wait for those that learn the people (<see cref="WithStageOrder"/>); a change of place
  /// records is one job too, whose trips and days wait for the place names of its photos. A change about the library
  /// runs in up to four phases, each a job: the sweeps that learn over the library, seeded with one minnex item since they
  /// read every item anyway; the stages that work item by item (place names, weather, the veil), seeded with every item
  /// or with the photos within reach of the user's homes; the trips, found again where the homes changed, seeded with one
  /// item; and the days whose captions read what changed, seeded with their photos once the phases before ended (none
  /// when no day reads it), or with one item when much of the library is to be made again, or, for a change of the user's
  /// homes, the days of the photos within reach of them, whose captions say whose place they were taken at. Seeding every item for a
  /// sweep over the library would run it once for each few thousand items. Every phase is a job of the same work, and
  /// says whether it works over the whole library.
  /// </summary>
  private (string JobId, IReadOnlyList<Phase> Phases) CreateJob(IReadOnlyList<Dispatch> members, IReadOnlyList<StageId> stageIds, string workId, IReadOnlyList<EngineReason> reasons)
  {
    var wholeLibrary = members.Any(member => member.WholeLibrary);
    if (!wholeLibrary)
    {
      // A change of place records names the places of the photos within reach before their trips and days, which wait
      // for the names of the job's photos.
      var items = members.SelectMany(member => member.Items).Distinct(StringComparer.Ordinal).ToArray();
      if (items.Length == 0 && members.Any(member => member.PlaceRecords))
      {
        throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "no_photos_in_reach", "No photo lies within reach of the places that changed.");
      }

      return (CreatePhaseJob(Parameters(members, false, workId, reasons), stageIds, items), Array.Empty<Phase>());
    }

    // The stages that work item by item go over every item, or, for a change of the user's homes, over the photos within reach of them.
    var scope = members.All(member => member.PlaceScope is not null)
        ? members.SelectMany(member => member.PlaceScope!).Distinct(StringComparer.Ordinal).ToArray()
        : null;
    var phases = new[]
    {
      new Phase(stageIds.Where(stage => LibraryLearningStages.Contains(stage.Value)).ToArray(), AllItems: false, OverTheLibrary: true),
      new Phase(stageIds.Where(stage => !LibraryLearningStages.Contains(stage.Value) && !LibraryStoryStages.Contains(stage.Value)).ToArray(), AllItems: scope is null, scope),
      new Phase(stageIds.Where(stage => stage.Value == FindTripsStage).ToArray(), AllItems: false),
      // The days of the photos within reach of the user's homes say whose place they were taken at again; a pass seeded
      // with them makes the days whose captions read what changed too.
      scope is { Length: > 0 }
          ? new Phase(stageIds.Where(stage => stage.Value == SummarizeDaysStage).ToArray(), AllItems: false, scope)
          : new Phase(stageIds.Where(stage => stage.Value == SummarizeDaysStage).ToArray(), AllItems: false, ChangedDays: true),
    }.Where(phase => phase.StageIds.Count > 0 && phase.Items is not { Count: 0 }).ToList();
    var jobId = CreatePhaseJob(Parameters(members, true, workId, reasons), phases[0]);
    return (jobId, phases.Skip(1).ToArray());
  }

  /// <summary>Makes the job of a change's next phase once its last job ended, seeded as its phase says; null when it has none left that can run.</summary>
  private string? NextPhase(OpenJob job)
  {
    while (job.Phases.Count > 0)
    {
      var phase = job.Phases[0];
      job.Phases.RemoveAt(0);
      try
      {
        using var connection = PipelineSqlite.OpenRead(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT job_params FROM jobs WHERE id = $id;";
        command.Parameters.AddWithValue("$id", job.JobId);
        // The phase is a job of the same work, with the same reasons; a job made before jobs told their work goes on with
        // the work it was given when the engine started.
        var parameters = command.ExecuteScalar() is string text
            ? JsonNode.Parse(text)!.AsObject()
            : new JsonObject { [JobParameter] = new JsonObject { ["wholeLibrary"] = true } };
        parameters[WorkParameter] ??= Work(job.WorkId, true, job.Reasons);
        return CreatePhaseJob(parameters, phase);
      }
      catch (PipelineJobCreationException)
      {
        // Nothing to seed: the next phase, if any.
      }
      catch (SqliteException)
      {
        // The library was busy: the phase runs on a later pass.
        job.Phases.Insert(0, phase);
        throw;
      }
    }

    return null;
  }

  private static JsonObject Parameters(IReadOnlyList<Dispatch> members, bool wholeLibrary, string workId, IReadOnlyList<EngineReason> reasons) => new()
  {
    [PipelineJobPlan.HighPriorityParameter] = "high",
    [JobParameter] = new JsonObject
    {
      ["changeSetIds"] = Strings(members.Select(member => member.Set.ChangeSetId)),
      ["personIds"] = Strings(members.SelectMany(member => member.Set.PersonIds).Distinct(StringComparer.Ordinal)),
      ["derivations"] = Strings(members.SelectMany(member => member.Set.Derivations).Distinct(StringComparer.Ordinal)),
      ["wholeLibrary"] = wholeLibrary,
    },
    [WorkParameter] = Work(workId, wholeLibrary, reasons),
  };

  /// <summary>
  /// The job of one phase of a change about the library: seeded with the photos the phase names, with those of the days
  /// whose captions read what changed (which stand for their days), with every active minnex item, or with one that
  /// stands for them all, which the job's work says (<see cref="WorkParameter"/>), with whether it works over the whole
  /// library.
  /// </summary>
  private string CreatePhaseJob(JsonObject parameters, Phase phase)
  {
    if (phase.ChangedDays)
    {
      var photos = photosOfChangedDays?.Invoke();
      if (photos is { Count: 0 })
      {
        throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "no_changed_days", "No day's caption reads what changed.");
      }

      phase = photos is null ? phase with { OverTheLibrary = true } : phase with { Items = photos };
    }

    parameters[WorkParameter]!["marker"] = phase.Items is null && !phase.AllItems;
    parameters[WorkParameter]!["wholeLibrary"] = phase.AllItems || phase.OverTheLibrary;
    parameters[WorkParameter]!["changedDays"] = phase.ChangedDays && phase.Items is not null;
    return CreatePhaseJob(parameters, phase.StageIds, phase.Items ?? (phase.AllItems ? ActiveMinnexItemIds() : MarkerItem()));
  }

  private string CreatePhaseJob(JsonObject parameters, IReadOnlyList<StageId> stageIds, IReadOnlyList<string> items)
  {
    if (items.Count == 0)
    {
      throw new PipelineJobCreationException(PipelineErrorCode.ValidationError, "no_minnex_items", "The library has no minnex item to derive.");
    }

    // A job over the whole library, or seeded with one minnex item that stands for it, counts no photos in its name.
    var counted = parameters[WorkParameter]?["wholeLibrary"]?.GetValue<bool>() != true && parameters[WorkParameter]?["marker"]?.GetValue<bool>() != true;
    var (_, reasons, _) = ReadWork(parameters[WorkParameter]?.ToJsonString());
    using var document = JsonDocument.Parse(WithStageOrder(parameters, stageIds).ToJsonString());
    var created = jobs.Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        DerivationJobName(counted ? items.Count : null, reasons),
        stageIds,
        JobParams: document.RootElement.Clone(),
        SeedItems: items.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    return created.JobId;
  }

  /// <summary>
  /// The job parameters with the order its stages ask for: the stages that read who is in the photos after those that
  /// learn the people, and the pixel products and people readers after choosing a new visual copy, which their
  /// contracts do not order (<see cref="PipelineJobStageOrder"/>).
  /// </summary>
  private static JsonObject WithStageOrder(JsonObject parameters, IReadOnlyList<StageId> stageIds)
  {
    var readers = stageIds.Where(stage => PeopleReadingStages.Contains(stage.Value)).ToArray();
    var order = stageIds
        .Where(stage => LibraryLearningStages.Contains(stage.Value))
        .SelectMany(learning => readers.Select(reader => new PipelineStageOrder(learning, reader)))
        .ToList();
    if (stageIds.Contains(CopyStageContracts.ChooseVisualCopyStageId))
    {
      var pixelStages = IntentDerivationRoutes.For("pixel_products")!.StageIds.ToHashSet();
      foreach (var stage in stageIds.Where(stage => stage != CopyStageContracts.ChooseVisualCopyStageId
          && (pixelStages.Contains(stage) || PeopleReadingStages.Contains(stage.Value))))
      {
        order.Add(new PipelineStageOrder(CopyStageContracts.ChooseVisualCopyStageId, stage));
      }
    }

    return PipelineJobStageOrder.With(parameters, order);
  }

  /// <summary>
  /// One active minnex item, the seed of a job about the library: the sweeps that learn read every item whatever they are
  /// seeded with, and the days and trips, told by the job that the item stands for the library
  /// (<see cref="Stories.FindTripsStageExecutor.SeedsStandForTheLibrary"/>), work only where what changed in the library
  /// reaches, or make every day and trip again for a request of the engine about the whole library.
  /// </summary>
  private IReadOnlyList<string> MarkerItem()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal LIMIT 1;";
    return command.ExecuteScalar() is string id ? new[] { id } : Array.Empty<string>();
  }

  /// <summary>
  /// The name of the job that brings changes up to date, as a plain sentence from counts only: job lists show it,
  /// and a change's own label can name a person who is hidden, a place or a text the user wrote. Only the owner's own
  /// change sets are their changes: those the engine made itself (the copies it found) never are.
  /// </summary>
  private static string DerivationJobName(int? items, IReadOnlyList<EngineReason> reasons)
  {
    var what = items is { } count ? Photos(count) : "library";
    var own = reasons.Where(reason => reason.Kind == EngineReason.ChangeKind).Sum(reason => reason.ChangeSetIds.Count);
    return own switch
    {
      0 when reasons.Count > 0 && reasons.All(reason => reason.Topic == EngineReason.CopiesTopic) => $"Updating {what} after duplicate detection",
      0 => $"Updating {what}",
      1 => $"Updating {what} after your change",
      _ => string.Create(CultureInfo.InvariantCulture, $"Updating {what} after {own:N0} changes"),
    };
  }

  private IReadOnlyList<string> ActiveMinnexItemIds()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;";
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  private void WriteRuns(Action<SqliteCommand> write)
  {
    using var connection = PipelineSqlite.OpenInteractiveWriter(databasePath);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      write(command);
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
  }

  private static JsonObject Report(Dispatch dispatch, IReadOnlyList<IntentDerivationStatus> statuses) => new()
  {
    ["minnexItemIds"] = Strings(dispatch.Set.MinnexItemIds),
    ["personIds"] = Strings(dispatch.Set.PersonIds),
    ["wholeLibrary"] = dispatch.WholeLibrary,
    ["dimensions"] = Strings(dispatch.Dimensions),
    ["followUps"] = Strings(dispatch.FollowUps),
    ["phases"] = PhasesJson(dispatch.Phases),
    ["derivations"] = new JsonArray(statuses.Select(status => (JsonNode?)new JsonObject
    {
      ["derivation"] = status.Derivation,
      ["state"] = status.State,
      ["stageIds"] = Strings(status.StageIds),
      ["jobId"] = status.JobId,
      ["reason"] = status.Reason,
    }).ToArray()),
  };

  private static JsonArray PhasesJson(IEnumerable<Phase> phases) => new(phases.Select(phase => (JsonNode?)new JsonObject
  {
    ["stageIds"] = Strings(phase.StageIds.Select(stage => stage.Value)),
    ["allItems"] = phase.AllItems,
    ["minnexItemIds"] = phase.Items is null ? null : Strings(phase.Items),
    ["changedDays"] = phase.ChangedDays,
    ["overTheLibrary"] = phase.OverTheLibrary,
  }).ToArray());

  private static IEnumerable<Phase> ReadPhases(JsonNode? node) =>
      node is JsonArray array
          ? array.OfType<JsonObject>().Select(phase => new Phase(
              ReadStrings(phase["stageIds"]).Select(stage => new StageId(stage)).ToArray(),
              phase["allItems"]?.GetValue<bool>() == true,
              phase["minnexItemIds"] is JsonArray items ? ReadStrings(items) : null,
              phase["changedDays"]?.GetValue<bool>() == true,
              phase["overTheLibrary"]?.GetValue<bool>() == true))
          : Array.Empty<Phase>();

  private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)value).ToArray());

  private static IReadOnlyList<string> ReadStrings(JsonNode? node) =>
      node is JsonArray array ? array.Select(item => item!.GetValue<string>()).ToArray() : Array.Empty<string>();

  private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  /// <summary>One change set of the feed, as the dispatcher reads it.</summary>
  /// <param name="Origin">Who made the change set: the user, the engine (copies it found) or an import of earlier decisions.</param>
  private sealed record ChangeSet(long Cursor, string ChangeSetId, string Command, string Origin, IReadOnlyList<string> Derivations, IReadOnlyList<string> MinnexItemIds, IReadOnlyList<string> PersonIds)
  {
    public static ChangeSet From(JsonObject node) => new(
        node["cursor"]!.GetValue<long>(),
        node["changeSetId"]!.GetValue<string>(),
        node["command"]!.GetValue<string>(),
        node["origin"]!.GetValue<string>(),
        ReadStrings(node["derivations"]),
        ReadStrings(node["minnexItemIds"]),
        ReadStrings(node["personIds"]));
  }

  /// <summary>A change set with the stages, dimensions and query-time derivations that bring it up to date.</summary>
  private sealed record Dispatch(
      ChangeSet Set,
      IReadOnlyList<StageId> StageIds,
      IReadOnlyList<string> Dimensions,
      IReadOnlyList<(string Derivation, DerivationRoute? Route, IReadOnlyList<StageId> Registered, string? Reason)> Routes,
      bool WholeLibrary,
      IReadOnlyList<string> FollowUps)
  {
    /// <summary>The phases of a change about the library that follow its first job.</summary>
    public IReadOnlyList<Phase> Phases { get; init; } = Array.Empty<Phase>();

    /// <summary>The photos its job works on: the change set's own, or those within reach of the place records it changed.</summary>
    public IReadOnlyList<string> Items { get; init; } = Set.MinnexItemIds;

    /// <summary>A change of place records that are not the user's homes: its job seeds the photos within reach of them.</summary>
    public bool PlaceRecords { get; init; }

    /// <summary>For a change of the user's own homes, which runs over the whole library: the photos within reach of the records it changed.</summary>
    public IReadOnlyList<string>? PlaceScope { get; init; }

    public IReadOnlyList<IntentDerivationStatus> Statuses(string? jobId, string? failure) => Routes.Select(route =>
    {
      var stageIds = route.Registered.Select(stageId => stageId.Value).ToArray();
      if (route.Route is null)
      {
        return new IntentDerivationStatus(route.Derivation, "skipped", stageIds, Reason: route.Reason);
      }

      if (FollowUps.Contains(route.Derivation, StringComparer.Ordinal))
      {
        return new IntentDerivationStatus(route.Derivation, stageIds.Length == 0 ? "skipped" : "queued", stageIds, Reason: route.Reason);
      }

      return route.Route.Kind switch
      {
        DerivationRouteKind.Stages when stageIds.Length == 0 => new IntentDerivationStatus(route.Derivation, "skipped", stageIds, Reason: route.Reason),
        DerivationRouteKind.Stages when jobId is null => new IntentDerivationStatus(route.Derivation, "skipped", stageIds, Reason: failure),
        DerivationRouteKind.Stages => new IntentDerivationStatus(route.Derivation, "queued", stageIds, jobId, route.Reason),
        DerivationRouteKind.Leaves => new IntentDerivationStatus(route.Derivation, "published", stageIds),
        _ => new IntentDerivationStatus(route.Derivation, "on_read", stageIds),
      };
    }).ToArray();
  }

  /// <summary>
  /// One job of a change about the library: its stages, seeded with the photos it names, with every minnex item, with
  /// those of the days whose captions read what changed (<see cref="ChangedDays"/>), or with one that stands for them
  /// all. <see cref="OverTheLibrary"/> says a phase seeded with one item works over the whole library (the sweeps that
  /// learn the people); one over every item does too.
  /// </summary>
  private sealed record Phase(IReadOnlyList<StageId> StageIds, bool AllItems, IReadOnlyList<string>? Items = null, bool ChangedDays = false, bool OverTheLibrary = false);

  /// <summary>
  /// A derivation asked for after a change set's job ended, for its minnex items and the photos its people are in, for
  /// the change set's reason.
  /// </summary>
  private sealed record FollowUp(string Derivation, IReadOnlyList<string> MinnexItemIds, IReadOnlyList<string> PersonIds, EngineReason Reason);

  /// <summary>Follow-ups of one derivation and reason as one request, with the work it goes on with (null for a new work).</summary>
  private sealed record FollowUpRequest(string Derivation, IReadOnlyCollection<string> MinnexItemIds, EngineReason Reason, string? WorkId);

  /// <summary>A derivation job that has not ended, with what it works on and what to publish when it ends.</summary>
  private sealed class OpenJob
  {
    public OpenJob(string jobId, LibraryChangeCause cause, string workId, IReadOnlyList<EngineReason> reasons)
    {
      JobId = jobId;
      Cause = cause;
      WorkId = workId;
      Reasons = reasons;
      WorkKey = IntentDerivationDispatcher.WorkKey(reasons);
    }

    public string JobId { get; }

    /// <summary>Why the job's items changed: a user intent write, or a sweep that asked for a derivation.</summary>
    public LibraryChangeCause Cause { get; }

    /// <summary>The work the job belongs to, which the jobs made for the same reasons while it runs go on with.</summary>
    public string WorkId { get; }

    public IReadOnlyList<EngineReason> Reasons { get; }

    public string WorkKey { get; }

    public List<string> ChangeSetIds { get; } = new();

    public HashSet<string> MinnexItemIds { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Dimensions { get; } = new(StringComparer.Ordinal);

    public bool WholeLibrary { get; private set; }

    /// <summary>The derivations asked for once the job ended, with the minnex items and people they are for.</summary>
    public List<FollowUp> FollowUps { get; } = new();

    /// <summary>The phases of a change about the library still to run after this job.</summary>
    public List<Phase> Phases { get; } = new();

    /// <summary>The same change sets, now worked on by the job of their next phase.</summary>
    public OpenJob Continued(string jobId)
    {
      var next = new OpenJob(jobId, Cause, WorkId, Reasons);
      next.ChangeSetIds.AddRange(ChangeSetIds);
      next.Add(MinnexItemIds, WholeLibrary, Dimensions);
      next.FollowUps.AddRange(FollowUps);
      next.Phases.AddRange(Phases);
      return next;
    }

    public void AddFollowUps(IEnumerable<string> derivations, IReadOnlyList<string> minnexItemIds, IReadOnlyList<string> personIds, EngineReason reason)
    {
      foreach (var derivation in derivations)
      {
        FollowUps.Add(new FollowUp(derivation, minnexItemIds, personIds, reason));
      }
    }

    public void Add(IEnumerable<string> minnexItemIds, bool wholeLibrary, IEnumerable<string> dimensions)
    {
      MinnexItemIds.UnionWith(minnexItemIds);
      Dimensions.UnionWith(dimensions);
      WholeLibrary |= wholeLibrary;
    }
  }
}
