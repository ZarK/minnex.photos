namespace Minnex.Photos.Sidecar;

using Minnex.Photos.Pipeline;

/// <summary>
/// Why a step of a job waits, as the pipeline map shows it (<c>waiting</c> of a subtask in <c>GET /api/app/jobs/{id}</c>
/// and of a step in <c>GET /api/app/work/{workId}</c>).
/// </summary>
internal static class PipelineWaitReason
{
  /// <summary>It could run, but the slots or the whole-library turns are held by other steps.</summary>
  public const string Turn = "turn";

  /// <summary>It has a turn and work, but its lanes wait for a CPU permit.</summary>
  public const string Permit = "permit";

  /// <summary>A whole-library step that has fewer photos ready than it gathers before a pass, while its upstream steps still give it more.</summary>
  public const string Threshold = "threshold";

  /// <summary>It has nothing to work on until its upstream steps give it photos.</summary>
  public const string Upstream = "upstream";

  /// <summary>
  /// It looks up the picture index of a library made before the index, which is still being filled: its photos are
  /// handed back until the library's photos are in it (<see cref="DhashSegmentStore"/>).
  /// </summary>
  public const string PictureIndex = "picture_index";
}

/// <summary>Whose work a job is, which decides whose steps get a turn first.</summary>
internal enum TurnClass
{
  /// <summary>Work the user's own write caused (<see cref="PipelineJobPlan.HighPriority"/>): its steps go first.</summary>
  UserWrite = 0,

  /// <summary>Imports and the other jobs the user started.</summary>
  Regular = 1,

  /// <summary>A follow-up the engine asked for itself (<see cref="PipelineJobPlan.FollowUp"/>): its steps run on the turns nothing else needs.</summary>
  FollowUp = 2,
}

/// <summary>The two kinds of turns the scheduler hands out.</summary>
internal enum TurnPool
{
  /// <summary>The slots of the steps that work photo by photo.</summary>
  Steps,

  /// <summary>The turns of the whole-library steps (convergence sweeps).</summary>
  Sweeps,
}

/// <summary>A job as the turns see it: whose work it is, whether it is an import, its age and its own limits.</summary>
internal sealed record TurnJob(string JobId, TurnClass Class, bool Import, string CreatedAt, int StepSlots, int SweepTurns)
{
  public int Limit(TurnPool pool) => pool == TurnPool.Sweeps ? SweepTurns : StepSlots;
}

/// <summary>One step of a job that holds a turn or waits for one.</summary>
internal sealed record TurnStep(string SubtaskId, TurnJob Job, StageId StageId, TurnPool Pool, int Tier, int Priority, string CreatedAt);

/// <summary>
/// A step that holds a turn. <paramref name="InFlight"/>: it has a batch claimed or executing, so a turn taken from it
/// comes free only once that batch is done. <paramref name="Draining"/>: it works off such a batch after its turn was
/// taken; its turn is already on its way to another step. <paramref name="Walks"/>: it walks its job's sources on a
/// thread of its own until it walked them all, so its turn is never taken back.
/// </summary>
internal sealed record TurnHolder(TurnStep Step, bool InFlight, bool Draining = false, bool Walks = false);

/// <param name="MayStart">Asked, in the order of the turns, of each step a turn would go to: false leaves it waiting.</param>
internal sealed record TurnRequest(
    int StepSlots,
    int SweepTurns,
    IReadOnlyList<TurnHolder> Holders,
    IReadOnlyList<TurnStep> Candidates,
    IReadOnlyDictionary<StageId, int> StageCaps,
    Func<TurnStep, bool> MayStart);

/// <summary>
/// What one round of turns decided: the steps that get a turn, the steps whose turn is taken back (they finish the
/// batch in hand and claim no other), and the steps that wait for a turn.
/// </summary>
internal sealed record TurnPlan(IReadOnlyList<TurnStep> Granted, IReadOnlyList<string> Revoked, IReadOnlyList<TurnStep> Waiting);

