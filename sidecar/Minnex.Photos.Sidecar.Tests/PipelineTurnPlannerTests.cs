using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The rules of the scheduler's turns and of the CPU permits, without threads, clock or library: who gets a sweep turn
/// or a slot first, which turn is kept for an import, which turn is taken back, and which lane gets a CPU permit.
/// </summary>
internal static class PipelineTurnPlannerTests
{
  private static readonly TurnJob Import = new("job_import", TurnClass.Regular, Import: true, "2026-10-03T12:00:00.000Z", StepSlots: 32, SweepTurns: 4);

  public static void Run()
  {
    AnImportsSweepsGetTurnsWhileFollowUpsKeepComing();
    PrioritiesDecideTheOrderInsideAJob();
    TheOldestImportIsKeptATurn();
    AStepPassedOverThreeTimesGoesNextOldestFirst();
    AFollowUpGivesItsTurnToAnImport();
    AFreeSlotGoesToTheImportsStepAndTheFollowUpKeepsItsOwn();
    AFollowUpGivesItsSlotToAStepOfAnImportOrOfAUsersWrite();
    AFollowUpsSlotComesFreeOnlyOnceItsBatchIsDone();
    AJobNeverHoldsMoreTurnsThanItsOwnLimit();
    LoweringJobStepSlotsRevokesExcessRunningStepHoldersEvenWithZeroWaitingCandidates();
    AFrontStepTakesTheSlotOfALaterStepOfItsJob();
    PermitsGoToTheBestRankFirst();
    AWaitingJobGetsAPermitAfterThreePassOvers();
    InsideAJobThePermitStaysWithTheLaneThatHasWork();
    AHighPriorityLaneGetsThePermitFirst();
    AnAgedLaneOfAJobLetsItsOtherLanesCountAgain();
    TheFollowUpsTogetherGetOnePermitInThirtyThree();
    ComputeProfilePermitLimitsCapGentlyAndNormalAndDrainOnLiveDowngradeAndWakeOnUpgrade();
    Console.WriteLine("Turn planner and permit queue tests passed.");
  }

  /// <summary>
  /// An import's lane keeps the only permit busy while three follow-up jobs wait. The follow-ups, together, get one
  /// permit in <see cref="PipelinePermitQueue.FollowUpPassOvers"/> + 1, not one each: they run on the capacity the
  /// import does not need, and never wait for its end.
  /// </summary>
  private static void TheFollowUpsTogetherGetOnePermitInThirtyThree()
  {
    var queue = new PipelinePermitQueue(1);
    var holder = Lane("job_import", 0);
    queue.Enter(holder);
    foreach (var index in Enumerable.Range(0, 3))
    {
      queue.Enter(Lane($"job_follow_up_{index}", 5, followUp: true));
    }

    var handedAt = new List<int>();
    for (var batch = 1; batch <= 3 * (PipelinePermitQueue.FollowUpPassOvers + 1); batch++)
    {
      if (queue.Offer(holder) is { } handed)
      {
        handedAt.Add(batch);

        // The follow-up's batch is done: its lane leaves, and the permit goes back to the import's lane.
        Require(queue.Release() == handed.Self, "After the follow-up's batch the import's lane gets the permit back.");
        queue.Enter(handed.Granted!.Rank);
      }
    }

    var gaps = handedAt.Zip(handedAt.Prepend(0), (at, before) => at - before).ToArray();
    Require(
        handedAt.Count == 3 && gaps.All(gap => gap >= PipelinePermitQueue.FollowUpPassOvers - 1 && gap <= PipelinePermitQueue.FollowUpPassOvers + 1),
        $"The three follow-ups together get the permit about once in {PipelinePermitQueue.FollowUpPassOvers} batches, not once each; they got it at batches {string.Join(", ", handedAt)}.");
  }

  /// <summary>
  /// An import with ten whole-library steps and follow-up jobs that keep coming, three every round, each holding its
  /// turn for one round; four turns. The import's steps all start, one per free turn at the least, and the import never
  /// waits behind a follow-up.
  /// </summary>
  private static void AnImportsSweepsGetTurnsWhileFollowUpsKeepComing()
  {
    var planner = new PipelineTurnPlanner();
    var importSteps = Enumerable.Range(0, 10).Select(index => Sweep($"subtask_import_{index:D2}", Import, tier: 4 + (index / 3), priority: 70 + index)).ToList();
    var followUps = new List<TurnStep>();
    var holders = new List<TurnHolder>();
    var startedAt = new Dictionary<string, int>(StringComparer.Ordinal);
    for (var round = 1; round <= 40 && startedAt.Count < importSteps.Count; round++)
    {
      for (var index = 0; index < 3; index++)
      {
        var job = new TurnJob($"job_follow_up_{round:D3}_{index}", TurnClass.FollowUp, Import: false, $"2026-10-03T12:{round:D2}:0{index}.000Z", StepSlots: 32, SweepTurns: 4);
        followUps.Add(Sweep($"subtask_{job.JobId}_find_trips", job, tier: 0, priority: 80));
      }

      // Every holder is done after one round of holding.
      holders.Clear();
      var plan = planner.Plan(Request(holders, importSteps.Where(step => !startedAt.ContainsKey(step.SubtaskId)).Concat(followUps).ToArray()));
      foreach (var step in plan.Granted)
      {
        holders.Add(new TurnHolder(step, InFlight: false));
        if (step.Job == Import)
        {
          startedAt[step.SubtaskId] = round;
        }
        else
        {
          followUps.Remove(step);
        }
      }

      Require(plan.Granted.Count == 4, $"Every free turn is handed out; round {round} handed out {plan.Granted.Count}.");
      Require(
          startedAt.Count == importSteps.Count || plan.Granted.All(step => step.Job == Import),
          $"While the import has a whole-library step to run, no follow-up gets a turn; round {round} gave {string.Join(", ", plan.Granted.Select(step => step.SubtaskId))}.");
    }

    Require(startedAt.Count == importSteps.Count && startedAt.Values.Max() == 3, $"The import's ten steps start in three rounds of four turns; got {string.Join(", ", startedAt.Select(entry => $"{entry.Key}@{entry.Value}"))}.");
  }

