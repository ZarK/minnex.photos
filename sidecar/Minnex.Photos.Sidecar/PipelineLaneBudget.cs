namespace Minnex.Photos.Sidecar;

/// <summary>
/// CPU permit priority: a high-priority job first, the engine's own follow-ups last, then the later tier, lower
/// priority number, older job, then subtask id. Later tiers first pulls each photo through the pipeline as soon as it
/// can go on: a stage further along never waits for the early stages to run out of work, which on a large import they
/// would only do at its end.
/// </summary>
internal readonly record struct LaneRank(string JobId, int Tier, int Priority, string JobCreatedAt, string SubtaskId, bool HighPriority = false, bool FollowUp = false) : IComparable<LaneRank>
{
  public int CompareTo(LaneRank other)
  {
    var result = other.HighPriority.CompareTo(HighPriority);
    if (result != 0)
    {
      return result;
    }

    result = FollowUp.CompareTo(other.FollowUp);
    if (result != 0)
    {
      return result;
    }

    result = other.Tier.CompareTo(Tier);
    if (result != 0)
    {
      return result;
    }

    result = Priority.CompareTo(other.Priority);
    if (result != 0)
    {
      return result;
    }

    result = string.CompareOrdinal(JobCreatedAt, other.JobCreatedAt);
    return result != 0 ? result : string.CompareOrdinal(SubtaskId, other.SubtaskId);
  }
}

/// <summary>A lane that waits for a CPU permit, in <see cref="PipelinePermitQueue"/>.</summary>
internal sealed class PermitWaiter
{
  private readonly object signal = new();
  private bool woken;

  public PermitWaiter(LaneRank rank, long sequence)
  {
    Rank = rank;
    Sequence = sequence;
  }

  public LaneRank Rank { get; }

  /// <summary>The order lanes began to wait in.</summary>
  public long Sequence { get; }

  /// <summary>How many times a permit went to, or stayed with, a better-ranked lane of another group while this one waited.</summary>
  public int PassOvers { get; set; }

  /// <summary>Set by the queue when the permit is this lane's.</summary>
  public bool Granted { get; set; }

  /// <summary>Wakes the lane once its permit is granted.</summary>
  public void Wake()
  {
    lock (signal)
    {
      woken = true;
      Monitor.Pulse(signal);
    }
  }

  /// <summary>Blocks until <see cref="Wake"/>; false when the token is cancelled first.</summary>
  public bool WaitForWake(CancellationToken token)
  {
    using var registration = token.Register(() =>
    {
      lock (signal)
      {
        Monitor.Pulse(signal);
      }
    });
    lock (signal)
    {
      while (!woken && !token.IsCancellationRequested)
      {
        Monitor.Wait(signal);
      }

      return woken;
    }
  }
}

/// <summary>
/// The order in which lanes get the engine's CPU permits, without threads or locks of its own (the budget guards it).
/// A permit goes to a lane of a high-priority job first, then to a lane that was passed over often enough, the one
/// waiting longest first, then by <see cref="LaneRank"/>. A lane is passed over when a permit goes to (or stays with) a
/// better-ranked lane of another group while it waits; once a passed-over lane got its permit, the other waiting lanes
/// of its group count again. A group is a job, and the engine's follow-ups are one group together. A lane that holds a
/// permit gives it up between two batches only to a lane of another group, or of a high-priority job: inside a job the
/// permits change hands only when a lane runs out of work, so the lanes of an import do not take turns at every batch.
/// Between jobs none waits behind the lanes of others for more than <see cref="MaxPassOvers"/> permits, so a small
/// job's steps run while an import keeps every core busy. The follow-ups, all of them together, get one permit in
/// <see cref="FollowUpPassOvers"/> while other jobs want them: they run on the capacity no other job needs, and never
/// wait for an import to end.
/// </summary>
internal sealed class PipelinePermitQueue
{
  /// <summary>How many permits may go to better-ranked lanes of other jobs before a waiting lane gets the next one.</summary>
  public const int MaxPassOvers = 3;

