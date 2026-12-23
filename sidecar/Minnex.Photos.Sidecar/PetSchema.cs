namespace Minnex.Photos.Sidecar;

/// <summary>
/// What animal detection records of each photo, and the one place that says which photos are a pet's. The animals
/// detection finds are faces of kind <c>animal</c> (<see cref="FaceSchema"/>), learnt by the people engine in the set of
/// their species. The photos the user put with a pet are user intent (<c>pet_photos</c>), which only the intent service
/// writes and which this part never changes.
/// </summary>
/// <remarks>
/// A photo whose tags name no cat or dog has a detection of state <c>none</c> and no animal face: no pixels were read
/// for it.
/// </remarks>
internal static class PetSchema
{
  public const string StateNone = "none";
  public const string StateDetected = "detected";
  public const string StateNoAnimals = "no_animals";
  public const string StateFailed = "failed";

  /// <summary>Values in an embedding of an animal face.</summary>
  public const int EmbeddingValues = FaceSchema.AnimalEmbeddingValues;

  public static LibrarySchemaPart Part { get; } = new("pets", new[]
  {
    """
    -- Per minnex item, the detection of the revision it shows: what was found, or that its tags name no cat or dog.
    CREATE TABLE IF NOT EXISTS pet_detections (
            minnex_item_id TEXT PRIMARY KEY,
            revision_id TEXT,
            state TEXT NOT NULL CHECK (state IN ('none', 'detected', 'no_animals', 'failed')),
            crop_count INTEGER NOT NULL DEFAULT 0 CHECK (crop_count >= 0),  -- The animal faces found
            detector_model TEXT,
            embedding_model TEXT,
            error TEXT,
            detected_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    PhotoMembers,
  });

  /// <summary>
  /// The photos with each pet as the pages read them: the photos the user put with the pet, and the photos the people
  /// engine has the pet in (its faces named by the user, by a file or for the user, as <c>item_people</c> holds them),
  /// only while the person is a pet. The one place that says which photos are a pet's.
  /// </summary>
  public const string PhotoMembers = """
      CREATE VIEW IF NOT EXISTS pet_photo_members AS
      SELECT pet_id, minnex_item_id FROM pet_photos
      UNION
      SELECT ip.person_id, ip.minnex_item_id FROM item_people AS ip JOIN persons AS p ON p.id = ip.person_id AND p.kind = 'pet';
      """;
}