  /// <summary>Inside one job, steps of one column start by priority, not by name, and a job's own order changes it.</summary>
  private static void PrioritiesDecideTheOrderInsideAJob()
  {
    var job = new TurnJob("job_order", TurnClass.Regular, Import: false, "2026-10-03T12:00:00.000Z", StepSlots: 1, SweepTurns: 1);
    var people = Sweep("subtask_job_order_people", job, tier: 0, priority: 30);
    var stacks = Sweep("subtask_job_order_stacks", job, tier: 0, priority: 20);
    var trips = Sweep("subtask_job_order_trips", job, tier: 0, priority: 10);
    Require(
        StartOrder(new[] { people, stacks, trips }).SequenceEqual(new[] { "trips", "stacks", "people" }),
        "Steps of one column start best priority first.");
    Require(
        StartOrder(new[] { people with { Priority = 2 }, stacks with { Priority = 1 }, trips with { Priority = 3 } }).SequenceEqual(new[] { "stacks", "people", "trips" }),
        "A job's own priorities decide its order.");
    Require(
        StartOrder(new[] { people with { Tier = 0, Priority = 90 }, trips with { Tier = 1, Priority = 1 } }).SequenceEqual(new[] { "people", "trips" }),
        "An earlier column starts before a later one, whatever their priorities.");
  }

  /// <summary>
  /// Three jobs of the user's own writes hold every turn but one, and a newer one waits as well; the oldest import's
  /// first step gets the last turn, kept for it, and when no turn is free it takes one back from another job.
  /// </summary>
  private static void TheOldestImportIsKeptATurn()
  {
    var writes = Enumerable.Range(0, 4)
        .Select(index => new TurnJob($"job_write_{index}", TurnClass.UserWrite, Import: false, $"2026-10-03T12:1{index}:00.000Z", StepSlots: 32, SweepTurns: 4))
        .ToArray();
    var importStep = Sweep("subtask_import_detect_duplicates", Import, tier: 4, priority: 70);
    var holders = writes.Take(3).Select(job => new TurnHolder(Sweep($"subtask_{job.JobId}_learn_people", job, 0, 50), InFlight: true)).ToArray();
    var plan = new PipelineTurnPlanner().Plan(Request(holders, new[] { Sweep("subtask_job_write_3_learn_people", writes[3], 0, 50), importStep }));
    Require(plan.Granted.SequenceEqual(new[] { importStep }), $"The free turn is kept for the oldest import; got {string.Join(", ", plan.Granted.Select(step => step.SubtaskId))}.");

    var full = writes.Select(job => new TurnHolder(Sweep($"subtask_{job.JobId}_learn_people", job, 0, 50), InFlight: true)).ToArray();
    var planner = new PipelineTurnPlanner();
    plan = planner.Plan(Request(full, new[] { importStep }));
    Require(
        plan.Granted.Count == 0 && plan.Revoked.SequenceEqual(new[] { "subtask_job_write_3_learn_people" }),
        $"With every turn held, the newest job gives its turn back after the batch in hand; got {string.Join(", ", plan.Revoked)}.");
    var draining = full.Select(holder => holder.Step.SubtaskId == "subtask_job_write_3_learn_people" ? holder with { Draining = true } : holder).ToArray();
    plan = planner.Plan(Request(draining, new[] { importStep }));
    Require(plan.Revoked.Count == 0 && plan.Granted.Count == 0, "While that job works off its batch, no other turn is taken back.");
    plan = planner.Plan(Request(full.Take(3).ToArray(), new[] { importStep }));
    Require(plan.Granted.SequenceEqual(new[] { importStep }), "Once its batch is done, the import gets the turn.");
  }