  /// <summary>How many permits may go to the lanes of other jobs before a waiting lane of the follow-ups gets the next one.</summary>
  public const int FollowUpPassOvers = 32;

  private readonly List<PermitWaiter> waiters = new();
  private readonly Dictionary<string, int> jobLimits = new(StringComparer.Ordinal);
  private readonly Dictionary<string, int> jobHeld = new(StringComparer.Ordinal);
  private long sequence;

  public PipelinePermitQueue(int permits)
  {
    Available = Math.Max(1, permits);
  }

  public int Available { get; private set; }

  public int Waiting => waiters.Count;

  public int LimitOf(string? jobId) =>
      !string.IsNullOrEmpty(jobId) && jobLimits.TryGetValue(jobId, out var limit) ? limit : int.MaxValue;

  public int HeldBy(string? jobId) =>
      !string.IsNullOrEmpty(jobId) && jobHeld.TryGetValue(jobId, out var held) ? held : 0;

  /// <summary>Sets the maximum simultaneous CPU permits for <paramref name="jobId"/> and returns any waiters woken by an increase.</summary>
  public IReadOnlyList<PermitWaiter> SetJobLimit(string jobId, int limit)
  {
    if (string.IsNullOrEmpty(jobId))
    {
      return Array.Empty<PermitWaiter>();
    }

    if (limit == int.MaxValue)
    {
      jobLimits.Remove(jobId);
    }
    else
    {
      jobLimits[jobId] = Math.Max(1, limit);
    }

    List<PermitWaiter>? woken = null;
    while (Available > 0 && Next(waiter => CanTakeForJob(waiter.Rank.JobId)) is { } chosen)
    {
      Available--;
      AddHeld(chosen.Waiter.Rank.JobId, 1);
      Grant(chosen.Waiter, chosen.Aged);
      woken ??= new List<PermitWaiter>();
      woken.Add(chosen.Waiter);
    }

    return (IReadOnlyList<PermitWaiter>?)woken ?? Array.Empty<PermitWaiter>();
  }

  /// <summary>Removes any per-job permit cap for <paramref name="jobId"/> and returns any waiters woken.</summary>
  public IReadOnlyList<PermitWaiter> ClearJobLimit(string jobId) => SetJobLimit(jobId, int.MaxValue);

  /// <summary>Takes a free permit at once while the job is within its cap and no eligible lane waits (null), or queues the lane and returns its place.</summary>
  public PermitWaiter? Enter(LaneRank rank)
  {
    if (Available > 0 && CanTakeForJob(rank.JobId) && !HasEligibleWaiter())
    {
      Available--;
      AddHeld(rank.JobId, 1);
      return null;
    }

    var waiter = new PermitWaiter(rank, sequence++);
    waiters.Add(waiter);
    return waiter;
  }

  /// <summary>Gives a permit back: the next eligible lane gets it (returned), or it stays free (null).</summary>
  public PermitWaiter? Release(string? jobId = null)
  {
    AddHeld(jobId, -1);
    Available++;
    if (Next(waiter => CanTakeForJob(waiter.Rank.JobId)) is not { } chosen)
    {
      return null;
    }

    Available--;
    AddHeld(chosen.Waiter.Rank.JobId, 1);
    Grant(chosen.Waiter, chosen.Aged);
    return chosen.Waiter;
  }

  /// <summary>
  /// Whether a lane that holds a permit keeps it at the end of a batch (<see cref="Offer"/> would return null): its job
  /// is within its active permit cap, and no eligible waiting lane of another group, or of a high-priority job, comes
  /// before it. When it keeps the permit, the lanes it keeps it from are passed over as if it had been granted again;
  /// when it does not, nothing changes, so the lane can write what it finished before it offers the permit.
  /// </summary>
  public bool Keeps(LaneRank rank)
  {
    if (HeldBy(rank.JobId) > LimitOf(rank.JobId))
    {
      return false;
    }

    if (NextBefore(rank) is not null)
    {
      return false;
    }

    PassOver(rank);
    return true;
  }

