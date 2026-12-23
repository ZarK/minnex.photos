using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The background work the Activity shows, one line per work: the jobs whose parameters name one work
/// (<see cref="IntentDerivationDispatcher.WorkParameter"/>), with the engine's requests that wait for their job. A work
/// is the jobs made for the same reasons while an earlier one of them had not ended: the phases of a change about the
/// library, or the jobs of one reason that a sweep asked for batch by batch.
/// <list type="bullet">
/// <item><c>GET /api/app/work</c>: the works with a job that has not ended or a request that waits.</item>
/// <item><c>GET /api/app/work/{workId}</c>: one work with its steps, its photos and its times.</item>
/// </list>
/// A change about the whole library runs a job over every photo, which counts its photos like any job, or a job seeded
/// with one photo that stands for them all (<c>work.marker</c> in its parameters, as for an engine request about the
/// whole library), whose steps are working or done, without counts. Neither has photos of its own: a work with a job
/// about the whole library lists only the photos of its other jobs, such as what follows a change for the photos of its
/// people.
/// </summary>
/// <remarks>
/// A work can grow long: an import that keeps finding copies makes a job of them every few seconds, all one work. The
/// library never takes a job out and an ended job never changes, so the jobs of a work that ended are added up once and
/// kept: a read takes in the jobs made since the last read and those that had not ended then, and no other. A reason
/// tells a few of its ids, the newest first, with how many there are.
/// </remarks>
internal sealed class EngineWork
{
  /// <summary>The most change set ids and person ids of each reason in the list of works.</summary>
  public const int ListedIds = 20;

  /// <summary>
  /// The most ids of each kind a reason tells in a work's details: as many as one read of the changes by id takes. Their
  /// ids go in the request line of one <c>GET /api/app/intent/changes?ids=</c>, which may be 8 KB long: 100 change set
  /// ids of 50 characters take about 5 KB.
  /// </summary>
  public const int DetailIds = 100;

  /// <summary>How many works are kept added up besides those the last list read: those read last.</summary>
  private const int KeptWorks = 16;

  private const string WorkIdOfJob = "json_extract(job_params, '$.work.workId')";

  private static readonly string[] Unfinished = { "creating", "pending", "running", "paused", "resuming", "cancelling" };

  private static readonly string UnfinishedStates = JsonSerializer.Serialize(Unfinished);

  private readonly string databasePath;
  private readonly EngineWorkPhotos photos;
  private readonly object gate = new();
  private readonly LinkedList<Tally> kept = new();

  /// <summary>How many works the last list read: they are all kept, so a list of more than <see cref="KeptWorks"/> works reads each one's new jobs only.</summary>
  private int listed;

