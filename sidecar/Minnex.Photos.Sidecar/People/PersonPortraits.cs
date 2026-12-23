namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// A person's portrait: a face region in a minnex item (Face is −1 for a metadata region with no detected face), or,
/// without any, a photo of them (no box).
/// </summary>
public readonly record struct Portrait(
    int Person,
    int Item,
    int Face,
    float CentreX,
    float CentreY,
    float Width,
    float Height,
    float Score,
    bool IsLookAgain = false,
    bool HasOtherPersonConflict = false)
{
  public bool IsPhoto => Width <= 0;
}

public static class PersonPortraits
{
  public const float IdealWidth = 0.45f;
  public const float AloneBonus = 1.1f;

  /// <summary>The fewest minnex items one worker reads when portraits are built side by side.</summary>
  private const int RangeItems = 4_096;

  /// <summary>
  /// Framing score for a metadata box (or fallback without detected face quality): min(w, 0.45), times (0.45 / w)²
  /// when w is over 0.45 (a face that fills the frame shows only its middle), times 1.1 when alone in the photo.
  /// </summary>
  public static float Score(float width, bool alone)
  {
    var score = Math.Min(width, IdealWidth) * (width > IdealWidth ? MathF.Pow(IdealWidth / width, 2) : 1f);
    return alone ? score * AloneBonus : score;
  }

  /// <summary>
  /// Strict portrait tier (smaller wins):
  /// 0 = user-chosen face;
  /// 1 = detected face not flagged <see cref="FaceFitBand.LookAgain"/>;
  /// 2 = detected <see cref="FaceFitBand.LookAgain"/> face without an <c>OtherPerson</c> conflict;
  /// 3 = detected <see cref="FaceFitBand.LookAgain"/> face with an <c>OtherPerson</c> conflict;
  /// 4 = unmatched metadata box (<c>Face &lt; 0</c>);
  /// 5 = boxless photo.
  /// </summary>
  internal static int Tier(Portrait portrait) =>
      float.IsPositiveInfinity(portrait.Score) ? 0
      : portrait.IsPhoto ? 5
      : portrait.Face < 0 ? 4
      : !portrait.IsLookAgain ? 1
      : !portrait.HasOtherPersonConflict ? 2
      : 3;

  /// <summary>Whether two portraits sit in the same strict tier (so score and item-order tie-breaking applies).</summary>
  internal static bool SameTier(Portrait a, Portrait b) => Tier(a) == Tier(b);

  /// <summary>
  /// Whether <paramref name="candidate"/> outranks <paramref name="held"/> as a portrait:
  /// user-chosen faces always win; any non-<see cref="FaceFitBand.LookAgain"/> detected face strictly beats any
  /// <see cref="FaceFitBand.LookAgain"/> detected face; within <see cref="FaceFitBand.LookAgain"/>, uncontested faces
  /// strictly beat conflicted faces; any detected face beats an unmatched metadata box, which beats a boxless photo;
  /// within the same tier, higher score wins.
  /// </summary>
  public static bool IsBetter(Portrait candidate, Portrait held)
  {
    var candidateTier = Tier(candidate);
    var heldTier = Tier(held);
    if (candidateTier != heldTier)
    {
      return candidateTier < heldTier;
    }

    return candidate.Score > held.Score;
  }

  /// <summary>
  /// Intrinsic visual quality of a detected face (0..~2.5), shared by person portraits, unknown group collages,
  /// and unnamed circle covers: combines pixel resolution, sharpness, head turn (yaw), detection score,
  /// expression (open eyes, smile, gaze; heavy penalties for closed eyes and <c>not_fitted</c>), eyewear
  /// (penalising sunglasses), and frame-edge clipping.
  /// </summary>
  public static float FaceIntrinsicQuality(FaceLearningFaces faces, int face)
  {
    var px = faces.Px[face];
    var pxFactor = px <= 0 ? 0.1f : Math.Clamp(0.25f + (0.75f * ((px - 32f) / 128f)), 0.20f, 1.10f);

    var rawSharpness = faces.Sharpness[face];
    var sharpnessFactor = rawSharpness > 0f
        ? Math.Clamp(MathF.Log10(1f + rawSharpness) / 2.5f, 0.15f, 1.15f)
        : 0.50f;

    var absYaw = MathF.Abs(faces.Yaw[face]);
    var yawFactor = absYaw <= 0.25f ? 1.0f : Math.Clamp(1.0f - ((absYaw - 0.25f) * 0.90f), 0.30f, 1.0f);

    var detScore = faces.Score[face];
    var scoreFactor = detScore <= 0f ? 0.50f : detScore >= FaceQuality.GoodMinimumScore ? 1.0f : Math.Clamp(detScore / FaceQuality.GoodMinimumScore, 0.35f, 1.0f);

    var expressionFactor = 1.0f;
    if (faces.VisualQuality is { } qualities && (uint)face < (uint)qualities.Length)
    {
      var q = qualities[face];
      if (q.HasExpression)
      {
        if (q.NotFitted)
        {
          expressionFactor *= 0.35f;
        }
        else
        {
          var eyesFactor = q.EyesOpen < 0.45f
              ? 0.25f + (0.45f * q.EyesOpen)
              : 0.75f + (0.25f * q.EyesOpen);
          expressionFactor *= eyesFactor * (1.0f + (0.12f * q.Smile) + (0.15f * q.Gaze));
        }
      }

      if (q.Sunglasses)
      {
        expressionFactor *= 0.60f;
      }
    }

    var edgeFactor = 1.0f;
    if (faces.Boxes is { } boxes && ((face * 4) + 3) < boxes.Length)
    {
      var o = face * 4;
      var cx = boxes[o];
      var cy = boxes[o + 1];
      var w = boxes[o + 2];
      var h = boxes[o + 3];
      if (w > 0f && h > 0f)
      {
        var minMargin = MathF.Min(MathF.Min(cx - (w * 0.5f), 1f - (cx + (w * 0.5f))), MathF.Min(cy - (h * 0.5f), 1f - (cy + (h * 0.5f))));
        if (minMargin < -0.02f)
        {
          edgeFactor = 0.35f;
        }
        else if (minMargin < 0.02f)
        {
          edgeFactor = 0.55f;
        }
      }
    }

    return pxFactor * sharpnessFactor * yawFactor * scoreFactor * expressionFactor * edgeFactor;
  }

