using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A face known before detection ran again: its permanent id, its box, the revision it was found on (none for a face
/// the user drew on the picture shown), whether user intent names it (an answer, a person it is not, a face kept apart
/// from it, a portrait) and whether detection no longer finds it (lost).
/// </summary>
public sealed record KnownFace(string FaceId, FaceBox Box, string? RevisionId = null, bool HasIntent = false, bool Lost = false);

/// <summary>A known face carried to a new detection, with the overlap that decided it.</summary>
public sealed record FaceIdentityMatch(string FaceId, int DetectedIndex, double IntersectionOverUnion);

/// <summary>
/// Face ids are permanent. When faces are detected again (another model, another canonical copy or
/// revision, a turned picture), each known face moves to a new face whose box overlaps it, when the
/// intersection over union is above 0.25; each new face takes at most one known face. The faces of each other known
/// revision are first turned the quarter turns that overlap the new faces clearly most (<see cref="BestTurn"/>), so a
/// file that shows the picture turned still hands its faces on; the faces of the revision detected again and the faces
/// the user drew are never turned. Overlaps of 0.5 or more, the same face found again, are matched first; among them
/// a face the user answered or otherwise named goes first, so its answer stays with the face shown, then a face
/// detection still finds before a lost one, then the best overlap, then the face found first. A known face without a
/// match keeps its id and its box. Both sets of boxes must be in the frame of the upright picture; a box found on a
/// picture turned by the user is turned back with <see cref="FaceBox.TurnClockwise"/> first.
/// </summary>
public static class FaceIdentity
{
  public const double MatchThreshold = 0.25;
  public const string IdPrefix = "face_";

  public static string NewFaceId() => IdPrefix + Guid.NewGuid().ToString("N");

  /// <param name="revisionId">The revision the faces were detected on now; its known faces are never turned.</param>
  public static IReadOnlyList<FaceIdentityMatch> Match(IReadOnlyList<KnownFace> known, IReadOnlyList<FaceBox> detected, string? revisionId = null)
  {
    ArgumentNullException.ThrowIfNull(known);
    ArgumentNullException.ThrowIfNull(detected);
    var boxes = TurnedToward(known, detected, revisionId);
    var pairs = new List<(double Overlap, int Known, int Detected)>();
    for (var k = 0; k < known.Count; k++)
    {
      for (var d = 0; d < detected.Count; d++)
      {
        var overlap = boxes[k].IntersectionOverUnion(detected[d]);
        if (overlap > MatchThreshold)
        {
          pairs.Add((overlap, k, d));
        }
      }
    }

    var knownTaken = new bool[known.Count];
    var detectedTaken = new bool[detected.Count];
    var matches = new List<FaceIdentityMatch>();
    foreach (var pair in pairs
            .OrderByDescending(pair => pair.Overlap >= FaceLearningSession.SameFaceOverlap)
            .ThenByDescending(pair => known[pair.Known].HasIntent)
            .ThenBy(pair => known[pair.Known].Lost)
            .ThenByDescending(pair => pair.Overlap)
            .ThenBy(pair => pair.Known)
            .ThenBy(pair => pair.Detected))
    {
      if (knownTaken[pair.Known] || detectedTaken[pair.Detected])
      {
        continue;
      }

      knownTaken[pair.Known] = true;
      detectedTaken[pair.Detected] = true;
      matches.Add(new FaceIdentityMatch(known[pair.Known].FaceId, pair.Detected, pair.Overlap));
    }

    return matches;
  }

  /// <summary>The id of each detected face: the known face it matched, or a new id.</summary>
  /// <param name="revisionId">The revision the faces were detected on now; its known faces are never turned.</param>
  public static IReadOnlyList<string> AssignIds(IReadOnlyList<KnownFace> known, IReadOnlyList<FaceBox> detected, string? revisionId = null)
  {
    var ids = new string?[detected.Count];
    foreach (var match in Match(known, detected, revisionId))
    {
      ids[match.DetectedIndex] = match.FaceId;
    }

    return ids.Select(id => id ?? NewFaceId()).ToList();
  }

  /// <summary>
  /// The quarter turns, clockwise, that bring the boxes of one picture onto the faces of another: the turn whose
  /// boxes overlap the other faces most in total, each box and each face counted once, best overlaps first. A turn
  /// must beat leaving the boxes as they are by more than a weak match (0.25), so the jitter of faces placed
  /// symmetrically about the middle never turns a picture. Without such a turn, none.
  /// </summary>
  public static int BestTurn(IReadOnlyList<FaceBox> boxes, IReadOnlyList<FaceBox> onto)
  {
    ArgumentNullException.ThrowIfNull(boxes);
    ArgumentNullException.ThrowIfNull(onto);
    var unturned = Overlap(boxes, onto, 0);
    var (best, bestTotal) = (0, unturned);
    for (var turn = 1; turn < 4; turn++)
    {
      var total = Overlap(boxes, onto, turn);
      if (total > bestTotal + 1e-9)
      {
        (best, bestTotal) = (turn, total);
      }
    }

    return bestTotal > unturned + MatchThreshold ? best : 0;
  }

  /// <summary>The total overlap of the boxes turned, matched one to one with the faces, best overlaps first.</summary>
  private static double Overlap(IReadOnlyList<FaceBox> boxes, IReadOnlyList<FaceBox> onto, int turn)
  {
    var pairs = new List<(double Overlap, int Box, int Onto)>();
    for (var b = 0; b < boxes.Count; b++)
    {
      var turned = boxes[b].TurnClockwise(turn);
      for (var o = 0; o < onto.Count; o++)
      {
        var overlap = turned.IntersectionOverUnion(onto[o]);
        if (overlap > 0)
        {
          pairs.Add((overlap, b, o));
        }
      }
    }

    var boxTaken = new bool[boxes.Count];
    var ontoTaken = new bool[onto.Count];
    var total = 0.0;
    foreach (var pair in pairs.OrderByDescending(pair => pair.Overlap).ThenBy(pair => pair.Box).ThenBy(pair => pair.Onto))
    {
      if (boxTaken[pair.Box] || ontoTaken[pair.Onto])
      {
        continue;
      }

      boxTaken[pair.Box] = true;
      ontoTaken[pair.Onto] = true;
      total += pair.Overlap;
    }

    return total;
  }

  /// <summary>
  /// The known boxes, the faces of each other revision turned the quarter turns that overlap the detected faces most;
  /// the faces of the revision detected now and the faces the user drew stay as they are.
  /// </summary>
  private static FaceBox[] TurnedToward(IReadOnlyList<KnownFace> known, IReadOnlyList<FaceBox> detected, string? revisionId)
  {
    var boxes = known.Select(face => face.Box).ToArray();
    foreach (var revision in Enumerable.Range(0, known.Count)
        .Where(index => known[index].RevisionId is { } own && own != revisionId)
        .GroupBy(index => known[index].RevisionId!, StringComparer.Ordinal))
    {
      var turn = BestTurn(revision.Select(index => known[index].Box).ToArray(), detected);
      foreach (var index in revision)
      {
        boxes[index] = known[index].Box.TurnClockwise(turn);
      }
    }

    return boxes;
  }
}
