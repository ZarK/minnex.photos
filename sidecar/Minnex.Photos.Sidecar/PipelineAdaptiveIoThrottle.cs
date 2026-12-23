using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Rolling per-worker read-throughput window used by the shared resource
/// governor to reduce fingerprint workers on slow storage and recover later.
/// </summary>
internal sealed class PipelineAdaptiveIoThrottle
{
  /// <summary>
  /// The smallest read that counts as a throughput sample. Reading a smaller file takes about as
  /// long as opening it, so its rate measures per-file latency, not the storage, and would cut
  /// workers on fast disks whenever small files come in a row.
  /// </summary>
  internal const long MinimumSampleBytes = 1024 * 1024;

  private readonly Queue<double> window = new();
  private int currentWorkers;
  private int samplesSinceAdjustment;
  private bool slowIoWarningEmitted;

  public int CurrentWorkers => currentWorkers;

  public void Reset(int configuredWorkers)
  {
    currentWorkers = Math.Max(1, configuredWorkers);
    window.Clear();
    samplesSinceAdjustment = 0;
    slowIoWarningEmitted = false;
  }

  public void RecordSample(long bytesRead, TimeSpan elapsed)
  {
    if (bytesRead < MinimumSampleBytes || elapsed <= TimeSpan.Zero)
    {
      return;
    }

    var megabytes = bytesRead / (1024d * 1024d);
    var seconds = Math.Max(elapsed.TotalSeconds, 0.001);
    window.Enqueue(megabytes / seconds);
    while (window.Count > FingerprintStageSettings.ThroughputWindowSize)
    {
      window.Dequeue();
    }

    samplesSinceAdjustment++;
  }

  public PipelineResourceDecision Apply(
          int configuredWorkers,
          FingerprintStageSettings settings,
          PipelineResourceDecision baseDecision)
  {
    var configuredCap = Math.Max(1, configuredWorkers);
    if (currentWorkers <= 0 || currentWorkers > configuredCap)
    {
      currentWorkers = configuredCap;
    }

    var warnings = baseDecision.Warnings.ToList();
    var average = window.Count == 0 ? (double?)null : window.Average();
    if (settings.AdaptiveIoThrottling
            && window.Count >= FingerprintStageSettings.ThroughputWindowSize
            && samplesSinceAdjustment > 0
            && average is double measured)
    {
      if (measured < settings.MinThroughputMbPerSec && currentWorkers > 1)
      {
        currentWorkers--;
        samplesSinceAdjustment = 0;
        slowIoWarningEmitted = true;
        warnings.Add(SlowIoWarning(measured, settings, currentWorkers, configuredCap));
        warnings.Add(WorkerThrottleWarning(measured, currentWorkers, configuredCap));
      }
      else if (measured < settings.MinThroughputMbPerSec && currentWorkers == 1 && !slowIoWarningEmitted)
      {
        samplesSinceAdjustment = 0;
        slowIoWarningEmitted = true;
        warnings.Add(SlowIoWarning(measured, settings, currentWorkers, configuredCap));
      }
      else if (measured > FingerprintStageSettings.RecoveryThroughputMbPerSec && currentWorkers < configuredCap)
      {
        currentWorkers++;
        samplesSinceAdjustment = 0;
        slowIoWarningEmitted = false;
      }
      else
      {
        samplesSinceAdjustment = 0;
      }
    }

    var memoryCapped = baseDecision.ItemWorkerCap is int memoryCap ? Math.Min(memoryCap, currentWorkers) : currentWorkers;
    return new PipelineResourceDecision(baseDecision.CanProceed, Math.Max(1, memoryCapped), warnings);
  }

  private static PipelineResourceWarning SlowIoWarning(
          double measuredMbPerSec,
          FingerprintStageSettings settings,
          int currentWorkers,
          int configuredCap) =>
          new(
                  "slow_io_detected",
                  "Slowed down: reading files slowly",
                  EventPriority.High,
                  new
                  {
                    resource = "disk",
                    measuredMbPerSec = RoundThroughput(measuredMbPerSec),
                    thresholdMbPerSec = settings.MinThroughputMbPerSec,
                    currentWorkers,
                    configuredWorkers = configuredCap,
                  });

  private static PipelineResourceWarning WorkerThrottleWarning(
          double measuredMbPerSec,
          int currentWorkers,
          int configuredCap) =>
          new(
                  "worker_throttle",
                  "Fingerprint workers were reduced because rolling read throughput fell below the configured threshold.",
                  EventPriority.High,
                  new
                  {
                    resource = "disk",
                    measuredMbPerSec = RoundThroughput(measuredMbPerSec),
                    currentWorkers,
                    configuredWorkers = configuredCap,
                  });

  private static double RoundThroughput(double value) =>
          Math.Round(value, 3, MidpointRounding.AwayFromZero);
}
