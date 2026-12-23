namespace Minnex.Photos.Sidecar;

using Minnex.Photos.Pipeline;

public sealed class ReferenceIntakeStageExecutor : IStageExecutor
{
  public StageId StageId => PipelineReferenceStages.LibraryIntakeStageId;

  public StageExecutionResult Execute(StageExecutionContext context)
  {
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.LibraryItemField.Value] = context.FilePath ?? context.MinnexItemId ?? context.ItemId,
        });
  }
}

public sealed class ReferenceMetadataStageExecutor : IStageExecutor
{
  public StageId StageId => PipelineReferenceStages.MetadataProjectionStageId;

  public StageExecutionResult Execute(StageExecutionContext context)
  {
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.MetadataProjectionField.Value] = context.FilePath ?? context.MinnexItemId ?? context.ItemId,
        });
  }
}

public sealed class ReferenceResolveMetadataStageExecutor : IStageExecutor
{
  public StageId StageId => PipelineReferenceStages.ResolveMetadataStageId;

  public StageExecutionResult Execute(StageExecutionContext context)
  {
    var itemReference = context.MinnexItemId ?? context.FilePath ?? context.ItemId;
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.FileCopyResolutionField.Value] = itemReference,
          [PipelineReferenceStages.MinnexItemValuesField.Value] = itemReference,
          [PipelineReferenceStages.ResolutionProvenanceField.Value] = itemReference,
          [PipelineReferenceStages.CapturedAtField.Value] = itemReference,
          [PipelineReferenceStages.LatitudeField.Value] = itemReference,
          [PipelineReferenceStages.LongitudeField.Value] = itemReference,
          [PipelineReferenceStages.CameraMakeField.Value] = itemReference,
          [PipelineReferenceStages.CameraModelField.Value] = itemReference,
          [PipelineReferenceStages.DimensionsField.Value] = itemReference,
          [PipelineReferenceStages.DisplayNameField.Value] = itemReference,
        });
  }
}

public sealed class ReferenceSimilarityStageExecutor : IStageExecutor
{
  public StageId StageId => PipelineReferenceStages.SimilaritySweepStageId;

  public StageExecutionResult Execute(StageExecutionContext context)
  {
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.SimilaritySummaryField.Value] = context.FilePath ?? context.MinnexItemId ?? context.ItemId,
        });
  }
}

public sealed class ReferencePostProcessStageExecutor : IStageExecutor
{
  public StageId StageId => PipelineReferenceStages.LibraryPostProcessStageId;

  public StageExecutionResult Execute(StageExecutionContext context)
  {
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.PostProcessSummaryField.Value] = context.FilePath ?? context.MinnexItemId ?? context.ItemId,
        });
  }
}

public sealed class ReferenceArchiveStageExecutor : IStageExecutor
{
  public StageId StageId => PipelineReferenceStages.ArchiveIndexStageId;

  public StageExecutionResult Execute(StageExecutionContext context)
  {
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>
        {
          [PipelineReferenceStages.ArchiveRecordField.Value] = context.FilePath ?? context.MinnexItemId ?? context.ItemId,
        });
  }
}