/// <summary>
/// Hands out the scheduler's turns, one round per dispatch pass, with no clock and no library: the steps that work
/// photo by photo get slots, the whole-library steps get the few sweep turns. A step waits in this order:
/// <list type="number">
/// <item>whose work it is: the user's own writes, then imports and other jobs, then the engine's own follow-ups, which
/// only get turns nothing else waits for;</item>
/// <item>a step passed over <see cref="MaxPassOvers"/> times (a turn went to another step while it waited) goes next,
/// the one waiting longest first, so no job starves another of its class;</item>
/// <item>the older job first, then inside a job the earlier column (tier) and the better priority.</item>
/// </list>
/// One sweep turn is kept for the oldest import that has a whole-library step to run: while it holds none, its first
/// step goes ahead of every other. A whole-library step that holds a turn another step is entitled to (the kept turn,
/// or a turn held by a step of a lower class) gives it back after the batch in hand. A step that works photo by photo
/// keeps its slot while it has photos, unless it is a follow-up's and a step of an import or of a user's write cannot
/// start without it, or an earlier step of its own job waits for a slot: then it gives its slot back after the batch
/// in hand, and waits for a slot no other job needs.
/// </summary>
internal sealed class PipelineTurnPlanner
{
  /// <summary>How many times a step may be passed over before it goes next.</summary>
  public const int MaxPassOvers = 3;

  private readonly Dictionary<string, Wait> waits = new(StringComparer.Ordinal);
  private long round;

  public TurnPlan Plan(TurnRequest request)
  {
    ArgumentNullException.ThrowIfNull(request);
    round++;
    var granted = new List<TurnStep>();
    var revoked = new List<string>();
    var waiting = new List<TurnStep>();
    var heldByStage = new Dictionary<StageId, int>();
    foreach (var holder in request.Holders)
    {
      heldByStage[holder.Step.StageId] = heldByStage.GetValueOrDefault(holder.Step.StageId) + 1;
    }

    foreach (var candidate in request.Candidates)
    {
      waits.TryAdd(candidate.SubtaskId, new Wait(round));
    }

    foreach (var pool in new[] { TurnPool.Sweeps, TurnPool.Steps })
    {
      var holders = request.Holders.Where(holder => holder.Step.Pool == pool).ToList();
      var candidates = request.Candidates.Where(candidate => candidate.Pool == pool).ToList();
      var poolLimit = pool == TurnPool.Sweeps ? request.SweepTurns : request.StepSlots;
      var heldByJob = new Dictionary<string, int>(StringComparer.Ordinal);
      foreach (var holder in holders)
      {
        heldByJob[holder.Step.Job.JobId] = heldByJob.GetValueOrDefault(holder.Step.Job.JobId) + 1;
      }

      var free = poolLimit - holders.Count;
      var excessRevoked = new HashSet<string>(StringComparer.Ordinal);
      var activeHolders = holders.Where(holder => !holder.Draining).ToList();

      // Trim excess non-draining, non-Walks holders whenever a job's live limit (for example switching to Gently)
      // drops below the active holder count, even when no candidates are waiting. Latest steps revoke first so
      // front-of-pipeline steps keep running.
      foreach (var group in activeHolders.GroupBy(holder => holder.Step.Job.JobId, StringComparer.Ordinal))
      {
        var excess = group.Count() - group.First().Step.Job.Limit(pool);
        if (excess <= 0)
        {
          continue;
        }

        foreach (var holder in group
            .Where(holder => !holder.Walks)
            .OrderByDescending(holder => holder.Step, Comparer<TurnStep>.Create(CompareHeld))
            .Take(excess))
        {
          excessRevoked.Add(holder.Step.SubtaskId);
          revoked.Add(holder.Step.SubtaskId);
          if (!holder.InFlight)
          {
            free++;
            heldByJob[holder.Step.Job.JobId]--;
            heldByStage[holder.Step.StageId]--;
          }
        }
      }

      var remainingActive = activeHolders.Where(holder => !excessRevoked.Contains(holder.Step.SubtaskId)).ToList();
      var poolExcess = remainingActive.Count - poolLimit;
      if (poolExcess > 0)
      {
        foreach (var holder in remainingActive
            .Where(holder => !holder.Walks)
            .OrderByDescending(holder => holder.Step, Comparer<TurnStep>.Create(CompareHeld))
            .Take(poolExcess))
        {
          excessRevoked.Add(holder.Step.SubtaskId);
          revoked.Add(holder.Step.SubtaskId);
          if (!holder.InFlight)
          {
            free++;
            heldByJob[holder.Step.Job.JobId]--;
            heldByStage[holder.Step.StageId]--;
          }
        }
      }

      if (candidates.Count == 0)
      {
        continue;
      }

      // Excess holders already revoked above must not be revoked a second time by TakeBack: in-flight ones are now
      // draining (releasing their slot once their current batch completes), while idle ones already freed their slot.
      var effectiveHolders = excessRevoked.Count == 0
          ? holders
          : holders
              .Where(holder => !excessRevoked.Contains(holder.Step.SubtaskId) || holder.InFlight)
              .Select(holder => excessRevoked.Contains(holder.Step.SubtaskId) ? holder with { Draining = true } : holder)
              .ToList();

      var ordered = candidates.Order(Comparer<TurnStep>.Create(CompareWaiting)).ToList();
      var kept = pool == TurnPool.Sweeps ? KeptTurn(effectiveHolders, ordered) : null;
      if (kept is not null)
      {
        ordered.Remove(kept);
        ordered.Insert(0, kept);
      }

      foreach (var holder in TakeBack(pool, effectiveHolders, ordered, kept, free, heldByJob, request.MayStart))
      {
        revoked.Add(holder.Step.SubtaskId);
        if (!holder.InFlight)
        {
          free++;
          heldByJob[holder.Step.Job.JobId]--;
          heldByStage[holder.Step.StageId]--;
        }
      }

      var grantedHere = new HashSet<string>(StringComparer.Ordinal);
      foreach (var candidate in ordered)
      {
        if (free <= 0)
        {
          break;
        }

        if (heldByJob.GetValueOrDefault(candidate.Job.JobId) >= candidate.Job.Limit(pool)
            || (request.StageCaps.TryGetValue(candidate.StageId, out var cap) && heldByStage.GetValueOrDefault(candidate.StageId) >= cap)
            || !request.MayStart(candidate))
        {
          continue;
        }

        granted.Add(candidate);
        grantedHere.Add(candidate.SubtaskId);
        free--;
        heldByJob[candidate.Job.JobId] = heldByJob.GetValueOrDefault(candidate.Job.JobId) + 1;
        heldByStage[candidate.StageId] = heldByStage.GetValueOrDefault(candidate.StageId) + 1;
        waits.Remove(candidate.SubtaskId);
      }

      foreach (var candidate in ordered.Where(candidate => !grantedHere.Contains(candidate.SubtaskId)))
      {
        waiting.Add(candidate);
        if (grantedHere.Count > 0)
        {
          waits[candidate.SubtaskId].PassOvers++;
        }
      }
    }

    // A step that no longer waits (it started, ended or its job stopped) starts afresh when it waits again.
    var stillWaiting = waiting.Select(step => step.SubtaskId).ToHashSet(StringComparer.Ordinal);
    foreach (var subtaskId in waits.Keys.Where(subtaskId => !stillWaiting.Contains(subtaskId)).ToArray())
    {
      waits.Remove(subtaskId);
    }

    return new TurnPlan(granted, revoked, waiting);
  }

