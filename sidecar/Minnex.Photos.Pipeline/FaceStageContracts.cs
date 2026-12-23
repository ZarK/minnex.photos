namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stages that find faces and learn who they are. <see cref="DetectFacesStageId"/> finds the
/// faces of each minnex item on its large tier and embeds them; <see cref="ReadFacesStageId"/> reads
/// what each face shows; <see cref="MatchFacesStageId"/> keeps every face's nearest faces;
/// <see cref="LearnPeopleStageId"/> learns owners, suggestions, groups and automatic names across
/// the library, for people's faces and the animal faces of <see cref="PetStageContracts.DetectPetsStageId"/>. The model
/// stages share the model lane; the two sweeps run library-wide.
/// </summary>
public static class FaceStageContracts
{
  public static readonly StageId DetectFacesStageId = new("detect_faces");
  public static readonly StageId ReadFacesStageId = new("read_faces");
  public static readonly StageId MatchFacesStageId = new("match_faces");
  public static readonly StageId LearnPeopleStageId = new("learn_people");
  public static readonly FieldName FacesField = new("faces");
  public static readonly FieldName FaceEmbeddingField = new("face_embedding");
  public static readonly FieldName FaceAttributesField = new("face_attributes");
  public static readonly FieldName FaceExpressionField = new("face_expression");
  public static readonly FieldName FaceNeighborsField = new("face_neighbors");
  public static readonly FieldName FaceTwinGroupField = new("face_twin_group");
  public static readonly FieldName FaceOwnerField = new("face_owner");
  public static readonly FieldName FaceSuggestionField = new("face_suggestion");
  public static readonly FieldName FaceGroupField = new("face_group");

  /// <summary>Finds each photo's faces once: it waits for the near-duplicate decision when its job makes one, and leaves a copy to its photo.</summary>
  public static StageContract CreateDetectFacesContract() => new(
          DetectFacesStageId,
          new[] { PipelineReferenceStages.ThumbnailPathField },
          new[] { FacesField, FaceEmbeddingField },
          Array.Empty<FieldName>(),
          new[] { CopyStageContracts.NearDuplicateDecisionField },
          PipelineExecutionClass.ModelBoundBatch,
          null,
          "Detect Faces",
          "Finds the faces in each photo's large preview and embeds each face for recognition.",
          StageCategory.Ai,
          EstimatedCostPerItem: 40,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 50);

  public static StageContract CreateReadFacesContract() => new(
          ReadFacesStageId,
          new[] { FacesField },
          new[] { FaceAttributesField, FaceExpressionField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ModelBoundBatch,
          null,
          "Read Faces",
          "Reads the age class, expression and eyewear of each face from a crop around it.",
          StageCategory.Ai,
          EstimatedCostPerItem: 10,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 55);

  /// <summary>Keeps the nearest faces of people's and animals' faces: it waits for the animal faces when its job makes them.</summary>
  public static StageContract CreateMatchFacesContract() => new(
          MatchFacesStageId,
          new[] { FaceEmbeddingField },
          new[] { FaceNeighborsField },
          Array.Empty<FieldName>(),
          new[] { PetStageContracts.AnimalFaceEmbeddingField },
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.LibraryWide,
          "Match Faces",
          "Keeps the 32 nearest faces of every face, of people and of each species of animal apart, as faces arrive and leave.",
          StageCategory.Ai,
          EstimatedCostPerItem: 5,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 60);

  /// <summary>
  /// Learns who each face and embedded name region belongs to across the library: waits for face matching
  /// and copy decisions when the job runs them, and still runs once metadata is extracted so Apple Photos
  /// and XMP person and pet name regions are recorded when face models are absent or detection fails.
  /// </summary>
  public static StageContract CreateLearnPeopleContract() => new(
          LearnPeopleStageId,
          new[] { PipelineReferenceStages.RawMetadataRecordField },
          new[] { FaceTwinGroupField, FaceOwnerField, FaceSuggestionField, FaceGroupField },
          Array.Empty<FieldName>(),
          new[] { FaceNeighborsField, CopyStageContracts.NearDuplicateDecisionField },
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.LibraryWide,
          "Learn People",
          "Learns who each face is from the answers: suggestions, groups of unknown faces and safe automatic names.",
          StageCategory.Ai,
          EstimatedCostPerItem: 5,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 65);
}
