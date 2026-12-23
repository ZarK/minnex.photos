using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The faces of minnex items and what the engine learns about them. A face has a permanent id that
/// survives detection again; its answers are user intent (<see cref="FaceIntentPart"/>), everything
/// else is derived and can be computed again. Face data is biometric: every table here can be
/// emptied without touching photos or persons.
/// </summary>
/// <remarks>
/// A face is detected on the large tier of the revision its minnex item shows, or drawn by the
/// user (<c>detection_source = 'manual'</c>, a box and nothing else). Boxes and landmarks are
/// fractions of that picture as the file's orientation shows it, before a turn by the user.
/// <c>px</c> is measured in pixels of the detection picture; <c>pixel_scale</c> is the factor from
/// the pixel thresholds of 1,280 px pictures to it, so <c>px / pixel_scale</c> is the size those
/// thresholds compare. A detected face that a later detection does not find again stays with
/// <c>state = 'lost'</c> while intent names it, and takes no part in learning.
/// A face is of kind <c>person</c> or <c>animal</c>. An animal face is the box of a cat or a dog that animal detection
/// found (its <c>species</c>), with the embedding of the animal model; its <c>px</c> is the larger side of the box.
/// Faces of the two kinds are never compared with each other, nor animal faces of two species.
/// </remarks>
internal static class FaceSchema
{
  public const string DetectionSourceAuto = "auto";
  public const string DetectionSourceManual = "manual";
  public const string StateCurrent = "current";
  public const string StateLost = "lost";
  public const string KindPerson = "person";
  public const string KindAnimal = "animal";

  /// <summary>The values in one stored embedding of the animal model; every other model's embeddings hold 512.</summary>
  public const int AnimalEmbeddingValues = 384;

  /// <summary>The SQL value of the number of values an embedding of the model in <paramref name="modelColumn"/> holds.</summary>
  private static string ValuesOf(string modelColumn) =>
      $"(CASE WHEN {modelColumn} = '{ModelCatalog.Dinov2SmallId}' THEN {AnimalEmbeddingValues} ELSE 512 END)";