  /// <summary>How many rounds a waiting step was passed over; zero for a step that does not wait.</summary>
  public int PassOvers(string subtaskId) => waits.TryGetValue(subtaskId, out var wait) ? wait.PassOvers : 0;

  /// <summary>
  /// The first step of the oldest import that has a whole-library step to run (or running), when that import holds
  /// no sweep turn: it is kept a turn.
  /// </summary>
  private static TurnStep? KeptTurn(IReadOnlyList<TurnHolder> holders, IReadOnlyList<TurnStep> ordered)
  {
    var oldest = holders.Select(holder => holder.Step.Job)
        .Concat(ordered.Select(step => step.Job))
        .Where(job => job.Import)
        .OrderBy(job => job.CreatedAt, StringComparer.Ordinal)
        .ThenBy(job => job.JobId, StringComparer.Ordinal)
        .FirstOrDefault();
    if (oldest is null || holders.Any(holder => holder.Step.Job.JobId == oldest.JobId && !holder.Draining))
    {
      return null;
    }

    return ordered.FirstOrDefault(step => step.Job.JobId == oldest.JobId);
  }

  /// <summary>
  /// The holders whose turn goes to a waiting step entitled to it. A sweep turn: the step kept a turn takes one from
  /// another job, and a step takes one from a step of a lower class. A slot: a step of an import or of a user's write
  /// takes one from a follow-up, and a step takes one from a later step of its own job. Turns that are free, or on their way back from a draining step, go first; then the
  /// holder of the latest place gives its turn first, as many as the step needs to start (more steps can hold slots
  /// than there are, since a step that works photo by photo holds its slot again when photos come). A step that may not
  /// start takes none.
  /// </summary>
  private static IReadOnlyList<TurnHolder> TakeBack(
      TurnPool pool,
      IReadOnlyList<TurnHolder> holders,
      IReadOnlyList<TurnStep> ordered,
      TurnStep? kept,
      int free,
      IReadOnlyDictionary<string, int> heldByJob,
      Func<TurnStep, bool> mayStart)
  {
    var coming = free + holders.Count(holder => holder.Draining);
    var givers = holders.Where(holder => !holder.Draining && !holder.Walks).OrderByDescending(holder => holder.Step, Comparer<TurnStep>.Create(CompareHeld)).ToList();
    var taken = new List<TurnHolder>();
    var takenByJob = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var step in ordered)
    {
      var atLimit = heldByJob.GetValueOrDefault(step.Job.JobId) + takenByJob.GetValueOrDefault(step.Job.JobId) >= step.Job.Limit(pool);
      if ((atLimit || coming <= 0) && pool == TurnPool.Steps && mayStart(step)
          && givers.FirstOrDefault(holder => holder.Step.Job.JobId == step.Job.JobId && CompareHeld(holder.Step, step) > 0) is { } later)
      {
        // Inside a job a step earlier in the pipeline takes the slot of a later one: the photos come from the front,
        // so a front step that waits holds up every step after it.
        givers.Remove(later);
        taken.Add(later);
        continue;
      }

      if (atLimit)
      {
        continue;
      }

      if (coming <= 0 && !mayStart(step))
      {
        continue;
      }

      while (coming <= 0 && givers.FirstOrDefault(holder => Gives(pool, holder.Step, step, kept)) is { } giver)
      {
        givers.Remove(giver);
        taken.Add(giver);
        coming++;
      }

      if (coming <= 0)
      {
        // The steps after this one are of the same class or a lower one: none of them may take a turn either.
        break;
      }

      coming--;
      takenByJob[step.Job.JobId] = takenByJob.GetValueOrDefault(step.Job.JobId) + 1;
    }

