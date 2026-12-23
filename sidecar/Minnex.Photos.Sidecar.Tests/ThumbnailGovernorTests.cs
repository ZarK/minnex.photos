using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

internal static class ThumbnailGovernorTests
{
  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  public static void Run()
  {
    MemoryPressureCollapsesThumbnailWorkers();
  }

  private static void MemoryPressureCollapsesThumbnailWorkers()
  {
    var governor = new PipelineResourceGovernor(
            new PipelineResourceGovernorOptions(MemoryPressureThreshold: 0.70),
            new FixedResourceProbe(800, 1000, diskFreeBytes: 10_000_000_000));
    var decision = governor.EvaluateItem(
            new PipelineResourceContext(
                    "job_thumbnails",
                    "subtask_thumbs",
                    PipelineReferenceStages.GenerateThumbnailsStageId,
                    PipelineExecutionClass.StreamingItemWorker,
                    JsonDocument.Parse("{}").RootElement,
                    DateTimeOffset.UtcNow),
            configuredItemWorkerCap: 4);
    Require(decision.CanProceed && decision.ItemWorkerCap == 1, "Memory pressure must collapse thumbnail workers to one.");
    Require(decision.Warnings.Any(warning => warning.WarningType == "memory_pressure"), "Memory pressure must record a warning.");
  }

  private sealed class FixedResourceProbe : IPipelineResourceProbe
  {
    private readonly long memoryLoad;
    private readonly long totalMemory;
    private readonly long diskFreeBytes;

    public FixedResourceProbe(long memoryLoad, long totalMemory, long diskFreeBytes)
    {
      this.memoryLoad = memoryLoad;
      this.totalMemory = totalMemory;
      this.diskFreeBytes = diskFreeBytes;
    }

    public PipelineResourceSnapshot Capture(string diskMonitorPath) =>
            new(memoryLoad, totalMemory, diskFreeBytes);
  }
}
