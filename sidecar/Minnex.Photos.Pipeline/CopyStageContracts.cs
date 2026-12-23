namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stages that make one photo one tile: the look-alikes of each minnex item, the file copies
/// that are one photo, the values a minnex item takes from its file copies and its user intent,
/// camera bursts and the stacks above them. All are convergence sweeps: a pass takes the new or
/// changed items of its job and works against the library, so results appear while an import runs.
/// </summary>
public static class CopyStageContracts
{
  public static readonly StageId JoinExactCopiesStageId = new("join_exact_copies");
  public static readonly StageId JoinNearDuplicatesStageId = new("join_near_duplicates");
  public static readonly StageId FindSimilarStageId = new("find_similar");
  public static readonly StageId DetectDuplicatesStageId = new("detect_duplicates");
  public static readonly StageId FuseMetadataStageId = new("fuse_metadata");
  public static readonly StageId ChooseVisualCopyStageId = new("choose_visual_copy");
  public static readonly StageId DetectStacksStageId = new("detect_stacks");
  public static readonly StageId FindStackLevelsStageId = new("find_stack_levels");

  /// <summary>
  /// Whether a file is a photo of its own (<see cref="CopyDecisions.Photo"/>) or a file copy of a photo the library
  /// already had (<see cref="CopyDecisions.Copy"/>). A stage that waits for it runs once per photo: it leaves a copy
  /// to its photo, and so does every stage that takes its fields only from such stages.
  /// </summary>
  public static readonly FieldName CopyDecisionField = new("copy_decision");

  /// <summary>
  /// Whether a file whose picture was decoded is a photo of its own (<see cref="CopyDecisions.Photo"/>), the same photo
  /// as one the library has, made smaller, saved again or turned, that joined it as one of its file copies, or a file of
  /// a photo that shows another file (<see cref="CopyDecisions.Copy"/>), or one that joined a photo and became the file
  /// it shows (<see cref="CopyDecisions.Shown"/>).
  /// The stages that read a photo's pixels wait for it when the job makes it: they leave a copy to its photo.
  /// </summary>
  public static readonly FieldName NearDuplicateDecisionField = new("near_duplicate_decision");

  /// <summary>The image embedding of a minnex item's shown revision, from the image model stage.</summary>
  public static readonly FieldName ImageEmbeddingField = new("image_embedding");
  public static readonly FieldName SimilarItemsField = new("similar_items");
  public static readonly FieldName NearDuplicateGroupField = new("near_duplicate_group");
  public static readonly FieldName FileCopyMembershipField = new("file_copy_membership");
  public static readonly FieldName CanonicalFileCopyField = new("canonical_file_copy_id");

  /// <summary>The file copy that shows a minnex item after the user chose another; no value is merged again.</summary>
  public static readonly FieldName VisualCopyField = new("visual_copy");
  public static readonly FieldName MergedValuesField = new("merged_values");
  public static readonly FieldName EffectiveCaptureTimeField = new("effective_capture_time");
  public static readonly FieldName EffectiveLocationField = new("effective_location");
  public static readonly FieldName StackIdField = new("stack_id");
  public static readonly FieldName StackLevelsField = new("stack_levels");