  /// <summary>
  /// A lane that holds a permit offers it to the waiting lanes between two batches. If its job currently holds more
  /// permits than its cap allows, it always yields its permit (returning it to the free pool or an eligible waiter) and
  /// queues. Otherwise it keeps the permit (null) unless an eligible waiting lane of another group, or of a
  /// high-priority job, comes before it.
  /// </summary>
  public (PermitWaiter Self, PermitWaiter? Granted)? Offer(LaneRank rank)
  {
    if (HeldBy(rank.JobId) > LimitOf(rank.JobId))
    {
      AddHeld(rank.JobId, -1);
      Available++;
      PermitWaiter? granted = null;
      if (Next(waiter => CanTakeForJob(waiter.Rank.JobId)) is { } chosen)
      {
        Available--;
        AddHeld(chosen.Waiter.Rank.JobId, 1);
        Grant(chosen.Waiter, chosen.Aged);
        granted = chosen.Waiter;
      }

      var self = new PermitWaiter(rank, sequence++);
      waiters.Add(self);
      return (self, granted);
    }

    if (NextBefore(rank) is not { } next)
    {
      PassOver(rank);
      return null;
    }

    AddHeld(rank.JobId, -1);
    AddHeld(next.Waiter.Rank.JobId, 1);
    Grant(next.Waiter, next.Aged);
    var parked = new PermitWaiter(rank, sequence++);
    waiters.Add(parked);
    return (parked, next.Waiter);
  }

  /// <summary>Takes a lane that was not granted a permit out of the queue; false when it was granted meanwhile.</summary>
  public bool Leave(PermitWaiter waiter) => !waiter.Granted && waiters.Remove(waiter);

  /// <summary>Takes up to <paramref name="count"/> free permits without waiting, respecting the job's cap and profile.</summary>
  public int TryTake(int count, string? jobId = null, string? jobProfile = null, int processorCount = 0)
  {
    if (count <= 0
        || string.Equals(jobProfile, "safe", StringComparison.OrdinalIgnoreCase)
        || HasEligibleWaiter())
    {
      return 0;
    }

    var taken = Math.Min(count, Available);
    if (!string.IsNullOrEmpty(jobId))
    {
      taken = Math.Min(taken, Math.Max(0, LimitOf(jobId) - HeldBy(jobId)));
    }

    if (string.Equals(jobProfile, "standard", StringComparison.OrdinalIgnoreCase))
    {
      var cores = Math.Max(1, processorCount > 0 ? processorCount : Environment.ProcessorCount);
      taken = Math.Min(taken, Math.Max(1, cores / 8));
    }

    if (taken <= 0)
    {
      return 0;
    }

    Available -= taken;
    AddHeld(jobId, taken);
    return taken;
  }

  private bool CanTakeForJob(string? jobId) => HeldBy(jobId) < LimitOf(jobId);

  private bool HasEligibleWaiter() => waiters.Any(waiter => CanTakeForJob(waiter.Rank.JobId));

  private void AddHeld(string? jobId, int delta)
  {
    if (string.IsNullOrEmpty(jobId) || delta == 0)
    {
      return;
    }

    var next = HeldBy(jobId) + delta;
    if (next <= 0)
    {
      jobHeld.Remove(jobId);
    }
    else
    {
      jobHeld[jobId] = next;
    }
  }

  /// <summary>The waiting lane that comes next, and whether it comes because it was passed over too often.</summary>
  private (PermitWaiter Waiter, bool Aged) Next() => Next(_ => true)!.Value;

