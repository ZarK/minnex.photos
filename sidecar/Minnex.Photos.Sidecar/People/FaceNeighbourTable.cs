namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// Each face's nearest faces, nearest first: up to K rows of (face, similarity). Learning looks only at these
/// lists, so it never compares every face with every other. A row may be shorter than K when the library holds
/// fewer faces; empty slots hold face -1.
/// </summary>
public sealed class FaceNeighbourTable
{
  public const int DefaultK = 32;
  private readonly int[] faces;
  private readonly float[] similarities;
  private readonly int[] counts;

  public FaceNeighbourTable(int faceCount, int k, int[] faces, float[] similarities)
  {
    ArgumentNullException.ThrowIfNull(faces);
    ArgumentNullException.ThrowIfNull(similarities);
    if (k <= 0 || faces.Length != faceCount * k || similarities.Length != faceCount * k)
    {
      throw new ArgumentException("A neighbour table needs K slots of face and similarity per face.");
    }

    FaceCount = faceCount;
    K = k;
    this.faces = faces;
    this.similarities = similarities;
    counts = new int[faceCount];
    for (var face = 0; face < faceCount; face++)
    {
      var row = face * k;
      var count = 0;
      while (count < k && faces[row + count] >= 0)
      {
        count++;
      }

      counts[face] = count;
    }
  }

  public int FaceCount { get; }

  public int K { get; }

  /// <summary>Builds the table from similarities stored as int8 × 127, as the neighbour sweep keeps them.</summary>
  public static FaceNeighbourTable FromInt8(int faceCount, int k, int[] faces, sbyte[] similarities)
  {
    ArgumentNullException.ThrowIfNull(similarities);
    var values = new float[similarities.Length];
    for (var i = 0; i < values.Length; i++)
    {
      values[i] = similarities[i] / 127f;
    }

    return new FaceNeighbourTable(faceCount, k, faces, values);
  }

  public ReadOnlySpan<int> Faces(int face) => faces.AsSpan(face * K, counts[face]);

  public ReadOnlySpan<float> Similarities(int face) => similarities.AsSpan(face * K, counts[face]);

  /// <summary>
  /// The most any face outside this face's list can be alike: the similarity of its K-th nearest face.
  /// A row that is not full already holds every other face, so nothing outside it binds (−1).
  /// </summary>
  public float Bound(int face) => counts[face] == K ? similarities[(face * K) + K - 1] : -1f;

  /// <summary>For each face, the faces that hold it in their lists (the reverse of the table).</summary>
  public FaceReverseNeighbours BuildReverse()
  {
    var offsets = new int[FaceCount + 1];
    for (var face = 0; face < FaceCount; face++)
    {
      foreach (var other in Faces(face))
      {
        offsets[other + 1]++;
      }
    }

    for (var face = 0; face < FaceCount; face++)
    {
      offsets[face + 1] += offsets[face];
    }

    var cursor = offsets.AsSpan(0, FaceCount).ToArray();
    var holders = new int[offsets[FaceCount]];
    for (var face = 0; face < FaceCount; face++)
    {
      foreach (var other in Faces(face))
      {
        holders[cursor[other]++] = face;
      }
    }

    return new FaceReverseNeighbours(offsets, holders);
  }
}

public sealed class FaceReverseNeighbours
{
  private readonly int[] offsets;
  private readonly int[] holders;

  internal FaceReverseNeighbours(int[] offsets, int[] holders)
  {
    this.offsets = offsets;
    this.holders = holders;
  }

  /// <summary>The faces whose nearest-face lists hold this face.</summary>
  public ReadOnlySpan<int> HoldersOf(int face) => holders.AsSpan(offsets[face], offsets[face + 1] - offsets[face]);
}