  public EngineWork(string databasePath, EngineWorkPhotos photos)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.photos = photos ?? throw new ArgumentNullException(nameof(photos));
  }

  public static LibrarySchemaPart SchemaPart { get; } = new("work", new[]
  {
    // The jobs of one work, through the work their parameters name.
    "CREATE INDEX IF NOT EXISTS idx_jobs_work ON jobs(json_extract(job_params, '$.work.workId'));",
  });

  /// <summary>
  /// The works with a job that has not ended, or with requests that wait for their job, oldest first:
  /// <c>[{ workId, state, wholeLibrary, reasons, progress, createdAt, startedAt, openJobIds, waiting }]</c>. The state is
  /// running, stopping (every job of it that has not ended is being cancelled), queued (nothing of it started yet),
  /// paused, waiting (for a stage that is not available here, or because its job could not be made), or done.
  /// <c>progress</c> is <c>{ done, total }</c> in photos, each photo once however many steps it goes through: the photos
  /// of the jobs that count their photos, and how many of them went through every step of their job (done, or failed);
  /// null while no job counts its photos. Each reason lists at most <see cref="ListedIds"/> change set ids and person
  /// ids.
  /// </summary>
  public JsonArray List(IReadOnlyList<EngineRequestPending> pending, IReadOnlyDictionary<string, string>? waitReasons = null)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var workIds = new List<string>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"SELECT DISTINCT {WorkIdOfJob} FROM jobs WHERE state IN (SELECT value FROM json_each($states)) AND {WorkIdOfJob} IS NOT NULL;";
      command.Parameters.AddWithValue("$states", UnfinishedStates);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        workIds.Add(reader.GetString(0));
      }
    }

    workIds.AddRange(pending.Select(request => request.WorkId).OfType<string>());
    var distinct = workIds.Distinct(StringComparer.Ordinal).ToArray();
    lock (gate)
    {
      listed = distinct.Length;
    }

    var works = distinct
        .Select(workId => Read(connection, workId, state =>
        {
          var effectiveWaitReasons = waitReasons is null || state is null
              ? waitReasons
              : DhashSegmentStore.WaitReasons(databasePath, state.Unfinished(), waitReasons);
          return Summary(workId, state, pending.Where(request => request.WorkId == workId).ToArray(), ListedIds, effectiveWaitReasons);
        }))
        .OrderBy(work => work["createdAt"]?.GetValue<string>() ?? "~", StringComparer.Ordinal);
    return new JsonArray(works.Select(work => (JsonNode?)work).ToArray());
  }

  /// <summary>
  /// One work, with what <see cref="List"/> tells (each reason with at most <see cref="DetailIds"/> ids of each kind)
  /// and its steps (each stage of its jobs, with the stages of the phases still to come and of the requests still
  /// waiting as <c>waiting</c>), when it ended (<c>completedAt</c>), and the photos it is for:
  /// <c>{ count, wholeLibrary }</c>, where <c>count</c> is the photos of its jobs that are not about the whole library,
  /// null while it has none of those: it works over the whole library, or its first job over photos is still to be made
  /// (between two phases, when <c>waiting.items</c> counts the photos it waits for) or being made. Null when no job or
  /// request has the work. <paramref name="waitReasons"/> tells why the subtasks of its open jobs wait
  /// (<see cref="PipelineSchedulerService.WaitReasons"/>).
  /// </summary>
  public JsonObject? Detail(string workId, IReadOnlyList<EngineRequestPending> pending, IReadOnlyDictionary<string, string> waitReasons)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var waiting = pending.Where(request => request.WorkId == workId).ToArray();
    return Read(connection, workId, state =>
    {
      if (state is null && waiting.Length == 0)
      {
        return null;
      }

      var effectiveWaitReasons = state is null
          ? waitReasons
          : DhashSegmentStore.WaitReasons(databasePath, state.Unfinished(), waitReasons);
      var work = Summary(workId, state, waiting, DetailIds, effectiveWaitReasons);
      var wholeLibrary = work["wholeLibrary"]!.GetValue<bool>();
      var steps = state?.Steps(effectiveWaitReasons) ?? new JsonArray();
      var byStage = steps.OfType<JsonObject>().ToDictionary(step => step["stageId"]!.GetValue<string>(), StringComparer.Ordinal);
      var laterStages = PlannedPhases(connection, state?.Open ?? Array.Empty<WorkJob>())
          .Concat(waiting.SelectMany(request => IntentDerivationRoutes.For(request.Derivation)?.StageIds.Select(stageId => stageId.Value) ?? Array.Empty<string>()))
          .Distinct(StringComparer.Ordinal);
      foreach (var stageId in laterStages)
      {
        if (!byStage.TryGetValue(stageId, out var existing))
        {
          var step = new JsonObject { ["stageId"] = stageId, ["state"] = "waiting" };
          steps.Add(step);
          byStage[stageId] = step;
        }
        else if (existing["state"]?.GetValue<string>() is not ("running" or "paused" or "waiting"))
        {
          existing["state"] = "waiting";
        }
      }

      if (steps.Any(step => step!["failed"]?.GetValue<long>() > 0))
      {
        var kinds = FailureKinds(connection, workId);
        foreach (var step in steps.OfType<JsonObject>())
        {
          if (kinds.TryGetValue(step["stageId"]!.GetValue<string>(), out var ofStep))
          {
            step["failures"] = new JsonArray(ofStep
                .OrderByDescending(kind => kind.Value)
                .ThenBy(kind => kind.Key, StringComparer.Ordinal)
                .Select(kind => (JsonNode?)new JsonObject { ["kind"] = kind.Key, ["items"] = kind.Value })
                .ToArray());
          }
        }
      }

      work["completedAt"] = state is { Open.Count: 0 } && waiting.Length == 0 ? state.Ended.CompletedAt : null;
      work["steps"] = steps;
      work["photos"] = new JsonObject
      {
        ["count"] = photos.Of(workId)?.Photos?.Cardinality is > 0 and var count ? count : null,
        ["wholeLibrary"] = wholeLibrary,
      };
      return work;
    });
  }

  /// <summary>
  /// How many photos failed in each stage of a work's jobs for each kind of failure (<see cref="StepFailureKinds"/>), by
  /// stage id. It reads the failed rows of the stages that count failed photos, and gives the kind of each stored
  /// failure, never its text.
  /// </summary>
  private static Dictionary<string, Dictionary<string, long>> FailureKinds(SqliteConnection connection, string workId)
  {
    var kinds = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT s.stage_id, i.error_message, COUNT(*)
        FROM jobs AS j
        JOIN job_subtasks AS s ON s.job_id = j.id AND s.failed_items > 0
        JOIN job_subtask_items AS i ON i.subtask_id = s.id AND i.state = 'failed'
        WHERE {WorkIdOfJob.Replace("job_params", "j.job_params", StringComparison.Ordinal)} = $work
        GROUP BY s.stage_id, i.error_message;
        """;
    command.Parameters.AddWithValue("$work", workId);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var stage = reader.GetString(0);
      if (!kinds.TryGetValue(stage, out var ofStage))
      {
        ofStage = new Dictionary<string, long>(StringComparer.Ordinal);
        kinds[stage] = ofStage;
      }

      var kind = StepFailureKinds.Of(reader.IsDBNull(1) ? null : reader.GetString(1));
      ofStage[kind] = ofStage.GetValueOrDefault(kind) + reader.GetInt64(2);
    }

    return kinds;
  }

  /// <summary>
  /// Brings the kept tally of a work up to date (the jobs made since the last read, and those that had not ended then)
  /// and gives it to <paramref name="use"/>, null when no job has the work, while no other read changes it. The works
  /// the last list read are never let go for another: a list reads all of them in turn.
  /// </summary>
  private T Read<T>(SqliteConnection connection, string workId, Func<WorkState?, T> use)
  {
    Tally tally;
    lock (gate)
    {
      tally = kept.FirstOrDefault(entry => entry.WorkId == workId) ?? new Tally(workId);
      kept.Remove(tally);
      kept.AddFirst(tally);
      while (kept.Count > KeptWorks + listed)
      {
        kept.RemoveLast();
      }
    }

    lock (tally)
    {
      var open = new List<WorkJob>();
      foreach (var job in NewOrOpenJobs(connection, workId, tally))
      {
        tally.Seen = Math.Max(tally.Seen, job.RowId);
        if (Unfinished.Contains(job.State))
        {
          open.Add(job);
        }
        else
        {
          tally.Ended.Add(job);
          tally.Reasons.Add(job.Reasons);
        }
      }

      tally.Open = open.Select(job => job.RowId).ToArray();
      return use(tally.Ended.Jobs == 0 && open.Count == 0 ? null : new WorkState(tally.Ended, tally.Reasons, open));
    }
  }

  /// <summary>The jobs of a work made after the tally's last read, and those that had not ended then, with their stages.</summary>
  private static List<WorkJob> NewOrOpenJobs(SqliteConnection connection, string workId, Tally tally)
  {
    const string Columns = """
        rowid, id, state, created_at, started_at, completed_at, total_items, completed_items + failed_items,
        COALESCE(json_extract(job_params, '$.work.wholeLibrary'), 0), COALESCE(json_extract(job_params, '$.work.marker'), 0),
        json_extract(job_params, '$.work.reasons')
        """;
    var jobs = new List<WorkJob>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"""
          SELECT {Columns} FROM jobs WHERE {WorkIdOfJob} = $work AND rowid > $seen
          UNION ALL
          SELECT {Columns} FROM jobs WHERE rowid IN (SELECT value FROM json_each($open)) AND rowid <= $seen
          ORDER BY 1;
          """;
      command.Parameters.AddWithValue("$work", workId);
      command.Parameters.AddWithValue("$seen", tally.Seen);
      command.Parameters.AddWithValue("$open", JsonSerializer.Serialize(tally.Open));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        jobs.Add(new WorkJob(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8) != 0,
            reader.GetInt64(9) != 0,
            !reader.IsDBNull(10) && JsonNode.Parse(reader.GetString(10)) is JsonArray reasons ? reasons.OfType<JsonObject>().Select(EngineReason.FromJson).ToArray() : Array.Empty<EngineReason>()));
      }
    }

    if (jobs.Count == 0)
    {
      return jobs;
    }

    var byJob = jobs.ToDictionary(job => job.JobId, StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT job_id, stage_id, state, total_items, completed_items, failed_items, id
          FROM job_subtasks WHERE job_id IN (SELECT value FROM json_each($jobs))
          ORDER BY rowid;
          """;
      command.Parameters.AddWithValue("$jobs", JsonSerializer.Serialize(byJob.Keys));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        byJob[reader.GetString(0)].Subtasks.Add(new WorkSubtask(reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), reader.GetString(6)));
      }
    }

    return jobs;
  }

  private static JsonObject Summary(string workId, WorkState? state, IReadOnlyList<EngineRequestPending> waiting, int listedIds, IReadOnlyDictionary<string, string>? waitReasons = null)
  {
    var sums = state?.Sums() ?? new JobSums();
    var open = state?.Open ?? Array.Empty<WorkJob>();
    var runState = open.Count > 0 && open.All(job => job.State == "cancelling") ? "stopping"
        : open.Any(job => job.State is "running" or "resuming" or "cancelling") ? "running"
        : open.Any(job => job.State is "creating" or "pending") ? "queued"
        : open.Count > 0 ? "paused"
        : waiting.Any(request => request.Waiting is not null) ? "waiting"
        : waiting.Count > 0 ? "queued"
        : "done";
    var waitingForTurn = false;
    if (runState == "running" && state is not null && waitReasons is { Count: > 0 })
    {
      var unfinished = open
          .SelectMany(job => job.Subtasks)
          .Where(subtask => subtask.State is "pending" or "running")
          .ToArray();
      if (unfinished.Length > 0
          && unfinished.All(subtask => waitReasons.ContainsKey(subtask.SubtaskId))
          && unfinished.Any(subtask => waitReasons.TryGetValue(subtask.SubtaskId, out var reason)
              && reason is PipelineWaitReason.Turn or PipelineWaitReason.Permit or PipelineWaitReason.Threshold or PipelineWaitReason.PictureIndex))
      {
        waitingForTurn = true;
      }
    }

    var stopped = waiting.Select(request => request.Waiting).OfType<EngineRequestWaiting>().ToArray();
    return new JsonObject
    {
      ["workId"] = workId,
      ["state"] = runState,
      ["waitingForTurn"] = waitingForTurn,
      // What runs or waits now: a work whose phase over the whole library ended and that runs over a few photos now says so.
      ["wholeLibrary"] = open.Count + waiting.Count > 0 ? open.Any(job => job.WholeLibrary) || waiting.Any(request => request.WholeLibrary) : sums.WholeLibrary,
      ["reasons"] = new JsonArray(Reasons(state, waiting).Select(reason => (JsonNode?)reason.ToJson(listedIds)).ToArray()),
      ["progress"] = sums.CountedJobs == 0 ? null : new JsonObject
      {
        ["done"] = sums.Done,
        ["total"] = sums.Items,
      },
      ["createdAt"] = sums.CreatedAt,
      ["startedAt"] = sums.StartedAt,
      ["openJobIds"] = new JsonArray(open.Select(job => (JsonNode?)job.JobId).ToArray()),
      ["waiting"] = waiting.Count == 0 ? null : new JsonObject
      {
        ["items"] = waiting.Sum(request => request.Items),
        ["stageIds"] = new JsonArray(stopped.SelectMany(wait => wait.StageIds).Distinct(StringComparer.Ordinal).Select(id => (JsonNode?)id).ToArray()),
        ["code"] = stopped.Select(wait => wait.Code).OfType<string>().FirstOrDefault(),
      },
    };
  }

  /// <summary>The reasons of a work: those of its ended jobs as kept, with those of its open jobs and waiting requests.</summary>
  private static IReadOnlyList<EngineReason> Reasons(WorkState? state, IReadOnlyList<EngineRequestPending> waiting) =>
      (state?.Reasons ?? new WorkReasons()).With((state?.Open ?? Array.Empty<WorkJob>()).SelectMany(job => job.Reasons).Concat(waiting.Select(request => request.Reason)));

  /// <summary>The stages of the phases a change about the library still has to run after its running job.</summary>
  private static IEnumerable<string> PlannedPhases(SqliteConnection connection, IReadOnlyList<WorkJob> open)
  {
    if (open.Count == 0)
    {
      return Array.Empty<string>();
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT report FROM intent_derivation_runs
        WHERE job_id IN (SELECT value FROM json_each($jobs)) AND state = 'running' AND json_array_length(report, '$.phases') > 0
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$jobs", JsonSerializer.Serialize(open.Select(job => job.JobId)));
    return command.ExecuteScalar() is string report && JsonNode.Parse(report)?["phases"] is JsonArray phases
        ? phases.OfType<JsonObject>().SelectMany(phase => phase["stageIds"]?.AsArray().Select(stageId => stageId!.GetValue<string>()) ?? Array.Empty<string>()).ToArray()
        : Array.Empty<string>();
  }

  /// <summary>One job of a work, with its reasons and stages.</summary>
  /// <param name="Done">Its photos that went through every step of it, done or failed.</param>
  /// <param name="WholeLibrary">The job is about the whole library: it has no photos of its own.</param>
  /// <param name="Marker">The job is seeded with one photo that stands for the library: its stages have no counts of photos.</param>
  private sealed record WorkJob(long RowId, string JobId, string State, string CreatedAt, string? StartedAt, string? CompletedAt, long Items, long Done, bool WholeLibrary, bool Marker, IReadOnlyList<EngineReason> Reasons)
  {
    public List<WorkSubtask> Subtasks { get; } = new();
  }

  private sealed record WorkSubtask(string StageId, string State, long Total, long Completed, long Failed, string SubtaskId);

  /// <summary>A work as one read sees it: what its ended jobs add up to, and its jobs that have not ended.</summary>
  private sealed record WorkState(JobSums Ended, WorkReasons Reasons, IReadOnlyList<WorkJob> Open)
  {
    /// <summary>What all its jobs add up to.</summary>
    public JobSums Sums()
    {
      var sums = Ended.Copy();
      foreach (var job in Open)
      {
        sums.Add(job);
      }

      return sums;
    }

    /// <summary>The subtasks of its open jobs that have not ended, with their stages.</summary>
    public IEnumerable<(string SubtaskId, string StageId)> Unfinished() =>
        Open.SelectMany(job => job.Subtasks).Where(subtask => subtask.State is "pending" or "running").Select(subtask => (subtask.SubtaskId, subtask.StageId));

    /// <summary>
    /// Its steps: the stages of its jobs in the order they were made, each <c>{ stageId, state, waiting, done, total,
    /// failed }</c> summed over the jobs that ran it. In a work's details a step with failed photos also has
    /// <c>failures</c>: <c>[{ kind, items }]</c>, the photos that failed for each kind of failure, the most first. While one of them has not ended the state is running, paused or
    /// waiting; once all ended it is failed when one failed, cancelled when all were, else done. <c>waiting</c> tells why
    /// a step of the open jobs waits while none of its subtasks works (picture index, turn, permit, threshold or
    /// upstream), else null.
    /// The counts are those of the jobs that count their photos: a step that only jobs seeded with one photo that stands
    /// for the library ran has none.
    /// </summary>
    public JsonArray Steps(IReadOnlyDictionary<string, string> waitReasons)
    {
      var waiting = Waiting(waitReasons);
      return new(Sums().Steps.Select(step =>
      {
        var state = step.Running + step.Paused + step.Pending > 0
            ? step.Running > 0 ? "running" : step.Paused > 0 ? "paused" : "waiting"
            : step.FailedSubtasks > 0 ? "failed"
            : step.Cancelled == step.Count ? "cancelled"
            : "done";
        var json = new JsonObject { ["stageId"] = step.StageId, ["state"] = state, ["waiting"] = waiting.GetValueOrDefault(step.StageId) };
        if (step.Counted > 0)
        {
          json["done"] = step.Done;
          json["total"] = step.Total;
          json["failed"] = step.Failed;
        }

        return (JsonNode?)json;
      }).ToArray());
    }

    /// <summary>
    /// Why each stage of the open jobs waits, by stage id: none while one of its subtasks works, else the first reason
    /// of picture index, turn, permit, threshold and upstream its subtasks wait for.
    /// </summary>
    private Dictionary<string, string> Waiting(IReadOnlyDictionary<string, string> waitReasons)
    {
      var order = new[] { PipelineWaitReason.PictureIndex, PipelineWaitReason.Turn, PipelineWaitReason.Permit, PipelineWaitReason.Threshold, PipelineWaitReason.Upstream };
      var waiting = new Dictionary<string, string>(StringComparer.Ordinal);
      foreach (var stage in Open.SelectMany(job => job.Subtasks).Where(subtask => subtask.State is "pending" or "running").GroupBy(subtask => subtask.StageId, StringComparer.Ordinal))
      {
        if (stage.Any(subtask => subtask.State == "running" && !waitReasons.ContainsKey(subtask.SubtaskId)))
        {
          continue;
        }

        var reasons = stage.Select(subtask => waitReasons.GetValueOrDefault(subtask.SubtaskId)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (order.FirstOrDefault(reasons.Contains) is { } reason)
        {
          waiting[stage.Key] = reason;
        }
      }

      return waiting;
    }
  }

  /// <summary>
  /// What jobs of a work add up to: how many, how many count their photos and how many photos those have and have done,
  /// the first and last times, whether one is about the whole library, and their stages summed stage by stage in the
  /// order they were made.
  /// </summary>
  private sealed class JobSums
  {
    private readonly Dictionary<string, StepSums> byStage = new(StringComparer.Ordinal);

    public int Jobs { get; private set; }

    /// <summary>The jobs that count their photos: all but those seeded with one photo that stands for the library.</summary>
    public int CountedJobs { get; private set; }

    public long Items { get; private set; }

    /// <summary>The photos of the jobs that count their photos that went through every step of their job.</summary>
    public long Done { get; private set; }

    public string? CreatedAt { get; private set; }

    public string? StartedAt { get; private set; }

    public string? CompletedAt { get; private set; }

    public bool WholeLibrary { get; private set; }

    public List<StepSums> Steps { get; } = new();

    public void Add(WorkJob job)
    {
      Jobs++;
      CountedJobs += job.Marker ? 0 : 1;
      Items += job.Marker ? 0 : job.Items;
      Done += job.Marker ? 0 : job.Done;
      CreatedAt = Earliest(CreatedAt, job.CreatedAt);
      StartedAt = Earliest(StartedAt, job.StartedAt);
      CompletedAt = string.CompareOrdinal(job.CompletedAt, CompletedAt) > 0 ? job.CompletedAt : CompletedAt;
      WholeLibrary |= job.WholeLibrary;
      foreach (var subtask in job.Subtasks)
      {
        if (!byStage.TryGetValue(subtask.StageId, out var step))
        {
          step = new StepSums(subtask.StageId);
          byStage[subtask.StageId] = step;
          Steps.Add(step);
        }

        step.Add(subtask, counted: !job.Marker);
      }
    }

    public JobSums Copy()
    {
      var copy = new JobSums { Jobs = Jobs, CountedJobs = CountedJobs, Items = Items, Done = Done, CreatedAt = CreatedAt, StartedAt = StartedAt, CompletedAt = CompletedAt, WholeLibrary = WholeLibrary };
      foreach (var step in Steps)
      {
        var stepCopy = step with { };
        copy.byStage[step.StageId] = stepCopy;
        copy.Steps.Add(stepCopy);
      }

      return copy;
    }

    private static string? Earliest(string? first, string? next) => first is null || (next is not null && string.CompareOrdinal(next, first) < 0) ? next : first;
  }

  /// <summary>
  /// One stage summed over the jobs that ran it: the photos of those that count them, and how many of its runs are in
  /// each state.
  /// </summary>
  private sealed record StepSums(string StageId)
  {
    public long Total { get; private set; }

    public long Done { get; private set; }

    public long Failed { get; private set; }

    public long Running { get; private set; }

    public long Paused { get; private set; }

    public long Pending { get; private set; }

    public long FailedSubtasks { get; private set; }

    public long Cancelled { get; private set; }

    public long Count { get; private set; }

    /// <summary>Its runs in jobs that count their photos.</summary>
    public long Counted { get; private set; }

    public void Add(WorkSubtask subtask, bool counted)
    {
      if (counted)
      {
        Total += subtask.Total;
        Done += subtask.Completed + subtask.Failed;
        Failed += subtask.Failed;
        Counted++;
      }

      Running += subtask.State == "running" ? 1 : 0;
      Paused += subtask.State == "paused" ? 1 : 0;
      Pending += subtask.State == "pending" ? 1 : 0;
      FailedSubtasks += subtask.State == "failed" ? 1 : 0;
      Cancelled += subtask.State == "cancelled" ? 1 : 0;
      Count++;
    }
  }

  /// <summary>
  /// The reasons of a work's ended jobs, one for each key in the order they came, each with the ids of all that have
  /// it in the order they came and their counts added up.
  /// </summary>
  private sealed class WorkReasons
  {
    private readonly Dictionary<string, Gathered> byKey = new(StringComparer.Ordinal);
    private readonly List<Gathered> order = new();

    public void Add(IEnumerable<EngineReason> reasons)
    {
      foreach (var reason in reasons)
      {
        if (!byKey.TryGetValue(reason.Key, out var gathered))
        {
          gathered = new Gathered(reason);
          byKey[reason.Key] = gathered;
          order.Add(gathered);
        }

        gathered.Add(reason, null);
      }
    }

    /// <summary>
    /// These reasons with <paramref name="more"/> (of jobs that have not ended, and requests that wait) added, without
    /// keeping them: the ids of each newest first.
    /// </summary>
    public IReadOnlyList<EngineReason> With(IEnumerable<EngineReason> more)
    {
      var added = new Dictionary<string, Gathered>(StringComparer.Ordinal);
      var newKeys = new List<Gathered>();
      foreach (var reason in more)
      {
        var known = byKey.GetValueOrDefault(reason.Key);
        if (!added.TryGetValue(reason.Key, out var gathered))
        {
          gathered = new Gathered(known?.First ?? reason);
          added[reason.Key] = gathered;
          if (known is null)
          {
            newKeys.Add(gathered);
          }
        }

        gathered.Add(reason, known);
      }

      return order.Select(gathered => gathered.Reason(added.GetValueOrDefault(gathered.First.Key)))
          .Concat(newKeys.Select(gathered => gathered.Reason(null)))
          .ToArray();
    }

    /// <summary>One reason gathered: the ids of all that have it, in the order they came, and the counts added up.</summary>
    private sealed class Gathered(EngineReason first)
    {
      private readonly List<string> changeSetIds = new();
      private readonly HashSet<string> knownChangeSets = new(StringComparer.Ordinal);
      private readonly List<string> personIds = new();
      private readonly HashSet<string> knownPeople = new(StringComparer.Ordinal);
      private int? items;
      private int? workouts;

      public EngineReason First { get; } = first;

      /// <summary>Adds a reason's ids that neither this nor <paramref name="kept"/> has, and its counts.</summary>
      public void Add(EngineReason reason, Gathered? kept)
      {
        changeSetIds.AddRange(reason.ChangeSetIds.Where(id => kept?.knownChangeSets.Contains(id) != true && knownChangeSets.Add(id)));
        personIds.AddRange(reason.PersonIds.Where(id => kept?.knownPeople.Contains(id) != true && knownPeople.Add(id)));
        items = Sum(items, reason.Items);
        workouts = Sum(workouts, reason.Workouts);
      }

      /// <summary>The reason with its ids newest first, and with what <paramref name="added"/> adds.</summary>
      public EngineReason Reason(Gathered? added) => First with
      {
        ChangeSetIds = NewestFirst(changeSetIds, added?.changeSetIds),
        PersonIds = NewestFirst(personIds, added?.personIds),
        Items = added is null ? items : Sum(items, added.items),
        Workouts = added is null ? workouts : Sum(workouts, added.workouts),
      };

      private static string[] NewestFirst(List<string> ids, List<string>? newer)
      {
        var all = new string[ids.Count + (newer?.Count ?? 0)];
        newer?.CopyTo(all, 0);
        ids.CopyTo(all, newer?.Count ?? 0);
        Array.Reverse(all, 0, newer?.Count ?? 0);
        Array.Reverse(all, newer?.Count ?? 0, ids.Count);
        return all;
      }

      private static int? Sum(int? total, int? more) => total is null && more is null ? null : (total ?? 0) + (more ?? 0);
    }
  }

  /// <summary>The kept tally of one work: what its ended jobs add up to, the last job read, and its jobs that had not ended.</summary>
  private sealed class Tally(string workId)
  {
    public string WorkId { get; } = workId;

    public long Seen { get; set; }

    public IReadOnlyList<long> Open { get; set; } = Array.Empty<long>();

    public JobSums Ended { get; } = new();

    public WorkReasons Reasons { get; } = new();
  }
}

/// <summary>The routes of the background work (<see cref="EngineWork"/>).</summary>
internal static class EngineWorkEndpoints
{
  public static IEndpointRouteBuilder MapWork(this IEndpointRouteBuilder app, EngineWork work, EngineDerivationRequests requests)
  {
    var read = new[] { HttpMethods.Get, HttpMethods.Head };
    app.MapMethods("/api/app/work", read, (HttpContext context, PipelineSchedulerService scheduler) => Results.Json(new JsonObject
    {
      ["work"] = work.List(requests.Snapshot(), scheduler.WaitReasons()),
      ["traceId"] = SidecarApi.ReadTraceId(context),
      ["spanId"] = SidecarApi.ReadSpanId(context),
    }));
    app.MapMethods("/api/app/work/{workId}", read, (HttpContext context, PipelineSchedulerService scheduler, string workId) => work.Detail(workId, requests.Snapshot(), scheduler.WaitReasons()) is { } detail
        ? Results.Json(new JsonObject { ["work"] = detail, ["traceId"] = SidecarApi.ReadTraceId(context), ["spanId"] = SidecarApi.ReadSpanId(context) })
        : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Work '{workId}' was not found."));
    return app;
  }
}
