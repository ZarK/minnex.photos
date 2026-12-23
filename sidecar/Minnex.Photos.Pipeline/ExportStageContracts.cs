namespace Minnex.Photos.Pipeline;

/// <summary>
/// The writing of an export: an export job holds this one stage, and each of its work items copies the files of one
/// photo to the export's target folder. No import holds it.
/// </summary>
public static class ExportStageContracts
{
  public static readonly StageId WriteExportStageId = new("write_export");

  /// <summary>How many files of the photo the work item wrote to the target folder.</summary>
  public static readonly FieldName ExportedFilesField = new("exported_files");

  public static StageContract CreateWriteExportContract() => new(
      WriteExportStageId,
      Array.Empty<FieldName>(),
      new[] { ExportedFilesField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Write Export",
      "Writes the files of each photo of an export to its target folder.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 90);
}
