namespace Minnex.Photos.Sidecar.People;

/// <summary>Where a face's owner comes from. There is no group source: names are never stored against a group.</summary>
public enum FaceOwnerSource : byte
{
  None = 0,
  User = 1,
  Metadata = 2,
  Automatic = 3,
}

public enum AutomaticNamingRule : byte
{
  /// <summary>Rule a: the nearest named faces are one person's, and the face's likeness agrees.</summary>
  ByNeighbours = 1,

  /// <summary>Rule b: the face is compared directly with the person's best reference faces.</summary>
  Direct = 2,
}

/// <summary>A name the engine gave a face without asking. It is derived data, never intent, and never a reference.</summary>
public readonly record struct AutomaticFaceName(int Person, AutomaticNamingRule Rule, float Likeness, float Margin, int Pass);

/// <summary>A named box from a file copy's metadata (an MWG region). It is not a face; it names the detected face it overlaps.</summary>
public readonly record struct MetadataFaceRegion(int Person, float CentreX, float CentreY, float Width, float Height);

/// <summary>
/// The names a minnex item's metadata holds: face regions, persons named without a box (tagged), and the persons of
/// faces the user drew by hand.
/// </summary>
public readonly record struct FaceItemNames(
        MetadataFaceRegion[]? Regions = null,
        int[]? Tagged = null,
        int[]? ManualFacePersons = null)
{
  /// <summary>Whether a face region, a tag or a drawn face names the person.</summary>
  public bool Mentions(int person) =>
          (Regions is not null && Array.Exists(Regions, region => region.Person == person))
          || (Tagged is not null && Array.IndexOf(Tagged, person) >= 0)
          || (ManualFacePersons is not null && Array.IndexOf(ManualFacePersons, person) >= 0);
}

/// <summary>
/// One person or pet in one minnex item: with a face or a face region of theirs in it, or only tagged,
/// and whether any active name region of theirs in the item matched no detected face.
/// </summary>
public readonly record struct PersonPresence(int Person, bool Faced, bool UnmatchedRegion = false);

public static class FaceOwnership
{
  public const float RegionMatchOverlap = 0.25f;

  /// <summary>
  /// Minimum share of a pet metadata region (such as Apple Photos' head-only Pet box) that must lie inside a
  /// full-body detected animal box to match it when pure IoU is below <see cref="RegionMatchOverlap"/>.
  /// </summary>
  public const float PetRegionMatchContainment = 0.50f;

  /// <summary>Intersection over union of two [centre x, centre y, width, height] boxes.</summary>
  public static float IntersectionOverUnion(
          float ax, float ay, float aw, float ah,
          float bx, float by, float bw, float bh)
  {
    var ix = Math.Max(0f, Math.Min(ax + (aw / 2), bx + (bw / 2)) - Math.Max(ax - (aw / 2), bx - (bw / 2)));
    var iy = Math.Max(0f, Math.Min(ay + (ah / 2), by + (bh / 2)) - Math.Max(ay - (ah / 2), by - (bh / 2)));
    var intersection = ix * iy;
    return intersection / ((aw * ah) + (bw * bh) - intersection + 1e-9f);
  }

  /// <summary>Share of the inner [centre x, centre y, width, height] box's area that lies inside the outer box.</summary>
  public static float Containment(
          float innerX, float innerY, float innerW, float innerH,
          float outerX, float outerY, float outerW, float outerH)
  {
    var area = innerW * innerH;
    if (area <= 0f)
    {
      return 0f;
    }

    var ix = Math.Max(0f, Math.Min(innerX + (innerW / 2), outerX + (outerW / 2)) - Math.Max(innerX - (innerW / 2), outerX - (outerW / 2)));
    var iy = Math.Max(0f, Math.Min(innerY + (innerH / 2), outerY + (outerH / 2)) - Math.Max(innerY - (innerH / 2), outerY - (outerH / 2)));
    return (ix * iy) / (area + 1e-9f);
  }

