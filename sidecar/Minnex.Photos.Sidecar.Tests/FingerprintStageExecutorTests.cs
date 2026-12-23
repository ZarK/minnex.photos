using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class FingerprintStageExecutorTests
{
  private static readonly TimeSpan EngineWaitTimeout = TestWait.Limit;

  public static void Run()
  {
    PersistsHashesAndOutputFieldsFromTheSourcePath();
    FailsOnlyTheItemWhoseSourceChanged();
    SecondRunReadsNothing();
    PersistsRealCorpusAndDuplicateIdentityWhileOpenFailuresContinue();
    PersistsMidStreamReadFailuresAsPartialItems();
    AChangedVersionGetsAFingerprintOfItsOwn();
    AFailedReadOfAChangedVersionKeepsEveryFingerprint();
    CancellingBeforeTheFirstReadPreservesPriorIdentity();
    LanesClaimUpToSixteenFilesAndCommitThemTogether();
    SourceLeaseKeepsTheStoredFingerprintConsistentWhenTheSourceIsReplaced();
    ReadsConfiguredChunkSizeFromJobParameters();
    RunsThroughTheEngineAfterDiscovery();
    FingerprintAndItemStateRollBackTogether();
    EngineRemainsBoundedAtTenThousandItems();
  }

  private static void PersistsRealCorpusAndDuplicateIdentityWhileOpenFailuresContinue()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var repoRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var negativeRoot = Path.Combine(repoRoot, "testdata", "corpora", "negative", "photos", "minnex_fixtures", "negative");
    var retrievalPath = Path.Combine(repoRoot, "testdata", "corpora", "retrieval", "photos", "inria_holidays", "holidays", "100000.jpg");
    if (!File.Exists(retrievalPath))
    {
      TestGroups.Skip("FingerprintStageExecutorTests: retrieval corpus", "the test media testdata/corpora/retrieval (see scripts/testdata/setup-testdata.py)");
      return;
    }
    var duplicatePath = Path.Combine(database.Root, "retrieval_100000_copy.jpg");
    File.Copy(retrievalPath, duplicatePath);
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_corpus");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root,
            ("negative", Path.Combine(negativeRoot, "truncated.jpg")),
            ("retrieval", retrievalPath),
            ("duplicate", duplicatePath),
            ("empty", Path.Combine(negativeRoot, "zero_byte.jpg")),
            ("missing", Path.Combine(database.Root, "deleted-before-read.jpg")));

    var results = RunBatch(new FingerprintStageExecutor(database.Path), database.Path, job, files);

    Require(results.Count(result => result.Result.Success) == 4, "Readable corpus items should complete independently of the missing source.");
    Require(!results.Single(result => result.ItemId == $"item_{files[4].DiscoveredFileId}").Result.Success, "A source deleted before its read should fail only its own item.");
    var repository = new FingerprintRepository(database.Path);
    var negative = repository.FindByRevisionId(files[0].RevisionId)!;
    Require(negative.ContentHashHex == FingerprintRepositoryTestSupport.NegativeContentHashHex && negative.HashStatus == FingerprintHashStatus.Complete, "A truncated but readable file should keep its complete byte identity.");
    var retrieval = repository.FindByRevisionId(files[1].RevisionId)!;
    var duplicate = repository.FindByRevisionId(files[2].RevisionId)!;
    Require(retrieval.RevisionId != duplicate.RevisionId, "Files with the same bytes should keep separate fingerprint rows.");
    Require(retrieval.ContentHash.SequenceEqual(duplicate.ContentHash) && retrieval.FastHash == duplicate.FastHash, "Files with the same bytes should share their hashes.");
    var empty = repository.FindByRevisionId(files[3].RevisionId)!;
    Require(empty.ContentHashHex == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" && empty.BytesHashed == 0, "A zero-byte file should store the canonical empty SHA-256 with zero bytes hashed.");
    Require(repository.FindByRevisionId(files[4].RevisionId) is null, "A failed open must not store a fingerprint.");
  }

  private static void PersistsMidStreamReadFailuresAsPartialItems()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_partial");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("partial", Path.Combine(database.Root, "network-interrupted.bin")));
    var bytes = Enumerable.Range(0, 100).Select(value => (byte)value).ToArray();
    var executor = new FingerprintStageExecutor(database.Path, new ContentHashOptions(64), new DelegateStreamFactory(_ => new FailAfterReadStream(bytes, 37)));

    var result = RunBatch(executor, database.Path, job, files).Single().Result;

    Require(result.Success && result.OutputFields![PipelineReferenceStages.HashStatusField.Value] == "partial", "A read that fails part-way should complete the item with hash_status partial.");
    Require(result.Warnings?.Single().WarningType == "partial_hash", "A partial hash should carry one partial_hash warning.");
    var stored = new FingerprintRepository(database.Path).FindByRevisionId(files[0].RevisionId)!;
    Require(stored.HashStatus == FingerprintHashStatus.Partial && stored.BytesHashed == 37, "The partial fingerprint should keep the length of the readable prefix.");
  }

  /// <summary>
  /// An edit in place is a pending revision of the same file copy. Its fingerprint is a row of its
  /// own, and the earlier revision keeps its fingerprint.
  /// </summary>
  private static void AChangedVersionGetsAFingerprintOfItsOwn()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var path = Path.Combine(database.Root, "mutable.bin");
    File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_changed_version");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("mutable", path));
    var executor = new FingerprintStageExecutor(database.Path);
    var repository = new FingerprintRepository(database.Path);

    Require(RunBatch(executor, database.Path, job, files).Single().Result.Success, "The first run should complete.");
    var first = repository.FindByRevisionId(files[0].RevisionId)!;
    File.WriteAllBytes(path, new byte[] { 1, 2, 3, 5 });
    var changed = LibraryTestRecords.AddPendingRevision(database.Path, $"{job.JobId}_rescan", files[0].FileCopyId, "mutable_v2", 4, DateTimeOffset.Parse("2026-01-02T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));
    Require(RunBatch(executor, database.Path, job, new[] { changed }).Single().Result.Success, "The changed version should complete.");
    var second = repository.FindByRevisionId(changed.RevisionId)!;

    Require(!first.ContentHash.SequenceEqual(second.ContentHash) && first.FastHash != second.FastHash, "Changed bytes should get their own hashes.");
    Require(repository.FindByRevisionId(files[0].RevisionId)!.ContentHash.SequenceEqual(first.ContentHash), "The earlier revision should keep its fingerprint.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 2, "Each revision should keep one fingerprint row.");
    Require(Scalar<string>(database.Path, $"SELECT state || ':' || (bytes_checked_at IS NOT NULL) FROM file_copy_revisions WHERE id = '{changed.RevisionId}';") == "pending:1", "The changed version should pass its byte checks and wait for its picture checks.");
  }

  /// <summary>A read that fails never deletes a fingerprint and never damages a revision.</summary>
  private static void AFailedReadOfAChangedVersionKeepsEveryFingerprint()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var path = Path.Combine(database.Root, "stale.bin");
    File.WriteAllBytes(path, new byte[] { 10, 20, 30, 40 });
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_stale");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("stale", path));
    var repository = new FingerprintRepository(database.Path);
    Require(RunBatch(new FingerprintStageExecutor(database.Path), database.Path, job, files).Single().Result.Success, "The first run should complete.");
    var oldHash = repository.FindByRevisionId(files[0].RevisionId)!.ContentHash;
    var changed = LibraryTestRecords.AddPendingRevision(database.Path, $"{job.JobId}_rescan", files[0].FileCopyId, "stale_v2", 4, DateTimeOffset.Parse("2026-01-02T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));

    var reread = new FingerprintStageExecutor(database.Path, streamFactory: new DelegateStreamFactory(_ => throw new IOException("source became unreadable")));
    var result = RunBatch(reread, database.Path, job, new[] { changed }).Single().Result;

    Require(!result.Success, "An unreadable file should fail the item.");
    Require(repository.FindByRevisionId(files[0].RevisionId) is { } kept && kept.ContentHash.SequenceEqual(oldHash), "A failed read must keep the earlier fingerprint.");
    Require(repository.FindByRevisionId(changed.RevisionId) is null, "A failed read stores no fingerprint for the changed version.");
    Require(Scalar<string>(database.Path, $"SELECT state FROM file_copy_revisions WHERE id = '{changed.RevisionId}';") == "pending", "A failed read must not damage the changed version.");
  }

  private static void CancellingBeforeTheFirstReadPreservesPriorIdentity()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var path = Path.Combine(database.Root, "cancelled-before-read.bin");
    File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_cancelled_before_read");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("cancelled_before_read", path));
    var repository = new FingerprintRepository(database.Path);
    Require(RunBatch(new FingerprintStageExecutor(database.Path), database.Path, job, files).Single().Result.Success, "The first run should complete.");
    var existing = repository.FindByRevisionId(files[0].RevisionId)!;
    var changed = LibraryTestRecords.AddPendingRevision(database.Path, $"{job.JobId}_rescan", files[0].FileCopyId, "cancelled_before_read_v2", 100, DateTimeOffset.Parse("2026-01-02T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));
    using var cancellation = new CancellationTokenSource();
    var executor = new FingerprintStageExecutor(
            database.Path,
            new ContentHashOptions(32),
            new DelegateStreamFactory(_ =>
            {
              cancellation.Cancel();
              return new MemoryStream(new byte[100], writable: false);
            }));

    var results = RunBatch(executor, database.Path, job, new[] { changed }, token: cancellation.Token);

    Require(results.Count == 0, "An item cancelled before its first read should get no result, so the engine releases it.");
    var preserved = repository.FindByRevisionId(files[0].RevisionId)!;
    Require(preserved.ContentHash.SequenceEqual(existing.ContentHash) && repository.FindByRevisionId(changed.RevisionId) is null, "Cancellation before the first read must keep the earlier fingerprint and store none.");
  }

  /// <summary>
  /// A lane claims up to sixteen files per batch. Each item gets its own result, a failed item
  /// removes only its own fingerprint, the batch's writes commit together, and a write that fails,
  /// such as for a file a rescan removed during the batch, fails only its own item.
  /// </summary>
  private static void LanesClaimUpToSixteenFilesAndCommitThemTogether()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var executor = new FingerprintStageExecutor(database.Path);
    Require(executor.LaneProfile == new StageLaneProfile(FingerprintStageExecutor.FilesPerBatch, int.MaxValue) && FingerprintStageExecutor.FilesPerBatch == 16, "Fingerprint lanes must claim at most sixteen files per batch with no stage limit on lanes.");

    var job = CreateJob(database.Path, database.Root, "job_fingerprint_batch");
    var sources = Enumerable.Range(0, FingerprintStageExecutor.FilesPerBatch)
            .Select(index =>
            {
              var path = Path.Combine(database.Root, $"batch-{index}.bin");
              File.WriteAllBytes(path, new[] { (byte)index, (byte)(index + 1) });
              return ($"batch_{index}", path);
            })
            .ToArray();
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, sources);
    File.Delete(sources[3].path);
    FingerprintRepositoryTestSupport.Execute(database.Path, $"""
            CREATE TRIGGER reject_batch_5_fingerprint
            BEFORE INSERT ON fingerprints
            WHEN NEW.revision_id = '{files[5].RevisionId}'
            BEGIN
              SELECT RAISE(ABORT, 'The revision was removed.');
            END;
            """);

    var results = RunBatch(executor, database.Path, job, files);

    Require(results.Select(result => result.ItemId).SequenceEqual(files.Select(file => $"item_{file.DiscoveredFileId}")), "Every item of the batch must get its own result in item order.");
    var batchSize = FingerprintStageExecutor.FilesPerBatch;
    Require(
            results.Count(result => result.Result.Success) == batchSize - 2
                    && !results[3].Result.Success
                    && results[5].Result.ErrorMessage is { } persistenceError
                    && persistenceError.StartsWith("Result persistence failed: ", StringComparison.Ordinal)
                    && persistenceError.Contains("The revision was removed.", StringComparison.Ordinal),
            $"Only the item whose file is gone and the item whose write fails may fail; got '{results[5].Result.ErrorMessage}'.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == batchSize - 2, "The other items' writes must commit.");
    var repository = new FingerprintRepository(database.Path);
    Require(repository.FindByRevisionId(files[3].RevisionId) is null && repository.FindByRevisionId(files[5].RevisionId) is null, "The failed items must store no fingerprint.");
  }

  /// <summary>
  /// A decoder that tries to swap the source for other bytes and back during decode. The lease
  /// blocks the swap where sharing is enforced; elsewhere the stored fingerprint must still
  /// describe the bytes that were hashed, or the item fails.
  /// </summary>
  private static void SourceLeaseKeepsTheStoredFingerprintConsistentWhenTheSourceIsReplaced()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var original = new byte[] { 1, 2, 3, 4 };
    var path = Path.Combine(database.Root, "changing-source.jpg");
    File.WriteAllBytes(path, original);
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_source_changed");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("source_changed", path));
    var attack = new SwapAttackStreamFactory(path);

    var result = RunBatch(new FingerprintStageExecutor(database.Path, streamFactory: attack), database.Path, job, files).Single().Result;

    var stored = new FingerprintRepository(database.Path).FindByRevisionId(files[0].RevisionId);
    Require(attack.WriteBlocked || attack.SwapCompleted, "The reader should have tried to replace the source.");
    Require(File.ReadAllBytes(path).SequenceEqual(original), "The source bytes should be the original bytes afterwards.");
    if (attack.WriteBlocked)
    {
      Require(result.Success && stored?.HashStatus == FingerprintHashStatus.Complete, $"With the swap blocked, the item should complete. error={result.ErrorMessage}");
    }

    Require(
            result.Success
                    ? stored is not null && stored.ContentHash.SequenceEqual(SHA256.HashData(original))
                    : stored is null,
            "A stored fingerprint must describe the hashed bytes, and a failed item must store none.");
  }

  private static void ReadsConfiguredChunkSizeFromJobParameters()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_configured");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("configured", Path.Combine(database.Root, "configured.bin")), ("fallback", Path.Combine(database.Root, "fallback.bin")));
    using var parameters = JsonDocument.Parse("{\"fingerprint\":{\"chunkSize\":7}}");
    var configured = new TrackingStream(new byte[29]);
    var fallback = new TrackingStream(new byte[29]);

    var configuredResult = RunBatch(new FingerprintStageExecutor(database.Path, new ContentHashOptions(13), new DelegateStreamFactory(_ => configured)), database.Path, job, files.Take(1).ToArray(), parameters.RootElement.Clone()).Single().Result;
    var fallbackResult = RunBatch(new FingerprintStageExecutor(database.Path, new ContentHashOptions(13), new DelegateStreamFactory(_ => fallback)), database.Path, job, files.Skip(1).ToArray()).Single().Result;

    Require(configuredResult.Success && fallbackResult.Success, "Both runs should complete.");
    Require(configured.MaximumReadRequest == 7, $"The job's fingerprint.chunkSize should set the read size; got {configured.MaximumReadRequest}.");
    Require(fallback.MaximumReadRequest == 13, $"Without fingerprint.chunkSize the executor's chunk size should apply; got {fallback.MaximumReadRequest}.");
  }

  private static void RunsThroughTheEngineAfterDiscovery()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var mediaRoot = Directory.CreateDirectory(Path.Combine(database.Root, "engine-media")).FullName;
    File.WriteAllBytes(Path.Combine(mediaRoot, "first.jpg"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(mediaRoot, "second.png"), new byte[] { 4, 5, 6 });
    var job = CreateJob(database.Path, mediaRoot, "job_fingerprint_engine");

    CreateEngine(database.Path, new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly), new FingerprintStageExecutor(database.Path)).Tick();

    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_fingerprint_engine';") == "completed", "The engine should run Discovery and Fingerprint to completion.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 2, "The engine should store one fingerprint per discovered file.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{FingerprintSubtaskId(job)}' AND state = 'completed';") == 2, "Every Fingerprint item should complete.");
  }

  private static void FingerprintAndItemStateRollBackTogether()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var mediaRoot = Directory.CreateDirectory(Path.Combine(database.Root, "rollback-media")).FullName;
    File.WriteAllBytes(Path.Combine(mediaRoot, "kept.jpg"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(mediaRoot, "rollback.jpg"), new byte[] { 1, 3, 3, 7 });
    var job = CreateJob(database.Path, mediaRoot, "job_fingerprint_rollback");
    FingerprintRepositoryTestSupport.Execute(database.Path, $"""
            CREATE TRIGGER reject_fingerprint_item
            BEFORE UPDATE OF state ON job_subtask_items
            WHEN NEW.subtask_id = '{FingerprintSubtaskId(job)}' AND NEW.state = 'completed'
              AND NEW.discovered_file_id = (SELECT id FROM discovered_files WHERE relative_path LIKE '%rollback.jpg')
            BEGIN
              SELECT RAISE(ABORT, 'simulated item persistence failure');
            END;
            """);

    var reported = new List<Exception>();
    new PipelineSchedulerService(
            database.Path,
            new PipelineSchedulerOptions(8, LaneBudget: 8),
            loopErrorHandler: exception =>
            {
              lock (reported)
              {
                reported.Add(exception);
              }
            },
            executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[]
            {
              new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly),
              new FingerprintStageExecutor(database.Path),
            })).Tick();

    Require(reported.Count == 1 && reported[0].Message.Contains("simulated item persistence failure", StringComparison.Ordinal), $"The engine should report the one rejected write; reported {reported.Count}.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints AS f JOIN discovered_files AS d ON d.revision_id = f.revision_id WHERE d.relative_path LIKE '%rollback.jpg';") == 0, "The fingerprint must roll back with the item state that could not be stored.");
    var rolledBackItem = Scalar<string>(database.Path, $"SELECT item.state || ':' || COALESCE(item.error_message, '') FROM job_subtask_items AS item JOIN discovered_files AS d ON d.id = item.discovered_file_id WHERE item.subtask_id = '{FingerprintSubtaskId(job)}' AND d.relative_path LIKE '%rollback.jpg';");
    Require(rolledBackItem.StartsWith("failed:", StringComparison.Ordinal) && rolledBackItem.Contains("simulated item persistence failure", StringComparison.Ordinal), $"The item whose state could not be stored should fail with the persistence error; got {rolledBackItem}.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints AS f JOIN discovered_files AS d ON d.revision_id = f.revision_id WHERE d.relative_path LIKE '%kept.jpg';") == 1, "The other item should keep its fingerprint.");
  }

  /// <summary>
  /// 10k items through the engine and a rerun finish in bounded time; the rerun reads no file and
  /// keeps every fingerprint, and a cancel stops a second 10k job promptly.
  /// </summary>
  private static void EngineRemainsBoundedAtTenThousandItems()
  {
    const int itemCount = 10_000;
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var bytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_10k");
    var opens = 0;
    var fingerprint = new FingerprintStageExecutor(
            database.Path,
            new ContentHashOptions(16),
            new DelegateStreamFactory(_ =>
            {
              Interlocked.Increment(ref opens);
              return new MemoryStream(bytes, writable: false);
            }));
    var engine = CreateEngine(database.Path, new SyntheticDiscovery(database.Root, itemCount, bytes.Length), fingerprint);

    var stopwatch = Stopwatch.StartNew();
    engine.Tick();
    stopwatch.Stop();

    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_fingerprint_10k';") == "completed", "A 10k job should complete.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{FingerprintSubtaskId(job)}' AND state = 'completed';") == itemCount, "Every Fingerprint item of the 10k job should complete.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == itemCount, "The 10k job should store one fingerprint per file.");
    Require(stopwatch.Elapsed < TimeSpan.FromSeconds(120), $"A 10k job must finish in bounded time; took {stopwatch.Elapsed}.");
    var hashedAt = Scalar<string>(database.Path, "SELECT hashed_at FROM fingerprints WHERE revision_id = 'file_copy_revision_job_fingerprint_10k_05000';");
    var opensBeforeRerun = Volatile.Read(ref opens);

    var rerunItems = new ImportDiscoveryRepository(database.Path).ListDiscoveredFiles(job.JobId);
    stopwatch.Restart();
    var rerun = RunBatch(fingerprint, database.Path, job, rerunItems);
    stopwatch.Stop();
    Require(rerun.Count == itemCount && rerun.All(result => result.Result.Success), "A rerun of the 10k items should complete every item.");
    Require(Volatile.Read(ref opens) == opensBeforeRerun, "A rerun should read no file whose revision has its fingerprint.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == itemCount, "A rerun should keep one fingerprint per file.");
    Require(Scalar<string>(database.Path, "SELECT hashed_at FROM fingerprints WHERE revision_id = 'file_copy_revision_job_fingerprint_10k_05000';") == hashedAt, "A rerun should keep the fingerprints as they were.");
    Require(stopwatch.Elapsed < TimeSpan.FromSeconds(120), $"A 10k rerun must finish in bounded time; took {stopwatch.Elapsed}.");

    var cancelJob = CreateJob(database.Path, database.Root, "job_fingerprint_10k_cancel");
    var opened = 0;
    using var manyOpened = new ManualResetEventSlim();
    using var cancelRequested = new ManualResetEventSlim();
    var cancelEngine = CreateEngine(
            database.Path,
            new SyntheticDiscovery(database.Root, itemCount, bytes.Length),
            new FingerprintStageExecutor(
                    database.Path,
                    new ContentHashOptions(16),
                    new DelegateStreamFactory(_ =>
                    {
                      // From the 200th open on, every lane holds its open until the cancel is in.
                      var open = Interlocked.Increment(ref opened);
                      if (open == 200)
                      {
                        manyOpened.Set();
                      }

                      if (open >= 200)
                      {
                        cancelRequested.Wait(EngineWaitTimeout);
                      }

                      return new MemoryStream(bytes, writable: false);
                    })));
    var tick = Task.Run(() => cancelEngine.Tick());
    Require(manyOpened.Wait(EngineWaitTimeout), "The cancel job should start fingerprinting.");
    cancelEngine.CancelJob(cancelJob.JobId);
    cancelRequested.Set();
    Require(tick.Wait(EngineWaitTimeout), "The engine should stop the cancelled job promptly.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_fingerprint_10k_cancel';") == "cancelled", "The cancelled job should end cancelled.");
    Require(Volatile.Read(ref opened) < 300, $"After the cancel no lane should open another file; opened {Volatile.Read(ref opened)}.");
  }

  private static PipelineSchedulerService CreateEngine(string databasePath, params IPipelineStageExecutor[] executors) =>
          new(databasePath, new PipelineSchedulerOptions(8, LaneBudget: 8), executorRegistry: new StageExecutorRegistry(executors));

  private static string FingerprintSubtaskId(CreatedPipelineJob job) =>
          job.Subtasks.Single(subtask => subtask.StageId == PipelineReferenceStages.FingerprintStageId).SubtaskId;

  /// <summary>
  /// A discovery generator that emits synthetic new files of the job's source folder in batches,
  /// keyed {jobId}_00000 and up. The files do not exist on disk.
  /// </summary>
  private sealed class SyntheticDiscovery(string sourceRoot, int count, long fileSize) : IItemSourceExecutor
  {
    public StageId StageId => PipelineReferenceStages.DiscoveryStageId;

    public void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken)
    {
      for (var start = 0; start < count; start += 256)
      {
        var batch = Enumerable.Range(start, Math.Min(256, count - start))
                .Select(index => ($"{context.JobId}_{index:D5}", $"{context.JobId}_{index:D5}.jpg", fileSize))
                .ToArray();
        sink.Emit(command => LibraryTestRecords.AddFiles(command, context.JobId, sourceRoot, batch));
      }
    }
  }

  private static void PersistsHashesAndOutputFieldsFromTheSourcePath()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var repoRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var standardPath = Path.Combine(repoRoot, "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000540502.jpg");
    var plainPath = Path.Combine(database.Root, "plain.bin");
    File.WriteAllBytes(plainPath, new byte[] { 1, 2, 3, 4 });
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_lane_happy");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("standard", standardPath), ("plain", plainPath));
    var openedPaths = new List<string>();
    var executor = new FingerprintStageExecutor(
            database.Path,
            streamFactory: new DelegateStreamFactory(path =>
            {
              openedPaths.Add(path);
              return new FileContentReadStreamFactory().OpenRead(path);
            }));

    var results = RunBatch(executor, database.Path, job, files);

    Require(results.Count == 2 && results.All(result => result.Result.Success), "Both readable items should complete.");
    Require(openedPaths.SequenceEqual(new[] { standardPath, plainPath }, StringComparer.Ordinal), "Content hashing must read the source path, not a private copy.");
    var standardFields = results[0].Result.OutputFields!;
    Require(standardFields["content_hash"] == FingerprintRepositoryTestSupport.StandardContentHashHex, "content_hash should carry the pinned SHA-256.");
    Require(standardFields["fast_hash"] == FingerprintRepositoryTestSupport.StandardFastHashSigned.ToString(System.Globalization.CultureInfo.InvariantCulture), "fast_hash should carry the pinned xxHash64.");
    Require(results.All(result => result.Result.OutputFields!.Keys.Order(StringComparer.Ordinal).SequenceEqual(new[] { "content_hash", "fast_hash", "hash_status" })), "Every item should report exactly content_hash, fast_hash and hash_status.");
    Require(results.All(result => result.Result.OutputFields!["hash_status"] == "complete"), "A fully read file should report hash_status complete, decodable or not.");
    Require(results.All(result => result.Result.Warnings is null), "Clean items should report no warnings.");

    var repository = new FingerprintRepository(database.Path);
    var standard = repository.FindByRevisionId(files[0].RevisionId)!;
    Require(standard.ContentHashHex == FingerprintRepositoryTestSupport.StandardContentHashHex && standard.FastHash == FingerprintRepositoryTestSupport.StandardFastHashSigned, "The write should persist the pinned byte identity.");
    Require(standard.HashStatus == FingerprintHashStatus.Complete && repository.FindByRevisionId(files[1].RevisionId)!.HashStatus == FingerprintHashStatus.Complete, "Both items should store a complete fingerprint.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM perceptual_hashes;") == 0, "Fingerprint must never write perceptual hashes.");
  }

  private static void FailsOnlyTheItemWhoseSourceChanged()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var changingPath = Path.Combine(database.Root, "changing.jpg");
    var stablePath = Path.Combine(database.Root, "stable.jpg");
    var grownPath = Path.Combine(database.Root, "grown.jpg");
    File.WriteAllBytes(changingPath, new byte[] { 1, 2, 3, 4 });
    File.WriteAllBytes(stablePath, new byte[] { 5, 6, 7, 8 });
    File.WriteAllBytes(grownPath, new byte[] { 9, 10 });
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_lane_changed");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("changing", changingPath), ("stable", stablePath), ("grown", grownPath));
    File.WriteAllBytes(grownPath, new byte[] { 9, 10, 11, 12, 13 });
    var executor = new FingerprintStageExecutor(
            database.Path,
            streamFactory: new DelegateStreamFactory(path =>
            {
              if (path == changingPath)
              {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
              }

              return new FileContentReadStreamFactory().OpenRead(path);
            }));

    var results = RunBatch(executor, database.Path, job, files);

    Require(results.Count == 3, "Every item should receive a result.");
    Require(!results[0].Result.Success && results[0].Result.ErrorMessage!.Contains("changed during fingerprinting", StringComparison.Ordinal), $"A source that changed during fingerprinting must fail its item: {results[0].Result.ErrorMessage}");
    Require(results[1].Result.Success && results[1].Result.Warnings is null, "An unrelated item must complete.");
    Require(results[2].Result.Success, "A file that grew after discovery should still complete.");
    Require(results[2].Result.Warnings!.Single() == new StageExecutionWarning("file_size_changed", "File size changed since discovery."), "A file that grew after discovery should carry one stable file_size_changed warning.");
    var repository = new FingerprintRepository(database.Path);
    Require(repository.FindByRevisionId(files[0].RevisionId) is null, "A failed item must not persist a fingerprint.");
    Require(repository.FindByRevisionId(files[1].RevisionId) is not null, "The unrelated item must persist its fingerprint.");
    Require(repository.FindByRevisionId(files[2].RevisionId)!.BytesHashed == 5, "The grown file should be hashed at its current length.");
  }

  /// <summary>A second run over a revision that has its fingerprint reads nothing and reports the stored hashes.</summary>
  private static void SecondRunReadsNothing()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var repoRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var standardPath = Path.Combine(repoRoot, "testdata", "corpora", "standard", "photos", "coco_2017", "val2017", "000000540502.jpg");
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_lane_rerun");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("standard", standardPath));
    var opens = 0;
    var executor = new FingerprintStageExecutor(
            database.Path,
            streamFactory: new DelegateStreamFactory(path =>
            {
              opens++;
              return new FileContentReadStreamFactory().OpenRead(path);
            }));

    var first = RunBatch(executor, database.Path, job, files);
    var hashedAt = new FingerprintRepository(database.Path).FindByRevisionId(files[0].RevisionId)!.HashedAt;
    var second = RunBatch(executor, database.Path, job, files);

    Require(first.Single().Result.Success && second.Single().Result.Success, "Both runs should complete the item.");
    Require(opens == 1, $"A second run should not read the file again; it was opened {opens} times.");
    Require(first.Single().Result.OutputFields!.SequenceEqual(second.Single().Result.OutputFields!), "A second run should report the same output fields.");
    Require(new FingerprintRepository(database.Path).FindByRevisionId(files[0].RevisionId)!.HashedAt == hashedAt, "A second run should keep the stored fingerprint.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 1, "A second run should leave one fingerprint.");
  }

  private static IReadOnlyList<StageItemResult> RunBatch(
          FingerprintStageExecutor executor,
          string databasePath,
          CreatedPipelineJob job,
          IReadOnlyList<DiscoveredFileRow> files,
          JsonElement? jobParams = null,
          CancellationToken token = default) =>
          PipelineEngineTestSupport.RunLaneBatch(
                  executor,
                  databasePath,
                  job.JobId,
                  FingerprintSubtaskId(job),
                  PipelineReferenceStages.FingerprintStageId,
                  files.Select((file, index) => new PipelineWorkItem($"item_{file.DiscoveredFileId}", index, file.DiscoveredFilePath, file.DiscoveredFileId, null)).ToArray(),
                  jobParams ?? EmptyParameters(),
                  token);

  private static CreatedPipelineJob CreateJob(string databasePath, string sourceRoot, string jobId)
  {
    var service = new PipelineJobCreationService(
            databasePath,
            PipelineReferenceStages.CreateRegistry(),
            () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
            () => jobId);
    using var parameters = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { sourceRoot } }));
    return service.Create(new PipelineJobCreationRequest(
            PipelineJobType.Import,
            "Fingerprint lane test",
            new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.FingerprintStageId },
            JobParams: parameters.RootElement.Clone()));
  }

  private static IReadOnlyList<DiscoveredFileRow> AddDiscoveredFiles(
          string databasePath,
          string jobId,
          string sourceRoot,
          params (string Id, string Path)[] files)
  {
    // Each file is recorded under its own folder, which becomes a source folder of the job.
    return files.Select(file => LibraryTestRecords.AddFile(
            databasePath,
            jobId,
            Path.GetDirectoryName(file.Path)!,
            Path.GetFileName(file.Path),
            key: file.Id,
            size: File.Exists(file.Path) ? new FileInfo(file.Path).Length : 0,
            modified: DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture))).ToArray();
  }

  private static JsonElement EmptyParameters()
  {
    using var document = JsonDocument.Parse("{}");
    return document.RootElement.Clone();
  }

  private static T Scalar<T>(string databasePath, string sql) =>
          FingerprintRepositoryTestSupport.Scalar<T>(databasePath, sql);

  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  private sealed class DelegateStreamFactory(Func<string, Stream> open) : IContentReadStreamFactory
  {
    public Stream OpenRead(string filePath) => open(filePath);
  }

  /// <summary>Returns <paramref name="successfulBytes"/> bytes, then fails every later read.</summary>
  private sealed class FailAfterReadStream(byte[] bytes, int successfulBytes) : MemoryStream(bytes, writable: false)
  {
    private bool completedSuccessfulRead;

    public override int Read(byte[] buffer, int offset, int count)
    {
      if (completedSuccessfulRead)
      {
        throw new IOException("simulated network interruption");
      }

      completedSuccessfulRead = true;
      return base.Read(buffer, offset, Math.Min(count, successfulBytes));
    }
  }

  private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
  {
    public int MaximumReadRequest { get; private set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
      MaximumReadRequest = Math.Max(MaximumReadRequest, count);
      return base.Read(buffer, offset, count);
    }
  }

  /// <summary>
  /// Tries to replace the source with other bytes and put the original back, keeping its timestamp,
  /// just before the content hash reads it.
  /// </summary>
  private sealed class SwapAttackStreamFactory(string sourcePath) : IContentReadStreamFactory
  {
    public bool WriteBlocked { get; private set; }

    public bool SwapCompleted { get; private set; }

    public Stream OpenRead(string filePath)
    {
      var originalTimestamp = File.GetLastWriteTimeUtc(sourcePath);
      var attackPath = $"{sourcePath}.{Guid.NewGuid():N}.swap";
      var restorePath = $"{sourcePath}.{Guid.NewGuid():N}.restore";
      try
      {
        File.WriteAllBytes(attackPath, new byte[] { 9, 8, 7, 6 });
        File.SetLastWriteTimeUtc(attackPath, originalTimestamp);
        File.Move(attackPath, sourcePath, overwrite: true);
        File.WriteAllBytes(restorePath, new byte[] { 1, 2, 3, 4 });
        File.SetLastWriteTimeUtc(restorePath, originalTimestamp);
        File.Move(restorePath, sourcePath, overwrite: true);
        SwapCompleted = true;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        WriteBlocked = true;
      }
      finally
      {
        File.Delete(attackPath);
        File.Delete(restorePath);
      }

      return new FileContentReadStreamFactory().OpenRead(filePath);
    }
  }
}
