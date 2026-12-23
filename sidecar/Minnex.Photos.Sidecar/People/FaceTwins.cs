namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// Twin faces: the same face in copies, edited versions or burst frames of one moment, in different minnex items.
/// Two faces are twins when their minnex items share a moment (the same near-duplicate group, the same stack, or
/// the same recorded capture second; a missing key never matches) and one is among the other's nearest faces with
/// similarity 0.82 or more. Twins join transitively. A review shows each twin set as one tile, and an answer on it
/// covers every face in it. Only capture times and stack membership decide the moment, never file names. Animal faces
/// are twins from their set's <see cref="FaceLearningSet.TwinSimilarity"/> (the species' link).
/// </summary>
public static class FaceTwins
{
  public const float MinimumSimilarity = 0.82f;

  /// <summary>Per face, its twin set: the lowest face number in the set (a face without twins is its own set).</summary>
  public static int[] Find(FaceLearningFaces faces, FaceNeighbourTable neighbours, IReadOnlyList<FaceLearningItem> items, IReadOnlyList<FaceLearningSet>? sets = null)
  {
    var parent = new int[faces.Count];
    for (var face = 0; face < parent.Length; face++)
    {
      parent[face] = face;
    }

    for (var face = 0; face < faces.Count; face++)
    {
      var ids = neighbours.Faces(face);
      var sims = neighbours.Similarities(face);
      var item = faces.Item[face];
      var minimum = sets is null ? MinimumSimilarity : sets[(int)faces.SetOf(face)].TwinSimilarity;
      for (var j = 0; j < ids.Length; j++)
      {
        if (sims[j] < minimum)
        {
          break;
        }

        var other = ids[j];
        var otherItem = faces.Item[other];
        if (otherItem == item || !SameMoment(items[item], items[otherItem]))
        {
          continue;
        }

        var a = Find(parent, face);
        var b = Find(parent, other);
        if (a != b)
        {
          // The lower face stays the set's number.
          parent[Math.Max(a, b)] = Math.Min(a, b);
        }
      }
    }

    for (var face = 0; face < parent.Length; face++)
    {
      parent[face] = Find(parent, face);
    }

    return parent;
  }

  public static bool SameMoment(FaceLearningItem a, FaceLearningItem b) =>
          (a.DuplicateGroupId is { } dupA && dupA == b.DuplicateGroupId)
          || (a.StackId is { } stackA && stackA == b.StackId)
          || (a.CaptureSecond is { } secondA && secondA == b.CaptureSecond);

  private static int Find(int[] parent, int face)
  {
    while (parent[face] != face)
    {
      parent[face] = parent[parent[face]];
      face = parent[face];
    }

    return face;
  }
}
