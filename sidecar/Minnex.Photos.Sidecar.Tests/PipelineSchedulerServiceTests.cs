using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class PipelineSchedulerServiceTests
{
  private static readonly TimeSpan ExecutorEnterTimeout = TestWait.Limit;

  public static async Task RunAsync()
  {
    StartsPendingEntryPointSubtask();
    KeepsDependentSubtaskPendingUntilDependencySatisfied();
    EnforcesGlobalSubtaskSlotLimit();
    EnforcesPerJobSubtaskSlotLimitFromPersistedConfig();
    EnforcesPerStageCap();
    FairlyDispatchesOlderReadySubtasksAcrossJobs();
    StartsAReadySubtaskPastABlockedOlderOne();
    StartsAnUncappedStagePastACappedOlderOne();
    DoesNotPerformItemWorkWhenDispatchingSubtasks();
    RejectsMalformedPersistedDagAsSchedulerError();
    await ContinuesLoopAfterTickFailureAsync();
    StartAbortsWhenRestartRecoveryFails();
    await ManualTicksSerializeWithRunningLoopAsync();
    await StartsAndStopsCleanlyAsync();
    DerivesJobStateForAllAm2TableRows();
    ProcessesEchoItemsToCompletion();
    RecordsEventHistoryForEchoLifecycle();
    await PausesJobAfterActiveItemFinishesAndResumesRemainingWorkAsync();
    await PauseAllJobsPausesPendingAndRunningJobsInOneTransactionAsync();
    await CancelsJobAfterActiveItemFinishesAndSkipsPendingDependentsAsync();
    await PausesSubtaskAfterActiveItemFinishesWithoutBlockingUnrelatedWorkAsync();
    CancelsOnlyDownstreamPendingSubtasks();
    await CancelsActiveSubtaskAfterDrainWithoutSkippingUnrelatedWorkAsync();
    RejectsInvalidControlTransitions();
    RecordsQueuedTransitionBeforeActivation();
    ExecutorRunsOutsideSchedulerWriteTransaction();
    ProducesDeterministicFailures();
    ProducesBlockedItemsWithConfiguredReason();
    BlockedResultTakesPrecedenceOverSuccessForCounts();
    ProducesWarningRecords();
    AggregatesRepeatedWarningRecords();
    MemoryGovernorReducesConcurrencyAndEmitsHighWarning();
    DiskGovernorPausesDiskConstrainedStagesAndEmitsCriticalWarning();
    await FastProfileKeepsFullWorkersAtEightyFivePercentMemoryWhileNormalAndGentlyReduceAsync();
    await MemoryExhaustionAndDiskLimitStopWorkInEveryModeAndResumeWhenClearedAsync();
    ResourceGovernorRejectsInvalidMemoryExhaustionThresholds();
    await SetJobSpeedUpdatesRunningLanesPersistsProfileAndRejectsInvalidTargetsAsync();
    ResourceGovernorOptionsReadDeterministicThresholdsFromEnvironment();
    ResourceGovernorOptionsRejectInvalidEnvironmentValues();
    ExternalToolGateBoundsConcurrentToolProcesses();
    ProviderGovernorBacksOffWithoutExpiringActiveLeases();
    WritesProgressCheckpointsAfterConfiguredCompletedItems();
    await ResumeRunsEveryReadyItemRowAsync();
    QueryServiceReturnsSharedAggregateStateAndHistory();
    QueryServiceReportsPersistedStates();
    QueryServiceWrapsMalformedDagStageIdsAsDomainErrors();
    ExecutorExceptionIsolatesToSingleItem();
    SingleCorruptItemDoesNotCrashSubtask();
    MissingExecutorFailsRunningSubtask();
    PromotesDependentItemsAsUpstreamOutputsArrive();
    KeepsDependentItemsBlockedUntilRequiredFieldsExist();
    RunsItemsWithoutOptionalFieldsTheirProducerCannotGive();
    await StartsDependentSubtaskBeforeUpstreamSubtaskCompletesAsync();
    TriggersConvergenceWhenReadyThresholdIsReached();
    TriggersConvergenceWhenUpstreamTerminatesWithNoReadyItems();
    UsesSeparateConvergenceBudgetWhileRegularSlotsAreFull();
    EnforcesPerJobConvergenceBudgetFromPersistedConfig();
    MaintainsConsistentSubtaskCounts();
    await ConcurrentWorkersClaimSingleItemOnceAsync();
    await EnforcesPerStageItemWorkerCapFromParallelismConfigAsync();
    ActiveItemsRecordExecutionClassLeaseDurationAndCompletionClearsLease();
    HeartbeatRenewalExtendsActiveLease();
    LostLeaseDropsStaleResultAndReprocessesItem();
    ExpiredLeaseReclaimResetsItemToReady();
    RestartRecoveryResetsExpiredLeasesAndQueuedItems();
    RestartRecoveryDefersUnexpiredLeasesAndPreservesPausedJobs();
    RestartRecoveryCompletesDrainedPausedJob();
    RestartRecoverySkipsPausedSubtaskLeasesUnderRunningJobs();
    RestartRecoveryTakesItemRowsAsTheCheckpoint();
    RestartRecoveryRecordsStateOnlyRepair();
    await RunningJobResumesAfterRestartRecoveryAsync();
    await DeferredRestartLeaseReclaimsAfterExpiryAsync();
    AutomaticLeaseReclaimSkipsPausedJobs();
  }

  private static void StartsPendingEntryPointSubtask()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_entry", PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1);

    var result = scheduler.Tick();

    Require(result.StartedCount == 1, "Scheduler tick should start one entry-point subtask when a slot is available.");
    Require(result.StartedSubtasks[0].StageId == PipelineReferenceStages.LibraryIntakeStageId, "Started subtask should be the echo entry stage.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE stage_id = 'library_intake';") == "running", "Entry-point subtask should transition to running.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_entry';") == "running", "Dispatching a subtask should mark its job running.");
  }

  private static void KeepsDependentSubtaskPendingUntilDependencySatisfied()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_chain", PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 2);

    var firstTick = scheduler.Tick();

    Require(firstTick.StartedCount == 1, "Only the entry stage should start before dependencies complete.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE stage_id = 'metadata_projection';") == "pending", "Dependent subtask should remain pending while upstream is not complete.");
    Execute(database.Path, "UPDATE job_subtasks SET state = 'completed', completed_at = '2026-01-01T00:00:01.000Z' WHERE stage_id = 'library_intake';");

    var secondTick = scheduler.Tick();

    Require(secondTick.StartedCount == 1, "Dependent subtask should start after the upstream dependency is satisfied.");
    Require(secondTick.StartedSubtasks[0].StageId == PipelineReferenceStages.MetadataProjectionStageId, "Second dispatch should start the dependent stage.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE stage_id = 'metadata_projection';") == "running", "Dependent subtask should transition to running once dependency is complete.");
  }

  private static void EnforcesGlobalSubtaskSlotLimit()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_a", PipelineReferenceStages.LibraryIntakeStageId);
    CreateJob(database.Path, "job_b", PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1);

    var firstTick = scheduler.Tick();
    var secondTick = scheduler.Tick();

    Require(firstTick.StartedCount == 1, "First tick should consume the only global subtask slot.");
    Require(secondTick.StartedCount == 0, "Second tick should not start more subtasks while the global slot is occupied.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE state = 'running';") == 1, "Global slot cap should limit running subtasks.");
  }

  private static void EnforcesPerJobSubtaskSlotLimitFromPersistedConfig()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_per_job_slots", PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId);
    MakeDependentStageIndependent(database.Path, "job_per_job_slots");
    Execute(database.Path, "UPDATE jobs SET parallelism_config = '{\"subtaskSlots\":1,\"convergenceBudget\":1,\"stageOverrides\":{}}' WHERE id = 'job_per_job_slots';");
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 4, convergenceBudget: 1);

    var result = scheduler.Tick();

    Require(result.StartedCount == 1, "Persisted per-job subtaskSlots should cap regular subtasks independently from scheduler-global slots.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_per_job_slots' AND state = 'running';") == 1, "Only one regular subtask from the capped job should run.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_per_job_slots' AND state = 'pending';") == 1, "Other ready subtasks from the capped job should remain pending for a later tick.");
  }

  private static void EnforcesPerStageCap()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_stage_a", PipelineReferenceStages.LibraryIntakeStageId);
    CreateJob(database.Path, "job_stage_b", PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 4, stageCaps: new Dictionary<StageId, int>
    {
      [PipelineReferenceStages.LibraryIntakeStageId] = 1,
    });

    var result = scheduler.Tick();

    Require(result.StartedCount == 1, "Per-stage cap should allow only one library_intake subtask to run at a time.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE stage_id = 'library_intake' AND state = 'running';") == 1, "Only one library_intake subtask should be running under the cap.");
  }

  private static void FairlyDispatchesOlderReadySubtasksAcrossJobs()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_old", "2026-01-01T00:00:00.000Z", PipelineReferenceStages.LibraryIntakeStageId);
    CreateJob(database.Path, "job_new", "2026-01-01T00:00:01.000Z", PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1);

    var result = scheduler.Tick();

    Require(result.StartedCount == 1, "Only one job should dispatch with one slot.");
    Require(result.StartedSubtasks[0].JobId == "job_old", "Scheduler should consider older pending subtasks before newer jobs.");
  }

  private static void DoesNotPerformItemWorkWhenDispatchingSubtasks()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_items_untouched", PipelineReferenceStages.LibraryIntakeStageId);
    var before = ItemStateSnapshot(database.Path, "job_items_untouched");
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1);

    scheduler.Tick();
    var after = ItemStateSnapshot(database.Path, "job_items_untouched");

    Require(before == after, "Scheduler dispatch should not queue, lease, or otherwise mutate item rows before worker execution exists.");
  }

  private static void StartsAReadySubtaskPastABlockedOlderOne()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_blocked", "2026-01-01T00:00:00.000Z", PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId);
    Execute(database.Path, "UPDATE job_subtasks SET state = 'running' WHERE job_id = 'job_blocked' AND stage_id = 'library_intake';");
    CreateJob(database.Path, "job_ready", "2026-01-01T00:00:01.000Z", PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(2),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.Tick();

    Require(result.StartedCount == 1, "Scheduler should start a ready subtask when an older one waits for its upstream.");
    Require(result.StartedSubtasks[0].JobId == "job_ready", "Scheduler should dispatch the ready job after skipping an older blocked dependent subtask.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_blocked' AND stage_id = 'metadata_projection';") == "pending", "Blocked dependent subtask should remain pending.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_ready';") == "running", "Ready job should dispatch despite an older blocked subtask.");
  }

  private static void StartsAnUncappedStagePastACappedOlderOne()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_running", "2026-01-01T00:00:00.000Z", PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE job_subtasks SET state = 'running' WHERE job_id = 'job_running';");
    CreateJob(database.Path, "job_capped", "2026-01-01T00:00:01.000Z", PipelineReferenceStages.LibraryIntakeStageId);
    CreateJob(database.Path, "job_ready_other_stage", "2026-01-01T00:00:02.000Z", PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId);
    Execute(database.Path, "UPDATE job_subtasks SET state = 'completed', completed_at = '2026-01-01T00:00:03.000Z' WHERE job_id = 'job_ready_other_stage' AND stage_id = 'library_intake';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(2, new Dictionary<StageId, int>
        {
          [PipelineReferenceStages.LibraryIntakeStageId] = 1,
        }),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.Tick();

    Require(result.StartedCount == 1, "Scheduler should start an uncapped stage when an older one waits for its stage cap.");
    Require(result.StartedSubtasks[0].JobId == "job_ready_other_stage", "Scheduler should dispatch an uncapped stage after skipping an older capped stage.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_capped';") == "pending", "Capped stage work should remain pending.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_ready_other_stage' AND stage_id = 'metadata_projection';") == "running", "Uncapped stage work should dispatch despite an older capped stage.");
  }

  private static async Task StartsAndStopsCleanlyAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_lifecycle", PipelineReferenceStages.LibraryIntakeStageId);
    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, TickInterval: TimeSpan.FromMilliseconds(10)),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));

    scheduler.Start();
    Require(scheduler.IsRunning, "Scheduler should report running after Start.");
    await WaitForSubtaskStateAsync(database.Path, "job_lifecycle", "running", TestWait.Limit);
    await scheduler.StopAsync();
    Require(!scheduler.IsRunning, "Scheduler should stop cleanly without a runaway background task.");
    CreateJob(database.Path, "job_after_stop", PipelineReferenceStages.LibraryIntakeStageId);
    await Task.Delay(100);
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_after_stop';") == "pending", "Stopped scheduler should not continue dispatching newly created work in the background.");
  }

  private static async Task ContinuesLoopAfterTickFailureAsync()
  {
    using var database = CreateDatabase();
    var errorCount = 0;
    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, TickInterval: TimeSpan.FromMilliseconds(10)),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        _ => Interlocked.Increment(ref errorCount));

    scheduler.Start();
    Require(scheduler.IsRunning, "Scheduler should start before isolated tick failures are introduced.");
    Execute(database.Path, "ALTER TABLE jobs RENAME TO broken_jobs;");
    await TestWait.UntilAsync(() => Volatile.Read(ref errorCount) > 0, "Scheduler loop should report tick failures through the loop error handler.");
    Require(scheduler.IsRunning, "Scheduler loop should keep running after an isolated tick failure.");
    await scheduler.StopAsync();
    Require(!scheduler.IsRunning, "Scheduler with isolated tick failures should still stop cleanly.");
  }

  private static void StartAbortsWhenRestartRecoveryFails()
  {
    var missingDatabasePath = Path.Combine(Path.GetTempPath(), "minnex.photos", "scheduler-tests", Guid.NewGuid().ToString("N"), "missing", "scheduler.sqlite");
    var errorCount = 0;
    var scheduler = new PipelineSchedulerService(
        missingDatabasePath,
        new PipelineSchedulerOptions(1, TickInterval: TimeSpan.FromMilliseconds(10)),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        _ => Interlocked.Increment(ref errorCount));

    try
    {
      RequireThrows<SqliteException>(() => scheduler.Start(), "Scheduler start should rethrow restart recovery failures.");
      Require(Volatile.Read(ref errorCount) == 1, "Scheduler start should report restart recovery failures through the loop error handler.");
      Require(!scheduler.IsRunning, "Scheduler should not start its background loop after restart recovery fails.");
    }
    finally
    {
      scheduler.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
  }

  private static async Task ManualTicksSerializeWithRunningLoopAsync()
  {
    using var database = CreateDatabase();
    for (var index = 0; index < 8; index++)
    {
      CreateJob(database.Path, $"job_concurrent_{index}", PipelineReferenceStages.LibraryIntakeStageId);
    }

    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(2, TickInterval: TimeSpan.FromMilliseconds(1)),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));

    scheduler.Start();
    var manualTicks = Enumerable.Range(0, 16)
        .Select(_ => Task.Run(() => scheduler.Tick()))
        .ToArray();

    await Task.WhenAll(manualTicks);
    await scheduler.StopAsync();

    Require(manualTicks.Sum(tick => tick.Result.StartedCount) <= 2, "Manual ticks racing a running loop should serialize and never over-dispatch beyond the global slot cap.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE state = 'running';") == 2, "Background and manual scheduler ticks should respect the global slot cap when more work is pending.");
  }

  private static void RejectsMalformedPersistedDagAsSchedulerError()
  {
    RequireMalformedDagRejected("{\"edges\":[{\"toStageId\":\"metadata_projection\"}]}", "missing edge source");
    RequireMalformedDagRejected("{\"edges\":[{\"fromStageId\":\"library_intake\",\"toStageId\":\"not-a-stage-id\"}]}", "invalid edge target");
    RequireMalformedDagRejected("{\"edges\":[{\"fromStageId\":\"not-a-stage-id\",\"toStageId\":\"metadata_projection\"}]}", "invalid edge source");
    RequireMalformedDagRejected("{}", "missing edges array");
    RequireMalformedDagRejected("{\"edges\":{}}", "non-array edges");
  }

  private static void DerivesJobStateForAllAm2TableRows()
  {
    Require(PipelineJobStateDerivation.DeriveJobState(new[] { SubtaskState.Pending, SubtaskState.Pending }) == JobState.Pending, "All pending subtasks should derive pending job state.");
    Require(PipelineJobStateDerivation.DeriveJobState(new[] { SubtaskState.Running, SubtaskState.Pending }) == JobState.Running, "Any running subtask should derive running job state.");
    Require(PipelineJobStateDerivation.DeriveJobState(new[] { SubtaskState.Paused, SubtaskState.Completed }) == JobState.Paused, "Paused subtasks with no running work should derive paused job state.");
    Require(PipelineJobStateDerivation.DeriveJobState(new[] { SubtaskState.Completed, SubtaskState.Completed }) == JobState.Completed, "All completed subtasks should derive completed job state.");
    Require(PipelineJobStateDerivation.DeriveJobState(new[] { SubtaskState.Completed, SubtaskState.CompletedWithErrors }) == JobState.CompletedWithErrors, "Completed subtasks with errors should derive completed_with_errors job state.");
    Require(PipelineJobStateDerivation.DeriveJobState(new[] { SubtaskState.Failed, SubtaskState.Completed }) == JobState.Failed, "Failed subtasks with no running work should derive failed job state.");
    Require(PipelineJobStateDerivation.DeriveJobState(new[] { SubtaskState.Cancelled, SubtaskState.Skipped }) == JobState.Cancelled, "All cancelled or skipped subtasks should derive cancelled job state.");
    Require(PipelineJobStateDerivation.DeriveTerminalSubtaskState(new PipelineSubtaskStateCounts(0, 0, 0, 0, 0, 0, 0), upstreamsTerminal: false) is null, "Zero-count downstream subtasks should not derive terminal before upstreams finish.");
  }

  private static void RequireMalformedDagRejected(string resolvedDagJson, string reason)
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, $"job_malformed_dag_{reason.Replace(' ', '_')}", PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId);
    SetResolvedDag(database.Path, resolvedDagJson);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 2);

    var exception = RequireThrows<PipelineSchedulerException>(() => scheduler.Tick(), $"Malformed persisted DAG edges should surface as scheduler domain errors for {reason}.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Malformed DAG edges should return validation errors.");
    Require(exception.Rule == "invalid_resolved_dag", "Malformed DAG edges should use the stable invalid_resolved_dag rule.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id LIKE 'job_malformed_dag_%' AND state = 'running';") == 0, "Malformed DAG dispatch attempts should roll back any subtask state changes.");
  }

  private static void ProcessesEchoItemsToCompletion()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_complete", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":5}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_complete' AND state = 'completed';") == 5, "Echo items should be processed to completion.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_echo_complete';") == "completed", "Echo subtask should complete when all items are done.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_echo_complete';") == "completed", "Single-stage echo job should complete.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_echo_complete';") == 5, "Subtask completed count should match.");

    // Verify output fields are stored
    var outputFields = Scalar<string>(database.Path, "SELECT output_fields FROM job_subtask_items WHERE job_id = 'job_echo_complete' AND state = 'completed' LIMIT 1;");
    Require(!string.IsNullOrWhiteSpace(outputFields), "Completed items should store output fields.");
    using var output = JsonDocument.Parse(outputFields);
    Require(output.RootElement.TryGetProperty("library_item", out _), "Output fields should contain library_item.");
  }

  private static void RecordsQueuedTransitionBeforeActivation()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_queued", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":3}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    UseSingleIntakeLane(database.Path, "job_echo_queued");
    Execute(database.Path, """
            CREATE TABLE queued_transition_observations (
                item_id TEXT NOT NULL,
                queued_items INTEGER NOT NULL,
                active_items INTEGER NOT NULL
            );
            """);
    Execute(database.Path, """
            CREATE TRIGGER observe_queued_to_active
            AFTER UPDATE OF state ON job_subtask_items
            WHEN OLD.state = 'queued' AND NEW.state = 'active'
            BEGIN
                INSERT INTO queued_transition_observations (item_id, queued_items, active_items)
                SELECT NEW.id, queued_items, active_items
                FROM job_subtasks
                WHERE id = NEW.subtask_id;
            END;
            """);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM queued_transition_observations;") == 3, "Every item should pass through queued before activation.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM queued_transition_observations WHERE queued_items >= 1 AND active_items <= 1;") == 3, "Subtask counts should expose queued state before active state is recorded.");
  }

  private static void ExecutorRunsOutsideSchedulerWriteTransaction()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_db_write", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "CREATE TABLE executor_write_observations (item_id TEXT NOT NULL);");
    var registry = new StageExecutorRegistry(new IStageExecutor[] { new WritingStageExecutor(database.Path) });
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry);

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM executor_write_observations;") == 2, "Executors should be able to write through another SQLite connection without scheduler write-lock contention.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_echo_db_write';") == "completed", "Executor-side writes should not prevent item completion.");
  }

  private static void ProducesDeterministicFailures()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_fail", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":10}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { new DeterministicFailureStageExecutor() }));

    scheduler.Tick();
    scheduler.Tick();

    var failedCount = Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_fail' AND state = 'failed';");
    var completedCount = Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_fail' AND state = 'completed';");
    Require(failedCount > 0, "Failed executor results should produce failed items.");
    Require(completedCount > 0, "Failed executor results should leave some completed items.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_echo_fail';") == "completed_with_errors", "Subtask with failures should be completed_with_errors.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_echo_fail';") == "completed_with_errors", "Job with some failures should be completed_with_errors.");

    var errorMessage = Scalar<string>(database.Path, "SELECT error_message FROM job_subtask_items WHERE job_id = 'job_echo_fail' AND state = 'failed' LIMIT 1;");
    Require(errorMessage == "Library intake failed for test item", "Failed items should store the error message.");
    var errorStack = Scalar<string>(database.Path, "SELECT error_stack FROM job_subtask_items WHERE job_id = 'job_echo_fail' AND state = 'failed' LIMIT 1;");
    Require(errorStack == "DeterministicFailureStageExecutor.Execute", "Failed items should store the error stack.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_fail' AND state = 'failed' AND (leased_at IS NOT NULL OR leased_by IS NOT NULL OR lease_expires_at IS NOT NULL);") == 0, "Failed items should clear active lease fields.");
  }

  private static void ProducesBlockedItemsWithConfiguredReason()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_block", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":10}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { new DeterministicBlockedStageExecutor("Missing source media") }));

    scheduler.Tick();
    scheduler.Tick();

    var blockedCount = Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_block' AND state = 'blocked';");
    var completedCount = Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_block' AND state = 'completed';");
    Require(blockedCount > 0, "Blocked executor results should produce blocked items.");
    Require(completedCount > 0, "Blocked executor results should leave some completed items.");

    var blockedReason = Scalar<string>(database.Path, "SELECT blocked_reason FROM job_subtask_items WHERE job_id = 'job_echo_block' AND state = 'blocked' LIMIT 1;");
    Require(blockedReason == "Missing source media", "Blocked items should store the configured block reason.");

    using var blockedReasons = JsonDocument.Parse(Scalar<string>(database.Path, "SELECT blocked_reasons FROM job_subtasks WHERE job_id = 'job_echo_block';"));
    Require(blockedReasons.RootElement.GetProperty("Missing source media").GetInt32() == blockedCount, "Subtask blocked_reasons should aggregate blocked items.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_block' AND state = 'blocked' AND (leased_at IS NOT NULL OR leased_by IS NOT NULL OR lease_expires_at IS NOT NULL);") == 0, "Blocked items should clear active lease fields.");
  }

  private static void BlockedResultTakesPrecedenceOverSuccessForCounts()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_block_success", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var registry = new StageExecutorRegistry(new IStageExecutor[] { new SuccessfulBlockedStageExecutor() });
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry);

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_block_success' AND state = 'blocked';") == 2, "Blocked results should persist blocked items even if Success is true.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM jobs WHERE id = 'job_echo_block_success';") == 2, "Source items that are only blocked should count as completed items of the job.");
    Require(Scalar<int>(database.Path, "SELECT failed_items FROM jobs WHERE id = 'job_echo_block_success';") == 0, "Blocked results should not count as failed items.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_echo_block_success';") == "completed_with_errors", "Blocked results should make the job completed_with_errors.");
  }

  private static void ProducesWarningRecords()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_warn", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":10}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { new DeterministicWarningStageExecutor() }));

    scheduler.Tick();
    scheduler.Tick();

    var warningCount = Scalar<int>(database.Path, "SELECT COALESCE(SUM(item_count), 0) FROM job_warnings WHERE job_id = 'job_echo_warn';");
    Require(warningCount > 0, "Executor warnings should produce warning records.");
    Require(Scalar<int>(database.Path, "SELECT warning_count FROM jobs WHERE id = 'job_echo_warn';") == warningCount, "Job warning_count should match warning records.");

    var warningType = Scalar<string>(database.Path, "SELECT warning_type FROM job_warnings WHERE job_id = 'job_echo_warn' LIMIT 1;");
    Require(warningType == "library_intake_warning", "Warnings should store the warning type.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_echo_warn' AND event_type = 'warning';") == Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_warnings WHERE job_id = 'job_echo_warn';"), "Each aggregate warning row should write one warning event.");
  }

  private static void AggregatesRepeatedWarningRecords()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_warning_aggregate", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":3}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(
        database.Path,
        subtaskSlots: 1,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { new RepeatedWarningStageExecutor() }));

    scheduler.Tick();
    scheduler.Tick();

    var service = new PipelineJobStateService(database.Path);
    var warnings = service.ListJobWarnings("job_echo_warning_aggregate");
    Require(warnings.Count == 1, "Repeated identical warnings should aggregate into one queryable warning row.");
    Require(service.ListJobWarnings("job_echo_warning_aggregate", limit: 1).Count == 1, "Shared query service should page job warnings.");
    Require(warnings[0].WarningType == "repeated_warning", "Aggregated warning should preserve warning type.");
    Require(warnings[0].ItemCount == 3, "Aggregated warning should count affected items.");
    Require(Scalar<int>(database.Path, "SELECT warning_count FROM jobs WHERE id = 'job_echo_warning_aggregate';") == 3, "Job warning_count should count affected warning items.");
  }

  private static void MemoryGovernorReducesConcurrencyAndEmitsHighWarning()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_memory_governor", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE jobs SET parallelism_config = '{\"subtaskSlots\":1,\"convergenceBudget\":1,\"stageOverrides\":{\"library_intake\":{\"itemWorkers\":2}}}' WHERE id = 'job_memory_governor';");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var executor = new BlockingStageExecutor();
    var governor = new PipelineResourceGovernor(
        new PipelineResourceGovernorOptions(MemoryPressureThreshold: 0.70),
        new StubResourceProbe(new PipelineResourceSnapshot(800, 1000, 2_000_000_000)));
    var firstWorker = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }), workerId: "memory-worker-a", resourceGovernor: governor);
    var secondWorker = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { new ReferenceIntakeStageExecutor() }), workerId: "memory-worker-b", resourceGovernor: governor);

    var firstTick = Task.Run(() => firstWorker.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "First worker should claim one item before memory-cap verification.");
    WaitForActiveItems(database.Path, "job_memory_governor", 1);
    secondWorker.Tick();

    Require(Scalar<int>(database.Path, "SELECT active_items FROM job_subtasks WHERE job_id = 'job_memory_governor';") == 1, "Memory pressure should reduce effective item workers to one active item.");
    Require(Scalar<int>(database.Path, "SELECT ready_items + queued_items FROM job_subtasks WHERE job_id = 'job_memory_governor';") == 1, "Memory pressure should leave the other item waiting, at most claimed ahead, while one item is active.");
    Require(Scalar<string>(database.Path, "SELECT priority FROM job_warnings WHERE job_id = 'job_memory_governor' AND warning_type = 'memory_pressure' LIMIT 1;") == "HIGH", "Memory pressure warning should persist with HIGH priority.");
    executor.Release();
    firstTick.GetAwaiter().GetResult();
  }

  private static void DiskGovernorPausesDiskConstrainedStagesAndEmitsCriticalWarning()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_disk_governor", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2,\"diskConstrainedStages\":[\"library_intake\"]}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var governor = new PipelineResourceGovernor(
        new PipelineResourceGovernorOptions(DiskFreeSpaceThresholdBytes: 1_000),
        new StubResourceProbe(new PipelineResourceSnapshot(100, 1000, 100)));
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, resourceGovernor: governor);

    var result = scheduler.Tick();

    Require(result.StartedCount == 0, "Disk pressure should pause disk-constrained stage dispatch.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_disk_governor';") == "pending", "Disk-constrained subtask should remain pending while disk pressure is active.");
    Require(Scalar<string>(database.Path, "SELECT priority FROM job_warnings WHERE job_id = 'job_disk_governor' AND warning_type = 'disk_pressure' LIMIT 1;") == "CRITICAL", "Disk pressure warning should persist with CRITICAL priority.");
    var service = new PipelineJobStateService(database.Path);
    Require(service.ListJobEvents("job_disk_governor").Any(jobEvent => jobEvent.EventType == "warning" && jobEvent.Priority == EventPriority.Critical), "Disk governor warning should be queryable as a critical job event.");

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_disk_governor';") == "pending", "Disk pressure should keep holding the subtask back.");
    Require(Scalar<int>(database.Path, "SELECT warning_count FROM jobs WHERE id = 'job_disk_governor';") == 1, "Pressure that keeps holding a pending subtask back should count once, not once per dispatch pass.");
  }

  private static async Task FastProfileKeepsFullWorkersAtEightyFivePercentMemoryWhileNormalAndGentlyReduceAsync()
  {
    var probe = new MutableResourceProbe(new PipelineResourceSnapshot(850, 1000, 10_000_000_000));
    var governor = new PipelineResourceGovernor(
        new PipelineResourceGovernorOptions(MemoryPressureThreshold: 0.70, MemoryExhaustionThreshold: 0.95),
        probe);
    var now = new DateTimeOffset(2026, 11, 3, 14, 2, 0, TimeSpan.Zero);
    var emptyParams = ParseParams("{}");

    foreach (var fastProfile in new[] { "full", "max" })
    {
      var fastCtx = new PipelineResourceContext("job_fast", "sub_fast", PipelineReferenceStages.GenerateThumbnailsStageId, PipelineExecutionClass.StreamingItemWorker, emptyParams, now, fastProfile);
      var subDecision = governor.EvaluateSubtask(fastCtx);
      var itemDecision = governor.EvaluateItem(fastCtx, configuredItemWorkerCap: 4);
      Require(subDecision.CanProceed && subDecision.Warnings.Count == 0, $"Profile '{fastProfile}' must start pending subtasks at 85% memory.");
      Require(itemDecision.CanProceed && itemDecision.ItemWorkerCap == 4 && itemDecision.Warnings.Count == 0, $"Profile '{fastProfile}' must keep full item workers at 85% memory.");
    }

    foreach (var throttledProfile in new[] { "standard", "safe" })
    {
      var ctx = new PipelineResourceContext("job_throttled", "sub_throttled", PipelineReferenceStages.GenerateThumbnailsStageId, PipelineExecutionClass.StreamingItemWorker, emptyParams, now, throttledProfile);
      var subDecision = governor.EvaluateSubtask(ctx);
      var itemDecision = governor.EvaluateItem(ctx, configuredItemWorkerCap: 4);
      Require(!subDecision.CanProceed && subDecision.Warnings.Any(w => w.WarningType == "memory_pressure" && w.Message == "Slowed down: memory 85 % in use"), $"Profile '{throttledProfile}' must hold pending subtasks at 85% memory with plain-word warning.");
      Require(itemDecision.CanProceed && itemDecision.ItemWorkerCap == 1 && itemDecision.Warnings.Any(w => w.WarningType == "memory_pressure" && w.Message == "Slowed down: memory 85 % in use"), $"Profile '{throttledProfile}' must reduce item workers to 1 at 85% memory.");
    }

    // Production scheduler path: Fast keeps 2 concurrent workers at 85% memory with no slowdown; Normal reduces to 1 and reports slowdown, then clears at 50%.
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_fast_85", "2026-11-03T14:00:00.000Z", ParseParams("{\"itemCount\":2}"), PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE jobs SET profile = 'full', parallelism_config = '{\"subtaskSlots\":2,\"convergenceBudget\":1,\"stageOverrides\":{\"library_intake\":{\"itemWorkers\":2}}}' WHERE id = 'job_fast_85';");
    CreateJob(database.Path, "job_normal_85", "2026-11-03T14:00:01.000Z", ParseParams("{\"itemCount\":2}"), PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE jobs SET profile = 'standard', parallelism_config = '{\"subtaskSlots\":2,\"convergenceBudget\":1,\"stageOverrides\":{\"library_intake\":{\"itemWorkers\":2}}}' WHERE id = 'job_normal_85';");

    var executor = new BarrierIntakeExecutor();
    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(4, TickInterval: TimeSpan.FromMilliseconds(20), WorkerId: "fast-85-worker", LaneBudget: 8),
        utcNow: () => now,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }),
        resourceGovernor: governor);
    scheduler.Start();
    try
    {
      TestWait.Until(() => executor.ActiveCountFor("job_fast_85") == 2, "Fast job should run both workers concurrently at 85% memory.");
      Require(scheduler.ActiveSlowdown("job_fast_85") is null, "Fast job must report no active slowdown at 85% memory.");

      TestWait.Until(() => scheduler.ActiveSlowdown("job_normal_85") is { Kind: "memory_pressure" }, "Normal job should report active memory_pressure slowdown while held at 85% memory.");
      var slowdown = scheduler.ActiveSlowdown("job_normal_85")!;
      Require(slowdown.Text == "Slowed down: memory 85 % in use", $"Expected plain-word memory slowdown, got '{slowdown.Text}'.");
      Require(slowdown.Since == "2026-11-03T14:02:00.000Z", $"Expected slowdown start timestamp, got '{slowdown.Since}'.");
      Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_normal_85';") == "pending", "Normal job's pending subtask must stay held at 85% memory.");

      probe.Set(new PipelineResourceSnapshot(500, 1000, 10_000_000_000));
      scheduler.Wake();
      TestWait.Until(() => executor.ActiveCountFor("job_normal_85") == 2, "Normal job should start and run at full concurrency once memory drops to 50%.");
      TestWait.Until(() => scheduler.ActiveSlowdown("job_normal_85") is null, "Normal job slowdown must clear automatically once memory drops.");

      executor.ReleaseAll();
      TestWait.Until(
          () => Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_fast_85';") == "completed"
              && Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_normal_85';") == "completed",
          "Both jobs should complete cleanly.");
    }
    finally
    {
      executor.ReleaseAll();
    }
  }

  private static async Task MemoryExhaustionAndDiskLimitStopWorkInEveryModeAndResumeWhenClearedAsync()
  {
    var probe = new MutableResourceProbe(new PipelineResourceSnapshot(960, 1000, 10_000_000_000));
    var governor = new PipelineResourceGovernor(
        new PipelineResourceGovernorOptions(
            MemoryPressureThreshold: 0.70,
            MemoryExhaustionThreshold: 0.95,
            DiskFreeSpaceThresholdBytes: 1_073_741_824,
            DiskConstrainedStageIds: new HashSet<StageId> { PipelineReferenceStages.GenerateThumbnailsStageId, PipelineReferenceStages.LibraryIntakeStageId }),
        probe);
    var now = new DateTimeOffset(2026, 11, 3, 14, 5, 0, TimeSpan.Zero);
    var emptyParams = ParseParams("{}");

    // 96% memory exhaustion stops work in every mode (Gently, Normal, Fast, max).
    foreach (var profile in new[] { "safe", "standard", "full", "max" })
    {
      var ctx = new PipelineResourceContext("job_oom", "sub_oom", PipelineReferenceStages.GenerateThumbnailsStageId, PipelineExecutionClass.StreamingItemWorker, emptyParams, now, profile);
      var sub = governor.EvaluateSubtask(ctx);
      var item = governor.EvaluateItem(ctx, 4);
      Require(!sub.CanProceed && sub.Warnings.Any(w => w.WarningType == "memory_exhausted" && w.Priority == EventPriority.Critical && w.Message == "Paused for memory: 96 % in use"), $"Profile '{profile}' must stop pending subtasks at 96% memory.");
      Require(!item.CanProceed && item.ItemWorkerCap == 0 && item.Warnings.Any(w => w.WarningType == "memory_exhausted"), $"Profile '{profile}' must stop running lanes at 96% memory.");
    }

    // < 1 GiB disk free space stops disk-constrained work in every mode, including Fast.
    probe.Set(new PipelineResourceSnapshot(200, 1000, 500_000_000));
    foreach (var profile in new[] { "safe", "standard", "full", "max" })
    {
      var ctx = new PipelineResourceContext("job_disk", "sub_disk", PipelineReferenceStages.GenerateThumbnailsStageId, PipelineExecutionClass.StreamingItemWorker, emptyParams, now, profile);
      var sub = governor.EvaluateSubtask(ctx);
      var item = governor.EvaluateItem(ctx, 4);
      Require(!sub.CanProceed && sub.Warnings.Any(w => w.WarningType == "disk_pressure" && w.Priority == EventPriority.Critical && w.Message == "Paused: low free space on the library drive"), $"Profile '{profile}' must stop pending disk-constrained subtasks below 1 GiB.");
      Require(!item.CanProceed && item.ItemWorkerCap == 0 && item.Warnings.Any(w => w.WarningType == "disk_pressure"), $"Profile '{profile}' must stop running disk-constrained lanes below 1 GiB.");
    }

    // Production scheduler path for Fast ("full"): stops at 96% memory, then stops on low disk, then completes every item once cleared.
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_fast_limits", "2026-11-03T14:04:00.000Z", ParseParams("{\"itemCount\":4}"), PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE jobs SET profile = 'full', parallelism_config = '{\"subtaskSlots\":2,\"convergenceBudget\":1,\"stageOverrides\":{\"library_intake\":{\"itemWorkers\":2}}}' WHERE id = 'job_fast_limits';");

    probe.Set(new PipelineResourceSnapshot(960, 1000, 10_000_000_000));
    var executor = new BarrierIntakeExecutor();
    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(2, TickInterval: TimeSpan.FromMilliseconds(20), WorkerId: "limits-worker", LaneBudget: 8),
        utcNow: () => now,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }),
        resourceGovernor: governor);
    scheduler.Start();
    try
    {
      TestWait.Until(() => scheduler.ActiveSlowdown("job_fast_limits") is { Kind: "memory_exhausted", Text: "Paused for memory: 96 % in use" }, "Fast job must pause on 96% memory exhaustion.");
      Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_fast_limits';") == "pending", "Fast job subtask must remain pending while memory is exhausted.");

      // Clear memory, let first 2 items enter, then drop disk below 1 GiB so running lanes pause cleanly.
      probe.Set(new PipelineResourceSnapshot(400, 1000, 10_000_000_000));
      scheduler.Wake();
      TestWait.Until(() => executor.ActiveCountFor("job_fast_limits") == 2, "Fast job should start running after memory recovers.");

      probe.Set(new PipelineResourceSnapshot(400, 1000, 100_000_000));
      scheduler.Wake();
      TestWait.Until(() => scheduler.ActiveSlowdown("job_fast_limits") is { Kind: "disk_pressure", Text: "Paused: low free space on the library drive" }, "Fast job must report disk_pressure while running when disk drops below 1 GiB.");
      executor.ReleaseBatch(2);
      TestWait.Until(() => Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_fast_limits';") == 2, "In-flight items should commit cleanly while disk pause stops further claims.");
      Require(Scalar<int>(database.Path, "SELECT active_items FROM job_subtasks WHERE job_id = 'job_fast_limits';") == 0, "No further items should be claimed while disk free space is below 1 GiB.");
      Require(Scalar<int>(database.Path, "SELECT failed_items FROM job_subtasks WHERE job_id = 'job_fast_limits';") == 0, "Pausing for disk space must not fail any item.");

      probe.Set(new PipelineResourceSnapshot(400, 1000, 10_000_000_000));
      executor.ReleaseAll();
      scheduler.Wake();
      TestWait.Until(() => Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_fast_limits';") == "completed", "Fast job must resume and complete all items once disk recovers.");
      Require(Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_fast_limits';") == 4, "Every item must complete without drops or duplicates.");
      Require(scheduler.ActiveSlowdown("job_fast_limits") is null, "Slowdown must clear once the job completes.");
    }
    finally
    {
      executor.ReleaseAll();
    }
  }

  private static void ResourceGovernorRejectsInvalidMemoryExhaustionThresholds()
  {
    RequireThrows<ArgumentException>(
        () => new PipelineResourceGovernor(new PipelineResourceGovernorOptions(MemoryPressureThreshold: 0.70, MemoryExhaustionThreshold: 0.60)),
        "MemoryExhaustionThreshold below MemoryPressureThreshold must be rejected.");
    RequireThrows<ArgumentException>(
        () => new PipelineResourceGovernor(new PipelineResourceGovernorOptions(MemoryExhaustionThreshold: 0.0)),
        "Zero MemoryExhaustionThreshold must be rejected.");
    RequireThrows<ArgumentException>(
        () => new PipelineResourceGovernor(new PipelineResourceGovernorOptions(MemoryExhaustionThreshold: 1.1)),
        "MemoryExhaustionThreshold above 1 must be rejected.");
    RequireThrows<ArgumentException>(
        () => new PipelineResourceGovernor(new PipelineResourceGovernorOptions(MemoryExhaustionThreshold: double.NaN)),
        "NaN MemoryExhaustionThreshold must be rejected.");

    var defaultWithPressureOne = new PipelineResourceGovernorOptions(MemoryPressureThreshold: 1.0);
    Require(defaultWithPressureOne.EffectiveMemoryExhaustionThreshold == 1.0, "Omitted MemoryExhaustionThreshold must track MemoryPressureThreshold when pressure is 1.0.");
    _ = new PipelineResourceGovernor(defaultWithPressureOne);

    var envValues = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
      ["MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD"] = "0.75",
      ["MINNEX_RESOURCE_MEMORY_EXHAUSTION_THRESHOLD"] = "0.92",
    };
    var fromEnv = PipelineResourceGovernorOptions.FromEnvironment(envValues.GetValueOrDefault);
    Require(fromEnv.MemoryPressureThreshold == 0.75 && fromEnv.EffectiveMemoryExhaustionThreshold == 0.92, "Environment should override both memory thresholds.");

    var badEnv = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
      ["MINNEX_RESOURCE_MEMORY_EXHAUSTION_THRESHOLD"] = "not-a-number",
    };
    RequireThrows<ArgumentException>(
        () => PipelineResourceGovernorOptions.FromEnvironment(badEnv.GetValueOrDefault),
        "Non-numeric MINNEX_RESOURCE_MEMORY_EXHAUSTION_THRESHOLD must fail loudly.");
  }

  private static async Task SetJobSpeedUpdatesRunningLanesPersistsProfileAndRejectsInvalidTargetsAsync()
  {
    using var database = CreateDatabase();
    var hardware = new FixedHardwareFactsProvider(new PipelineHardwareFacts(CpuCores: 8, AvailableMemoryBytes: 16L * 1024 * 1024 * 1024, DiskKind: PipelineDiskKind.Ssd, HasGpu: false));
    var resolver = new PipelineParallelismProfileResolver(hardware);
    var probe = new MutableResourceProbe(new PipelineResourceSnapshot(850, 1000, 10_000_000_000));
    var governor = new PipelineResourceGovernor(new PipelineResourceGovernorOptions(MemoryPressureThreshold: 0.70, MemoryExhaustionThreshold: 0.95), probe);

    var jobId = "job_live_speed";
    CreateJob(database.Path, jobId, "2026-11-03T14:10:00.000Z", ParseParams("{\"itemCount\":8}"), PipelineReferenceStages.LibraryIntakeStageId);
    // Start Gently ("safe", 1 item worker) under 85% memory; first let it start running at 50% memory, then raise to 85%.
    var safeConfig = PipelineJobCreationService.SerializeParallelismConfig(resolver.ResolveForJob("safe", null, new[]
    {
      new PipelineDagNode(PipelineReferenceStages.LibraryIntakeStageId, "Library Intake", StageCategory.Core, PipelineExecutionClass.StreamingItemWorker, 0, 0),
    }));
    Execute(database.Path, $"UPDATE jobs SET profile = 'safe', parallelism_config = '{safeConfig.Replace("'", "''")}' WHERE id = '{jobId}';");

    probe.Set(new PipelineResourceSnapshot(500, 1000, 10_000_000_000));
    var executor = new BarrierIntakeExecutor();
    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(4, TickInterval: TimeSpan.FromMilliseconds(20), WorkerId: "speed-worker", LaneBudget: 8),
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }),
        resourceGovernor: governor,
        parallelismProfileResolver: resolver);
    scheduler.Start();
    try
    {
      TestWait.Until(() => executor.ActiveCountFor(jobId) == 1, "Gently import should start with 1 active worker.");

      // Raise memory to 85%: Gently reports memory_pressure slowdown.
      probe.Set(new PipelineResourceSnapshot(850, 1000, 10_000_000_000));
      scheduler.Wake();
      TestWait.Until(() => scheduler.ActiveSlowdown(jobId) is { Kind: "memory_pressure" }, "Gently import should report memory_pressure at 85% memory.");

      // Switch live to Fast ("full" -> 4 workers on 8-core hardware): clears memory_pressure immediately and scales up to 4 concurrent workers!
      var toFast = scheduler.SetJobSpeed(jobId, "full");
      Require(toFast.PreviousProfile == "safe" && toFast.Profile == "full" && toFast.Speed == "fast", "SetJobSpeed should report transition from safe to full/fast.");
      Require(Scalar<string>(database.Path, $"SELECT profile FROM jobs WHERE id = '{jobId}';") == "full", "Updated profile must persist to SQLite.");
      Require(Scalar<int>(database.Path, $"SELECT json_extract(parallelism_config, '$.stageOverrides.library_intake.itemWorkers') FROM jobs WHERE id = '{jobId}';") == 4, "Updated parallelism_config must persist 4 itemWorkers for full on 8 cores.");
      Require(scheduler.ActiveSlowdown(jobId) is null, "Switching to Fast must immediately clear moderate memory_pressure slowdown at 85% memory.");
      TestWait.Until(() => executor.ActiveCountFor(jobId) == 4, "Live runner should scale up to 4 concurrent workers after switching to Fast.");

      // Switch live back down to Gently ("safe" -> 1 worker) and release everything: no items dropped or duplicated.
      var toGently = scheduler.SetJobSpeed(jobId, "safe");
      Require(toGently.PreviousProfile == "full" && toGently.Profile == "safe" && toGently.Speed == "gently", "SetJobSpeed should report transition back to safe/gently.");
      Require(Scalar<string>(database.Path, $"SELECT profile FROM jobs WHERE id = '{jobId}';") == "safe", "Downgraded profile must persist to SQLite.");
      Require(Scalar<int>(database.Path, $"SELECT json_extract(parallelism_config, '$.stageOverrides.library_intake.itemWorkers') FROM jobs WHERE id = '{jobId}';") == 1, "Downgraded parallelism_config must persist 1 itemWorker.");

      executor.ReleaseAll();
      TestWait.Until(() => Scalar<string>(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "completed", "Job must complete cleanly after scaling up and down.");
      Require(executor.ExecutedItemIdsFor(jobId).Count == 8 && executor.ExecutedItemIdsFor(jobId).Distinct(StringComparer.Ordinal).Count() == 8, "Every item must execute exactly once across live speed changes.");

      // Negative cases: missing job (NotFound), terminal job (InvalidStateTransition), non-import job (InvalidStateTransition).
      RequireSchedulerError(() => scheduler.SetJobSpeed("job_missing", "full"), PipelineErrorCode.NotFound, "Missing job must return NotFound.");
      RequireSchedulerError(() => scheduler.SetJobSpeed(jobId, "standard"), PipelineErrorCode.InvalidStateTransition, "Terminal import must reject speed changes.");
      Require(Scalar<string>(database.Path, $"SELECT profile FROM jobs WHERE id = '{jobId}';") == "safe", "Rejected speed change must not mutate persisted profile.");

      CreateJob(database.Path, "job_enrichment_speed", "2026-11-03T14:11:00.000Z", ParseParams("{\"itemCount\":1}"), PipelineReferenceStages.LibraryIntakeStageId);
      Execute(database.Path, "UPDATE jobs SET type = 'enrichment', profile = 'standard' WHERE id = 'job_enrichment_speed';");
      RequireSchedulerError(() => scheduler.SetJobSpeed("job_enrichment_speed", "full"), PipelineErrorCode.InvalidStateTransition, "Non-import job must reject speed changes.");
      Require(Scalar<string>(database.Path, "SELECT profile FROM jobs WHERE id = 'job_enrichment_speed';") == "standard", "Rejected non-import speed change must not mutate persisted profile.");
    }
    finally
    {
      executor.ReleaseAll();
    }
  }

  private static void ResourceGovernorOptionsReadDeterministicThresholdsFromEnvironment()
  {
    var values = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
      ["MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD"] = "1",
      ["MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES"] = "0",
      ["MINNEX_RESOURCE_DISK_MONITOR_PATH"] = "C:\\minnex-temp",
      ["MINNEX_RESOURCE_EXTERNAL_TOOL_CONCURRENCY_LIMIT"] = "7",
    };

    var options = PipelineResourceGovernorOptions.FromEnvironment(values.GetValueOrDefault);

    Require(options.MemoryPressureThreshold == 1, "Environment should override the memory pressure threshold.");
    Require(options.DiskFreeSpaceThresholdBytes == 0, "Environment should override the disk free space threshold.");
    Require(options.DiskMonitorPath == "C:\\minnex-temp", "Environment should override the disk monitor path.");
    Require(options.ExternalToolConcurrencyLimit == 7, "Environment should override the external tool concurrency limit.");
  }

  private static void ExternalToolGateBoundsConcurrentToolProcesses()
  {
    Require(new PipelineResourceGovernorOptions().ExternalToolConcurrencyLimit is null, "The tool gate should default to the processor-based slot count.");
    Require(PipelineResourceGovernorOptions.DefaultExternalToolConcurrencyLimit == Math.Max(4, Environment.ProcessorCount / 2), "The default tool gate should have half the logical cores, and at least four, slots.");
    var governor = new PipelineResourceGovernor(new PipelineResourceGovernorOptions(ExternalToolConcurrencyLimit: 1));
    var held = governor.AcquireExternalToolSlot(CancellationToken.None);
    Require(!AcquiresWithin(governor, TimeSpan.FromMilliseconds(50)), "A blocked acquisition should end when its token is cancelled.");

    var waiter = Task.Run(() => governor.AcquireExternalToolSlot(CancellationToken.None));
    TestWait.Until(() => governor.ExternalToolWaiters == 1, "A tool process should queue on the external tool gate.");
    Require(!waiter.Wait(TimeSpan.FromMilliseconds(100)), "A tool process should wait while every slot is held.");
    held.Dispose();
    held.Dispose();
    Require(waiter.Wait(ExecutorEnterTimeout), "Releasing the slot should let the waiting tool process start.");
    Require(!AcquiresWithin(governor, TimeSpan.FromMilliseconds(50)), "A slot released twice should free only one slot.");
    waiter.Result.Dispose();
    Require(AcquiresWithin(governor, ExecutorEnterTimeout), "An acquisition should succeed once the slot is free.");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var threwOnCancelled = false;
    try
    {
      governor.AcquireExternalToolSlot(cancelled.Token).Dispose();
    }
    catch (OperationCanceledException)
    {
      threwOnCancelled = true;
    }

    Require(threwOnCancelled, "An already-cancelled token must throw even when an external tool slot is free.");
  }

  /// <summary>Takes and releases one tool slot, or returns false when none frees within <paramref name="timeout"/>.</summary>
  private static bool AcquiresWithin(PipelineResourceGovernor governor, TimeSpan timeout)
  {
    using var cancellation = new CancellationTokenSource(timeout);
    try
    {
      governor.AcquireExternalToolSlot(cancellation.Token).Dispose();
      return true;
    }
    catch (OperationCanceledException)
    {
      return false;
    }
  }

  private static void ResourceGovernorOptionsRejectInvalidEnvironmentValues()
  {
    var values = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
      ["MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD"] = "not-a-number",
    };

    RequireThrows<ArgumentException>(
        () => PipelineResourceGovernorOptions.FromEnvironment(values.GetValueOrDefault),
        "Invalid memory threshold environment values should fail fast.");
  }

  private static void ProviderGovernorBacksOffWithoutExpiringActiveLeases()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_provider_governor", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE job_subtasks SET execution_class = 'provider-bound' WHERE job_id = 'job_provider_governor';");
    var now = DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture);
    var governor = new PipelineResourceGovernor(probe: new StubResourceProbe(new PipelineResourceSnapshot(100, 1000, 2_000_000_000)));
    var executor = new RateLimitedOnceStageExecutor(TimeSpan.FromSeconds(10));
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => now,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }),
        resourceGovernor: governor);

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT active_items FROM job_subtasks WHERE job_id = 'job_provider_governor';") == 0, "Provider rate backoff should not leave an active item lease running.");
    Require(Scalar<int>(database.Path, "SELECT ready_items FROM job_subtasks WHERE job_id = 'job_provider_governor';") == 1, "Provider rate backoff should return the item to ready for retry after backoff.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtask_items WHERE job_id = 'job_provider_governor';") == "ready", "Provider-rate-limited item should be ready rather than failed or expired.");
    Require(Scalar<int>(database.Path, "SELECT failed_items FROM jobs WHERE id = 'job_provider_governor';") == 0, "Provider rate backoff should not increment job failed_items.");
    Require(Scalar<int>(database.Path, "SELECT error_count FROM jobs WHERE id = 'job_provider_governor';") == 0, "Provider rate backoff should not increment job error_count.");
    Require(Scalar<string>(database.Path, "SELECT priority FROM job_warnings WHERE job_id = 'job_provider_governor' AND warning_type = 'provider_rate_limited' LIMIT 1;") == "HIGH", "Provider backoff warning should persist with HIGH priority.");
    now = now.AddSeconds(5);
    scheduler.Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtask_items WHERE job_id = 'job_provider_governor';") == "ready", "Provider backoff should suppress retries until Retry-After expires.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM jobs WHERE id = 'job_provider_governor';") == 0, "Provider backoff should not complete work before Retry-After expires.");
    now = now.AddSeconds(6);
    scheduler.Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_provider_governor';") == "completed", "Provider-bound work should resume after retry-after backoff expires.");
    Require(Scalar<int>(database.Path, "SELECT failed_items FROM jobs WHERE id = 'job_provider_governor';") == 0, "Provider retry success should leave failed_items at zero.");
    Require(Scalar<int>(database.Path, "SELECT error_count FROM jobs WHERE id = 'job_provider_governor';") == 0, "Provider retry success should leave error_count at zero.");
  }

  private static void RecordsEventHistoryForEchoLifecycle()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_events", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();
    scheduler.Tick();

    var service = new PipelineJobStateService(database.Path);
    var events = service.ListJobEvents("job_echo_events");
    Require(events.Any(jobEvent => jobEvent.EventType == "info" && jobEvent.Message.Contains("created", StringComparison.Ordinal)), "Job creation should be recorded in job_events.");
    Require(events.Any(jobEvent => jobEvent.EventType == "state_change" && jobEvent.SubtaskId is null && jobEvent.Message.Contains("pending to running", StringComparison.Ordinal)), "Job start state change should be recorded.");
    Require(events.Any(jobEvent => jobEvent.EventType == "state_change" && jobEvent.SubtaskId is not null && jobEvent.Message.Contains("pending to running", StringComparison.Ordinal)), "Subtask start state change should be recorded.");
    Require(events.Any(jobEvent => jobEvent.EventType == "state_change" && jobEvent.SubtaskId is not null && jobEvent.Message.Contains("running to completed", StringComparison.Ordinal)), "Subtask completion state change should be recorded.");
    Require(events.Any(jobEvent => jobEvent.EventType == "state_change" && jobEvent.SubtaskId is null && jobEvent.Message.Contains("running to completed", StringComparison.Ordinal)), "Job completion state change should be recorded.");
  }

  private static async Task PausesJobAfterActiveItemFinishesAndResumesRemainingWorkAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_control_pause", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    UseSingleIntakeLane(database.Path, "job_control_pause");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var executor = new BlockingStageExecutor();
    var scheduler = CreateScheduler(
        database.Path,
        subtaskSlots: 1,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }));

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "Pause test should block while one item is active.");
    WaitForActiveItems(database.Path, "job_control_pause", 1);
    var pause = scheduler.PauseJob("job_control_pause");

    Require(pause.PreviousState == "running" && pause.CurrentState == "paused", "PauseJob should move the job into paused intent immediately.");
    Require(Scalar<string>(database.Path, "SELECT control_requested FROM jobs WHERE id = 'job_control_pause';") == "pause", "PauseJob should persist explicit job-level pause intent.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_pause';") == "running", "Active subtask should remain running until its active item drains.");
    Require(Scalar<string>(database.Path, "SELECT control_requested FROM job_subtasks WHERE job_id = 'job_control_pause';") == "pause", "Pause should persist subtask control intent while active work drains.");

    executor.Release();
    await tick.ConfigureAwait(false);

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_control_pause' AND state = 'completed';") == 1, "Pause should allow the active item to complete.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_pause';") == "paused", "Subtask should pause after the active item drains with ready work remaining.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_control_pause';") == "paused", "Job should remain paused after cooperative subtask drain.");
    Require(Scalar<int>(database.Path, "SELECT ready_items FROM job_subtasks WHERE job_id = 'job_control_pause';") == 1, "Paused subtask should retain unprocessed ready work.");
    Require(Scalar<string>(database.Path, "SELECT control_requested FROM job_subtasks WHERE job_id = 'job_control_pause';") == "pause", "Job-level pause intent should remain on the paused subtask until ResumeJob consumes it.");

    scheduler.Tick();
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_control_pause' AND state = 'completed';") == 1, "Paused jobs should not claim additional ready items.");

    var resumeSubtaskWhileJobPaused = RequireThrows<PipelineSchedulerException>(
        () => scheduler.ResumeSubtask("job_control_pause", Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_control_pause';")),
        "ResumeSubtask should reject while the parent job still has job-level pause intent.");
    Require(resumeSubtaskWhileJobPaused.Code == PipelineErrorCode.InvalidStateTransition && resumeSubtaskWhileJobPaused.Rule == "invalid_state_transition", "ResumeSubtask under job-level pause should use structured invalid transition errors.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_pause';") == "paused", "Rejected ResumeSubtask should leave the job-paused subtask paused.");

    var resume = scheduler.ResumeJob("job_control_pause");
    Require(resume.PreviousState == "paused" && resume.CurrentState == "running", "ResumeJob should return the job to running after prior work started.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs WHERE id = 'job_control_pause' AND control_requested IS NULL;") == 1, "ResumeJob should clear explicit job-level pause intent.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_control_pause' AND control_requested IS NULL;") == 1, "ResumeJob should clear consumed job-level subtask pause intent.");
    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_control_pause' AND state = 'completed';") == 2, "Resume should process remaining ready work.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_control_pause';") == "completed", "Resumed job should complete after remaining work finishes.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_control_pause' AND event_type = 'info' AND message LIKE '%pause was requested%';") == 1, "Pause request should be recorded in job history.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_control_pause' AND event_type = 'info' AND message LIKE '%resume was requested%';") == 1, "Resume request should be recorded in job history.");
  }

  private static async Task PauseAllJobsPausesPendingAndRunningJobsInOneTransactionAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_pause_all_running", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    UseSingleIntakeLane(database.Path, "job_pause_all_running");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();

    CreateJob(database.Path, "job_pause_all_pending", "2026-01-01T00:00:01.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    CreateJob(database.Path, "job_pause_all_done", "2026-01-01T00:00:02.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE jobs SET state = 'completed', completed_at = '2026-01-01T00:00:03.000Z' WHERE id = 'job_pause_all_done';");

    var executor = new BlockingStageExecutor();
    var scheduler = CreateScheduler(
        database.Path,
        subtaskSlots: 1,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }));

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "PauseAll test should block while running job has an active item.");
    WaitForActiveItems(database.Path, "job_pause_all_running", 1);

    var result = scheduler.PauseAllJobs();
    Require(scheduler.IsAllPaused, "PauseAllJobs should set IsAllPaused.");
    Require(result.Count == 2, $"Expected 2 jobs paused (running + pending), got {result.Count}.");
    Require(result.PausedJobIds.SequenceEqual(new[] { "job_pause_all_running", "job_pause_all_pending" }, StringComparer.Ordinal),
        $"Expected pausedJobIds=[job_pause_all_running, job_pause_all_pending], got [{string.Join(", ", result.PausedJobIds)}].");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_all_running';") == "paused", "Running job should transition to paused.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_all_pending';") == "paused", "Pending job should transition to paused.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_all_done';") == "completed", "Completed job must remain untouched.");

    executor.Release();
    await tick.ConfigureAwait(false);

    var empty = scheduler.PauseAllJobs();
    Require(empty.Count == 0 && empty.PausedJobIds.Count == 0, $"Second PauseAllJobs should return 0, got {empty.Count}.");
    Require(scheduler.IsAllPaused, "Second PauseAllJobs should keep IsAllPaused true.");

    // Resuming a single job while another remains paused keeps IsAllPaused true.
    var resumedOne = scheduler.ResumeJob("job_pause_all_running");
    Require(resumedOne.CurrentState == "running", $"Expected resumed running job to return to running, got {resumedOne.CurrentState}.");
    Require(scheduler.IsAllPaused, "IsAllPaused must remain true while another paused job still exists.");

    // Pause all again, then ResumeAllJobs resumes both paused jobs and clears IsAllPaused.
    var pausedAgain = scheduler.PauseAllJobs();
    Require(pausedAgain.Count == 1 && pausedAgain.PausedJobIds.SequenceEqual(new[] { "job_pause_all_running" }, StringComparer.Ordinal),
        $"Expected re-pausing active job only, got [{string.Join(", ", pausedAgain.PausedJobIds)}].");
    var resumedAll = scheduler.ResumeAllJobs();
    Require(!scheduler.IsAllPaused, "ResumeAllJobs must clear IsAllPaused.");
    Require(resumedAll.Count == 2, $"Expected ResumeAllJobs to resume 2 jobs, got {resumedAll.Count}.");
    Require(resumedAll.ResumedJobIds.SequenceEqual(new[] { "job_pause_all_running", "job_pause_all_pending" }, StringComparer.Ordinal),
        $"Unexpected resumedJobIds: [{string.Join(", ", resumedAll.ResumedJobIds)}].");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_all_running';") == "running", "Previously started job should resume to running.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_all_pending';") == "pending", "Previously unstarted job should resume to pending.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_all_done';") == "completed", "Completed job must remain untouched by ResumeAllJobs.");

    // Resuming the last remaining paused job via ResumeJob clears IsAllPaused automatically.
    scheduler.PauseAllJobs();
    Require(scheduler.IsAllPaused, "PauseAllJobs should set IsAllPaused again.");
    scheduler.ResumeJob("job_pause_all_running");
    Require(scheduler.IsAllPaused, "One paused job still remains.");
    scheduler.ResumeJob("job_pause_all_pending");
    Require(!scheduler.IsAllPaused, "Resuming the last paused job should clear IsAllPaused.");
  }

  private static async Task CancelsJobAfterActiveItemFinishesAndSkipsPendingDependentsAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_control_cancel", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId);
    UseSingleIntakeLane(database.Path, "job_control_cancel");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var executor = new BlockingStageExecutor();
    var scheduler = CreateScheduler(
        database.Path,
        subtaskSlots: 1,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }));

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "Cancel test should block while one item is active.");
    WaitForActiveItems(database.Path, "job_control_cancel", 1);
    var cancel = scheduler.CancelJob("job_control_cancel");

    Require(cancel.PreviousState == "running" && cancel.CurrentState == "cancelling", "CancelJob should persist cancelling intent while active work drains.");
    Require(Scalar<string>(database.Path, "SELECT control_requested FROM jobs WHERE id = 'job_control_cancel';") == "cancel", "CancelJob should persist explicit job-level cancel intent while active work drains.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_control_cancel';") == "cancelling", "Job should stay cancelling while active work remains.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_cancel' AND stage_id = 'metadata_projection';") == "skipped", "Job cancel should skip not-started dependent subtasks.");
    Require(Scalar<string>(database.Path, "SELECT control_requested FROM job_subtasks WHERE job_id = 'job_control_cancel' AND stage_id = 'library_intake';") == "cancel", "Running subtask should persist cancel intent while active work drains.");

    executor.Release();
    await tick.ConfigureAwait(false);

    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_cancel' AND stage_id = 'library_intake';") == "cancelled", "Running subtask should become cancelled after active work drains.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_control_cancel';") == "cancelled", "Job-level cancellation should finalize as cancelled even when some active work completed first.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs WHERE id = 'job_control_cancel' AND control_requested IS NULL;") == 1, "Finalized job cancellation should clear consumed job-level cancel intent.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_control_cancel' AND state = 'completed';") == 1, "Cancellation should not discard the active item result that completed cooperatively.");
    scheduler.Tick();
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_control_cancel' AND state = 'completed';") == 1, "Cancelled jobs should not claim additional ready items.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_control_cancel' AND event_type = 'info' AND message LIKE '%cancel was requested%';") == 1, "Cancel request should be recorded in job history.");

    // A subtask that settles after the stop (here: one ending with a failure) leaves the job stopped.
    Execute(database.Path, "UPDATE job_subtasks SET state = 'failed' WHERE job_id = 'job_control_cancel' AND stage_id = 'library_intake';");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path, Pooling = false }.ToString()))
    {
      connection.Open();
      using var command = connection.CreateCommand();
      Require(PipelineItemStore.ApplyDerivedJobState(command, "job_control_cancel", "2026-01-01T00:01:00.000Z") == "cancelled", "A cancelled job should stay cancelled when its subtasks settle afterwards.");
    }

    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_control_cancel';") == "cancelled", "A stopped job should never become a finished one.");
  }

  private static void CancelsOnlyDownstreamPendingSubtasks()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_control_subtask_cancel", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId,
        PipelineReferenceStages.SimilaritySweepStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 2);
    var dependentSubtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel' AND stage_id = 'metadata_projection';");

    var cancel = scheduler.CancelSubtask("job_control_subtask_cancel", dependentSubtaskId);

    Require(cancel.PreviousState == "pending" && cancel.CurrentState == "cancelled", "Pending subtask cancellation should immediately mark the target cancelled.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel' AND stage_id = 'library_intake';") == "pending", "Cancelling a subtask should leave non-downstream pending subtasks unchanged.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel' AND stage_id = 'metadata_projection';") == "cancelled", "Cancelled target subtask should be terminal.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel' AND stage_id = 'similarity_sweep';") == "skipped", "Cancelling a subtask should skip its not-started downstream dependents.");

    scheduler.Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel' AND stage_id = 'library_intake';") == "running", "Unrelated upstream work should remain dispatchable after downstream cancellation.");
  }

  private static async Task PausesSubtaskAfterActiveItemFinishesWithoutBlockingUnrelatedWorkAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_control_subtask_pause_active", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId,
        PipelineReferenceStages.SimilaritySweepStageId);
    UseSingleIntakeLane(database.Path, "job_control_subtask_pause_active");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    MakeDependentStageIndependentAndConvergenceDownstreamOfEcho(database.Path, "job_control_subtask_pause_active");
    var executor = new BlockingStageExecutor();
    var scheduler = CreateScheduler(
        database.Path,
        subtaskSlots: 1,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor, new ReferenceMetadataStageExecutor(), new ReferenceSimilarityStageExecutor() }),
        convergenceTriggerThresholds: new Dictionary<StageId, int> { [PipelineReferenceStages.SimilaritySweepStageId] = 999 });
    var echoSubtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_control_subtask_pause_active' AND stage_id = 'library_intake';");

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "Subtask pause test should block while the target item is active.");
    WaitForActiveItems(database.Path, "job_control_subtask_pause_active", 1);
    var pause = scheduler.PauseSubtask("job_control_subtask_pause_active", echoSubtaskId);

    Require(pause.PreviousState == "running" && pause.CurrentState == "running", "PauseSubtask should report the persisted target state while active work drains.");
    Require(Scalar<string>(database.Path, "SELECT control_requested FROM job_subtasks WHERE id = 'subtask_job_control_subtask_pause_active_library_intake';") == "pause", "Active target subtask should persist pause intent until its item drains.");

    executor.Release();
    await tick.ConfigureAwait(false);

    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_pause_active' AND stage_id = 'library_intake';") == "paused", "Target subtask should pause after active work drains.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_control_subtask_pause_active';") == "paused", "Aggregate job state may reflect a paused subtask without becoming a global pause intent.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs WHERE id = 'job_control_subtask_pause_active' AND control_requested IS NULL;") == 1, "Subtask-only pause should not set job-level pause intent.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_pause_active' AND stage_id = 'metadata_projection';") is "pending" or "running" or "completed", "The target pause should not pause, cancel or skip an unrelated subtask.");

    var resumeJob = RequireThrows<PipelineSchedulerException>(() => scheduler.ResumeJob("job_control_subtask_pause_active"), "ResumeJob should reject aggregate paused state caused only by a subtask pause.");
    Require(resumeJob.Code == PipelineErrorCode.InvalidStateTransition && resumeJob.Rule == "invalid_state_transition", "ResumeJob without job-level pause intent should use structured invalid transition errors.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_pause_active' AND stage_id = 'library_intake';") == "paused", "Rejected ResumeJob should leave subtask-only pause intact.");

    scheduler.Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_pause_active' AND stage_id = 'metadata_projection';") == "completed", "Unrelated pending work should remain dispatchable while a different subtask is paused.");

    var resume = scheduler.ResumeSubtask("job_control_subtask_pause_active", echoSubtaskId);
    Require(resume.PreviousState == "paused" && resume.CurrentState == "running", "ResumeSubtask should only resume the paused target subtask.");
    scheduler.Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_pause_active' AND stage_id = 'library_intake';") == "completed", "Resumed target subtask should complete its remaining ready work.");
  }

  private static async Task CancelsActiveSubtaskAfterDrainWithoutSkippingUnrelatedWorkAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_control_subtask_cancel_active", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId,
        PipelineReferenceStages.SimilaritySweepStageId);
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    MakeDependentStageIndependentAndConvergenceDownstreamOfEcho(database.Path, "job_control_subtask_cancel_active");
    var executor = new BlockingStageExecutor();
    var scheduler = CreateScheduler(
        database.Path,
        subtaskSlots: 1,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor, new ReferenceMetadataStageExecutor(), new ReferenceSimilarityStageExecutor() }),
        convergenceTriggerThresholds: new Dictionary<StageId, int> { [PipelineReferenceStages.SimilaritySweepStageId] = 999 });
    var echoSubtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel_active' AND stage_id = 'library_intake';");

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "Active subtask cancel test should block while the target item is active.");
    WaitForActiveItems(database.Path, "job_control_subtask_cancel_active", 1);
    var cancel = scheduler.CancelSubtask("job_control_subtask_cancel_active", echoSubtaskId);

    Require(cancel.PreviousState == "running" && cancel.CurrentState == "running", "CancelSubtask should report the persisted target state while active work drains.");
    Require(Scalar<string>(database.Path, "SELECT control_requested FROM job_subtasks WHERE id = 'subtask_job_control_subtask_cancel_active_library_intake';") == "cancel", "Active target subtask should persist cancel intent until its item drains.");

    executor.Release();
    await tick.ConfigureAwait(false);

    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel_active' AND stage_id = 'library_intake';") == "cancelled", "Target subtask should become cancelled after active work drains.");
    var convergenceStateAfterCancel = Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel_active' AND stage_id = 'similarity_sweep';");
    Require(convergenceStateAfterCancel == "completed", $"A downstream stage should finish the item it received before the cancelled upstream drained, found '{convergenceStateAfterCancel}'.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_control_subtask_cancel_active' AND subtask_id = 'subtask_job_control_subtask_cancel_active_similarity_sweep' AND state = 'completed';") == 1, "The downstream stage should complete the item the cancelled upstream finished.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel_active' AND stage_id = 'metadata_projection';") is not ("skipped" or "cancelled"), "Active subtask cancellation should not skip unrelated pending subtasks.");

    scheduler.Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_control_subtask_cancel_active' AND stage_id = 'metadata_projection';") == "completed", "Unrelated pending work should remain dispatchable after active subtask cancellation.");
  }

  private static void RejectsInvalidControlTransitions()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_control_invalid", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: CreateExecutorRegistry());
    scheduler.Tick();
    scheduler.Tick();

    var pauseCompleted = RequireThrows<PipelineSchedulerException>(() => scheduler.PauseJob("job_control_invalid"), "Pausing a completed job should be rejected.");
    Require(pauseCompleted.Code == PipelineErrorCode.InvalidStateTransition && pauseCompleted.Rule == "invalid_state_transition", "Invalid job controls should use structured invalid transition errors.");
    var resumeCompletedSubtask = RequireThrows<PipelineSchedulerException>(
        () => scheduler.ResumeSubtask("job_control_invalid", Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_control_invalid';")),
        "Resuming a completed subtask should be rejected.");
    Require(resumeCompletedSubtask.Code == PipelineErrorCode.InvalidStateTransition && resumeCompletedSubtask.Rule == "invalid_state_transition", "Invalid subtask controls should use structured invalid transition errors.");
  }

  private static void WritesProgressCheckpointsAfterConfiguredCompletedItems()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_checkpoint", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":3}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, CheckpointCompletedItemInterval: 2),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();
    scheduler.Tick();

    var checkpointJson = Scalar<string>(database.Path, "SELECT last_checkpoint FROM job_subtasks WHERE job_id = 'job_echo_checkpoint';");
    using var checkpoint = JsonDocument.Parse(checkpointJson);
    Require(checkpoint.RootElement.GetProperty("lastCompletedItemId").GetString()?.Length > 0, "Checkpoint should include the last completed item ID.");
    Require(checkpoint.RootElement.GetProperty("counts").GetProperty("completed").GetInt32() == 2, "Checkpoint should capture cumulative counts at the configured item interval.");
    Require(checkpoint.RootElement.GetProperty("timing").TryGetProperty("elapsedMilliseconds", out _), "Checkpoint should include timing data.");

    CreateJob(database.Path, "job_echo_time_checkpoint", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var timeScheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, CheckpointCompletedItemInterval: 10, CheckpointInterval: TimeSpan.FromSeconds(5)),
        () => DateTimeOffset.Parse("2026-01-01T00:00:06.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: CreateExecutorRegistry());

    timeScheduler.Tick();
    timeScheduler.Tick();

    Require(Scalar<string>(database.Path, "SELECT last_checkpoint FROM job_subtasks WHERE job_id = 'job_echo_time_checkpoint';").Length > 0, "Checkpoint should also write after the configured elapsed interval even before the completed-item interval is reached.");
  }

  private static async Task ResumeRunsEveryReadyItemRowAsync()
  {
    using var database = CreateDatabase();
    var itemIds = new[] { "z_checkpoint_item", "a_checkpoint_item" };
    var creation = new PipelineJobCreationService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        () => "job_checkpoint_resume",
        itemIdFactory: (_, _, itemIndex) => itemIds[itemIndex]);
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Resume from item rows",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: ParseParams("{\"itemCount\":2}")));
    UseSingleIntakeLane(database.Path, "job_checkpoint_resume");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var executor = new BlockingStageExecutor();
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, CheckpointCompletedItemInterval: 1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:01.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }));

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "Resume test should block while the first item is active.");
    WaitForActiveItems(database.Path, "job_checkpoint_resume", 1);
    scheduler.PauseJob("job_checkpoint_resume");
    executor.Release();
    await tick.ConfigureAwait(false);

    var checkpointJson = Scalar<string>(database.Path, "SELECT last_checkpoint FROM job_subtasks WHERE job_id = 'job_checkpoint_resume';");
    string lastCompletedItemId;
    using (var checkpoint = JsonDocument.Parse(checkpointJson))
    {
      Require(checkpoint.RootElement.GetProperty("counts").GetProperty("completed").GetInt32() == 1, "Pause should leave an informational checkpoint after the completed active item.");
      lastCompletedItemId = checkpoint.RootElement.GetProperty("lastCompletedItemId").GetString() ?? string.Empty;
    }

    // The checkpoint still names the first item, but its row says it is ready again.
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'ready', completed_at = NULL, output_fields = NULL WHERE id = '{lastCompletedItemId}';");
    Execute(database.Path, "UPDATE job_subtasks SET ready_items = 2, completed_items = 0 WHERE job_id = 'job_checkpoint_resume';");
    Execute(database.Path, "UPDATE jobs SET completed_items = 0 WHERE id = 'job_checkpoint_resume';");

    scheduler.ResumeJob("job_checkpoint_resume");
    scheduler.Tick();

    Require(executor.ExecuteCount == 3, $"Resume should execute every ready item row, including the one the checkpoint names; executed {executor.ExecuteCount} times.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_checkpoint_resume' AND state = 'completed' AND output_fields IS NOT NULL;") == 2, "Every completed item should carry the output of an execution.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM jobs WHERE id = 'job_checkpoint_resume';") == 2, "Each item should be counted once as completed.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_checkpoint_resume';") == "completed", "The resumed job should complete.");
    var resumeDetails = Scalar<string>(database.Path, "SELECT details FROM job_events WHERE job_id = 'job_checkpoint_resume' AND message LIKE '%resume was requested%' ORDER BY id DESC LIMIT 1;");
    using var details = JsonDocument.Parse(resumeDetails);
    Require(!details.RootElement.TryGetProperty("checkpointRestoredItemCount", out _), "Resume should not restore items from the checkpoint.");
  }

  private static void QueryServiceReturnsSharedAggregateStateAndHistory()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_query", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();
    scheduler.Tick();

    var service = new PipelineJobStateService(database.Path);
    var snapshot = service.GetJobState("job_echo_query");
    Require(snapshot.DerivedState == JobState.Completed, "Shared query service should expose derived aggregate job state.");
    Require(snapshot.Subtasks.Count == 1 && snapshot.Subtasks[0].Counts.CompletedItems == 2, "Shared query service should expose subtask counts for UI/API consumers.");
    Require(service.ListJobWarnings("job_echo_query").Sum(warning => warning.ItemCount) == Scalar<int>(database.Path, "SELECT warning_count FROM jobs WHERE id = 'job_echo_query';"), "Shared query service should expose persisted warnings consistently with job aggregates.");
    Require(service.ListJobEvents("job_echo_query").Count > 0, "Shared query service should expose event history for UI/API consumers.");
    Require(service.ListJobEvents("job_echo_query", limit: 1).Count == 1, "Shared query service should page job events.");
  }

  private static void QueryServiceReportsPersistedStates()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_query_window", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId);
    Execute(database.Path, """
            UPDATE jobs
            SET state = 'running'
            WHERE id = 'job_echo_query_window';

            UPDATE job_subtasks
            SET state = 'running'
            WHERE job_id = 'job_echo_query_window' AND stage_id = 'library_intake';

            UPDATE job_subtasks
            SET state = 'running', total_items = 1, ready_items = 0, queued_items = 0, active_items = 0, completed_items = 1
            WHERE job_id = 'job_echo_query_window' AND stage_id = 'metadata_projection';
            """);

    var snapshot = new PipelineJobStateService(database.Path).GetJobState("job_echo_query_window");

    Require(snapshot.PersistedState == JobState.Running && snapshot.DerivedState == JobState.Running, "The job should be reported running while a subtask runs.");
    var downstream = snapshot.Subtasks.Single(subtask => subtask.StageId == PipelineReferenceStages.MetadataProjectionStageId);
    Require(downstream.PersistedState == SubtaskState.Running, "Fixture should keep the downstream subtask running.");
    Require(downstream.DerivedTerminalState is null, "A running subtask with no open items and a running upstream should not be reported terminal.");
    Require(snapshot.Subtasks.All(subtask => subtask.DerivedTerminalState is null), "No running subtask should be reported terminal.");
  }

  private static void QueryServiceWrapsMalformedDagStageIdsAsDomainErrors()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_query_invalid_dag", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId);
    Execute(database.Path, """
            UPDATE jobs
            SET resolved_dag = '{"edges":[{"fromStageId":"not-a-stage-id","toStageId":"metadata_projection"}]}'
            WHERE id = 'job_echo_query_invalid_dag';
            """);

    var exception = RequireThrows<PipelineSchedulerException>(() => new PipelineJobStateService(database.Path).GetJobState("job_echo_query_invalid_dag"), "Malformed query DAG stage IDs should surface as domain errors.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Malformed query DAG stage IDs should return validation errors.");
    Require(exception.Rule == "invalid_job_state_data", "Malformed query DAG stage IDs should use the stable invalid job state data rule.");
  }

  private static void ExecutorExceptionIsolatesToSingleItem()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_exception", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":5}"),
        PipelineReferenceStages.LibraryIntakeStageId);

    var throwingExecutor = new ThrowingStageExecutor(PipelineReferenceStages.LibraryIntakeStageId);
    var registry = new StageExecutorRegistry(new IStageExecutor[] { throwingExecutor, new ReferenceMetadataStageExecutor() });
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry);

    scheduler.Tick();
    scheduler.Tick();

    var failedCount = Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_exception' AND state = 'failed';");
    Require(failedCount == 5, "All items should fail when executor throws.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_echo_exception';") == "failed", "Subtask with all failures should be failed.");

    var errorMessage = Scalar<string>(database.Path, "SELECT error_message FROM job_subtask_items WHERE job_id = 'job_echo_exception' LIMIT 1;");
    Require(errorMessage == "Simulated executor exception", "Failed items should store the exception message.");
  }

  private static void SingleCorruptItemDoesNotCrashSubtask()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_single_corrupt", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":3}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var registry = new StageExecutorRegistry(new IStageExecutor[] { new FirstItemThrowingStageExecutor() });
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry);

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_single_corrupt' AND state = 'failed';") == 1, "One corrupt item should fail exactly one item.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_single_corrupt' AND state = 'completed';") == 2, "Scheduler should continue processing items after a corrupt item throws.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_echo_single_corrupt';") == "completed_with_errors", "A mixed-success subtask should complete with errors instead of crashing.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_echo_single_corrupt';") == "completed_with_errors", "A job with isolated corrupt-item failure should complete with errors instead of failing outright.");
    Require(Scalar<string>(database.Path, "SELECT error_message FROM job_subtask_items WHERE job_id = 'job_echo_single_corrupt' AND state = 'failed';") == "Simulated corrupt item", "Corrupt item failure should retain its error message for inspection.");
  }

  private static void MissingExecutorFailsRunningSubtask()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_missing_executor", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":3}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: new StageExecutorRegistry(Array.Empty<IStageExecutor>()));

    scheduler.Tick();

    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_echo_missing_executor';") == "failed", "A missing executor should fail the running subtask instead of stranding it.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_echo_missing_executor';") == "failed", "A missing executor should fail the job instead of leaving it running.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_missing_executor' AND state = 'failed';") == 3, "A missing executor should fail all non-terminal items.");
    var errorMessage = Scalar<string>(database.Path, "SELECT error_message FROM job_subtask_items WHERE job_id = 'job_echo_missing_executor' LIMIT 1;");
    Require(errorMessage == "No executor registered for stage library_intake", "Missing executor failures should persist a clear item error message.");
  }

  private static void PromotesDependentItemsAsUpstreamOutputsArrive()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_stream_counts", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 2, executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_stream_counts' AND stage_id = 'metadata_projection';") == 2, "Dependent items should complete after upstream item output fields arrive.");
    Require(Scalar<int>(database.Path, "SELECT blocked_items FROM job_subtasks WHERE job_id = 'job_stream_counts' AND stage_id = 'metadata_projection';") == 0, "Dependent blocked_items should decrease as items become ready.");
    Require(Scalar<string>(database.Path, "SELECT blocked_reasons FROM job_subtasks WHERE job_id = 'job_stream_counts' AND stage_id = 'metadata_projection';") == "{}", "Dependent blocked_reasons should clear when all blocked items are promoted.");
  }

  private static void KeepsDependentItemsBlockedUntilRequiredFieldsExist()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_stream_contract", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId);
    var registry = new StageExecutorRegistry(new IStageExecutor[]
    {
            new WrongFieldStageExecutor(PipelineReferenceStages.LibraryIntakeStageId, "unrelated_output"),
            new ReferenceMetadataStageExecutor(),
            new ReferenceSimilarityStageExecutor(),
    });
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 2, executorRegistry: registry);

    scheduler.Tick();

    Require(Scalar<int>(database.Path, "SELECT ready_items FROM job_subtasks WHERE job_id = 'job_stream_contract' AND stage_id = 'metadata_projection';") == 0, "Dependent items should not become ready when the required field is absent.");
    Require(Scalar<int>(database.Path, "SELECT blocked_items FROM job_subtasks WHERE job_id = 'job_stream_contract' AND stage_id = 'metadata_projection';") == 2, "Dependent items should remain blocked based on the field contract, not stage names.");
  }

  /// <summary>
  /// A stage waits for an optional field whose producer runs in the job; when the producer blocks an item (a model
  /// that is not installed), the stage runs the item without the field instead of blocking it too.
  /// </summary>
  private static void RunsItemsWithoutOptionalFieldsTheirProducerCannotGive()
  {
    using var database = CreateDatabase();
    var intake = PipelineReferenceStages.CreateRegistry().GetStage(PipelineReferenceStages.LibraryIntakeStageId);
    var reading = new StageContract(
        OptionalReadingStageExecutor.ReadStageId,
        new[] { PipelineReferenceStages.LibraryItemField },
        new[] { OptionalReadingStageExecutor.ReadingField },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Read extra",
        "Scheduler test fixture for a reading whose model is missing.",
        StageCategory.Ai,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true);
    var scoring = new StageContract(
        OptionalReadingStageExecutor.ScoreStageId,
        new[] { PipelineReferenceStages.LibraryItemField },
        new[] { new FieldName("extra_score") },
        Array.Empty<FieldName>(),
        new[] { OptionalReadingStageExecutor.ReadingField },
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Score extra",
        "Scheduler test fixture for a stage that can run without the reading.",
        StageCategory.LocalEnrichment,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true);
    new PipelineJobCreationService(
        database.Path,
        new InMemoryStageRegistry(new[] { intake, reading, scoring }),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        () => "job_optional_reading").Create(new PipelineJobCreationRequest(
            PipelineJobType.Import,
            "Optional reading",
            new[] { PipelineReferenceStages.LibraryIntakeStageId, reading.StageId, scoring.StageId },
            JobParams: ParseParams("{\"itemCount\":4}")));
    var scorer = new OptionalReadingStageExecutor(OptionalReadingStageExecutor.ScoreStageId);
    var registry = new StageExecutorRegistry(new IStageExecutor[]
    {
            new ReferenceIntakeStageExecutor(),
            new OptionalReadingStageExecutor(OptionalReadingStageExecutor.ReadStageId),
            scorer,
    });
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 3, executorRegistry: registry);

    for (var tick = 0; tick < 6 && Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_optional_reading';") is "pending" or "running"; tick++)
    {
      scheduler.Tick();
    }

    Require(Scalar<string>(database.Path, "SELECT dependency_type FROM (SELECT json_extract(value, '$.dependencyType') AS dependency_type FROM jobs, json_each(json_extract(jobs.resolved_dag, '$.edges')) WHERE jobs.id = 'job_optional_reading' AND json_extract(value, '$.toStageId') = 'score_extra' AND json_extract(value, '$.fromStageId') = 'read_extra');") == "optional-gate", "The scoring stage should wait for the reading its job makes, though no gate was asked for.");
    Require(Scalar<int>(database.Path, "SELECT blocked_items FROM job_subtasks WHERE job_id = 'job_optional_reading' AND stage_id = 'read_extra';") == 4, "The reading without its model should block every item.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_optional_reading' AND stage_id = 'score_extra';") == 4, "The scoring stage should run every item without the reading.");
    Require(Scalar<int>(database.Path, "SELECT blocked_items FROM job_subtasks WHERE job_id = 'job_optional_reading' AND stage_id = 'score_extra';") == 0, "No item should be blocked at the scoring stage.");
    Require(scorer.Executed == 4, "The scoring executor should see each item once.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_optional_reading';") == "completed_with_errors", "The job should finish, with the blocked reading as its errors.");
  }

  private static async Task StartsDependentSubtaskBeforeUpstreamSubtaskCompletesAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_stream_live", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId);
    Execute(database.Path, "UPDATE jobs SET parallelism_config = '{\"subtaskSlots\":2,\"convergenceBudget\":1,\"stageOverrides\":{\"library_intake\":{\"itemWorkers\":2},\"metadata_projection\":{\"itemWorkers\":1}}}' WHERE id = 'job_stream_live';");
    var echoExecutor = new FirstItemThenBlockingStageExecutor();
    var dependentExecutor = new SignalingDependentStageExecutor();
    var registry = new StageExecutorRegistry(new IStageExecutor[]
    {
            echoExecutor,
            dependentExecutor,
            new ReferenceSimilarityStageExecutor(),
    });
    var upstreamWorker = CreateScheduler(database.Path, subtaskSlots: 2, executorRegistry: registry, workerId: "stream-upstream");

    var upstreamTick = Task.Run(() => upstreamWorker.Tick());
    try
    {
      Require(echoExecutor.WaitForBlockedSecondItem(TestWait.Limit), "Echo executor should block on the second item while the first item has already produced output.");
      Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_stream_live' AND stage_id = 'library_intake';") == "running", "Upstream echo subtask should still be running while downstream becomes eligible.");
      Require(dependentExecutor.WaitForExecution(TestWait.Limit), "Dependent executor should start processing streamed-ready work before the upstream subtask completes.");
      await TestWait.UntilAsync(() => Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_stream_live' AND stage_id = 'metadata_projection';") == 1, "Dependent executor should complete the streamed-ready item before upstream completion.");
    }
    finally
    {
      echoExecutor.ReleaseSecondItem();
      await upstreamTick.ConfigureAwait(false);
    }
  }

  private static void TriggersConvergenceWhenReadyThresholdIsReached()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_convergence_threshold", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId,
        PipelineReferenceStages.SimilaritySweepStageId);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(2, ConvergenceBudget: 1, ConvergenceTriggerThresholds: new Dictionary<StageId, int>
        {
          [PipelineReferenceStages.SimilaritySweepStageId] = 2,
        }),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_convergence_threshold' AND stage_id = 'similarity_sweep';") == "completed", "Convergence executor should be registered and process threshold-triggered work.");
  }

  private static void TriggersConvergenceWhenUpstreamTerminatesWithNoReadyItems()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_convergence_terminal", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId,
        PipelineReferenceStages.SimilaritySweepStageId);
    var registry = new StageExecutorRegistry(new IStageExecutor[]
    {
            new ReferenceIntakeStageExecutor(),
            new WrongFieldStageExecutor(PipelineReferenceStages.MetadataProjectionStageId, "not_convergence_input"),
            new ReferenceSimilarityStageExecutor(),
    });
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 2, executorRegistry: registry);

    scheduler.Tick();
    scheduler.Tick();
    scheduler.Tick();

    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_convergence_terminal' AND stage_id = 'similarity_sweep';") == "completed_with_errors", "Zero-ready terminal convergence should finalize blocked work as completed_with_errors instead of stranding it.");
  }

  private static void UsesSeparateConvergenceBudgetWhileRegularSlotsAreFull()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_running_regular", "2026-01-01T00:00:00.000Z", PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE job_subtasks SET state = 'running' WHERE job_id = 'job_running_regular';");
    CreateJob(database.Path, "job_pending_regular", "2026-01-01T00:00:01.000Z", PipelineReferenceStages.LibraryIntakeStageId);
    CreateJob(database.Path, "job_convergence_ready", "2026-01-01T00:00:02.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId,
        PipelineReferenceStages.SimilaritySweepStageId);
    Execute(database.Path, "UPDATE job_subtasks SET state = 'completed', completed_at = '2026-01-01T00:00:03.000Z' WHERE job_id = 'job_convergence_ready' AND stage_id IN ('library_intake', 'metadata_projection');");
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'completed', output_fields = '{\"library_item\":\"seed\"}' WHERE job_id = 'job_convergence_ready' AND subtask_id LIKE '%library_intake%';");
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'completed', output_fields = '{\"metadata_projection_output\":\"seed\"}' WHERE job_id = 'job_convergence_ready' AND subtask_id LIKE '%metadata_projection%';");
    Execute(database.Path, "UPDATE job_subtasks SET ready_items = 2, blocked_items = 0, blocked_reasons = '{}' WHERE job_id = 'job_convergence_ready' AND stage_id = 'similarity_sweep';");
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'ready', blocked_reason = NULL WHERE job_id = 'job_convergence_ready' AND subtask_id LIKE '%similarity_sweep%';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, ConvergenceBudget: 1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: CreateExecutorRegistry());

    var result = scheduler.Tick();

    Require(result.StartedSubtasks.Any(subtask => subtask.StageId == PipelineReferenceStages.SimilaritySweepStageId), "Convergence budget should start convergence work even when regular subtask slots are full.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_pending_regular';") == "pending", "Regular candidate should remain pending while the regular slot is occupied.");
  }

  private static void EnforcesPerJobConvergenceBudgetFromPersistedConfig()
  {
    using var database = CreateDatabase();
    var firstStage = new StageId("convergence_first");
    var secondStage = new StageId("convergence_second");
    var registry = new InMemoryStageRegistry(new[]
    {
            SchedulerStage(firstStage.Value, PipelineExecutionClass.ConvergenceSweep),
            SchedulerStage(secondStage.Value, PipelineExecutionClass.ConvergenceSweep),
        });
    var creation = new PipelineJobCreationService(
        database.Path,
        registry,
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        () => "job_convergence_cap");
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Per-job convergence cap",
        new[] { firstStage, secondStage },
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 2, ConvergenceBudget: 1),
        JobParams: ParseParams("{\"itemCount\":2}")));
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 2, convergenceBudget: 2);

    var result = scheduler.Tick();

    Require(result.StartedCount == 1, "Persisted per-job convergenceBudget should cap convergence subtasks independently from the scheduler-global budget.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_convergence_cap' AND state = 'running';") == 1, "Only one convergence subtask from the capped job should run.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_convergence_cap' AND state = 'pending';") == 1, "The second ready convergence subtask should remain pending for a later tick.");
  }

  private static void MaintainsConsistentSubtaskCounts()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_echo_counts", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":10}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var scheduler = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: CreateExecutorRegistry());

    scheduler.Tick();
    scheduler.Tick();

    var subtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_echo_counts';");
    var total = Scalar<int>(database.Path, $"SELECT total_items FROM job_subtasks WHERE id = '{subtaskId}';");
    var ready = Scalar<int>(database.Path, $"SELECT ready_items FROM job_subtasks WHERE id = '{subtaskId}';");
    var queued = Scalar<int>(database.Path, $"SELECT queued_items FROM job_subtasks WHERE id = '{subtaskId}';");
    var active = Scalar<int>(database.Path, $"SELECT active_items FROM job_subtasks WHERE id = '{subtaskId}';");
    var completed = Scalar<int>(database.Path, $"SELECT completed_items FROM job_subtasks WHERE id = '{subtaskId}';");
    var failed = Scalar<int>(database.Path, $"SELECT failed_items FROM job_subtasks WHERE id = '{subtaskId}';");
    var blocked = Scalar<int>(database.Path, $"SELECT blocked_items FROM job_subtasks WHERE id = '{subtaskId}';");

    Require(ready == 0, "Ready items should be zero after processing.");
    Require(queued == 0, "Queued items should be zero after processing.");
    Require(active == 0, "Active items should be zero after processing.");
    Require(total == completed + failed + blocked, "Total should equal sum of terminal states.");

    var actualCompleted = Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{subtaskId}' AND state = 'completed';");
    var actualFailed = Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{subtaskId}' AND state = 'failed';");
    var actualBlocked = Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{subtaskId}' AND state = 'blocked';");
    Require(completed == actualCompleted, "Completed count should match actual completed items.");
    Require(failed == actualFailed, "Failed count should match actual failed items.");
    Require(blocked == actualBlocked, "Blocked count should match actual blocked items.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM jobs WHERE id = 'job_echo_counts';") == actualCompleted, "Job completed count should match actual completed items.");
    Require(Scalar<int>(database.Path, "SELECT failed_items FROM jobs WHERE id = 'job_echo_counts';") == actualFailed, "Job failed count should match actual failed items.");
    Require(Scalar<int>(database.Path, "SELECT error_count FROM jobs WHERE id = 'job_echo_counts';") == actualFailed, "Job error_count should match failed item count.");
  }

  private static async Task ConcurrentWorkersClaimSingleItemOnceAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_lease_race", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var executor = new BlockingStageExecutor();
    var registry = new StageExecutorRegistry(new IStageExecutor[] { executor });
    var firstWorker = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry, workerId: "race-worker-a");
    var secondWorker = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry, workerId: "race-worker-b");
    using var startGate = new ManualResetEventSlim();

    var firstTick = Task.Run(() =>
    {
      startGate.Wait();
      return firstWorker.Tick();
    });
    var secondTick = Task.Run(() =>
    {
      startGate.Wait();
      return secondWorker.Tick();
    });
    startGate.Set();
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "One worker should enter the executor after claiming the item.");
    Require(SpinWait.SpinUntil(() => firstTick.IsCompleted || secondTick.IsCompleted, TestWait.Limit), "The competing worker should finish its tick while the leased item is held.");
    executor.Release();
    await Task.WhenAll(firstTick, secondTick);

    Require(executor.ExecuteCount == 1, "Only one worker should execute the single ready item in a double-claim race.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_lease_race' AND state = 'completed';") == 1, "The raced item should complete exactly once.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_lease_race';") == 1, "Subtask completed count should not double-count a raced item.");
  }

  private static async Task EnforcesPerStageItemWorkerCapFromParallelismConfigAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_item_worker_cap", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":8}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE jobs SET parallelism_config = '{\"subtaskSlots\":1,\"convergenceBudget\":1,\"stageOverrides\":{\"library_intake\":{\"itemWorkers\":2}}}' WHERE id = 'job_item_worker_cap';");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var executor = new BlockingStageExecutor();
    var registry = new StageExecutorRegistry(new IStageExecutor[] { executor });
    var firstWorker = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry, workerId: "item-worker-a");
    var secondWorker = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry, workerId: "item-worker-b");
    var cappedWorker = CreateScheduler(database.Path, subtaskSlots: 1, executorRegistry: registry, workerId: "item-worker-c");
    const string inFlightSql = "SELECT active_items || ':' || queued_items || ':' || ready_items FROM job_subtasks WHERE job_id = 'job_item_worker_cap';";

    // Each of the two itemWorkers lanes executes one item and holds the next one claimed ahead, so
    // the subtask keeps at most 2 x itemWorkers items in flight, whichever workers claim them.
    var firstTick = Task.Run(() => firstWorker.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "First item worker should claim and hold the first ready item.");
    Require(
        SpinWait.SpinUntil(() => executor.ExecuteCount == 2 && Scalar<string>(database.Path, inFlightSql) == "2:2:4", ExecutorEnterTimeout),
        $"The first worker should run one item on each of its two lanes and claim one ahead per lane; got {executor.ExecuteCount} running and {Scalar<string>(database.Path, inFlightSql)}.");
    var secondTick = Task.Run(() => secondWorker.Tick());
    var cappedTick = cappedWorker.Tick();

    Require(cappedTick.StartedCount == 0, "Additional workers should not start new subtasks while processing an already-running subtask.");
    Require(executor.ExecuteCount == 2, "Other workers must not run items while the subtask is at its in-flight cap.");
    Require(Scalar<string>(database.Path, inFlightSql) == "2:2:4", "Other workers must not claim past the in-flight cap of two items per itemWorkers lane.");

    executor.Release();
    await Task.WhenAll(firstTick, secondTick).ConfigureAwait(false);
    await TestWait.UntilAsync(() =>
    {
      if (Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_item_worker_cap' AND state = 'completed';") == 8)
      {
        return true;
      }

      cappedWorker.Tick();
      return Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_item_worker_cap' AND state = 'completed';") == 8;
    }, "All items should complete after capped workers release.");
  }

  private static void ActiveItemsRecordExecutionClassLeaseDurationAndCompletionClearsLease()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_lease_duration", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var executor = new BlockingStageExecutor();
    var scheduler = CreateScheduler(
        database.Path,
        subtaskSlots: 1,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }),
        workerId: "duration-worker",
        leaseDurations: new Dictionary<PipelineExecutionClass, TimeSpan>
        {
          [PipelineExecutionClass.StreamingItemWorker] = TimeSpan.FromSeconds(42),
        });

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "Executor should block while the item is active and leased.");
    WaitForActiveItems(database.Path, "job_lease_duration", 1);
    var leaseSnapshot = ReadLeaseSnapshot(database.Path, "job_lease_duration");
    Require(leaseSnapshot.State == "active", "Claimed item should be active while the executor is running.");
    Require(leaseSnapshot.LeasedAt == "2026-01-01T00:00:00.000Z", "Claimed item should record leased_at.");
    Require(leaseSnapshot.LeasedBy == "duration-worker", "Claimed item should record the lease owner.");
    Require(leaseSnapshot.LeaseExpiresAt == "2026-01-01T00:00:42.000Z", "Streaming item worker lease duration should come from execution-class configuration.");

    executor.Release();
    tick.GetAwaiter().GetResult();
    var completedSnapshot = ReadLeaseSnapshot(database.Path, "job_lease_duration");
    Require(completedSnapshot.State == "completed", "Item should complete after the blocking executor releases.");
    Require(completedSnapshot.LeasedAt is null && completedSnapshot.LeasedBy is null && completedSnapshot.LeaseExpiresAt is null, "Completed items should not retain active lease fields.");
  }

  private static void HeartbeatRenewalExtendsActiveLease()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_lease_heartbeat", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var now = DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture);
    var executor = new BlockingStageExecutor(() => now = now.AddMilliseconds(80));
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(
            1,
            WorkerId: "heartbeat-worker",
            LeaseDurations: new Dictionary<PipelineExecutionClass, TimeSpan>
            {
              [PipelineExecutionClass.StreamingItemWorker] = TimeSpan.FromMilliseconds(100),
            },
            LeaseHeartbeatInterval: TimeSpan.FromMilliseconds(10)),
        () => now,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }));

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForEntered(ExecutorEnterTimeout), "Heartbeat test executor should be active.");
    var itemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_lease_heartbeat';");
    var leasedAt = Scalar<string>(database.Path, "SELECT leased_at FROM job_subtask_items WHERE job_id = 'job_lease_heartbeat';");
    // The claim happens before the executor advances the clock, so the claimed lease ends 100 ms after it.
    // The engine-wide heartbeat may renew before this read, so the expiry is compared with the claimed value.
    var initialExpiry = "2026-01-01T00:00:00.100Z";
    TestWait.Until(() => Scalar<string>(database.Path, "SELECT lease_expires_at FROM job_subtask_items WHERE job_id = 'job_lease_heartbeat';") != initialExpiry, "Heartbeat should renew and extend the active item lease.");
    Require(scheduler.RenewItemLease(itemId, "heartbeat-worker", leasedAt, PipelineExecutionClass.StreamingItemWorker), "Explicit heartbeat renewal should also succeed for active lease owner and lease identity.");
    executor.Release();
    tick.GetAwaiter().GetResult();
  }

  private static void ExpiredLeaseReclaimResetsItemToReady()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_lease_expired", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var subtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_lease_expired';");
    var itemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_lease_expired' ORDER BY id LIMIT 1;");
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'active', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'expired-worker', lease_expires_at = '2026-01-01T00:00:01.000Z', started_at = '2026-01-01T00:00:00.000Z' WHERE id = '{itemId}';");
    Execute(database.Path, $"UPDATE job_subtasks SET state = 'running', ready_items = 1, active_items = 1 WHERE id = '{subtaskId}';");
    Execute(database.Path, "UPDATE jobs SET state = 'running' WHERE id = 'job_lease_expired';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.ReclaimExpiredLeases();

    Require(result.ReclaimedItemCount == 1, "Reclaim should report the expired active item.");
    Require(result.ReclaimedSubtaskCount == 1, "Reclaim should report the affected subtask.");
    var snapshot = ReadLeaseSnapshot(database.Path, "job_lease_expired", itemId);
    Require(snapshot.State == "ready", "Expired active item should reset to ready.");
    Require(snapshot.LeasedAt is null && snapshot.LeasedBy is null && snapshot.LeaseExpiresAt is null, "Reclaimed items should clear lease fields.");
    Require(Scalar<int>(database.Path, $"SELECT ready_items FROM job_subtasks WHERE id = '{subtaskId}';") == 2, "Reclaim should increment ready_items.");
    Require(Scalar<int>(database.Path, $"SELECT active_items FROM job_subtasks WHERE id = '{subtaskId}';") == 0, "Reclaim should decrement active_items.");
  }

  private static void RestartRecoveryResetsExpiredLeasesAndQueuedItems()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_expired", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":3}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var subtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_restart_expired';");
    var expiredItemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_expired' ORDER BY item_index LIMIT 1;");
    var queuedItemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_expired' ORDER BY item_index LIMIT 1 OFFSET 1;");
    Execute(database.Path, "UPDATE jobs SET state = 'running' WHERE id = 'job_restart_expired';");
    Execute(database.Path, $"UPDATE job_subtasks SET state = 'running', ready_items = 1, queued_items = 1, active_items = 1 WHERE id = '{subtaskId}';");
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'active', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'crashed-worker', lease_expires_at = '2026-01-01T00:00:01.000Z', started_at = '2026-01-01T00:00:00.000Z' WHERE id = '{expiredItemId}';");
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'queued', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'crashed-worker', lease_expires_at = '2026-01-01T00:00:30.000Z' WHERE id = '{queuedItemId}';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.RecoverAfterRestart();

    Require(result.ScannedJobCount == 1 && result.RecoveredJobCount == 1, "Restart recovery should report the interrupted running job.");
    Require(result.ExpiredLeaseItemCount == 1, "Restart recovery should report one expired active lease.");
    Require(result.QueuedItemCount == 1, "Restart recovery should report one orphaned queued item.");
    Require(ReadLeaseSnapshot(database.Path, "job_restart_expired", expiredItemId).State == "ready", "Expired active item should reset to ready during restart recovery.");
    Require(ReadLeaseSnapshot(database.Path, "job_restart_expired", queuedItemId).State == "ready", "Orphaned queued item should reset to ready during restart recovery.");
    Require(Scalar<int>(database.Path, $"SELECT ready_items FROM job_subtasks WHERE id = '{subtaskId}';") == 3, "Restart recovery should recalculate ready item counts from item rows.");
    Require(Scalar<int>(database.Path, $"SELECT active_items + queued_items FROM job_subtasks WHERE id = '{subtaskId}';") == 0, "Restart recovery should clear active and queued counts after resetting orphaned work.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_restart_expired' AND message LIKE '%restart recovery%';") == 1, "Restart recovery should record a job history event.");
  }

  private static void RestartRecoveryDefersUnexpiredLeasesAndPreservesPausedJobs()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_paused", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var activeItemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_paused' ORDER BY item_index LIMIT 1;");
    Execute(database.Path, """
            UPDATE jobs SET state = 'paused', control_requested = 'pause', control_requested_at = '2026-01-01T00:00:00.000Z' WHERE id = 'job_restart_paused';
            UPDATE job_subtasks SET state = 'running', ready_items = 1, active_items = 1, control_requested = 'pause', control_requested_at = '2026-01-01T00:00:00.000Z' WHERE job_id = 'job_restart_paused';
            """);
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'active', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'live-worker', lease_expires_at = '2026-01-01T00:01:00.000Z', started_at = '2026-01-01T00:00:00.000Z' WHERE id = '{activeItemId}';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.RecoverAfterRestart();

    Require(result.PreservedPausedJobCount == 1, "Restart recovery should report paused jobs as preserved.");
    Require(result.DeferredActiveItemCount == 1, "Restart recovery should defer active items whose leases have not expired.");
    Require(ReadLeaseSnapshot(database.Path, "job_restart_paused", activeItemId).State == "active", "Unexpired active item should remain leased after restart recovery.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_paused';") == "paused", "Paused job should remain paused after restart recovery.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_restart_paused';") == "paused", "Paused subtask should remain paused after restart recovery.");
  }

  private static void RestartRecoverySkipsPausedSubtaskLeasesUnderRunningJobs()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_paused_subtask", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var activeItemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_paused_subtask' ORDER BY item_index LIMIT 1;");
    Execute(database.Path, """
            UPDATE jobs SET state = 'running' WHERE id = 'job_restart_paused_subtask';
            UPDATE job_subtasks SET state = 'paused', ready_items = 1, active_items = 1, control_requested = 'pause', control_requested_at = '2026-01-01T00:00:00.000Z' WHERE job_id = 'job_restart_paused_subtask';
            """);
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'active', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'paused-subtask-worker', lease_expires_at = '2026-01-01T00:00:01.000Z', started_at = '2026-01-01T00:00:00.000Z' WHERE id = '{activeItemId}';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.RecoverAfterRestart();

    Require(result.ExpiredLeaseItemCount == 0, "Restart recovery should not reclaim expired active leases from paused subtasks under running jobs.");
    Require(ReadLeaseSnapshot(database.Path, "job_restart_paused_subtask", activeItemId).State == "active", "Paused-subtask active item should remain leased after restart recovery.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_paused_subtask';") == "running", "Parent job should remain running when only a child subtask is paused.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_restart_paused_subtask';") == "paused", "Paused subtask should remain paused after restart recovery.");
  }

  private static void RestartRecoveryCompletesDrainedPausedJob()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_paused_drained", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var itemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_paused_drained';");
    Execute(database.Path, """
            UPDATE jobs SET state = 'paused', completed_items = 1, control_requested = 'pause', control_requested_at = '2026-01-01T00:00:00.000Z' WHERE id = 'job_restart_paused_drained';
            UPDATE job_subtasks SET state = 'running', ready_items = 0, queued_items = 0, active_items = 0, completed_items = 1, control_requested = 'pause', control_requested_at = '2026-01-01T00:00:00.000Z' WHERE job_id = 'job_restart_paused_drained';
            """);
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'completed', completed_at = '2026-01-01T00:00:01.000Z' WHERE id = '{itemId}';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.RecoverAfterRestart();

    Require(result.RecoveredJobCount == 1, "Restart recovery should report drained paused-job completion as recovered work.");
    Require(result.PreservedPausedJobCount == 0, "Restart recovery should not count drained paused jobs as preserved after they complete.");
    Require(result.DeferredActiveItemCount == 0, "Restart recovery should not defer leases for already-terminal drained pause work.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_restart_paused_drained';") == "completed", "Drained pause recovery should complete the stranded running subtask.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_paused_drained';") == "completed", "Drained pause recovery should complete the stranded paused job.");
  }

  private static void RestartRecoveryTakesItemRowsAsTheCheckpoint()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_checkpoint", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var firstItemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_checkpoint' ORDER BY item_index LIMIT 1;");
    var checkpoint = JsonSerializer.Serialize(new
    {
      lastCompletedItemId = firstItemId,
      lastCompletedItemIndex = 0,
      counts = new
      {
        completed = 1,
      },
    });
    Execute(database.Path, "UPDATE jobs SET state = 'running', completed_items = 0 WHERE id = 'job_restart_checkpoint';");
    Execute(database.Path, "UPDATE job_subtasks SET state = 'running', ready_items = 2, completed_items = 0, last_checkpoint = $checkpoint WHERE job_id = 'job_restart_checkpoint';", checkpoint);
    var executor = new BlockingStageExecutor();
    executor.Release();
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }));

    var result = scheduler.RecoverAfterRestart();

    Require(result.CheckpointRestoredItemCount == 0, "Restart recovery should not restore items from the checkpoint.");
    Require(Scalar<string>(database.Path, $"SELECT state FROM job_subtask_items WHERE id = '{firstItemId}';") == "ready", "An item the checkpoint names stays ready when its row is ready.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_restart_checkpoint';") == 0, "Restart recovery should not change counters from the checkpoint.");

    scheduler.Tick();

    Require(executor.ExecuteCount == 2, $"Both ready items should execute after recovery; executed {executor.ExecuteCount}.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_restart_checkpoint' AND state = 'completed' AND output_fields IS NOT NULL;") == 2, "Every completed item should carry the output of an execution.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_checkpoint';") == "completed", "The recovered job should complete.");
  }

  private static void RestartRecoveryRecordsStateOnlyRepair()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_state_only", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var itemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_state_only';");
    Execute(database.Path, """
            UPDATE jobs SET state = 'running', completed_items = 1 WHERE id = 'job_restart_state_only';
            UPDATE job_subtasks SET state = 'running', ready_items = 0, queued_items = 0, active_items = 0, completed_items = 1 WHERE job_id = 'job_restart_state_only';
            """);
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'completed', completed_at = '2026-01-01T00:00:01.000Z' WHERE id = '{itemId}';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var result = scheduler.RecoverAfterRestart();

    Require(result.RecoveredJobCount == 1, "Restart recovery should report state-only repairs as recovered jobs.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_restart_state_only';") == "completed", "Restart recovery should complete a stranded running subtask whose items are terminal.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_state_only';") == "completed", "Restart recovery should complete a stranded running job whose subtasks are terminal.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_restart_state_only' AND message LIKE '%restart recovery%';") == 1, "State-only restart recovery should record a job history event.");
    var details = Scalar<string>(database.Path, "SELECT details FROM job_events WHERE job_id = 'job_restart_state_only' AND message LIKE '%restart recovery%' ORDER BY id DESC LIMIT 1;");
    using var document = JsonDocument.Parse(details);
    Require(document.RootElement.GetProperty("stateTransitionRecovered").GetBoolean(), "State-only restart recovery event should explain that a state transition was recovered.");
  }

  private static async Task RunningJobResumesAfterRestartRecoveryAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_resume", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var itemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_resume';");
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'active', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'crashed-worker', lease_expires_at = '2026-01-01T00:00:01.000Z', started_at = '2026-01-01T00:00:00.000Z' WHERE id = '{itemId}';");
    Execute(database.Path, "UPDATE job_subtasks SET ready_items = 0, active_items = 1 WHERE job_id = 'job_restart_resume';");
    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, TickInterval: TimeSpan.FromMilliseconds(10)),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: CreateExecutorRegistry());

    scheduler.Start();
    await TestWait.UntilAsync(() => Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_resume';") == "completed", "Scheduler start should recover and resume an interrupted running job to completion.");
    await scheduler.StopAsync().ConfigureAwait(false);
    Require(ReadLeaseSnapshot(database.Path, "job_restart_resume", itemId).State == "completed", "Recovered item should be reprocessed and completed after scheduler restart.");
  }

  private static async Task DeferredRestartLeaseReclaimsAfterExpiryAsync()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_restart_deferred", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    Execute(database.Path, "UPDATE jobs SET parallelism_config = '{\"subtaskSlots\":1,\"convergenceBudget\":1,\"stageOverrides\":{\"library_intake\":{\"itemWorkers\":1}}}' WHERE id = 'job_restart_deferred';");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var itemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_deferred' ORDER BY item_index LIMIT 1;");
    var readyItemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_restart_deferred' ORDER BY item_index LIMIT 1 OFFSET 1;");
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'active', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'recently-crashed-worker', lease_expires_at = '2026-01-01T00:00:10.000Z', started_at = '2026-01-01T00:00:00.000Z' WHERE id = '{itemId}';");
    Execute(database.Path, "UPDATE job_subtasks SET ready_items = 1, active_items = 1 WHERE job_id = 'job_restart_deferred';");
    var now = DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture);
    await using var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, TickInterval: TimeSpan.FromMilliseconds(10)),
        () => now,
        executorRegistry: CreateExecutorRegistry());

    scheduler.Start();
    await TestWait.UntilAsync(() => ReadLeaseSnapshot(database.Path, "job_restart_deferred", readyItemId).State == "completed", "Ready backlog should run while a deferred restart lease is still valid.");
    Require(ReadLeaseSnapshot(database.Path, "job_restart_deferred", itemId).State == "active", "Deferred non-expired restart lease should not be reclaimed before expiry.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_deferred';") == "running", "Job should remain running while the deferred lease is still valid.");

    now = DateTimeOffset.Parse("2026-01-01T00:00:11.000Z", System.Globalization.CultureInfo.InvariantCulture);
    await TestWait.UntilAsync(() => Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart_deferred';") == "completed", "Scheduler loop should reclaim a deferred restart lease after expiry and resume the running job.");
    await scheduler.StopAsync().ConfigureAwait(false);
    Require(ReadLeaseSnapshot(database.Path, "job_restart_deferred", itemId).State == "completed", "Deferred item should complete after its expired lease is automatically reclaimed.");
    Require(ReadLeaseSnapshot(database.Path, "job_restart_deferred", readyItemId).State == "completed", "Ready backlog should complete after the deferred item is reclaimed.");
  }

  private static void AutomaticLeaseReclaimSkipsPausedJobs()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_paused_reclaim", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":2}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    var activeItemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_paused_reclaim' ORDER BY item_index LIMIT 1;");
    Execute(database.Path, """
            UPDATE jobs SET state = 'paused', control_requested = 'pause', control_requested_at = '2026-01-01T00:00:00.000Z' WHERE id = 'job_paused_reclaim';
            UPDATE job_subtasks SET state = 'paused', ready_items = 1, active_items = 1, control_requested = 'pause', control_requested_at = '2026-01-01T00:00:00.000Z' WHERE job_id = 'job_paused_reclaim';
            """);
    Execute(database.Path, $"UPDATE job_subtask_items SET state = 'active', leased_at = '2026-01-01T00:00:00.000Z', leased_by = 'paused-worker', lease_expires_at = '2026-01-01T00:00:01.000Z', started_at = '2026-01-01T00:00:00.000Z' WHERE id = '{activeItemId}';");
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        () => DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture),
        executorRegistry: CreateExecutorRegistry());

    var result = scheduler.Tick();

    Require(result.StartedCount == 0, "Automatic lease reclaim should not start paused-job work.");
    Require(ReadLeaseSnapshot(database.Path, "job_paused_reclaim", activeItemId).State == "active", "Automatic lease reclaim should not reset active items for paused jobs.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_paused_reclaim';") == "paused", "Paused job should remain paused after automatic lease reclaim runs.");
    Require(Scalar<string>(database.Path, "SELECT state FROM job_subtasks WHERE job_id = 'job_paused_reclaim';") == "paused", "Paused subtask should remain paused after automatic lease reclaim runs.");
  }

  private static void LostLeaseDropsStaleResultAndReprocessesItem()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_lease_lost", "2026-01-01T00:00:00.000Z",
        ParseParams("{\"itemCount\":1}"),
        PipelineReferenceStages.LibraryIntakeStageId);
    UseSingleIntakeLane(database.Path, "job_lease_lost");
    CreateScheduler(database.Path, subtaskSlots: 1).Tick();
    var now = DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture);
    var executor = new StaleThenFreshStageExecutor();
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(
            1,
            WorkerId: "lost-lease-worker",
            LeaseDurations: new Dictionary<PipelineExecutionClass, TimeSpan>
            {
              [PipelineExecutionClass.StreamingItemWorker] = TimeSpan.FromSeconds(31),
            }),
        () => now,
        executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { executor }));

    var tick = Task.Run(() => scheduler.Tick());
    Require(executor.WaitForFirstEntered(ExecutorEnterTimeout), "Executor should start before its lease expires.");
    WaitForActiveItems(database.Path, "job_lease_lost", 1);
    now = now.AddMinutes(1);
    var reclaim = scheduler.ReclaimExpiredLeases();
    Require(reclaim.ReclaimedItemCount == 1, "An expired lease should be reclaimable while its executor still runs.");
    executor.ReleaseFirst();
    tick.GetAwaiter().GetResult();

    var itemId = Scalar<string>(database.Path, "SELECT id FROM job_subtask_items WHERE job_id = 'job_lease_lost';");
    Require(executor.ExecuteCount == 2, "The reclaimed item should run again.");
    Require(ReadLeaseSnapshot(database.Path, "job_lease_lost", itemId).State == "completed", "The reprocessed item should complete.");
    Require(Scalar<string>(database.Path, "SELECT output_fields FROM job_subtask_items WHERE job_id = 'job_lease_lost';").Contains("fresh_output", StringComparison.Ordinal), "The result of the lost lease should not be persisted.");
    Require(Scalar<int>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_lease_lost';") == 1, "The item should be counted once.");
  }

  private static void CreateJob(string databasePath, string jobId, params StageId[] stageIds) =>
      CreateJob(databasePath, jobId, "2026-01-01T00:00:00.000Z", stageIds);

  /// <summary>Runs library_intake with one lane so exactly one item executes at a time.</summary>
  private static void UseSingleIntakeLane(string databasePath, string jobId) =>
      Execute(databasePath, $"UPDATE jobs SET parallelism_config = json_set(parallelism_config, '$.stageOverrides.library_intake.itemWorkers', 1) WHERE id = '{jobId}';");

  /// <summary>A lane starts executing while its activation commits; wait until the active count shows it.</summary>
  private static void WaitForActiveItems(string databasePath, string jobId, int activeItems)
  {
    var deadline = DateTimeOffset.UtcNow.Add(ExecutorEnterTimeout);
    while (Scalar<int>(databasePath, $"SELECT COALESCE(SUM(active_items), 0) FROM job_subtasks WHERE job_id = '{jobId}';") < activeItems)
    {
      if (DateTimeOffset.UtcNow >= deadline)
      {
        throw new TimeoutException($"Job '{jobId}' did not reach {activeItems} active items.");
      }

      Thread.Sleep(5);
    }
  }

  private static void CreateJob(string databasePath, string jobId, string createdAt, params StageId[] stageIds) =>
      CreateJob(databasePath, jobId, createdAt, ParseParams("{\"itemCount\":2}"), stageIds);

  private static JsonElement ParseParams(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }

  private static void CreateJob(string databasePath, string jobId, string createdAt, JsonElement jobParams, params StageId[] stageIds)
  {
    var service = new PipelineJobCreationService(
        databasePath,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse(createdAt, System.Globalization.CultureInfo.InvariantCulture),
        () => jobId);
    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        $"Scheduler fixture {jobId}",
        stageIds,
        JobParams: jobParams));
  }

  private static PipelineSchedulerService CreateScheduler(
      string databasePath,
      int subtaskSlots,
      IReadOnlyDictionary<StageId, int>? stageCaps = null,
      IStageExecutorRegistry? executorRegistry = null,
      string? workerId = null,
      IReadOnlyDictionary<PipelineExecutionClass, TimeSpan>? leaseDurations = null,
      int convergenceBudget = 1,
      IReadOnlyDictionary<StageId, int>? convergenceTriggerThresholds = null,
      IPipelineResourceGovernor? resourceGovernor = null) =>
      new(
          databasePath,
          new PipelineSchedulerOptions(subtaskSlots, stageCaps, WorkerId: workerId, LeaseDurations: leaseDurations, ConvergenceBudget: convergenceBudget, ConvergenceTriggerThresholds: convergenceTriggerThresholds),
          () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
          executorRegistry: executorRegistry,
          resourceGovernor: resourceGovernor);

  private static IStageExecutorRegistry CreateExecutorRegistry() =>
      new StageExecutorRegistry(new IStageExecutor[]
      {
            new ReferenceIntakeStageExecutor(),
            new ReferenceMetadataStageExecutor(),
            new ReferenceSimilarityStageExecutor(),
      });

  private static StageContract SchedulerStage(string stageId, PipelineExecutionClass executionClass) =>
      new(
          new StageId(stageId),
          Array.Empty<FieldName>(),
          new[] { new FieldName($"{stageId}_output") },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          executionClass,
          executionClass == PipelineExecutionClass.ConvergenceSweep ? ScopePolicy.ImportScope : null,
          stageId.Replace('_', ' '),
          $"Scheduler test fixture for {stageId}.",
          StageCategory.Core,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true);

  private static void MakeDependentStageIndependentAndConvergenceDownstreamOfEcho(string databasePath, string jobId)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT resolved_dag FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var resolvedDagJson = Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)
        ?? throw new InvalidOperationException($"Expected resolved DAG for job '{jobId}'.");
    var resolvedDag = JsonNode.Parse(resolvedDagJson)?.AsObject()
        ?? throw new InvalidOperationException($"Expected resolved DAG object for job '{jobId}'.");
    var edges = resolvedDag["edges"]?.AsArray()
        ?? throw new InvalidOperationException($"Expected resolved DAG edges for job '{jobId}'.");
    for (var index = edges.Count - 1; index >= 0; index--)
    {
      var toStageId = (string?)edges[index]?["toStageId"];
      if (string.Equals(toStageId, PipelineReferenceStages.MetadataProjectionStageId.Value, StringComparison.Ordinal)
          || string.Equals(toStageId, PipelineReferenceStages.SimilaritySweepStageId.Value, StringComparison.Ordinal))
      {
        edges.RemoveAt(index);
      }
    }

    edges.Add(new JsonObject
    {
      ["fromStageId"] = PipelineReferenceStages.LibraryIntakeStageId.Value,
      ["toStageId"] = PipelineReferenceStages.SimilaritySweepStageId.Value,
      ["fieldName"] = PipelineReferenceStages.LibraryItemField.Value,
    });

    command.Parameters.Clear();
    command.CommandText = "UPDATE jobs SET resolved_dag = $resolvedDag WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$resolvedDag", resolvedDag.ToJsonString());
    command.ExecuteNonQuery();

    command.Parameters.Clear();
    command.CommandText = "UPDATE job_subtasks SET ready_items = total_items, blocked_items = 0, blocked_reasons = '{}' WHERE job_id = $jobId AND stage_id IN ($dependentStageId, $convergenceStageId);";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$dependentStageId", PipelineReferenceStages.MetadataProjectionStageId.Value);
    command.Parameters.AddWithValue("$convergenceStageId", PipelineReferenceStages.SimilaritySweepStageId.Value);
    command.ExecuteNonQuery();

    command.Parameters.Clear();
    command.CommandText = "UPDATE job_subtask_items SET state = 'ready', blocked_reason = NULL WHERE job_id = $jobId AND subtask_id IN (SELECT id FROM job_subtasks WHERE job_id = $jobId AND stage_id IN ($dependentStageId, $convergenceStageId));";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$dependentStageId", PipelineReferenceStages.MetadataProjectionStageId.Value);
    command.Parameters.AddWithValue("$convergenceStageId", PipelineReferenceStages.SimilaritySweepStageId.Value);
    command.ExecuteNonQuery();
  }

  private static void MakeDependentStageIndependent(string databasePath, string jobId)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT resolved_dag FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var resolvedDagJson = Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)
        ?? throw new InvalidOperationException($"Expected resolved DAG for job '{jobId}'.");
    var resolvedDag = JsonNode.Parse(resolvedDagJson)?.AsObject()
        ?? throw new InvalidOperationException($"Expected resolved DAG object for job '{jobId}'.");
    var edges = resolvedDag["edges"]?.AsArray()
        ?? throw new InvalidOperationException($"Expected resolved DAG edges for job '{jobId}'.");
    for (var index = edges.Count - 1; index >= 0; index--)
    {
      if (string.Equals((string?)edges[index]?["toStageId"], PipelineReferenceStages.MetadataProjectionStageId.Value, StringComparison.Ordinal))
      {
        edges.RemoveAt(index);
      }
    }

    command.Parameters.Clear();
    command.CommandText = "UPDATE jobs SET resolved_dag = $resolvedDag WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$resolvedDag", resolvedDag.ToJsonString());
    command.ExecuteNonQuery();

    command.Parameters.Clear();
    command.CommandText = "UPDATE job_subtasks SET ready_items = total_items, blocked_items = 0, blocked_reasons = '{}' WHERE job_id = $jobId AND stage_id = $dependentStageId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$dependentStageId", PipelineReferenceStages.MetadataProjectionStageId.Value);
    command.ExecuteNonQuery();

    command.Parameters.Clear();
    command.CommandText = "UPDATE job_subtask_items SET state = 'ready', blocked_reason = NULL WHERE job_id = $jobId AND subtask_id IN (SELECT id FROM job_subtasks WHERE job_id = $jobId AND stage_id = $dependentStageId);";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$dependentStageId", PipelineReferenceStages.MetadataProjectionStageId.Value);
    command.ExecuteNonQuery();
  }

  private static async Task WaitForSubtaskStateAsync(string databasePath, string jobId, string expectedState, TimeSpan timeout)
  {
    var deadline = DateTimeOffset.UtcNow.Add(timeout);
    while (DateTimeOffset.UtcNow < deadline)
    {
      if (ReadSubtaskState(databasePath, jobId) == expectedState)
      {
        return;
      }

      await Task.Delay(10);
    }

    throw new TimeoutException($"Subtask for job '{jobId}' did not reach state '{expectedState}' within {timeout}.");
  }

  private static string ReadSubtaskState(string databasePath, string jobId)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state FROM job_subtasks WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected subtask state for job: {jobId}");
    }

    return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
  }

  private static void SetResolvedDag(string databasePath, string resolvedDagJson)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE jobs SET resolved_dag = $resolvedDagJson WHERE id LIKE 'job_malformed_dag_%';";
    command.Parameters.AddWithValue("$resolvedDagJson", resolvedDagJson);
    command.ExecuteNonQuery();
  }

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "scheduler-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-scheduler.sqlite");
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
      Pooling = false,
    }.ToString();

    using var connection = new SqliteConnection(connectionString);
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                migration_id TEXT PRIMARY KEY,
                applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                description TEXT NOT NULL
            );
            """;
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();

    return new TestDatabase(root, databasePath);
  }

  private static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static void Execute(string databasePath, string sql)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static void Execute(string databasePath, string sql, string checkpointJson)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$checkpoint", checkpointJson);
    command.ExecuteNonQuery();
  }

  private static string ItemStateSnapshot(string databasePath, string jobId)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT id, state, leased_at, leased_by, lease_expires_at
            FROM job_subtask_items
            WHERE job_id = $jobId
            ORDER BY id;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    using var reader = command.ExecuteReader();
    var rows = new List<string>();
    while (reader.Read())
    {
      rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(index => reader.IsDBNull(index) ? "" : reader.GetString(index))));
    }

    return string.Join("\n", rows);
  }

  private static LeaseSnapshot ReadLeaseSnapshot(string databasePath, string jobId, string? itemId = null)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT state, leased_at, leased_by, lease_expires_at
            FROM job_subtask_items
            WHERE job_id = $jobId AND ($itemId IS NULL OR id = $itemId)
            ORDER BY id
            LIMIT 1;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$itemId", itemId ?? (object)DBNull.Value);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      throw new InvalidOperationException($"Expected lease snapshot for job: {jobId}");
    }

    return new LeaseSnapshot(
        reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3));
  }

  private static SqliteConnection OpenReadConnection(string databasePath)
  {
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWrite,
      Pooling = false,
    }.ToString();
    var connection = new SqliteConnection(connectionString);
    connection.Open();
    return connection;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  private sealed class ThrowingStageExecutor : IStageExecutor
  {
    public ThrowingStageExecutor(StageId stageId) => StageId = stageId;

    public StageId StageId { get; }

    public StageExecutionResult Execute(StageExecutionContext context) => throw new InvalidOperationException("Simulated executor exception");
  }

  private sealed class FirstItemThrowingStageExecutor : IStageExecutor
  {
    private int executionCount;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      if (Interlocked.Increment(ref executionCount) == 1)
      {
        throw new InvalidOperationException("Simulated corrupt item");
      }

      return new StageExecutionResult(
          Success: true,
          OutputFields: new Dictionary<string, string>
          {
            [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
          });
    }
  }

  private sealed class WritingStageExecutor : IStageExecutor
  {
    private readonly string databasePath;

    public WritingStageExecutor(string databasePath) => this.databasePath = databasePath;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      using var connection = OpenReadConnection(databasePath);
      using var command = connection.CreateCommand();
      command.CommandText = "INSERT INTO executor_write_observations (item_id) VALUES ($itemId);";
      command.Parameters.AddWithValue("$itemId", context.ItemId);
      command.ExecuteNonQuery();

      return new StageExecutionResult(
          Success: true,
          OutputFields: new Dictionary<string, string>
          {
            [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
          });
    }
  }

  private sealed class SuccessfulBlockedStageExecutor : IStageExecutor
  {
    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context) => new(
        Success: true,
        BlockedReason: "Success with missing input");
  }

  private sealed class DeterministicFailureStageExecutor : IStageExecutor
  {
    private int executionCount;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      var count = Interlocked.Increment(ref executionCount);
      if (count % 3 == 1)
      {
        return new StageExecutionResult(
            Success: false,
            ErrorMessage: "Library intake failed for test item",
            ErrorStack: "DeterministicFailureStageExecutor.Execute");
      }

      return CompletedLibraryItem(context);
    }
  }

  /// <summary>A reading stage whose model is missing (every item blocked), or a stage that scores every item.</summary>
  private sealed class OptionalReadingStageExecutor(StageId stageId) : IStageExecutor
  {
    public static readonly StageId ReadStageId = new("read_extra");
    public static readonly StageId ScoreStageId = new("score_extra");
    public static readonly FieldName ReadingField = new("extra_reading");

    private int executed;

    public int Executed => Volatile.Read(ref executed);

    public StageId StageId => stageId;

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      Interlocked.Increment(ref executed);
      return stageId == ReadStageId
          ? new StageExecutionResult(Success: false, BlockedReason: "The extra model is not installed")
          : new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["extra_score"] = "1" });
    }
  }

  private sealed class DeterministicBlockedStageExecutor : IStageExecutor
  {
    private readonly string blockedReason;
    private int executionCount;

    public DeterministicBlockedStageExecutor(string blockedReason) => this.blockedReason = blockedReason;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      var count = Interlocked.Increment(ref executionCount);
      if (count % 3 == 1)
      {
        return new StageExecutionResult(
            Success: false,
            BlockedReason: blockedReason);
      }

      return CompletedLibraryItem(context);
    }
  }

  private sealed class DeterministicWarningStageExecutor : IStageExecutor
  {
    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context) => new(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
        },
        Warnings: new[]
        {
                new StageExecutionWarning("library_intake_warning", "Library intake warning"),
        });
  }

  private sealed class RepeatedWarningStageExecutor : IStageExecutor
  {
    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context) => new(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
        },
        Warnings: new[]
        {
                new StageExecutionWarning("repeated_warning", "Repeated warning"),
        });
  }

  private static StageExecutionResult CompletedLibraryItem(StageExecutionContext context) => new(
      Success: true,
      OutputFields: new Dictionary<string, string>
      {
        [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
      });

  private sealed class BlockingStageExecutor : IStageExecutor
  {
    private readonly ManualResetEventSlim entered = new();
    private readonly ManualResetEventSlim release = new();
    private readonly Action? onExecute;
    private int executeCount;

    public BlockingStageExecutor(Action? onExecute = null) => this.onExecute = onExecute;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public int ExecuteCount => Volatile.Read(ref executeCount);

    public bool WaitForEntered(TimeSpan timeout) => entered.Wait(timeout);

    public void Release() => release.Set();

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      Interlocked.Increment(ref executeCount);
      onExecute?.Invoke();
      entered.Set();
      if (!release.Wait(TestWait.Limit))
      {
        throw new TimeoutException("Blocking test executor was not released.");
      }

      return new StageExecutionResult(
          Success: true,
          OutputFields: new Dictionary<string, string>
          {
            [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
          });
    }
  }

  private sealed class WrongFieldStageExecutor : IStageExecutor
  {
    private readonly string fieldName;

    public WrongFieldStageExecutor(StageId stageId, string fieldName)
    {
      StageId = stageId;
      this.fieldName = fieldName;
    }

    public StageId StageId { get; }

    public StageExecutionResult Execute(StageExecutionContext context) => new(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [fieldName] = $"wrong_output_{context.ItemId}",
        });
  }

  private sealed class FirstItemThenBlockingStageExecutor : IStageExecutor
  {
    private readonly ManualResetEventSlim secondItemEntered = new();
    private readonly ManualResetEventSlim releaseSecondItem = new();
    private int executionCount;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public bool WaitForBlockedSecondItem(TimeSpan timeout) => secondItemEntered.Wait(timeout);

    public void ReleaseSecondItem() => releaseSecondItem.Set();

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      var count = Interlocked.Increment(ref executionCount);
      if (count == 2)
      {
        secondItemEntered.Set();
        if (!releaseSecondItem.Wait(TestWait.Limit))
        {
          throw new TimeoutException("Second streaming test item was not released.");
        }
      }

      return new StageExecutionResult(
          Success: true,
          OutputFields: new Dictionary<string, string>
          {
            [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
          });
    }
  }

  private sealed class SignalingDependentStageExecutor : IStageExecutor
  {
    private readonly ManualResetEventSlim executed = new();
    private readonly ReferenceMetadataStageExecutor inner = new();

    public StageId StageId => PipelineReferenceStages.MetadataProjectionStageId;

    public bool WaitForExecution(TimeSpan timeout) => executed.Wait(timeout);

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      executed.Set();
      return inner.Execute(context);
    }
  }

  private sealed class StaleThenFreshStageExecutor : IStageExecutor
  {
    private readonly ManualResetEventSlim firstEntered = new();
    private readonly ManualResetEventSlim releaseFirst = new();
    private int executeCount;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public int ExecuteCount => Volatile.Read(ref executeCount);

    public bool WaitForFirstEntered(TimeSpan timeout) => firstEntered.Wait(timeout);

    public void ReleaseFirst() => releaseFirst.Set();

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      if (Interlocked.Increment(ref executeCount) == 1)
      {
        firstEntered.Set();
        if (!releaseFirst.Wait(TestWait.Limit))
        {
          throw new TimeoutException("The first execution was not released.");
        }

        return Output(context, "stale_output");
      }

      return Output(context, "fresh_output");
    }

    private static StageExecutionResult Output(StageExecutionContext context, string prefix) => new(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.LibraryItemField.Value] = $"{prefix}_{context.ItemId}",
        });
  }

  private sealed class RateLimitedOnceStageExecutor : IStageExecutor
  {
    private readonly TimeSpan retryAfter;
    private int executionCount;

    public RateLimitedOnceStageExecutor(TimeSpan retryAfter) => this.retryAfter = retryAfter;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      if (Interlocked.Increment(ref executionCount) == 1)
      {
        return new StageExecutionResult(
            Success: false,
            ProviderRateLimit: new StageProviderRateLimit(new StageId("echo_provider"), retryAfter));
      }

      return new StageExecutionResult(
          Success: true,
          OutputFields: new Dictionary<string, string>
          {
            [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
          });
    }
  }

  private sealed class StubResourceProbe : IPipelineResourceProbe
  {
    private readonly PipelineResourceSnapshot snapshot;

    public StubResourceProbe(PipelineResourceSnapshot snapshot) => this.snapshot = snapshot;

    public PipelineResourceSnapshot Capture(string diskMonitorPath) => snapshot;
  }

  private sealed class MutableResourceProbe : IPipelineResourceProbe
  {
    private PipelineResourceSnapshot snapshot;

    public MutableResourceProbe(PipelineResourceSnapshot initial) => snapshot = initial;

    public void Set(PipelineResourceSnapshot next) => Volatile.Write(ref snapshot, next);

    public PipelineResourceSnapshot Capture(string diskMonitorPath) => Volatile.Read(ref snapshot);
  }

  private sealed class FixedHardwareFactsProvider : IPipelineHardwareFactsProvider
  {
    private readonly PipelineHardwareFacts facts;

    public FixedHardwareFactsProvider(PipelineHardwareFacts facts) => this.facts = facts;

    public PipelineHardwareFacts Detect() => facts;
  }

  private sealed class BarrierIntakeExecutor : IStageExecutor
  {
    private readonly object gate = new();
    private readonly Dictionary<string, int> activeByJob = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> executedByJob = new(StringComparer.Ordinal);
    private readonly Queue<ManualResetEventSlim> waiters = new();
    private bool releaseAll;

    public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

    public int ActiveCountFor(string jobId)
    {
      lock (gate)
      {
        return activeByJob.GetValueOrDefault(jobId);
      }
    }

    public IReadOnlyList<string> ExecutedItemIdsFor(string jobId)
    {
      lock (gate)
      {
        return executedByJob.TryGetValue(jobId, out var ids) ? ids.ToArray() : Array.Empty<string>();
      }
    }

    public void ReleaseBatch(int count)
    {
      lock (gate)
      {
        for (var i = 0; i < count && waiters.Count > 0; i++)
        {
          waiters.Dequeue().Set();
        }
      }
    }

    public void ReleaseAll()
    {
      lock (gate)
      {
        releaseAll = true;
        while (waiters.Count > 0)
        {
          waiters.Dequeue().Set();
        }
      }
    }

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      ManualResetEventSlim? signal = null;
      lock (gate)
      {
        activeByJob[context.JobId] = activeByJob.GetValueOrDefault(context.JobId) + 1;
        if (!executedByJob.TryGetValue(context.JobId, out var list))
        {
          list = new List<string>();
          executedByJob[context.JobId] = list;
        }

        list.Add(context.ItemId);
        if (!releaseAll)
        {
          signal = new ManualResetEventSlim(false);
          waiters.Enqueue(signal);
        }
      }

      try
      {
        if (signal is not null && !signal.Wait(TestWait.Limit, context.CancellationToken))
        {
          throw new TimeoutException("BarrierIntakeExecutor was not released.");
        }
      }
      finally
      {
        signal?.Dispose();
        lock (gate)
        {
          activeByJob[context.JobId] = Math.Max(0, activeByJob.GetValueOrDefault(context.JobId) - 1);
        }
      }

      return new StageExecutionResult(
          Success: true,
          OutputFields: new Dictionary<string, string>
          {
            [PipelineReferenceStages.LibraryItemField.Value] = $"library_item_{context.ItemId}",
          });
    }
  }

  private static void RequireSchedulerError(Action action, PipelineErrorCode expectedCode, string message)
  {
    try
    {
      action();
    }
    catch (PipelineSchedulerException ex) when (ex.Code == expectedCode)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private sealed record LeaseSnapshot(string State, string? LeasedAt, string? LeasedBy, string? LeaseExpiresAt);

  private sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root);
  }
}