  /// <summary>The waiting lane, among those <paramref name="eligible"/>, that comes next; null when none is.</summary>
  private (PermitWaiter Waiter, bool Aged)? Next(Func<PermitWaiter, bool> eligible)
  {
    PermitWaiter? next = null;
    foreach (var waiter in waiters)
    {
      if (waiter.Rank.HighPriority && eligible(waiter) && (next is null || Before(waiter, next)))
      {
        next = waiter;
      }
    }

    if (next is not null)
    {
      return (next, false);
    }

    foreach (var waiter in waiters)
    {
      if (waiter.PassOvers >= (waiter.Rank.FollowUp ? FollowUpPassOvers : MaxPassOvers) && eligible(waiter) && (next is null || waiter.Sequence < next.Sequence))
      {
        next = waiter;
      }
    }

    if (next is not null)
    {
      return (next, true);
    }

    foreach (var waiter in waiters)
    {
      if (eligible(waiter) && (next is null || Before(waiter, next)))
      {
        next = waiter;
      }
    }

    return next is null ? null : (next, false);
  }

  /// <summary>
  /// The waiting lane that takes the permit of a lane of <paramref name="rank"/> at the end of its batch, if any: the
  /// one that comes next among the lanes of other groups and of high-priority jobs, when it comes before that lane.
  /// </summary>
  private (PermitWaiter Waiter, bool Aged)? NextBefore(LaneRank rank)
  {
    if (waiters.Count == 0)
    {
      return null;
    }

    var next = Next(waiter => CanTakeForJob(waiter.Rank.JobId)
        && (!SameGroup(waiter.Rank, rank) || (waiter.Rank.HighPriority && !rank.HighPriority)));
    return next is { } chosen && ComesBefore(chosen.Waiter, chosen.Aged, rank) ? chosen : null;
  }

  /// <summary>Whether a waiting lane comes before a lane of <paramref name="rank"/> that holds a permit.</summary>
  private static bool ComesBefore(PermitWaiter next, bool aged, LaneRank rank) =>
      next.Rank.HighPriority != rank.HighPriority ? next.Rank.HighPriority : aged || next.Rank.CompareTo(rank) < 0;

  private void Grant(PermitWaiter next, bool aged)
  {
    waiters.Remove(next);
    next.Granted = true;
    if (aged)
    {
      // The other lanes of its group count again from now.
      foreach (var waiter in waiters.Where(waiter => SameGroup(waiter.Rank, next.Rank)))
      {
        waiter.PassOvers = 0;
      }
    }

    PassOver(next.Rank);
  }

  /// <summary>A permit went to a lane of <paramref name="rank"/>: every waiting lane of another group it outranks is passed over.</summary>
  private void PassOver(LaneRank rank)
  {
    foreach (var waiter in waiters)
    {
      if (CanTakeForJob(waiter.Rank.JobId) && !SameGroup(waiter.Rank, rank) && rank.CompareTo(waiter.Rank) < 0)
      {
        waiter.PassOvers++;
      }
    }
  }

  /// <summary>The lanes of one job are a group, and the lanes of all follow-ups are one group.</summary>
  private static bool SameGroup(LaneRank left, LaneRank right) =>
      left.FollowUp ? right.FollowUp : !right.FollowUp && string.Equals(left.JobId, right.JobId, StringComparison.Ordinal);

  private static bool Before(PermitWaiter waiter, PermitWaiter other)
  {
    var result = waiter.Rank.CompareTo(other.Rank);
    return result < 0 || (result == 0 && waiter.Sequence < other.Sequence);
  }
}

/// <summary>
/// The engine-wide CPU budget. CPU-class lanes hold one permit while they have a batch in hand or executing; a lane
/// asks between batches whether it keeps its permit (<see cref="Keeps"/>), and when it does not, writes what it
/// finished and offers it (<see cref="Offer"/>); <see cref="PipelinePermitQueue"/> decides who gets it.
/// </summary>
internal sealed class PipelineLaneBudget
{
  private readonly object gate = new();
  private readonly PipelinePermitQueue queue;

  public PipelineLaneBudget(int permits)
  {
    queue = new PipelinePermitQueue(permits);
  }

  /// <summary>
  /// Two permits per logical core. A CPU-class lane holds its permit while it also waits on file
  /// reads and child processes, so one permit per core left cores idle while ready items waited.
  /// MINNEX_PIPELINE_LANE_BUDGET overrides it.
  /// </summary>
  public static int DefaultPermits => 2 * Math.Max(1, Environment.ProcessorCount);