  /// <summary>
  /// Right after its fingerprint, a file the scan found new whose bytes a photo already has joins that photo as one of
  /// its file copies, before any step reads its pixels; every other file is a photo of its own. Previews and every
  /// step after them wait for this decision.
  /// </summary>
  public static StageContract CreateJoinExactCopiesContract() => new(
          JoinExactCopiesStageId,
          new[] { PipelineReferenceStages.ContentHashField },
          new[] { CopyDecisionField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Join Exact Copies",
          "Groups identical files under one item before pixel decoding.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 17);

  /// <summary>
  /// Right after its previews, a file the scan found new that is the same photo as one the library has (made smaller,
  /// saved again or turned: a dHash within 4 bits, the vetoes and the aligned pixel test of the copy sweep) joins that
  /// photo as one of its file copies, before any step reads its pixels for itself; the photo shows it when it is the
  /// richer file. Every other file is a photo of its own, and whatever this check is unsure of is left to the copy sweep.
  /// </summary>
  public static StageContract CreateJoinNearDuplicatesContract() => new(
          JoinNearDuplicatesStageId,
          new[] { PipelineReferenceStages.ThumbnailPathField },
          new[] { NearDuplicateDecisionField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Join Near-Duplicates",
          "Groups resized, re-saved, or rotated duplicate files before AI analysis.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 5,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 27);

  /// <summary>
  /// The 12 nearest minnex items of each item by image embedding, and its near-duplicate group.
  /// It needs the image embedding stage, so it is registered where that stage is.
  /// </summary>
  public static StageContract CreateFindSimilarContract() => new(
          FindSimilarStageId,
          new[] { ImageEmbeddingField },
          new[] { SimilarItemsField, NearDuplicateGroupField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.LibraryWide,
          "Find Similar",
          "Finds the look-alikes of each photo and its near-duplicates across the library.",
          StageCategory.Ai,
          EstimatedCostPerItem: 5,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 60);

  /// <summary>
  /// The file copies that are one photo: same bytes, candidate pairs refused by recorded capture data
  /// before an aligned pixel test, and Live Photo and RAW pairs by their recorded capture data.
  /// It reads look-alikes when they are present but does not wait for them: an item the image model
  /// cannot read would otherwise never be checked for copies. It waits for a file's near-duplicate
  /// decision when its job makes one, so the files it reads are not joined by that decision while
  /// it works, and it decides what that decision left.
  /// </summary>
  public static StageContract CreateDetectDuplicatesContract() => new(
          DetectDuplicatesStageId,
          new[] { PipelineReferenceStages.ContentHashField, PipelineReferenceStages.PerceptualHashField },
          new[] { FileCopyMembershipField },
          Array.Empty<FieldName>(),
          new[] { NearDuplicateDecisionField },
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.LibraryWide,
          "Detect Copies",
          "Groups Live Photo clips, RAW pairs, edited versions, and visual copies into one item. Items appear in Library as each batch finishes.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 20,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 70);

  /// <summary>
  /// The file copy that shows each minnex item, the values it takes from its file copies, and the
  /// effective capture time and location with the user's intent applied.
  /// </summary>
  public static StageContract CreateFuseMetadataContract() => new(
          FuseMetadataStageId,
          new[] { FileCopyMembershipField },
          new[] { CanonicalFileCopyField, MergedValuesField, EffectiveCaptureTimeField, EffectiveLocationField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.LibraryWide,
          "Merge Values",
          "Selects the primary display file and combines dates, GPS, and metadata across grouped files.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 2,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 75);

  /// <summary>
  /// The file copy that shows each minnex item after the user chose another, without merging its values again.
  /// </summary>
  public static StageContract CreateChooseVisualCopyContract() => new(
          ChooseVisualCopyStageId,
          new[] { FileCopyMembershipField },
          new[] { VisualCopyField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Choose Visual Copy",
          "Updates the display file when you pick a preferred copy.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 74);

  /// <summary>
  /// Camera bursts as one level of stacks, with the cover of each stack: the photos a camera or phone
  /// marked as one burst with its own burst id. It needs no look-alikes, so it does not wait for them.
  /// </summary>
  public static StageContract CreateDetectStacksContract() => new(
          DetectStacksStageId,
          new[] { EffectiveCaptureTimeField },
          new[] { StackIdField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.ImportScope,
          "Detect Bursts",
          "Stacks the photos a camera or phone marked as one burst and chooses the photo that shows each stack.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 80);

  /// <summary>
  /// The stacks above bursts that the library's stack slider folds by: photos taken in the same moment, look-alikes
  /// minutes apart and scenes, each level made of whole stacks of the level below, with the cover of each stack. It
  /// needs the bursts and the capture time, and waits for the image embedding, the pick score and the face readings
  /// when the job makes them, so the first covers it chooses are already the best ones.
  /// </summary>
  public static StageContract CreateFindStackLevelsContract() => new(
          FindStackLevelsStageId,
          new[] { EffectiveCaptureTimeField, StackIdField },
          new[] { StackLevelsField },
          Array.Empty<FieldName>(),
          new[] { ImageEmbeddingField, AiStages.PickScoreField, FaceStageContracts.FaceExpressionField },
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.ImportScope,
          "Fold Look-alikes",
          "Folds the photos taken in the same moment, the look-alikes and the scenes for the stack slider, and chooses the photo that shows each.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 85);
}

/// <summary>The values of <see cref="CopyStageContracts.CopyDecisionField"/> and <see cref="CopyStageContracts.NearDuplicateDecisionField"/>.</summary>
public static class CopyDecisions
{
  /// <summary>The file is a photo of its own.</summary>
  public const string Photo = "photo";

  /// <summary>
  /// The file joined a photo that has its bytes or its picture, as one of its file copies, or is a file copy of a photo
  /// that shows another file.
  /// </summary>
  public const string Copy = "copy";

  /// <summary>The file joined a photo as one of its file copies and is the file it shows now: the picture steps read it once more.</summary>
  public const string Shown = "shown";
}
