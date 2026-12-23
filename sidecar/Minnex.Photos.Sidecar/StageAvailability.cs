using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

public sealed record StageAvailabilityStatus(bool Available, string? Reason)
{
  public static StageAvailabilityStatus AvailableStatus { get; } = new(true, null);
}

public interface IStageAvailabilityProvider
{
  StageAvailabilityStatus GetAvailability(StageId stageId);
}

public static class MetadataExtractionStageAvailability
{
  public static string? DescribeUnavailability(MetadataToolAdapterSet adapters)
  {
    ArgumentNullException.ThrowIfNull(adapters);
    var missing = new List<string>();
    var imageAvailability = adapters.ImageAdapter.ProbeAvailability();
    if (!imageAvailability.Available)
    {
      missing.Add(imageAvailability.Error ?? $"{adapters.ImageAdapter.AdapterName} is not available.");
    }

    var videoAvailability = adapters.VideoAdapter.ProbeAvailability();
    if (!videoAvailability.Available)
    {
      missing.Add(videoAvailability.Error ?? $"{adapters.VideoAdapter.AdapterName} is not available.");
    }

    if (missing.Count == 0)
    {
      return null;
    }

    return "Extract Metadata is unavailable: "
            + string.Join(" ", missing)
            + " Imports without the Extract Metadata module, such as Discovery-only imports, can still run.";
  }
}

/// <summary>
/// Reports runtime availability for registered stages. Metadata tool probes run
/// lazily and are cached for the process lifetime. In-process stages are
/// available whenever their production executors are registered.
/// </summary>
public sealed class PipelineStageAvailabilityProvider : IStageAvailabilityProvider
{
  private static readonly StageAvailabilityStatus FingerprintUnavailable = new(
          false,
          "Fingerprint processing is unavailable in this runtime.");
  private static readonly StageAvailabilityStatus GenerateThumbnailsUnavailable = new(
          false,
          "Generate Thumbnails processing is unavailable in this runtime.");
  private readonly Lazy<StageAvailabilityStatus> metadataExtractionStatus;
  private static readonly HashSet<StageId> ModelStageIds = new()
  {
    AiStages.EmbedImageStageId,
    AiStages.ReadImageStageId,
    AiStages.DetectSensitivityStageId,
    FaceStageContracts.DetectFacesStageId,
    FaceStageContracts.ReadFacesStageId,
    PetStageContracts.DetectPetsStageId,
    CopyDescriptorStageContracts.StoreCopyDescriptorsStageId,
    AiStages.ReadTextStageId,
  };

  private readonly Lazy<StageAvailabilityStatus> modelRuntimeStatus;
  private readonly IStageExecutorRegistry? executorRegistry;

  /// <param name="modelRuntime">
  /// The ONNX Runtime library status for the model stages; by default the one of this process.
  /// </param>
  public PipelineStageAvailabilityProvider(
          Func<ExternalToolSlotSource, MetadataToolAdapterSet> toolAdapterFactory,
          IStageExecutorRegistry? executorRegistry = null,
          Func<ModelRuntimeLibraryStatus?>? modelRuntime = null)
  {
    ArgumentNullException.ThrowIfNull(toolAdapterFactory);
    this.executorRegistry = executorRegistry;
    var library = modelRuntime ?? (() => ModelRuntimeLibrary.Status);
    modelRuntimeStatus = new Lazy<StageAvailabilityStatus>(() => library() is { Available: false } status
        ? new StageAvailabilityStatus(false, status.Reason)
        : StageAvailabilityStatus.AvailableStatus);
    metadataExtractionStatus = new Lazy<StageAvailabilityStatus>(() =>
    {
      using var adapters = toolAdapterFactory(new ExternalToolSlotSource());
      var unavailability = MetadataExtractionStageAvailability.DescribeUnavailability(adapters);
      return unavailability is null ? StageAvailabilityStatus.AvailableStatus : new StageAvailabilityStatus(false, unavailability);
    });
  }

  public StageAvailabilityStatus GetAvailability(StageId stageId)
  {
    if (stageId == PipelineReferenceStages.MetadataExtractionStageId)
    {
      return metadataExtractionStatus.Value;
    }

    if (stageId == PipelineReferenceStages.FingerprintStageId)
    {
      return executorRegistry?.FindExecutor(stageId) is null
              ? FingerprintUnavailable
              : StageAvailabilityStatus.AvailableStatus;
    }

    if (stageId == PipelineReferenceStages.GenerateThumbnailsStageId)
    {
      return executorRegistry?.FindExecutor(stageId) is null
              ? GenerateThumbnailsUnavailable
              : StageAvailabilityStatus.AvailableStatus;
    }

    // The model stages, text in photos among them, need ONNX Runtime, which has no library for some platforms.
    if (ModelStageIds.Contains(stageId))
    {
      return modelRuntimeStatus.Value;
    }

    return StageAvailabilityStatus.AvailableStatus;
  }
}