  /// <summary>
  /// Steps of one class wait in the order of their jobs' age; a step passed over three times goes next, the one that
  /// waits longest first.
  /// </summary>
  private static void AStepPassedOverThreeTimesGoesNextOldestFirst()
  {
    var older = new TurnJob("job_older", TurnClass.Regular, Import: false, "2026-10-03T12:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    var newer = new TurnJob("job_newer", TurnClass.Regular, Import: false, "2026-10-03T12:30:00.000Z", StepSlots: 32, SweepTurns: 4);
    var planner = new PipelineTurnPlanner();
    var waiting = Sweep("subtask_newer_find_trips", newer, tier: 0, priority: 80);
    var granted = new List<string>();
    for (var round = 0; round < 5; round++)
    {
      var olderStep = Sweep($"subtask_older_{round}", older, tier: 0, priority: 10);
      var plan = planner.Plan(Request(Array.Empty<TurnHolder>(), new[] { olderStep, waiting }, sweepTurns: 1));
      granted.Add(plan.Granted.Single().SubtaskId);
      if (plan.Granted.Single() == waiting)
      {
        break;
      }

      Require(planner.PassOvers(waiting.SubtaskId) == round + 1, $"The waiting step was passed over {round + 1} times; the planner counted {planner.PassOvers(waiting.SubtaskId)}.");
    }

    Require(
        granted.SequenceEqual(new[] { "subtask_older_0", "subtask_older_1", "subtask_older_2", waiting.SubtaskId }),
        $"After three pass-overs the newer job's step goes next; got {string.Join(", ", granted)}.");
  }

  /// <summary>A follow-up that holds every turn gives one back to an import's step at its batch boundary, and only as many as the import needs.</summary>
  private static void AFollowUpGivesItsTurnToAnImport()
  {
    var followUps = Enumerable.Range(0, 4)
        .Select(index => new TurnJob($"job_follow_up_{index}", TurnClass.FollowUp, Import: false, $"2026-10-03T12:4{index}:00.000Z", StepSlots: 32, SweepTurns: 4))
        .ToArray();
    var holders = followUps.Select(job => new TurnHolder(Sweep($"subtask_{job.JobId}_find_trips", job, 0, 80), InFlight: false)).ToArray();
    var importSteps = new[] { Sweep("subtask_import_a", Import, 4, 70), Sweep("subtask_import_b", Import, 5, 72) };
    var plan = new PipelineTurnPlanner().Plan(Request(holders, importSteps));
    Require(plan.Revoked.Count == 2 && plan.Granted.SequenceEqual(importSteps), $"Two follow-ups give their turns to the import's two steps; took back {string.Join(", ", plan.Revoked)}, gave {string.Join(", ", plan.Granted.Select(step => step.SubtaskId))}.");
    Require(plan.Revoked.SequenceEqual(new[] { "subtask_job_follow_up_3_find_trips", "subtask_job_follow_up_2_find_trips" }), "The newest follow-ups give theirs first.");

    var regular = new TurnJob("job_regular", TurnClass.Regular, Import: false, "2026-10-03T13:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    var regularHolders = Enumerable.Range(0, 4).Select(index => new TurnHolder(Sweep($"subtask_regular_{index}", regular, 0, 10 + index), InFlight: false)).ToArray();
    plan = new PipelineTurnPlanner().Plan(Request(regularHolders, new[] { Sweep("subtask_follow_up_waiting", followUps[0], 0, 80) }));
    Require(plan.Revoked.Count == 0 && plan.Granted.Count == 0, "A follow-up never takes a turn from another job's step.");
  }

  /// <summary>The steps that work photo by photo are ordered by the same rules: a free slot goes to the import's step, and a follow-up keeps the slot no other job needs.</summary>
  private static void AFreeSlotGoesToTheImportsStepAndTheFollowUpKeepsItsOwn()
  {
    var followUp = new TurnJob("job_follow_up", TurnClass.FollowUp, Import: false, "2026-10-03T12:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    var holders = new[] { new TurnHolder(Step("subtask_follow_up_resolve", followUp, 2, 20), InFlight: false) };
    var importStep = Step("subtask_import_thumbnails", Import, 3, 25);
    var waitingFollowUp = Step("subtask_follow_up_places", followUp, 3, 40);
    var plan = new PipelineTurnPlanner().Plan(Request(holders, new[] { waitingFollowUp, importStep }, stepSlots: 2));
    Require(plan.Revoked.Count == 0 && plan.Granted.SequenceEqual(new[] { importStep }), "The free slot goes to the import's step, and the follow-up keeps its own.");
  }

  /// <summary>
  /// Follow-ups hold every slot when a step of an import becomes ready: the newest follow-up gives its slot back, and
  /// the import's step starts in the same round. A step of a user's write takes one the same way; a follow-up never
  /// takes one from another job's step, an import's step never from another import's, and a scan that walks its
  /// folders keeps its slot.
  /// </summary>
  private static void AFollowUpGivesItsSlotToAStepOfAnImportOrOfAUsersWrite()
  {
    var followUps = Enumerable.Range(0, 3)
        .Select(index => new TurnJob($"job_follow_up_{index}", TurnClass.FollowUp, Import: false, $"2026-10-03T12:4{index}:00.000Z", StepSlots: 32, SweepTurns: 4))
        .ToArray();
    var holders = followUps.Select(job => new TurnHolder(Step($"subtask_{job.JobId}_read_image", job, 6, 40), InFlight: false)).ToArray();
    var importStep = Step("subtask_import_read_text", Import, 6, 34);
    var plan = new PipelineTurnPlanner().Plan(Request(holders, new[] { importStep }, stepSlots: 3));
    Require(
        plan.Revoked.SequenceEqual(new[] { "subtask_job_follow_up_2_read_image" }) && plan.Granted.SequenceEqual(new[] { importStep }),
        $"The newest follow-up gives its slot to the import's step, which starts at once; took back {string.Join(", ", plan.Revoked)}, gave {string.Join(", ", plan.Granted.Select(step => step.SubtaskId))}.");

    var write = new TurnJob("job_write", TurnClass.UserWrite, Import: false, "2026-10-03T13:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    var writeStep = Step("subtask_write_fuse", write, 0, 10);
    plan = new PipelineTurnPlanner().Plan(Request(holders, new[] { writeStep }, stepSlots: 3));
    Require(plan.Revoked.Count == 1 && plan.Granted.SequenceEqual(new[] { writeStep }), "A step of the user's write takes a follow-up's slot the same way.");

    // More steps hold slots than there are: as many follow-ups give theirs as the import's step needs to start.
    plan = new PipelineTurnPlanner().Plan(Request(holders.Append(new TurnHolder(Step("subtask_import_thumbnails", Import, 2, 25), InFlight: true)).ToArray(), new[] { importStep }, stepSlots: 2));
    Require(
        plan.Revoked.Count == 3 && plan.Granted.SequenceEqual(new[] { importStep }),
        $"With four steps holding two slots, every follow-up gives its slot back so the import's step starts; took back {string.Join(", ", plan.Revoked)}.");

    var other = new TurnJob("job_other_import", TurnClass.Regular, Import: true, "2026-10-03T13:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    var importHolders = new[] { new TurnHolder(Step("subtask_import_thumbnails", Import, 2, 25), InFlight: false) };
    plan = new PipelineTurnPlanner().Plan(Request(importHolders, new[] { Step("subtask_follow_up_waiting", followUps[0], 0, 80), Step("subtask_other_import_scan", other, 0, 10) }, stepSlots: 1));
    Require(plan.Revoked.Count == 0 && plan.Granted.Count == 0, "Neither a follow-up nor another import takes the slot of an import's step.");

    var scanning = new[] { new TurnHolder(Step("subtask_follow_up_scan", followUps[0], 0, 10), InFlight: true, Walks: true) };
    plan = new PipelineTurnPlanner().Plan(Request(scanning, new[] { importStep }, stepSlots: 1));
    Require(plan.Revoked.Count == 0, "A step that walks its sources keeps its slot until it walked them all.");
  }

  /// <summary>
  /// A follow-up whose slot is taken back while it has a batch in hand keeps it until that batch is done: the import's
  /// step waits that long, and no second follow-up gives its slot for the same step.
  /// </summary>
  private static void AFollowUpsSlotComesFreeOnlyOnceItsBatchIsDone()
  {
    var planner = new PipelineTurnPlanner();
    var followUp = new TurnJob("job_follow_up", TurnClass.FollowUp, Import: false, "2026-10-03T12:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    var otherFollowUp = followUp with { JobId = "job_follow_up_older", CreatedAt = "2026-10-03T11:00:00.000Z" };
    var busy = Step("subtask_follow_up_read_image", followUp, 6, 40);
    var older = Step("subtask_follow_up_older_read_image", otherFollowUp, 6, 40);
    var importStep = Step("subtask_import_read_text", Import, 6, 34);
    var plan = planner.Plan(Request(new[] { new TurnHolder(busy, InFlight: true), new TurnHolder(older, InFlight: false) }, new[] { importStep }, stepSlots: 2));
    Require(plan.Revoked.SequenceEqual(new[] { busy.SubtaskId }) && plan.Granted.Count == 0, "The newest follow-up gives its slot back, but its batch in hand holds it: the import's step waits.");
    Require(plan.Waiting.SequenceEqual(new[] { importStep }), "The import's step waits for that slot.");

    plan = planner.Plan(Request(new[] { new TurnHolder(busy, InFlight: true, Draining: true), new TurnHolder(older, InFlight: false) }, new[] { importStep }, stepSlots: 2));
    Require(plan.Revoked.Count == 0 && plan.Granted.Count == 0, "While the batch is worked off, the slot is on its way to the import's step: no other follow-up gives its own.");

    plan = planner.Plan(Request(new[] { new TurnHolder(older, InFlight: false) }, new[] { importStep, busy }, stepSlots: 2));
    Require(plan.Granted.SequenceEqual(new[] { importStep }) && plan.Waiting.SequenceEqual(new[] { busy }), "Once the batch is done the import's step starts, and the follow-up waits for a slot no other job needs.");
  }

  /// <summary>A job's own limit holds whatever the free turns: the next job's step gets the turn it cannot take.</summary>
  private static void AJobNeverHoldsMoreTurnsThanItsOwnLimit()
  {
    var capped = Import with { SweepTurns = 1 };
    var other = new TurnJob("job_other", TurnClass.Regular, Import: false, "2026-10-03T13:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    var plan = new PipelineTurnPlanner().Plan(Request(
        Array.Empty<TurnHolder>(),
        new[] { Sweep("subtask_import_a", capped, 4, 70), Sweep("subtask_import_b", capped, 4, 71), Sweep("subtask_other_a", other, 0, 10) },
        sweepTurns: 2));
    Require(plan.Granted.Select(step => step.SubtaskId).SequenceEqual(new[] { "subtask_import_a", "subtask_other_a" }), $"Each job gets no more than its own limit; got {string.Join(", ", plan.Granted.Select(step => step.SubtaskId))}.");
  }

  /// <summary>
  /// Switching a running import live to Gently lowers its per-job StepSlots from 16/32 down to 2 even while zero
  /// candidates wait: excess non-draining, non-Walks step holders are revoked latest-first so front-of-pipeline steps
  /// keep running and excess later steps drain after their current batch.
  /// </summary>
  private static void LoweringJobStepSlotsRevokesExcessRunningStepHoldersEvenWithZeroWaitingCandidates()
  {
    var gently = Import with { StepSlots = 2, SweepTurns = 1 };
    var walk = new TurnHolder(Step("subtask_import_scan", gently, tier: 0, priority: 5), InFlight: true, Walks: true);
    var thumb = new TurnHolder(Step("subtask_import_thumbnails", gently, tier: 3, priority: 25), InFlight: true);
    var embed = new TurnHolder(Step("subtask_import_embed", gently, tier: 5, priority: 30), InFlight: true);
    var faces = new TurnHolder(Step("subtask_import_faces", gently, tier: 6, priority: 40), InFlight: true);
    var ocr = new TurnHolder(Step("subtask_import_ocr", gently, tier: 6, priority: 50), InFlight: false);

    var planner = new PipelineTurnPlanner();
    var plan = planner.Plan(Request(new[] { walk, thumb, embed, faces, ocr }, Array.Empty<TurnStep>(), stepSlots: 32, sweepTurns: 4));

    // Five active holders exceed Gently's StepSlots = 2 by 3: revoke the 3 latest non-Walks steps (ocr, faces, embed),
    // keeping walk (tier 0) and thumbnails (tier 3) running.
    Require(
        plan.Revoked.SequenceEqual(new[] { "subtask_import_ocr", "subtask_import_faces", "subtask_import_embed" }),
        $"Lowering StepSlots must revoke the 3 latest excess holders even with zero waiting candidates; got {string.Join(", ", plan.Revoked)}.");
    Require(plan.Granted.Count == 0, "No candidates were waiting to be granted.");

    // On the next tick while embed and faces are draining (and ocr is already idle), non-draining count is 2 == limit:
    // nothing further is revoked.
    var drainingPlan = planner.Plan(Request(
        new[] { walk, thumb, embed with { Draining = true }, faces with { Draining = true } },
        Array.Empty<TurnStep>(),
        stepSlots: 32,
        sweepTurns: 4));
    Require(drainingPlan.Revoked.Count == 0, $"Already-draining holders must not trigger extra revocations; got {string.Join(", ", drainingPlan.Revoked)}.");
  }

  /// <summary>
  /// An import holds all its slots with its later steps (the AI steps) when its front step (the previews) gets photos
  /// again: the latest of them gives its slot back, and the front step starts once that batch is done. A later step
  /// never takes a slot from an earlier one, and a step never takes one from another import's step.
  /// </summary>
  private static void AFrontStepTakesTheSlotOfALaterStepOfItsJob()
  {
    var capped = Import with { StepSlots = 2 };
    var holders = new[]
    {
      new TurnHolder(Step("subtask_import_embed", capped, 5, 30), InFlight: false),
      new TurnHolder(Step("subtask_import_read_text", capped, 5, 45), InFlight: false),
    };
    var previews = Step("subtask_import_thumbnails", capped, 3, 25);
    var plan = new PipelineTurnPlanner().Plan(Request(holders, new[] { previews }, stepSlots: 8));
    Require(
        plan.Revoked.SequenceEqual(new[] { "subtask_import_read_text" }) && plan.Granted.SequenceEqual(new[] { previews }),
        $"The latest step gives its slot to the front step, which starts; took back {string.Join(", ", plan.Revoked)}, gave {string.Join(", ", plan.Granted.Select(step => step.SubtaskId))}.");

    plan = new PipelineTurnPlanner().Plan(Request(new[] { new TurnHolder(previews, InFlight: false), holders[0] }, new[] { Step("subtask_import_read_faces", capped, 6, 55) }, stepSlots: 8));
    Require(plan.Revoked.Count == 0 && plan.Granted.Count == 0, "A later step waits for a slot of its own; it never takes one from an earlier step.");

    var other = new TurnJob("job_other", TurnClass.Regular, Import: true, "2026-10-03T13:00:00.000Z", StepSlots: 32, SweepTurns: 4);
    plan = new PipelineTurnPlanner().Plan(Request(holders, new[] { Step("subtask_other_thumbnails", other, 3, 25) }, stepSlots: 2));
    Require(plan.Revoked.Count == 0 && plan.Granted.Count == 0, "A step never takes a slot from another import's step.");
  }

  /// <summary>
  /// Fresh waiters get permits by rank: a high-priority job first, a follow-up last, then the later tier, the better
  /// priority and the older job.
  /// </summary>
  private static void PermitsGoToTheBestRankFirst()
  {
    RequireFirst(Lane("job_write", 0, high: true), Lane("job_import", 7), "A lane of the user's write goes before a later tier.");
    RequireFirst(Lane("job_import", 0), Lane("job_follow_up", 7, followUp: true), "A follow-up's lane goes after any other job's, whatever its tier.");
    RequireFirst(Lane("job_import", 5), Lane("job_import", 3), "The later tier goes first, so each photo is pulled through.");
    RequireFirst(Lane("job_import", 5, priority: 1), Lane("job_import", 5, priority: 9), "Inside a tier the better priority goes first.");
    RequireFirst(Lane("job_older", 5), Lane("job_newer", 5, createdAt: "2026-10-03T13:00:00.000Z"), "Between equals the older job goes first.");
  }

  /// <summary>
  /// A lane of an older job holds the only permit and offers it between its batches; a newer job's lane waits. The
  /// holder keeps it while it comes first, and the waiting lane gets it after it was passed over three times.
  /// </summary>
  private static void AWaitingJobGetsAPermitAfterThreePassOvers()
  {
    var queue = new PipelinePermitQueue(1);
    var holder = Lane("job_import", 5);
    queue.Enter(holder);
    var waiting = queue.Enter(Lane("job_small", 0, createdAt: "2026-10-03T13:00:00.000Z"))!;
    for (var batch = 1; batch <= PipelinePermitQueue.MaxPassOvers; batch++)
    {
      Require(queue.Offer(holder) is null, $"The holder keeps its permit at the end of batch {batch}.");
      Require(waiting.PassOvers == batch, $"The waiting lane was passed over {batch} times; it counts {waiting.PassOvers}.");
    }

    var handed = queue.Offer(holder);
    Require(handed is { } given && given.Granted == waiting && !given.Self.Granted, "After three pass-overs the waiting lane gets the permit and the holder waits.");
    Require(queue.Release() == handed!.Value.Self, "When the small job's lane is done, the holder gets it back.");

    var sameJob = new PipelinePermitQueue(1);
    sameJob.Enter(holder);
    var sibling = sameJob.Enter(Lane("job_import", 3))!;
    for (var batch = 0; batch < 5; batch++)
    {
      Require(sameJob.Offer(holder) is null, "A lane of the same job is never passed over: inside a job the later step keeps the permit.");
    }

    Require(sibling.PassOvers == 0, "The lane of the same job counts no pass-overs.");
  }

  /// <summary>
  /// Inside a job, a lane that has work keeps its permit at the end of every batch, also when a later step of its job
  /// waits; the later step gets a permit when one comes free. The question whether a lane keeps its permit changes
  /// nothing when it does not, so the lane can write what it finished first.
  /// </summary>
  private static void InsideAJobThePermitStaysWithTheLaneThatHasWork()
  {
    var queue = new PipelinePermitQueue(1);
    var early = Lane("job_import", 1);
    queue.Enter(early);
    var later = queue.Enter(Lane("job_import", 6))!;
    for (var batch = 0; batch < 5; batch++)
    {
      Require(queue.Keeps(early) && queue.Offer(early) is null, "The import's early step keeps its permit while the import's later step waits.");
    }

    Require(queue.Release() == later, "When the early step runs out of work, the later step of the import gets the permit.");

    var busy = new PipelinePermitQueue(1);
    var holder = Lane("job_import", 5);
    busy.Enter(holder);
    var small = busy.Enter(Lane("job_small", 0, createdAt: "2026-10-03T13:00:00.000Z"))!;
    small.PassOvers = PipelinePermitQueue.MaxPassOvers;
    Require(!busy.Keeps(holder) && small.PassOvers == PipelinePermitQueue.MaxPassOvers && !small.Granted && busy.Waiting == 1, "A lane that does not keep its permit changes nothing by asking.");
    Require(busy.Offer(holder) is { } handed && handed.Granted == small, "It then offers the permit, and the passed-over lane gets it.");
  }

  /// <summary>A lane of a high-priority job gets the permit at the next batch boundary of any other lane.</summary>
  private static void AHighPriorityLaneGetsThePermitFirst()
  {
    var queue = new PipelinePermitQueue(1);
    var holder = Lane("job_import", 5);
    queue.Enter(holder);
    var aged = queue.Enter(Lane("job_small", 0, createdAt: "2026-10-03T13:00:00.000Z"))!;
    aged.PassOvers = PipelinePermitQueue.MaxPassOvers;
    var high = queue.Enter(Lane("job_write", 0, high: true))!;
    Require(queue.Offer(holder) is { } handed && handed.Granted == high, "The high-priority lane comes before an aged one and the holder.");
    Require(queue.Release() == aged, "The aged lane comes next.");
  }

  /// <summary>Once an aged lane of a job got its permit, the job's other waiting lanes count their pass-overs again.</summary>
  private static void AnAgedLaneOfAJobLetsItsOtherLanesCountAgain()
  {
    var queue = new PipelinePermitQueue(1);
    var holder = Lane("job_import", 5);
    queue.Enter(holder);
    var first = queue.Enter(Lane("job_small", 0, createdAt: "2026-10-03T13:00:00.000Z"))!;
    var second = queue.Enter(Lane("job_small", 1, createdAt: "2026-10-03T13:00:00.000Z"))!;
    first.PassOvers = PipelinePermitQueue.MaxPassOvers;
    second.PassOvers = PipelinePermitQueue.MaxPassOvers;
    var handed = queue.Offer(holder);
    Require(handed is { } given && given.Granted == first && second.PassOvers == 0, "The longest waiting aged lane goes, and its job's other lane counts again.");
  }

  /// <summary>
  /// Verifies the 3-tier compute profile permit calibration (Gently = 1-2 permits + 0 intra-batch borrows,
  /// Normal = 50% of logical cores combined, Fast = uncapped), live downgrade draining via Keeps/Offer even with
  /// zero waiters, and live upgrade waking parked waiters without deadlock.
  /// </summary>
  private static void ComputeProfilePermitLimitsCapGentlyAndNormalAndDrainOnLiveDowngradeAndWakeOnUpgrade()
  {
    Require(PipelineLaneBudget.JobPermitLimitForProfile("safe", 32) == 2, "Gently on 32 cores caps at 2 permits.");
    Require(PipelineLaneBudget.JobPermitLimitForProfile("safe", 16) == 1, "Gently on 16 cores caps at 1 permit.");
    Require(PipelineLaneBudget.JobPermitLimitForProfile("safe", 8) == 1, "Gently on 8 cores caps at 1 permit.");
    Require(PipelineLaneBudget.JobPermitLimitForProfile("standard", 32) == 16, "Normal on 32 cores caps at 16 permits (50%).");
    Require(PipelineLaneBudget.JobPermitLimitForProfile("standard", 16) == 8, "Normal on 16 cores caps at 8 permits (50%).");
    Require(PipelineLaneBudget.JobPermitLimitForProfile("standard", 8) == 4, "Normal on 8 cores caps at 4 permits (50%).");
    Require(PipelineLaneBudget.JobPermitLimitForProfile("full", 32) == int.MaxValue, "Fast is uncapped per job.");
    Require(PipelineLaneBudget.JobPermitLimitForProfile("max", 32) == int.MaxValue, "Max is uncapped per job.");

    // 1. Gently caps active permits at 2 and forbids intra-batch TryTake borrows (returns 0).
    var queue = new PipelinePermitQueue(64);
    queue.SetJobLimit("job_gently", PipelineLaneBudget.JobPermitLimitForProfile("safe", 32));
    Require(queue.Enter(Lane("job_gently", 0, 10)) is null, "Gently lane 1 enters.");
    Require(queue.Enter(Lane("job_gently", 0, 11)) is null, "Gently lane 2 enters.");
    var gentlyThird = queue.Enter(Lane("job_gently", 0, 12));
    Require(gentlyThird is not null && queue.HeldBy("job_gently") == 2, "Gently lane 3 parks at limit 2.");
    Require(queue.TryTake(4, "job_gently", "safe", processorCount: 32) == 0, "Gently never borrows intra-batch permits.");

    // Another uncapped job is NOT blocked behind job_gently's capped waiter.
    Require(queue.Enter(Lane("job_other", 0, 10)) is null, "Uncapped job enters immediately even while a capped job has parked waiters.");
    queue.Release("job_other");

    // 2. Normal caps lanes + intra-batch borrows combined at 50% of cores and caps per-call borrow at cores/8.
    queue.SetJobLimit("job_normal", PipelineLaneBudget.JobPermitLimitForProfile("standard", 32));
    for (var i = 0; i < 14; i++)
    {
      Require(queue.Enter(Lane("job_normal", 0, 10 + i)) is null, $"Normal lane {i + 1} enters.");
    }

    var borrowed = queue.TryTake(10, "job_normal", "standard", processorCount: 32);
    Require(borrowed == 2 && queue.HeldBy("job_normal") == 16, $"Normal borrow respects remaining headroom (got {borrowed}, held {queue.HeldBy("job_normal")}).");
    Require(queue.TryTake(4, "job_normal", "standard", processorCount: 32) == 0, "Normal cannot exceed 50% cap.");
    for (var i = 0; i < borrowed; i++)
    {
      queue.Release("job_normal");
    }

    // With 10 held and headroom 6 on 32 cores, a single TryTake is capped at cores/8 = 4.
    for (var i = 0; i < 4; i++)
    {
      queue.Release("job_normal");
    }

    var singleCallBorrow = queue.TryTake(10, "job_normal", "standard", processorCount: 32);
    Require(singleCallBorrow == 4, $"Normal per-call borrow is capped at cores/8 = 4 (got {singleCallBorrow}).");

    // 3. Live downgrade (Fast -> Normal -> Gently) returns Keeps == false even with zero waiters, drains via Offer, and live upgrade wakes parked waiters.
    var live = new PipelineLaneBudget(16);
    var lanes = Enumerable.Range(0, 4).Select(i => Lane("job_live", 0, 10 + i)).ToArray();
    foreach (var rank in lanes)
    {
      Require(live.Acquire(rank, CancellationToken.None), "Fast lane acquires permit.");
    }

    Require(live.Keeps(lanes[0]), "Under Fast, lane keeps permit with 0 waiters.");

    // Downgrade to Gently (limit = 1): excess lanes immediately see Keeps == false with 0 waiters!
    live.SetJobLimit("job_live", 1);
    Require(!live.Keeps(lanes[3]), "Downgraded excess lane sees Keeps == false even with zero waiters.");

    using var parkedCts = new CancellationTokenSource();
    var parkedTasks = new List<Task<bool>>();
    for (var i = 1; i < 4; i++)
    {
      var rank = lanes[i];
      var started = new ManualResetEventSlim(false);
      parkedTasks.Add(Task.Run(() =>
      {
        started.Set();
        return live.Offer(rank, parkedCts.Token);
      }));
      started.Wait(TimeSpan.FromSeconds(5));
    }

    // Wait briefly until excess lanes have parked in Offer; lane 0 must now keep its 1 remaining permit.
    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (!live.Keeps(lanes[0]) && DateTime.UtcNow < deadline)
    {
      Thread.Sleep(5);
    }

    Require(live.Keeps(lanes[0]), "Once 3 excess lanes yield via Offer, the 1 remaining Gently lane keeps its permit.");
    Require(parkedTasks.All(task => !task.IsCompleted), "Yielded excess lanes remain parked under Gently cap.");

    // Live upgrade back to Fast (uncapped): all 3 parked lanes wake immediately without deadlock!
    live.SetJobLimit("job_live", int.MaxValue);
    Require(Task.WaitAll(parkedTasks.ToArray(), TimeSpan.FromSeconds(5)), "Upgrading Gently -> Fast wakes all parked lanes without deadlock.");
    Require(parkedTasks.All(task => task.Result), "All woken lanes received permits.");
    foreach (var _ in lanes)
    {
      live.Release("job_live");
    }

    live.ClearJobLimit("job_live");
  }

  private static IReadOnlyList<string> StartOrder(IReadOnlyList<TurnStep> steps)
  {
    var planner = new PipelineTurnPlanner();
    var started = new List<string>();
    var left = steps.ToList();
    while (left.Count > 0)
    {
      var granted = planner.Plan(Request(Array.Empty<TurnHolder>(), left, sweepTurns: 1)).Granted.Single();
      started.Add(granted.SubtaskId[(granted.SubtaskId.LastIndexOf('_') + 1)..]);
      left.Remove(granted);
    }

    return started;
  }

  /// <summary>Two lanes wait for the only permit, in either order of arrival; <paramref name="first"/> gets it when it comes free.</summary>
  private static void RequireFirst(LaneRank first, LaneRank second, string rule)
  {
    foreach (var arrival in new[] { new[] { first, second }, new[] { second, first } })
    {
      var queue = new PipelinePermitQueue(1);
      queue.Enter(Lane("job_holder", 9));
      foreach (var rank in arrival)
      {
        queue.Enter(rank);
      }

      Require(queue.Release()!.Rank == first, rule);
    }
  }

  private static TurnRequest Request(IReadOnlyList<TurnHolder> holders, IReadOnlyList<TurnStep> candidates, int sweepTurns = 4, int stepSlots = 32) =>
      new(stepSlots, sweepTurns, holders, candidates, new Dictionary<StageId, int>(), _ => true);

  private static TurnStep Sweep(string subtaskId, TurnJob job, int tier, int priority) => new(subtaskId, job, new StageId("sweep"), TurnPool.Sweeps, tier, priority, job.CreatedAt);

  private static TurnStep Step(string subtaskId, TurnJob job, int tier, int priority) => new(subtaskId, job, new StageId("step"), TurnPool.Steps, tier, priority, job.CreatedAt);

  private static LaneRank Lane(string jobId, int tier, int priority = 10, string createdAt = "2026-10-03T12:00:00.000Z", bool high = false, bool followUp = false) =>
      new(jobId, tier, priority, createdAt, $"subtask_{jobId}_{tier}_{priority}", high, followUp);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
