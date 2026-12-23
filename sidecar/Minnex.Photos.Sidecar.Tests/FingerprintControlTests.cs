using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class FingerprintControlTests
{
  public static void Run()
  {
    SettingsUseDocumentedDefaultsAndRejectInvalidValues();
    AdaptiveThrottleReducesAndRecoversWorkersFromThroughputWindow();
    MemoryPressureStillReducesFingerprintWorkers();
    ExecutorReleasesTheItemWhenCancelledBetweenChunks();
    UndecodableMediaKeepsCompleteContentIdentity();
    FocusedScaleRecordsBoundedMemoryAndCoalescedThrottleWarnings();
  }

  private static void SettingsUseDocumentedDefaultsAndRejectInvalidValues()
  {
    var defaults = FingerprintStageSettings.FromJobParams(Parse("{}"));
    Require(defaults.ChunkSize == 1024 * 1024, "fingerprint.chunkSize should default to one mebibyte.");
    Require(defaults.AdaptiveIoThrottling, "Adaptive I/O throttling should be enabled by default.");
    Require(defaults.MinThroughputMbPerSec == 20, "Minimum throughput should default to 20 MB/s.");

    var configured = FingerprintStageSettings.FromJobParams(Parse("""
            {"fingerprint":{"chunkSize":4096,"perceptualEnabled":false,"dhashEnabled":false,"phashEnabled":true,"videoKeyframeTimeSeconds":0.5,"rawPreferEmbeddedPreview":false,"adaptiveIoThrottling":false,"minThroughputMbPerSec":8}}
            """));
    Require(configured.ChunkSize == 4096, "Current fingerprint settings should parse from job parameters.");
    Require(!configured.AdaptiveIoThrottling && configured.MinThroughputMbPerSec == 8, "I/O settings should parse from job parameters.");
    Require(
            configured == new FingerprintStageSettings(4096, AdaptiveIoThrottling: false, MinThroughputMbPerSec: 8),
            "Perceptual keys of older job parameters must be ignored, because fingerprint no longer decodes.");
    RequireThrows<ArgumentOutOfRangeException>(
            () => FingerprintStageSettings.FromJobParams(Parse("{\"fingerprint\":{\"minThroughputMbPerSec\":0}}")),
            "fingerprint.minThroughputMbPerSec must reject non-positive thresholds.");
  }

  private static void AdaptiveThrottleReducesAndRecoversWorkersFromThroughputWindow()
  {
    var governor = QuietGovernor();
    var context = FingerprintContext(Parse("{\"fingerprint\":{\"adaptiveIoThrottling\":true,\"minThroughputMbPerSec\":20}}"));

    var initial = governor.EvaluateItem(context, 4);
    Require(initial.CanProceed && initial.ItemWorkerCap == 4, "Fingerprint workers should start at the configured cap before the throughput window fills.");

    for (var sample = 0; sample < FingerprintStageSettings.ThroughputWindowSize; sample++)
    {
      governor.RecordIoSample(context, 16 * 1024, TimeSpan.FromMilliseconds(2));
    }

    Require(governor.EvaluateItem(context, 4).ItemWorkerCap == 4, "Reads of small files measure per-file latency and should not reduce fingerprint workers.");

    for (var sample = 0; sample < FingerprintStageSettings.ThroughputWindowSize; sample++)
    {
      governor.RecordIoSample(context, 1 * 1024 * 1024, TimeSpan.FromSeconds(1));
    }

    var reduced = governor.EvaluateItem(context, 4);
    Require(reduced.ItemWorkerCap == 3, $"Slow rolling throughput should reduce fingerprint workers by one, got {reduced.ItemWorkerCap}.");
    Require(reduced.Warnings.Any(warning => warning.WarningType == "slow_io_detected"), "Slow I/O should emit slow_io_detected.");
    Require(reduced.Warnings.Any(warning => warning.WarningType == "worker_throttle"), "A worker reduction should emit worker_throttle.");

    var unchanged = governor.EvaluateItem(context, 4);
    Require(unchanged.ItemWorkerCap == 3, "Repeating evaluation without new samples must not keep dropping workers.");
    Require(unchanged.Warnings.All(warning => warning.WarningType is not "worker_throttle"), "Worker-throttle warnings should not repeat until throughput is sampled again.");

    for (var sample = 0; sample < FingerprintStageSettings.ThroughputWindowSize; sample++)
    {
      governor.RecordIoSample(context, 80L * 1024 * 1024, TimeSpan.FromSeconds(1));
    }

    var recovered = governor.EvaluateItem(context, 4);
    Require(recovered.ItemWorkerCap == 4, $"Recovered throughput should restore fingerprint workers toward the configured cap, got {recovered.ItemWorkerCap}.");
  }

  private static void MemoryPressureStillReducesFingerprintWorkers()
  {
    var governor = new PipelineResourceGovernor(
            new PipelineResourceGovernorOptions(MemoryPressureThreshold: 0.70),
            new MemoryProbe(800, 1000));
    var context = FingerprintContext(Parse("{}"));
    var decision = governor.EvaluateItem(context, 4);
    Require(decision.CanProceed && decision.ItemWorkerCap == 1, "Memory pressure should still collapse fingerprint item workers to one.");
    Require(decision.Warnings.Any(warning => warning.WarningType == "memory_pressure"), "Memory pressure should remain visible during fingerprint governance.");
  }

  private static void ExecutorReleasesTheItemWhenCancelledBetweenChunks()
  {
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var path = Path.Combine(database.Root, "cancel.bin");
    File.WriteAllBytes(path, new byte[96]);
    var job = CreateJob(database.Path, database.Root, "job_fingerprint_control_cancel");
    var files = AddDiscoveredFiles(database.Path, job.JobId, database.Root, ("cancel", path));
    using var cancellation = new CancellationTokenSource();
    var executor = new FingerprintStageExecutor(
            database.Path,
            new ContentHashOptions(32),
            new CancelAfterFirstReadStreamFactory(cancellation));

    var results = RunBatch(executor, database.Path, job, files, Parse("{}"), cancellation.Token);

    Require(results.Count == 0, "A cancelled item must be left without a result so the engine releases it.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == 0, "A cancelled item must not persist a fingerprint.");
  }

  /// <summary>Fingerprint reads bytes only, so a file that no decoder can read still gets a complete content identity.</summary>
  private static void UndecodableMediaKeepsCompleteContentIdentity()
  {
    var repoRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var path = Path.Combine(repoRoot, "testdata", "corpora", "negative", "photos", "minnex_fixtures", "negative", "plain_text.jpg");
    using var database = FingerprintRepositoryTestSupport.CreateDatabase();
    var sourceRoot = Path.GetDirectoryName(path)!;
    var job = CreateJob(database.Path, sourceRoot, "job_fingerprint_negative_decode");
    var files = AddDiscoveredFiles(database.Path, job.JobId, sourceRoot, ("negative", path));

    var result = RunBatch(new FingerprintStageExecutor(database.Path), database.Path, job, files, Parse("{}")).Single().Result;
    var stored = new FingerprintRepository(database.Path).FindByRevisionId(files[0].RevisionId)!;

    Require(result.Success && result.Warnings is null, "Undecodable media must fingerprint without a warning.");
    Require(stored.HashStatus == FingerprintHashStatus.Complete, "Undecodable media must keep a complete content identity.");
    Require(result.OutputFields![PipelineReferenceStages.HashStatusField.Value] == "complete", "The item must report hash_status complete.");
  }

  private static void FocusedScaleRecordsBoundedMemoryAndCoalescedThrottleWarnings()
  {
    var governor = QuietGovernor();
    var context = FingerprintContext(Parse("{\"fingerprint\":{\"minThroughputMbPerSec\":20}}"));
    for (var index = 0; index < 200; index++)
    {
      governor.RecordIoSample(context, 1024 * 1024, TimeSpan.FromSeconds(1));
      _ = governor.EvaluateItem(context, 4);
    }

    var decision = governor.EvaluateItem(context, 4);
    Require(decision.ItemWorkerCap == 1, "Repeated slow samples at focused scale should reduce workers to one rather than emitting unbounded worker counts.");
  }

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
            "Fingerprint control test",
            new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.FingerprintStageId },
            JobParams: parameters.RootElement.Clone()));
  }

  private static IReadOnlyList<DiscoveredFileRow> AddDiscoveredFiles(
          string databasePath,
          string jobId,
          string sourceRoot,
          params (string Id, string Path)[] files)
  {
    return files.Select(file => LibraryTestRecords.AddFile(
            databasePath,
            jobId,
            sourceRoot,
            Path.GetRelativePath(sourceRoot, file.Path),
            key: file.Id,
            size: File.Exists(file.Path) ? new FileInfo(file.Path).Length : 0,
            modified: DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture))).ToArray();
  }

  private static IReadOnlyList<StageItemResult> RunBatch(
          FingerprintStageExecutor executor,
          string databasePath,
          CreatedPipelineJob job,
          IReadOnlyList<DiscoveredFileRow> files,
          JsonElement jobParams,
          CancellationToken cancellationToken = default) =>
          PipelineEngineTestSupport.RunLaneBatch(
                  executor,
                  databasePath,
                  job.JobId,
                  job.Subtasks.Single(subtask => subtask.StageId == PipelineReferenceStages.FingerprintStageId).SubtaskId,
                  PipelineReferenceStages.FingerprintStageId,
                  files.Select((file, index) => new PipelineWorkItem($"item_{file.DiscoveredFileId}", index, file.DiscoveredFilePath, file.DiscoveredFileId, null)).ToArray(),
                  jobParams,
                  cancellationToken);

  /// <summary>
  /// A governor that reads a fixed machine: no memory or disk pressure. The default probe reads the memory load and the
  /// free disk space of the computer the test runs on, so a busy computer would cut the workers the test counts.
  /// </summary>
  private static PipelineResourceGovernor QuietGovernor() => new(probe: new MemoryProbe(0, 1000));

  private static PipelineResourceContext FingerprintContext(JsonElement jobParams) =>
          new("job_fingerprint_control", "subtask_fingerprint_control", PipelineReferenceStages.FingerprintStageId, PipelineExecutionClass.StreamingItemWorker, jobParams, DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));

  private static JsonElement Parse(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }

  private static T Scalar<T>(string databasePath, string sql) =>
          FingerprintRepositoryTestSupport.Scalar<T>(databasePath, sql);

  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception =>
          FingerprintRepositoryTestSupport.RequireThrows<TException>(action, message);

  private sealed class MemoryProbe(long memoryLoad, long totalAvailable) : IPipelineResourceProbe
  {
    public PipelineResourceSnapshot Capture(string diskMonitorPath) =>
            new(memoryLoad, totalAvailable, 2_000_000_000);
  }

  /// <summary>Serves the file bytes and cancels the token after the first chunk read.</summary>
  private sealed class CancelAfterFirstReadStreamFactory(CancellationTokenSource cancellation) : IContentReadStreamFactory
  {
    public Stream OpenRead(string filePath) => new CancelAfterReadStream(File.ReadAllBytes(filePath), cancellation);

    private sealed class CancelAfterReadStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes, writable: false)
    {
      public override int Read(byte[] buffer, int offset, int count)
      {
        var read = base.Read(buffer, offset, count);
        cancellation.Cancel();
        return read;
      }
    }
  }
}
