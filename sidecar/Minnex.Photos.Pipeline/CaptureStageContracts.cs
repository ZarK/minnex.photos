namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stages of capture details and colour: the capture profile and frame signals of each file
/// copy revision, the 1x framing of each camera model with the zoom steps it gives, and the colour
/// of each minnex item.
/// </summary>
public static class CaptureStageContracts
{
  public static readonly StageId ClassifyCaptureStageId = new("classify_capture");
  public static readonly StageId MeasureCameraFramingStageId = new("measure_camera_framing");
  public static readonly StageId AnalyzeColorStageId = new("analyze_color");
  public static readonly FieldName CaptureProfileField = new("capture_profile");
  public static readonly FieldName FrameSignalsField = new("frame_signals");
  public static readonly FieldName CameraFramingField = new("camera_framing");
  public static readonly FieldName ZoomStepField = new("zoom_step");
  public static readonly FieldName ColorProfileField = new("color_profile");

  public static StageContract CreateClassifyCaptureContract() => new(
      ClassifyCaptureStageId,
      new[] { PipelineReferenceStages.RawMetadataRecordField },
      new[] { CaptureProfileField, FrameSignalsField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Classify Capture",
      "Reads format, pixels, camera, lens, capture modes, origin and frame signals from each file's stored metadata.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 2,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 22);

  public static StageContract CreateMeasureCameraFramingContract() => new(
      MeasureCameraFramingStageId,
      new[] { CaptureProfileField },
      new[] { CameraFramingField, ZoomStepField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.LibraryWide,
      "Measure Camera Framing",
      "Measures each camera model's 1x framing over the library and gives photos their zoom steps.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 23);

  /// <summary>Reads each photo's colours once: it waits for the near-duplicate decision when its job makes one, and leaves a copy to its photo.</summary>
  public static StageContract CreateAnalyzeColorContract() => new(
      AnalyzeColorStageId,
      new[] { PipelineReferenceStages.ThumbnailPathField },
      new[] { ColorProfileField },
      Array.Empty<FieldName>(),
      new[] { CopyStageContracts.NearDuplicateDecisionField },
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Analyze Color",
      "Finds each photo's palette, dominant colour and tone from its small preview.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 5,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: 30);
}
