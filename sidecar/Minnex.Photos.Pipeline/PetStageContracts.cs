namespace Minnex.Photos.Pipeline;

/// <summary>
/// The stage that finds the cats and dogs of photos. <see cref="DetectPetsStageId"/> finds the animals of each photo that
/// the tags say shows a cat or a dog and writes each as an animal face with its embedding; it reads no pixels of any other
/// photo. Which pet each animal face is, the people engine learns with the faces of people (<see cref="FaceStageContracts"/>).
/// </summary>
public static class PetStageContracts
{
  public static readonly StageId DetectPetsStageId = new("detect_pets");
  public static readonly FieldName AnimalFacesField = new("animal_faces");
  public static readonly FieldName AnimalFaceEmbeddingField = new("animal_face_embedding");

  /// <summary>
  /// Finds each photo's animals once, after its tags: it waits for the near-duplicate decision when its job makes one,
  /// and for the photo's faces when its job finds them, since it takes out the faces that are the animals' heads; it
  /// leaves a copy to its photo.
  /// </summary>
  public static StageContract CreateDetectPetsContract() => new(
          DetectPetsStageId,
          new[] { PipelineReferenceStages.ThumbnailPathField, AiStages.TagsField },
          new[] { AnimalFacesField, AnimalFaceEmbeddingField },
          Array.Empty<FieldName>(),
          new[] { CopyStageContracts.NearDuplicateDecisionField, FaceStageContracts.FacesField },
          PipelineExecutionClass.ModelBoundBatch,
          null,
          "Detect Pets",
          "Finds the cats and dogs in the photos that show one and embeds each animal for recognition.",
          StageCategory.Ai,
          EstimatedCostPerItem: 30,
          Retryable: true,
          Idempotent: true,
          DefaultPriority: 52);
}
