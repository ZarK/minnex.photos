using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// An animal's head is a face of kind <c>animal</c> only (issue #74). The face detector of people also finds the heads
/// of cats and dogs, so detect_pets takes out the faces of kind <c>person</c> that lie on an animal it finds and are no
/// person's head. The rule: a detected person face is an animal's head when at least <see cref="OnAnimal"/> of its box
/// lies in the box of an animal, unless it is at the head of a person the animal detector finds in the same picture: at
/// least <see cref="OnPerson"/> of its box in that person's box and its top at most <see cref="HeadDrop"/> face heights
/// under the top of that box.
/// <para>
/// Measured on the 266 public pictures of 20 cats and dogs (testdata/selections/pets_commons.json): detect_faces finds
/// 136 faces, 25 touch an animal. The 22 that are no person's face (21 heads of cats and dogs and a dog's eye, one a cloth
/// under a dog) lie 0.545 to 1 on the animal; 3 of them lie in a person's box, 2.73, 3.37 and 4.49 face heights under its
/// top (a cat and dogs held in the arms). The 3 others stay: a girl's face under a box the detector called a dog lies
/// 0.968 on it, 1.52 face heights under the top of her person box (a hat above her face); a woman's face beside her cat
/// lies 0.049 on it; a wall found as a face lies 0.157 on a cat. The 92 faces on no animal that lie in a person's box
/// have their top 0.42 face heights above to 1.29 under the top of that box. In the 6 public LFW pictures of the app
/// walk, detect_pets finds no animal, so none of their 7 faces is taken out.
/// </para>
/// A face the user drew, or a face lost already, is never taken out. A face that user intent names stays as lost, with
/// its answers and out of learning, as a face detection no longer finds does; any other goes with what was derived from
/// it.
/// </summary>
internal static class AnimalHeads
{
  /// <summary>The least share of a face's box in an animal's box for the face to lie on the animal.</summary>
  public const double OnAnimal = 0.5;

  /// <summary>The least share of a face's box in a person's box for the face to be in that person.</summary>
  public const double OnPerson = 0.5;

  /// <summary>The most face heights the top of a person's face lies under the top of the person's box.</summary>
  public const double HeadDrop = 2.0;

  /// <summary>Whether a face of kind person found by the face detector is the head of one of these animals, with the people of the picture.</summary>
  public static bool IsAnimalHead(FaceBox face, IEnumerable<FaceBox> animals, IEnumerable<FaceBox> persons)
  {
    ArgumentNullException.ThrowIfNull(animals);
    ArgumentNullException.ThrowIfNull(persons);
    return animals.Any(animal => Inside(face, animal) >= OnAnimal)
        && !persons.Any(person => Inside(face, person) >= OnPerson && Drop(face, person) <= HeadDrop);
  }

  /// <summary>The share of <paramref name="face"/>'s box that lies in <paramref name="box"/>.</summary>
  public static double Inside(FaceBox face, FaceBox box)
  {
    var width = Math.Min(face.CenterX + (face.Width / 2), box.CenterX + (box.Width / 2)) - Math.Max(face.CenterX - (face.Width / 2), box.CenterX - (box.Width / 2));
    var height = Math.Min(face.CenterY + (face.Height / 2), box.CenterY + (box.Height / 2)) - Math.Max(face.CenterY - (face.Height / 2), box.CenterY - (box.Height / 2));
    var area = face.Width * face.Height;
    return width <= 0 || height <= 0 || area <= 0 ? 0 : width * height / area;
  }

  /// <summary>How far the top of the face lies under the top of the person's box, in face heights.</summary>
  private static double Drop(FaceBox face, FaceBox person) =>
      ((face.CenterY - (face.Height / 2)) - (person.CenterY - (person.Height / 2))) / face.Height;

  /// <summary>
  /// Takes out the faces of kind person of a minnex item that are the heads of its animals, inside the engine write
  /// transaction, and keeps the count of its face detection to the faces it keeps. Returns how many were taken out.
  /// </summary>
  public static int TakeOut(SqliteCommand command, string minnexItemId, IReadOnlyList<FaceBox> animals, IReadOnlyList<FaceBox> persons, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    if (animals.Count == 0)
    {
      return 0;
    }

    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var heads = FaceRecords.FacesOf(connection, minnexItemId, command.Transaction)
        .Where(face => face.DetectionSource != FaceSchema.DetectionSourceManual && face.State == FaceSchema.StateCurrent && IsAnimalHead(face.Box, animals, persons))
        .ToList();
    foreach (var face in heads)
    {
      if (FaceRecords.HasIntent(command, face.Id))
      {
        FaceRecords.Execute(command, "UPDATE faces SET state = 'lost', updated_at = $now WHERE ordinal = $ordinal;", ("$now", now), ("$ordinal", face.Ordinal));
        FaceRecords.ForgetDerived(command, face.Ordinal, face.Id);
      }
      else
      {
        FaceRecords.Delete(command, face.Ordinal, face.Id);
      }
    }

    if (heads.Count > 0)
    {
      FaceRecords.Execute(
          command,
          """
          UPDATE face_detections
          SET face_count = (SELECT COUNT(*) FROM faces
                            WHERE minnex_item_id = $item AND kind = 'person' AND detection_source = 'auto' AND state = 'current'),
              state = CASE WHEN EXISTS (SELECT 1 FROM faces
                                        WHERE minnex_item_id = $item AND kind = 'person' AND detection_source = 'auto' AND state = 'current')
                           THEN 'detected' ELSE 'no_faces' END
          WHERE minnex_item_id = $item AND state IN ('detected', 'no_faces');
          """,
          ("$item", minnexItemId));
    }

    return heads.Count;
  }
}
