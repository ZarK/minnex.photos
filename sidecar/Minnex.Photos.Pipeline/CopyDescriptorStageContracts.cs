namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stage contract for copy-detection descriptors: reads each minnex item's medium tier and stores one
/// copy-detection descriptor per photo, independent of other items.
/// </summary>
public static class CopyDescriptorStageContracts
{
  public static readonly StageId StoreCopyDescriptorsStageId = new("store_copy_descriptors");
  public static readonly FieldName CopyDescriptorField = new("copy_descriptor");
  public const int StoreCopyDescriptorsPriority = 35;

  public static StageContract CreateStoreCopyDescriptorsContract() => new(
      StoreCopyDescriptorsStageId,
      new[] { PipelineReferenceStages.ThumbnailPathField },
      new[] { CopyDescriptorField },
      Array.Empty<FieldName>(),
      new[] { CopyStageContracts.NearDuplicateDecisionField },
      PipelineExecutionClass.ModelBoundBatch,
      null,
      "Store Copy Descriptors",
      "Stores a copy-detection descriptor of each minnex item's medium tier.",
      StageCategory.Ai,
      EstimatedCostPerItem: 10,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: StoreCopyDescriptorsPriority);
}
