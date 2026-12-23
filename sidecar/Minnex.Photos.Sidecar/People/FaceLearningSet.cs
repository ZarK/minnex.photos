namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// The learning sets of the people engine: people's faces, cats' faces and dogs' faces. Faces of two sets are never
/// compared: nearest faces, groups, likeness, twins and "look like your selection" are worked out within one set. A
/// face is only ever named, suggested or offered someone of its kind: a person for a person's face, a pet of any
/// species or of none for an animal's.
/// </summary>
public enum FaceSetKind : byte
{
  Person = 0,
  Cat = 1,
  Dog = 2,
}

/// <summary>The names the stores and routes give the sets.</summary>
public static class FaceSets
{
  public const int Count = 3;

  /// <summary>The species of an animal set ("cat" or "dog"), or null for people's faces.</summary>
  public static string? SpeciesOf(FaceSetKind kind) => kind switch
  {
    FaceSetKind.Cat => "cat",
    FaceSetKind.Dog => "dog",
    _ => null,
  };

  /// <summary>The kind of a face of the set as the routes give it: <c>person</c> or <c>animal</c>.</summary>
  public static string KindOf(FaceSetKind kind) => kind == FaceSetKind.Person ? "person" : "animal";

  /// <summary>The animal set of a species, or null for a species no set learns.</summary>
  public static FaceSetKind? OfSpecies(string? species) => species switch
  {
    "cat" => FaceSetKind.Cat,
    "dog" => FaceSetKind.Dog,
    _ => null,
  };
}

/// <summary>The learning sets the library learns, with their thresholds.</summary>
internal static class FaceLearningSets
{
  /// <summary>The person set with the face model's calibration, and the cat and dog sets with their measured thresholds.</summary>
  public static IReadOnlyList<FaceLearningSet> All(FaceCalibrationResult calibration) =>
  [
    FaceLearningSet.Person(calibration),
    FaceLearningSet.Animal(FaceSetKind.Cat, PetThresholds.Cat.High, PetThresholds.Cat.Margin, PetThresholds.Cat.Low, PetThresholds.Cat.Link),
    FaceLearningSet.Animal(FaceSetKind.Dog, PetThresholds.Dog.High, PetThresholds.Dog.Margin, PetThresholds.Dog.Low, PetThresholds.Dog.Link),
  ];
}

/// <summary>
/// What a learning set learns with: its embedding dimension and the thresholds measured for its model. The person set
/// has the thresholds measured for the face model (the calibrated link and the rules of <see cref="AutomaticFaceNaming"/>,
/// <see cref="PersonFaceReview"/> and <see cref="FaceTwins"/>); an animal set has the thresholds measured for its species
/// (<c>PetThresholds</c>): a face is named from <see cref="NameFrom"/> with <see cref="NameMargin"/> over the second pet,
/// suggested from <see cref="SuggestFrom"/>, sure from <see cref="SureFrom"/>, and linked into groups and twins from
/// <see cref="Link"/>; it has no size floors.
/// </summary>
/// <param name="Kind">Which set.</param>
/// <param name="Dimensions">The values in one embedding of the set's model.</param>
/// <param name="Link">The similarity from which two faces may be one person or animal: groups, look-alikes and weak joins.</param>
/// <param name="Average">The mean similarity two unknown groups need to join.</param>
/// <param name="SuggestFrom">The score from which a face is suggested as a person.</param>
/// <param name="SureFrom">The likeness from which a face is in the Sure band of its person.</param>
/// <param name="LookAgainBelow">The likeness under which a face is in the Look again band.</param>
/// <param name="TwinSimilarity">The similarity from which faces of one moment are twins.</param>
/// <param name="NameFrom">An animal set: the score from which a face is named for the user.</param>
/// <param name="NameMargin">An animal set: how far the best pet leads the second for a face to be named for the user.</param>
/// <param name="NameReferences">The reference faces a person needs before faces are named as them for the user.</param>
public sealed record FaceLearningSet(
    FaceSetKind Kind,
    int Dimensions,
    float Link,
    float Average,
    float SuggestFrom,
    float SureFrom,
    float LookAgainBelow,
    float TwinSimilarity,
    float NameFrom,
    float NameMargin,
    int NameReferences)
{
  /// <summary>The values of the face model's embeddings.</summary>
  public const int PersonDimensions = 512;

  /// <summary>The values of the animal model's embeddings.</summary>
  public const int AnimalDimensions = 384;

  /// <summary>A pet a face is named as needs this many reference faces, as on main (<c>PetThresholds.MinimumReferences</c>).</summary>
  public const int AnimalNameReferences = 2;

  public bool IsPerson => Kind == FaceSetKind.Person;

  /// <summary>The person set with the calibrated link of the face model; suggestions never dip below Look again.</summary>
  public static FaceLearningSet Person(FaceCalibrationResult calibration)
  {
    ArgumentNullException.ThrowIfNull(calibration);
    return new(
        FaceSetKind.Person,
        PersonDimensions,
        calibration.Link,
        calibration.Average,
        Math.Max(calibration.Link, PersonFaceReview.LookAgainBelow),
        PersonFaceReview.SureLikeness,
        PersonFaceReview.LookAgainBelow,
        FaceTwins.MinimumSimilarity,
        float.NaN,
        float.NaN,
        AutomaticFaceNaming.MinimumReferenceFaces);
  }

  /// <summary>An animal set with the thresholds measured for its species.</summary>
  public static FaceLearningSet Animal(FaceSetKind kind, double high, double margin, double low, double link)
  {
    if (kind == FaceSetKind.Person)
    {
      throw new ArgumentOutOfRangeException(nameof(kind), "An animal set is of a species.");
    }

    return new(
        kind,
        AnimalDimensions,
        (float)link,
        (float)link - FaceCalibration.AverageBelowLink,
        (float)low,
        (float)high,
        (float)low,
        (float)link,
        (float)high,
        (float)margin,
        AnimalNameReferences);
  }
}