  /// <summary>
  /// Full portrait score for one detected face: framing score, intrinsic face quality (size, sharpness, yaw,
  /// expression, eyewear, edge clipping), photo exposure (penalising very dark or blown-out frames), fit band
  /// and ownership trust, photo <c>pick_score</c>, and a gentle <c>1.1×</c> solo tie-breaker.
  /// </summary>
  public static float ScoreFace(
          FaceLearningSession session,
          int face,
          int item,
          float width,
          bool alone,
          FaceFitBand? fitBand = null)
  {
    var framing = Score(width, alone);
    var quality = FaceIntrinsicQuality(session.Faces, face);

    var exposureFactor = 1.0f;
    var pickFactor = 1.0f;
    if ((uint)item < (uint)session.Items.Count)
    {
      var itemInfo = session.Items[item];
      if (float.IsFinite(itemInfo.Lightness))
      {
        exposureFactor = itemInfo.Lightness is < 25f or > 85f ? 0.65f
            : itemInfo.Lightness is >= 30f and <= 75f ? 1.06f
            : 0.95f;
      }

      if (float.IsFinite(itemInfo.PickScore))
      {
        pickFactor = itemInfo.PickScore < 0f
            ? 0.45f
            : 0.85f + (0.30f * Math.Clamp(itemInfo.PickScore / 100f, 0f, 1.2f));
      }
    }

    var trustFactor = 1.0f;
    if (fitBand == FaceFitBand.LookAgain)
    {
      trustFactor *= 0.30f;
    }
    else if (fitBand == FaceFitBand.Probably)
    {
      trustFactor *= 0.88f;
    }

    if ((uint)face < (uint)session.OwnerSource.Length)
    {
      trustFactor *= session.OwnerSource[face] switch
      {
        FaceOwnerSource.User => 1.05f,
        FaceOwnerSource.Automatic => 0.92f,
        _ => 1.0f,
      };
    }

    return framing * quality * exposureFactor * pickFactor * trustFactor;
  }

  /// <summary>
  /// Every person's portrait in one pass. The face the user chose wins while it is still named as that person and its
  /// minnex item is not veiled. Else the highest-scoring real detected face among the person's non-veiled photos,
  /// falling back to unmatched metadata face regions only when the person has zero detected faces, and finally to a
  /// non-veiled photo (portrait-shaped alone, else alone, else any).
  /// </summary>
  /// <remarks>
  /// Ranges of minnex items are read side by side and merged in minnex item order, so a tie goes to the first minnex item
  /// as in one pass over them.
  /// </remarks>
  public static IReadOnlyDictionary<int, Portrait> Build(
          FaceLearningSession session,
          Func<int, bool> isVeiled,
          Func<int, bool> isPortraitShaped,
          IReadOnlyDictionary<int, int>? chosenFaces = null,
          Func<int, FaceFitBand?>? fitBandOf = null,
          Func<int, bool>? hasConflictOf = null)
  {
    var boxes = session.Faces.Boxes ?? throw new InvalidOperationException("Portraits need face boxes.");
    var itemCount = session.Items.Count;
    var rangeSize = Math.Max(RangeItems, (itemCount / (Environment.ProcessorCount * 4)) + 1);
    var parts = new (Dictionary<int, Portrait> Best, Dictionary<int, (int Rank, int Item)> Photos)[(itemCount + rangeSize - 1) / rangeSize];
    Parallel.For(0, parts.Length, range =>
    {
      var rangeBest = new Dictionary<int, Portrait>();
      var rangePhotos = new Dictionary<int, (int Rank, int Item)>();
      for (var item = range * rangeSize; item < Math.Min(itemCount, (range + 1) * rangeSize); item++)
      {
        var people = session.ItemPeople[item];
        if (people.Length == 0 || isVeiled(item))
        {
          continue;
        }

        var alone = people.Length == 1;
        var portraitShaped = isPortraitShaped(item);
        foreach (var presence in people)
        {
          OfferPhoto(rangePhotos, presence.Person, (alone && portraitShaped ? 0 : alone ? 1 : 2, item));
        }

        foreach (var region in RegionsIn(session, item, fitBandOf, hasConflictOf))
        {
          Offer(rangeBest, region);
        }
      }

      parts[range] = (rangeBest, rangePhotos);
    });

    var best = new Dictionary<int, Portrait>();
    var photos = new Dictionary<int, (int Rank, int Item)>();
    foreach (var (rangeBest, rangePhotos) in parts)
    {
      foreach (var candidate in rangeBest.Values)
      {
        Offer(best, candidate);
      }

      foreach (var (person, photo) in rangePhotos)
      {
        OfferPhoto(photos, person, photo);
      }
    }

    foreach (var (person, face) in chosenFaces ?? new Dictionary<int, int>())
    {
      if (face >= 0 && face < session.Owner.Length && session.Owner[face] == person && !isVeiled(session.Faces.Item[face]))
      {
        var o = face * 4;
        best[person] = new Portrait(person, session.Faces.Item[face], face, boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3], float.PositiveInfinity);
      }
    }

