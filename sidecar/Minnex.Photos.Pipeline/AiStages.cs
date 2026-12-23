namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stages of the image readings: the fast path that reads every minnex item once (the image
/// embedding with its raw sharpness, and the readings derived from it), the sensitivity
/// detector, the sensitivity assessment, the pick score, the text in the photo and the reference
/// statistics the readings are measured against. Each pixel stage reads a stored thumbnail tier of
/// the revision its minnex item shows, never the original, and waits for the near-duplicate decision
/// when its job makes one, so it reads each photo once and leaves a copy to its photo.
/// </summary>
public static class AiStages
{
  public static readonly StageId EmbedImageStageId = new("embed_image");
  public static readonly StageId ReadImageStageId = new("read_image");
  public static readonly StageId DetectSensitivityStageId = new("detect_sensitivity");
  public static readonly StageId AssessSensitivityStageId = new("assess_sensitivity");
  public static readonly StageId ScoreItemsStageId = new("score_items");
  public static readonly StageId ReadTextStageId = new("read_text");
  public static readonly StageId UpdateStatisticsStageId = new("update_statistics");
  public static readonly StageId RecognizeMealStageId = new("recognize_meal");

  public static readonly FieldName ImageEmbeddingField = new("image_embedding");
  public static readonly FieldName SharpnessRawField = new("sharpness_raw");
  public static readonly FieldName AiKeywordsField = new("ai_keywords");
  public static readonly FieldName ContentTypeField = new("content_type");
  public static readonly FieldName TagsField = new("tags");
  public static readonly FieldName AppealRawField = new("appeal_raw");
  public static readonly FieldName SurfaceField = new("surface");
  public static readonly FieldName SensitiveScoresField = new("sensitive_scores");
  public static readonly FieldName SensitivityDetectorScoreField = new("sensitivity_detector_score");
  public static readonly FieldName SensitivityStateField = new("sensitivity_state");
  public static readonly FieldName PickScoreField = new("pick_score");
  public static readonly FieldName OcrTextField = new("ocr_text");
  public static readonly FieldName ReferenceStatisticsField = new("reference_statistics");
  public static readonly FieldName MealStateField = new("meal_state");

  /// <summary>
  /// The order among peers of one tier (lower first): what becomes visible first during an import.
  /// The readings and the sensitivity come before text in the photo; the statistics sweep comes last.
  /// </summary>
  public const int EmbedImagePriority = 30;
  public const int DetectSensitivityPriority = 31;
  public const int ReadImagePriority = 32;
  public const int AssessSensitivityPriority = 33;
  public const int ScoreItemsPriority = 40;
  public const int ReadTextPriority = 45;
  public const int RecognizeMealPriority = 46;
  public const int UpdateStatisticsPriority = 50;

  public static IReadOnlyList<StageContract> CreateContracts() => new[]
  {
    CreateEmbedImageContract(),
    CreateReadImageContract(),
    CreateDetectSensitivityContract(),
    CreateAssessSensitivityContract(),
    CreateScoreItemsContract(),
    CreateReadTextContract(),
    CreateRecognizeMealContract(),
    CreateUpdateStatisticsContract(),
  };

  public static StageContract CreateEmbedImageContract() => new(
      EmbedImageStageId,
      new[] { PipelineReferenceStages.ThumbnailPathField },
      new[] { ImageEmbeddingField, SharpnessRawField },
      Array.Empty<FieldName>(),
      new[] { CopyStageContracts.NearDuplicateDecisionField },
      PipelineExecutionClass.ModelBoundBatch,
      null,
      "Embed Images",
      "Embeds each minnex item's medium tier with the image model and measures its raw sharpness.",
      StageCategory.Ai,
      EstimatedCostPerItem: 20,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: EmbedImagePriority);

  public static StageContract CreateReadImageContract() => new(
      ReadImageStageId,
      new[] { ImageEmbeddingField },
      new[] { AiKeywordsField, ContentTypeField, TagsField, AppealRawField, SurfaceField, SensitiveScoresField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Read Images",
      "Derives keywords, tags, the content type, appeal, the surface and the sensitive readings from the image embedding.",
      StageCategory.Ai,
      EstimatedCostPerItem: 5,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: ReadImagePriority);

  public static StageContract CreateDetectSensitivityContract() => new(
      DetectSensitivityStageId,
      new[] { PipelineReferenceStages.ThumbnailPathField },
      new[] { SensitivityDetectorScoreField },
      Array.Empty<FieldName>(),
      new[] { CopyStageContracts.NearDuplicateDecisionField },
      PipelineExecutionClass.ModelBoundBatch,
      null,
      "Detect Sensitivity",
      "Checks each photo for sensitive content.",
      StageCategory.Ai,
      EstimatedCostPerItem: 30,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: DetectSensitivityPriority);

  public static StageContract CreateAssessSensitivityContract() => new(
      AssessSensitivityStageId,
      new[] { SensitiveScoresField, SensitivityDetectorScoreField },
      new[] { SensitivityStateField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Assess Sensitivity",
      "Derives each minnex item's sensitive state at every level from its stored readings and the user's choices.",
      StageCategory.Ai,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: AssessSensitivityPriority);

  /// <summary>
  /// Scores every minnex item once it has its thumbnail, with the readings it has: it waits for the image reading
  /// and the sensitive state when the job makes them, and scores without them when they cannot be made (no image
  /// model).
  /// </summary>
  public static StageContract CreateScoreItemsContract() => new(
      ScoreItemsStageId,
      new[] { PipelineReferenceStages.ThumbnailPathField },
      new[] { PickScoreField },
      Array.Empty<FieldName>(),
      new[] { AppealRawField, SensitivityStateField, CopyStageContracts.NearDuplicateDecisionField },
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Score Items",
      "Scores how well each minnex item stands for many, for covers and picks.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: ScoreItemsPriority);

  public static StageContract CreateReadTextContract() => new(
      ReadTextStageId,
      new[] { PipelineReferenceStages.ThumbnailPathField },
      new[] { OcrTextField },
      Array.Empty<FieldName>(),
      new[] { CopyStageContracts.NearDuplicateDecisionField },
      PipelineExecutionClass.ModelBoundBatch,
      null,
      "Read Text",
      "Reads the text written in each minnex item's largest stored tier.",
      StageCategory.Ai,
      EstimatedCostPerItem: 40,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: ReadTextPriority);

  public static StageContract CreateRecognizeMealContract() => new(
      RecognizeMealStageId,
      Array.Empty<FieldName>(),
      new[] { MealStateField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.ProviderBound,
      null,
      "Read Meals",
      "Joins camera photos with food into meals and asks Minnex Node what each meal holds, when Analyse food is on. It runs beside imports, in small steps.",
      StageCategory.ExternalEnrichment,
      EstimatedCostPerItem: 40,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: RecognizeMealPriority);

  public static StageContract CreateUpdateStatisticsContract() => new(
      UpdateStatisticsStageId,
      new[] { AiKeywordsField },
      new[] { ReferenceStatisticsField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.LibraryWide,
      "Update Statistics",
      "Renews the library statistics the readings are measured against and writes again the readings whose decisions they change.",
      StageCategory.Ai,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: UpdateStatisticsPriority);
}