  /// <summary>
  /// Maximum simultaneous CPU permits a job may hold (across active stage lanes and intra-batch borrows combined)
  /// for its compute profile: Gently caps at 1-2 permits, Normal caps at 50% of logical cores, Fast is uncapped.
  /// </summary>
  public static int JobPermitLimitForProfile(string? profile, int processorCount)
  {
    var cores = Math.Max(1, processorCount);
    if (string.Equals(profile, "safe", StringComparison.OrdinalIgnoreCase))
    {
      return Math.Clamp(cores / 16, 1, 2);
    }

    if (string.Equals(profile, "standard", StringComparison.OrdinalIgnoreCase))
    {
      return Math.Max(2, cores / 2);
    }

    return int.MaxValue;
  }

  /// <summary>Sets the active CPU permit limit for <paramref name="jobId"/> and wakes any newly eligible waiters.</summary>
  public void SetJobLimit(string jobId, int limit)
  {
    IReadOnlyList<PermitWaiter> woken;
    lock (gate)
    {
      woken = queue.SetJobLimit(jobId, limit);
    }

    foreach (var waiter in woken)
    {
      waiter.Wake();
    }
  }

  /// <summary>Removes any per-job CPU permit limit for <paramref name="jobId"/> and wakes any newly eligible waiters.</summary>
  public void ClearJobLimit(string jobId)
  {
    IReadOnlyList<PermitWaiter> woken;
    lock (gate)
    {
      woken = queue.ClearJobLimit(jobId);
    }

    foreach (var waiter in woken)
    {
      waiter.Wake();
    }
  }

  /// <summary>
  /// Whether a lane that holds a permit keeps it at the end of a batch (<see cref="PipelinePermitQueue.Keeps"/>). A
  /// lane that does not keeps it until it calls <see cref="Offer"/>.
  /// </summary>
  public bool Keeps(LaneRank rank)
  {
    lock (gate)
    {
      return queue.Keeps(rank);
    }
  }

  /// <summary>Blocks until a permit is granted. Returns false when the token is cancelled first.</summary>
  public bool Acquire(LaneRank rank, CancellationToken token)
  {
    PermitWaiter? waiter;
    lock (gate)
    {
      if (token.IsCancellationRequested)
      {
        return false;
      }

      waiter = queue.Enter(rank);
    }

    return waiter is null || Wait(waiter, token);
  }

  /// <summary>
  /// Offers a held permit to the waiting lanes, between two batches (<see cref="PipelinePermitQueue.Offer"/>): the
  /// lane keeps it unless its job exceeds its cap or a waiting lane comes before it, and then waits for its turn like
  /// any other lane. Returns false, without a permit, when the token is cancelled first.
  /// </summary>
  public bool Offer(LaneRank rank, CancellationToken token)
  {
    (PermitWaiter Self, PermitWaiter? Granted)? handed;
    lock (gate)
    {
      handed = queue.Offer(rank);
    }

    if (handed is not { } given)
    {
      return true;
    }

    given.Granted?.Wake();
    return Wait(given.Self, token);
  }

  public void Release(string? jobId = null)
  {
    PermitWaiter? next;
    lock (gate)
    {
      next = queue.Release(jobId);
    }

    next?.Wake();
  }

  /// <summary>Takes up to <paramref name="count"/> free permits without waiting, only while no eligible lane waits for one.</summary>
  public int TryAcquire(int count, string? jobId = null, string? jobProfile = null, int processorCount = 0)
  {
    lock (gate)
    {
      return queue.TryTake(count, jobId, jobProfile, processorCount);
    }
  }

  private bool Wait(PermitWaiter waiter, CancellationToken token)
  {
    if (waiter.WaitForWake(token))
    {
      return true;
    }

    lock (gate)
    {
      if (queue.Leave(waiter))
      {
        return false;
      }
    }

    // The permit was granted as the wait was cancelled: it goes back.
    Release(waiter.Rank.JobId);
    return false;
  }
}