    return taken;
  }

  /// <summary>Whether a holder gives its turn to a waiting step of another job that is entitled to it.</summary>
  private static bool Gives(TurnPool pool, TurnStep holder, TurnStep step, TurnStep? kept) =>
      holder.Job.JobId != step.Job.JobId
      && (pool == TurnPool.Sweeps
          ? holder.Job.Class > step.Job.Class || ReferenceEquals(step, kept)
          : holder.Job.Class == TurnClass.FollowUp && step.Job.Class < TurnClass.FollowUp);

  private int CompareWaiting(TurnStep left, TurnStep right)
  {
    var result = left.Job.Class.CompareTo(right.Job.Class);
    if (result != 0)
    {
      return result;
    }

    var leftWait = waits[left.SubtaskId];
    var rightWait = waits[right.SubtaskId];
    var leftAged = leftWait.PassOvers >= MaxPassOvers;
    var rightAged = rightWait.PassOvers >= MaxPassOvers;
    if (leftAged != rightAged)
    {
      return leftAged ? -1 : 1;
    }

    if (leftAged)
    {
      result = leftWait.Since.CompareTo(rightWait.Since);
      if (result != 0)
      {
        return result;
      }
    }

    return CompareHeld(left, right);
  }

  /// <summary>The place of a step by whose work it is, its job's age, its column and its priority.</summary>
  private static int CompareHeld(TurnStep left, TurnStep right)
  {
    var result = left.Job.Class.CompareTo(right.Job.Class);
    if (result == 0)
    {
      result = string.CompareOrdinal(left.Job.CreatedAt, right.Job.CreatedAt);
    }

    if (result == 0)
    {
      result = string.CompareOrdinal(left.Job.JobId, right.Job.JobId);
    }

    if (result == 0)
    {
      result = left.Tier.CompareTo(right.Tier);
    }

    if (result == 0)
    {
      result = left.Priority.CompareTo(right.Priority);
    }

    if (result == 0)
    {
      result = string.CompareOrdinal(left.CreatedAt, right.CreatedAt);
    }

    return result != 0 ? result : string.CompareOrdinal(left.SubtaskId, right.SubtaskId);
  }

  private sealed class Wait(long since)
  {
    /// <summary>The round the step began to wait in.</summary>
    public long Since { get; } = since;

    public int PassOvers { get; set; }
  }
}