    foreach (var (person, (_, item)) in photos)
    {
      best.TryAdd(person, new Portrait(person, item, -1, 0, 0, 0, 0, 0));
    }

    return best;
  }

  /// <summary>
  /// The face regions of one minnex item as portrait candidates with their scores: detected faces owned by each person
  /// first (never outranked by an unmatched metadata box), then unmatched metadata regions not contradicted by answers.
  /// </summary>
  public static List<Portrait> RegionsIn(
          FaceLearningSession session,
          int item,
          Func<int, FaceFitBand?>? fitBandOf = null,
          Func<int, bool>? hasConflictOf = null)
  {
    var boxes = session.Faces.Boxes ?? throw new InvalidOperationException("Portraits need face boxes.");
    var result = new List<Portrait>();
    var people = session.ItemPeople[item];
    if (people.Length == 0)
    {
      return result;
    }

    var alone = people.Length == 1;
    var bestInItem = new Dictionary<int, Portrait>();
    var itemFaces = session.ItemFaces.FacesOf(item);

    foreach (var face in itemFaces)
    {
      var person = session.Owner[face];
      if (person < 0)
      {
        continue;
      }

      var o = face * 4;
      var fitBand = fitBandOf?.Invoke(face);
      var isLookAgain = fitBand == FaceFitBand.LookAgain;
      var hasConflict = isLookAgain && (hasConflictOf?.Invoke(face) ?? false);
      var score = ScoreFace(session, face, item, boxes[o + 2], alone, fitBand);
      var candidate = new Portrait(person, item, face, boxes[o], boxes[o + 1], boxes[o + 2], boxes[o + 3], score, isLookAgain, hasConflict);
      if (!bestInItem.TryGetValue(person, out var held) || IsBetter(candidate, held))
      {
        bestInItem[person] = candidate;
      }
    }

    var regions = session.Names[item].Regions ?? [];
    for (var r = 0; r < regions.Length; r++)
    {
      var region = regions[r];
      if (region.Width <= 0 || region.Height <= 0 || !session.IsFaced(item, region.Person) || Contradicted(session, itemFaces, r))
      {
        continue;
      }

      var matchedFace = MatchedFace(session, itemFaces, r);
      if (matchedFace >= 0)
      {
        // Already scored from the real detected face above; skip duplicate.
        continue;
      }

      if (!bestInItem.ContainsKey(region.Person))
      {
        bestInItem[region.Person] = new Portrait(region.Person, item, -1, region.CentreX, region.CentreY, region.Width, region.Height, Score(region.Width, alone));
      }
    }

    result.AddRange(bestInItem.Values);
    return result;
  }

  private static void Offer(Dictionary<int, Portrait> best, Portrait candidate)
  {
    if (!best.TryGetValue(candidate.Person, out var held) || IsBetter(candidate, held))
    {
      best[candidate.Person] = candidate;
    }
  }

  private static void OfferPhoto(Dictionary<int, (int Rank, int Item)> photos, int person, (int Rank, int Item) photo)
  {
    if (!photos.TryGetValue(person, out var held) || photo.Rank < held.Rank)
    {
      photos[person] = photo;
    }
  }

  private static bool Contradicted(FaceLearningSession session, ReadOnlySpan<int> itemFaces, int region)
  {
    foreach (var face in itemFaces)
    {
      if (session.MatchedRegionOf(face) == region && session.Owner[face] != session.MetadataPersonOf(face))
      {
        return true;
      }
    }

    return false;
  }

  private static int MatchedFace(FaceLearningSession session, ReadOnlySpan<int> itemFaces, int region)
  {
    foreach (var face in itemFaces)
    {
      if (session.MatchedRegionOf(face) == region)
      {
        return face;
      }
    }

    return -1;
  }
}