  public static LibrarySchemaPart Part { get; } = new("faces", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS faces (
            ordinal INTEGER PRIMARY KEY AUTOINCREMENT,      -- Stable number of nearest-face lists; never reused
            id TEXT NOT NULL UNIQUE,                        -- 'face_<guid32>', permanent through detection again
            minnex_item_id TEXT NOT NULL,
            file_copy_id TEXT,                              -- The file copy whose revision the face was found or drawn on
            revision_id TEXT,
            detection_source TEXT NOT NULL CHECK (detection_source IN ('auto', 'manual')),
            state TEXT NOT NULL CHECK (state IN ('current', 'lost')),
            kind TEXT NOT NULL DEFAULT 'person' CHECK (kind IN ('person', 'animal')),
            species TEXT CHECK ((kind = 'person' AND species IS NULL) OR (kind = 'animal' AND species IN ('cat', 'dog') AND detection_source = 'auto')),
            box_x REAL NOT NULL,                            -- Centre x, centre y, width and height as fractions of the picture
            box_y REAL NOT NULL,
            box_w REAL NOT NULL CHECK (box_w > 0),
            box_h REAL NOT NULL CHECK (box_h > 0),
            landmarks BLOB CHECK (landmarks IS NULL OR length(landmarks) = 40),  -- 5 x (x, y) as float32 fractions
            picture_width INTEGER CHECK (picture_width IS NULL OR picture_width > 0),
            picture_height INTEGER CHECK (picture_height IS NULL OR picture_height > 0),
            pixel_scale REAL CHECK (pixel_scale IS NULL OR (pixel_scale > 0 AND pixel_scale <= 1)),
            px INTEGER CHECK (px IS NULL OR px > 0),
            score REAL,
            sharpness INTEGER,
            yaw REAL,
            detector_model TEXT,
            change_id TEXT,                                 -- A drawn face: the user intent change that drew it
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            CHECK (detection_source = 'manual' OR (px IS NOT NULL AND score IS NOT NULL AND detector_model IS NOT NULL))
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_faces_item ON faces(minnex_item_id);",
    $"""
    -- The recognition embedding of each detected face: a unit vector times 127 as int8, 512 values of the face
    -- model or 384 of the animal model.
    CREATE TABLE IF NOT EXISTS face_embeddings (
            face_ordinal INTEGER PRIMARY KEY,               -- faces.ordinal
            model TEXT NOT NULL,
            vector BLOB NOT NULL CHECK (length(vector) = {ValuesOf("model")})
    );
    """,
    """
    -- Each detected face's nearest faces, nearest first: up to 32 of (int32 face ordinal, int8 similarity times 127).
    CREATE TABLE IF NOT EXISTS face_neighbors (
            face_ordinal INTEGER PRIMARY KEY,
            model TEXT NOT NULL,
            neighbors BLOB NOT NULL CHECK (length(neighbors) % 5 = 0 AND length(neighbors) <= 160)
    );
    """,
    """
    -- Per minnex item, the detection of the revision it shows: what was found, or why nothing is there.
    CREATE TABLE IF NOT EXISTS face_detections (
            minnex_item_id TEXT PRIMARY KEY,
            revision_id TEXT,
            state TEXT NOT NULL CHECK (state IN ('detected', 'no_faces', 'failed', 'no_input')),
            face_count INTEGER NOT NULL DEFAULT 0 CHECK (face_count >= 0),
            detector_model TEXT,
            embedding_model TEXT,
            picture_width INTEGER,
            picture_height INTEGER,
            pixel_scale REAL,
            error TEXT,
            detected_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- Per minnex item, the readings of its faces: attributes from the image model, and whether the face
    -- landmarker read the expressions of its faces of 40 px or more (face_expressions) or is not installed.
    CREATE TABLE IF NOT EXISTS face_readings (
            minnex_item_id TEXT PRIMARY KEY,
            revision_id TEXT,
            detected_at TEXT,                               -- The detection whose faces were read
            attributes_state TEXT NOT NULL CHECK (attributes_state IN ('read', 'no_faces', 'failed', 'not_enabled')),
            attributes_model TEXT,
            expression_state TEXT NOT NULL CHECK (expression_state IN ('read', 'not_enabled')),
            error TEXT,
            read_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_face_readings_attributes_model ON face_readings(attributes_model, minnex_item_id) WHERE attributes_state = 'read';",
    """
    CREATE TABLE IF NOT EXISTS face_attributes (
            face_id TEXT PRIMARY KEY,
            model TEXT NOT NULL,
            expression TEXT NOT NULL,
            expression_p REAL NOT NULL,
            age TEXT NOT NULL,
            age_p REAL NOT NULL,
            age_est REAL,
            age_sd REAL,
            age_probs BLOB CHECK (age_probs IS NULL OR length(age_probs) = 13),
            eyewear TEXT NOT NULL,
            eyewear_p REAL NOT NULL,
            read_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- What the face landmarker read of a detected face of 40 px or more: how closed each eye is, the
    -- smile, the sideways and upward gaze (whole percent) and the head's turn and tilt (whole degrees);
    -- or that it fitted no face in the crop (turned away or hidden). A face without a row is not processed
    -- yet; the rows belong to the detection face_readings.detected_at names.
    CREATE TABLE IF NOT EXISTS face_expressions (
            face_id TEXT PRIMARY KEY,
            model TEXT NOT NULL,
            state TEXT NOT NULL CHECK (state IN ('read', 'not_fitted')),
            blink_left INTEGER,
            blink_right INTEGER,
            smile INTEGER,
            sideways INTEGER,
            up INTEGER,
            turn INTEGER,
            tilt INTEGER,
            read_at TEXT NOT NULL,
            CHECK ((state = 'read') = (blink_left IS NOT NULL AND blink_right IS NOT NULL AND smile IS NOT NULL
                AND sideways IS NOT NULL AND up IS NOT NULL AND turn IS NOT NULL AND tilt IS NOT NULL))
    ) WITHOUT ROWID;
    """,
    """
    -- What learning found for each detected face: its owner and where the owner comes from, its
    -- suggestion, its look-alike set-aside, its unknown group (named by the group's first face, for
    -- display only), its twin set, and how well it fits its owner.
    CREATE TABLE IF NOT EXISTS face_people (
            face_id TEXT PRIMARY KEY,
            owner_person_id TEXT,
            owner_by TEXT CHECK (owner_by IS NULL OR owner_by IN ('user', 'metadata', 'auto')),
            suggestion_person_id TEXT,
            suggestion_score REAL,
            stranger_score REAL,
            group_face_id TEXT,
            group_weak INTEGER CHECK (group_weak IS NULL OR group_weak IN (0, 1)),
            twin_face_id TEXT,
            fit_likeness REAL,
            fit_other_person_id TEXT,
            fit_other_likeness REAL,
            fit_band TEXT CHECK (fit_band IS NULL OR fit_band IN ('look', 'maybe', 'auto', 'sure')),
            updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_face_people_owner ON face_people(owner_person_id) WHERE owner_person_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_face_people_suggestion ON face_people(suggestion_person_id) WHERE suggestion_person_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_face_people_group ON face_people(group_face_id) WHERE group_face_id IS NOT NULL;",
    // An answer on a face covers its twins: they are found by their twin set.
    "CREATE INDEX IF NOT EXISTS idx_face_people_twin ON face_people(twin_face_id) WHERE twin_face_id IS NOT NULL;",
    """
    -- The persons and pets in each minnex item: with a face or a face region of theirs (faced = 1), or only named
    -- without a box, and whether any active name region of theirs in the item matched no detected face.
    CREATE TABLE IF NOT EXISTS item_people (
            minnex_item_id TEXT NOT NULL,
            person_id TEXT NOT NULL,
            faced INTEGER NOT NULL CHECK (faced IN (0, 1)),
            unmatched_region INTEGER NOT NULL DEFAULT 0 CHECK (unmatched_region IN (0, 1)),
            PRIMARY KEY (minnex_item_id, person_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_people_person ON item_people(person_id);",
    "CREATE INDEX IF NOT EXISTS idx_item_people_unmatched_region ON item_people(minnex_item_id) WHERE unmatched_region = 1;",
    "CREATE INDEX IF NOT EXISTS idx_persons_hidden ON persons(id) WHERE hidden = 1;",
    $"""
    -- Per person: the average of their reference faces (float32 of unit length, as many as the model's embeddings
    -- hold), how many faces it is made of, and how many faces they own.
    CREATE TABLE IF NOT EXISTS person_faces (
            person_id TEXT PRIMARY KEY,
            model TEXT NOT NULL,
            average BLOB CHECK (average IS NULL OR length(average) = 4 * {ValuesOf("model")}),
            reference_count INTEGER NOT NULL CHECK (reference_count >= 0),
            face_count INTEGER NOT NULL CHECK (face_count >= 0),
            updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- The similarity from which two faces may be one person, per embedding model.
    CREATE TABLE IF NOT EXISTS face_calibration (
            model TEXT PRIMARY KEY,
            link REAL NOT NULL,
            average REAL NOT NULL,
            same_person_pairs INTEGER NOT NULL,
            different_person_pairs INTEGER NOT NULL,
            reference_faces INTEGER NOT NULL,
            computed_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    """
    -- Names the engine gave faces without asking, when every sign agreed. Derived data, never intent.
    CREATE TABLE IF NOT EXISTS face_automatic_names (
            face_id TEXT PRIMARY KEY,
            person_id TEXT NOT NULL,
            rule TEXT NOT NULL CHECK (rule IN ('a', 'b')),
            likeness REAL NOT NULL,
            margin REAL NOT NULL,
            model TEXT NOT NULL,
            pass INTEGER NOT NULL,
            created_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_face_automatic_names_person ON face_automatic_names(person_id);",
  }, EnsureColumns);

  private static void EnsureColumns(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "PRAGMA table_info(face_attributes);";
    var existing = new HashSet<string>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        existing.Add(reader.GetString(1));
      }
    }

    if (!existing.Contains("age_est"))
    {
      command.Parameters.Clear();
      command.CommandText = "ALTER TABLE face_attributes ADD COLUMN age_est REAL;";
      command.ExecuteNonQuery();
    }

    if (!existing.Contains("age_sd"))
    {
      command.Parameters.Clear();
      command.CommandText = "ALTER TABLE face_attributes ADD COLUMN age_sd REAL;";
      command.ExecuteNonQuery();
    }

    if (!existing.Contains("age_probs"))
    {
      command.Parameters.Clear();
      command.CommandText = "ALTER TABLE face_attributes ADD COLUMN age_probs BLOB CHECK (age_probs IS NULL OR length(age_probs) = 13);";
      command.ExecuteNonQuery();
    }
  }

  /// <summary>
  /// The user's answers about faces: who a face is (or that it is nobody named here, not a face, or
  /// someone the user does not know), whether to ask about it again, the persons it is not, and the
  /// faces that are not the same person. Only the intent service writes them.
  /// </summary>
  public static LibrarySchemaPart FaceIntentPart { get; } = new("face_intent", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS face_answers (
            face_id TEXT PRIMARY KEY,
            answer TEXT CHECK (answer IS NULL OR answer IN ('person', 'none', 'not_a_face', 'set_aside')),
            person_id TEXT,
            ask_again INTEGER CHECK (ask_again IS NULL OR ask_again IN (0, 1)),
            change_id TEXT NOT NULL,
            CHECK (answer IS NOT NULL OR ask_again = 1),
            CHECK ((answer IS 'person') = (person_id IS NOT NULL))
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_face_answers_person ON face_answers(person_id) WHERE person_id IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS face_person_rejections (
            face_id TEXT NOT NULL,
            person_id TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (face_id, person_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_face_person_rejections_person ON face_person_rejections(person_id);",
    """
    -- Two faces that are not the same person, stored once with the smaller id first; it applies both ways.
    CREATE TABLE IF NOT EXISTS face_pairs_apart (
            face_a_id TEXT NOT NULL,
            face_b_id TEXT NOT NULL,
            change_id TEXT NOT NULL,
            PRIMARY KEY (face_a_id, face_b_id),
            CHECK (face_a_id < face_b_id)
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_face_pairs_apart_b ON face_pairs_apart(face_b_id);",
  });
}