  /// <summary>
  /// Matches each metadata face region of every item to the detected face it overlaps best, when the overlap is
  /// above 0.25 — or, for a pet region (which tools like Apple Photos draw tightly around a pet's head), when at
  /// least <see cref="PetRegionMatchContainment"/> of the region lies inside a full-body animal box — among the faces
  /// of the kind of the region's person (a person's region names a person's face, a pet's region an animal face of
  /// any detected species). A region without a positive width and height is ignored. When two regions reach one face,
  /// the better match keeps it. Returns the matched region per face (−1 for none).
  /// </summary>
  public static int[] MatchRegions(FaceLearningFaces faces, FaceItemIndex itemFaces, IReadOnlyList<FaceItemNames> names, IReadOnlyList<LearningPerson>? persons = null, int onlyItem = -1)
  {
    var boxes = faces.Boxes ?? throw new InvalidOperationException("Matching face regions needs face boxes.");
    var matched = new int[faces.Count];
    Array.Fill(matched, -1);
    var bestMatchScore = new float[faces.Count];
    for (var item = onlyItem < 0 ? 0 : onlyItem; item < (onlyItem < 0 ? names.Count : onlyItem + 1); item++)
    {
      var regions = names[item].Regions;
      if (regions is null)
      {
        continue;
      }

      for (var r = 0; r < regions.Length; r++)
      {
        var region = regions[r];
        if (region.Width <= 0 || region.Height <= 0)
        {
          continue;
        }

        var best = 0f;
        var bestFace = -1;
        var petRegion = persons is not null && region.Person >= 0 && region.Person < persons.Count && persons[region.Person].Pet;
        foreach (var face in itemFaces.FacesOf(item))
        {
          if ((faces.SetOf(face) != FaceSetKind.Person) != petRegion)
          {
            continue;
          }

          var o = face * 4;
          var iou = IntersectionOverUnion(
                  boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3],
                  region.CentreX, region.CentreY, region.Width, region.Height);
          float score;
          if (iou > RegionMatchOverlap)
          {
            score = 1f + iou;
          }
          else if (petRegion)
          {
            var inside = Containment(
                    region.CentreX, region.CentreY, region.Width, region.Height,
                    boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3]);
            if (inside < PetRegionMatchContainment)
            {
              continue;
            }

            score = (inside * 0.5f) + iou;
          }
          else
          {
            continue;
          }

          if (score > best)
          {
            best = score;
            bestFace = face;
          }
        }

        if (bestFace >= 0 && (matched[bestFace] < 0 || best > bestMatchScore[bestFace]))
        {
          matched[bestFace] = r;
          bestMatchScore[bestFace] = best;
        }
      }
    }

    return matched;
  }

  /// <summary>
  /// Who a face belongs to, in this order: the user's answer (a non-person answer means nobody, and nothing
  /// below applies); a metadata region's person; an automatic name, unless naming is off or the person was rejected
  /// for the face. A person who is merged away or removed owns nothing, nor does a person of another kind than the
  /// face (<paramref name="faceSet"/>): a pet owns animal faces of every detected species, a person only people's faces.
  /// </summary>
  public static (int Person, FaceOwnerSource Source) Resolve(
          int face,
          FaceIntentState intents,
          int metadataPerson,
          AutomaticFaceName? automatic,
          IReadOnlyList<LearningPerson> persons,
          FaceSetKind faceSet = FaceSetKind.Person)
  {
    var answer = intents.Answer[face];
    if (answer != FaceAnswer.NoAnswer)
    {
      var person = intents.AnswerPerson[face];
      return answer == FaceAnswer.Person && Fits(persons, person, faceSet) ? (person, FaceOwnerSource.User) : (-1, FaceOwnerSource.None);
    }

    if (metadataPerson >= 0)
    {
      return Fits(persons, metadataPerson, faceSet) ? (metadataPerson, FaceOwnerSource.Metadata) : (-1, FaceOwnerSource.None);
    }

    if (automatic is { } name && intents.AutomaticNaming && !intents.IsRejected(face, name.Person) && Fits(persons, name.Person, faceSet))
    {
      return (name.Person, FaceOwnerSource.Automatic);
    }

    return (-1, FaceOwnerSource.None);
  }

  /// <summary>
  /// The people in one minnex item. A face with an owner puts its person in the item. When the metadata named a face
  /// and its owner is now someone else, that region leaves the item, and the region's person leaves it too when it
  /// was their only region there. Persons named without a box stay tagged; drawn faces count as faces. A pet's region
  /// that names no detected face puts the pet in the item as tagged, as the pets the user put a photo with are.
  /// </summary>
  public static PersonPresence[] ResolveItemPeople(
          ReadOnlySpan<int> itemFaces,
          FaceItemNames names,
          ReadOnlySpan<int> owner,
          ReadOnlySpan<int> matchedRegion,
          IReadOnlyList<LearningPerson> persons)
  {
    var regions = names.Regions ?? [];
    var dropped = regions.Length == 0 ? null : new bool[regions.Length];
    var matched = regions.Length == 0 ? null : new bool[regions.Length];
    var contradicted = new List<int>();
    foreach (var face in itemFaces)
    {
      var r = matchedRegion[face];
      if (r >= 0 && r < regions.Length)
      {
        matched![r] = true;
        if (owner[face] != regions[r].Person)
        {
          dropped![r] = true;
          contradicted.Add(regions[r].Person);
        }
      }
    }

    var faced = new List<int>();
    var taggedPets = new List<int>();
    var unmatched = new HashSet<int>();
    for (var r = 0; r < regions.Length; r++)
    {
      if (!dropped![r] && regions[r].Width > 0 && regions[r].Height > 0)
      {
        var person = regions[r].Person;
        if (!matched![r] && IsActive(persons, person))
        {
          unmatched.Add(person);
        }

        AddActive(!matched![r] && IsPet(persons, person) ? taggedPets : faced, person, persons);
      }
    }

    foreach (var face in itemFaces)
    {
      if (owner[face] >= 0)
      {
        AddActive(faced, owner[face], persons);
      }
    }

    foreach (var person in names.ManualFacePersons ?? [])
    {
      AddActive(faced, person, persons);
    }

    var result = new List<PersonPresence>(faced.Count + taggedPets.Count + (names.Tagged?.Length ?? 0));
    foreach (var person in faced)
    {
      result.Add(new PersonPresence(person, true, unmatched.Contains(person)));
    }

    foreach (var person in taggedPets.Concat(names.Tagged ?? []))
    {
      if (IsActive(persons, person) && !faced.Contains(person) && !contradicted.Contains(person) && !result.Exists(p => p.Person == person))
      {
        result.Add(new PersonPresence(person, false, unmatched.Contains(person)));
      }
    }

    return [.. result];
  }

  private static bool IsPet(IReadOnlyList<LearningPerson> persons, int person) =>
          person >= 0 && person < persons.Count && persons[person].Pet;

  private static void AddActive(List<int> list, int person, IReadOnlyList<LearningPerson> persons)
  {
    if (IsActive(persons, person) && !list.Contains(person))
    {
      list.Add(person);
    }
  }

  private static bool IsActive(IReadOnlyList<LearningPerson> persons, int person) =>
          person >= 0 && person < persons.Count && persons[person].Active;

  private static bool Fits(IReadOnlyList<LearningPerson> persons, int person, FaceSetKind faceSet) =>
          person >= 0 && person < persons.Count && persons[person].Fits(faceSet);
}
