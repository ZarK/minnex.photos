using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// Faces nobody has named that learning believes are one person. Derived; it never carries user intent. Faces
/// are in the order they joined: the faces that formed the group, then the weaker faces that joined it after.
/// The key is the group's lowest face number, for display and navigation only.
/// </summary>
public sealed class UnknownFaceGroup
{
  public UnknownFaceGroup(int[] faces, bool[] weak)
  {
    if (faces.Length != weak.Length)
    {
      throw new ArgumentException("Every face of a group needs its weak flag.");
    }

    Faces = faces;
    Weak = weak;
    Key = faces.Length == 0 ? -1 : faces.Min();
  }

  public int Key { get; }

  public int[] Faces { get; }

  public bool[] Weak { get; }

  /// <summary>The group without the faces that fail a test, or null when fewer than 2 faces are left.</summary>
  public UnknownFaceGroup? Keep(Func<int, bool> test)
  {
    var kept = new List<int>(Faces.Length);
    var weak = new List<bool>(Faces.Length);
    for (var i = 0; i < Faces.Length; i++)
    {
      if (test(Faces[i]))
      {
        kept.Add(Faces[i]);
        weak.Add(Weak[i]);
      }
    }

    if (kept.Count < 2)
    {
      return null;
    }

    return kept.Count == Faces.Length ? this : new UnknownFaceGroup([.. kept], [.. weak]);
  }
}

/// <summary>
/// Forms unknown groups by average linkage over nearest faces. Seeds are good free faces without a suggestion.
/// Candidate pairs are good faces where one is among the other's nearest faces at the link or more, taken
/// strongest first in 128 similarity steps. Two groups join only when they share no minnex item, hold no pair the
/// user kept apart, and the mean similarity between the first 12 faces of each reaches the average threshold;
/// a pair of groups that failed stays failed until one of them changes. The larger group takes in the smaller.
/// Groups of 2 or more remain. Then weaker free faces (32 px or more) join the group their nearest faces are in,
/// when its top-three mean reaches the link and beats the next group and the nearest-face bound by 0.05, never
/// a group that already holds a face of their minnex item or a face they are kept apart from, counting faces
/// joined in the same pass. Each learning set groups its own faces with its own link and average (faces of two
/// sets are never nearest faces of each other); an animal set has no size floor for weaker faces.
/// Average linkage keeps one bridging pair of faces from chaining two people together.
/// </summary>
public static class UnknownFaceGrouping
{
  public const int MinimumGroupSize = 2;
  public const int LinkageSample = 12;
  public const int SimilaritySteps = 128;
  public const int WeakMinimumPx = 32;
  public const float WeakMargin = 0.05f;
  private const int D = FaceEmbeddingMatrix.Dimensions;

  /// <summary>Runs a regrouping; null when <paramref name="cancelled"/> reports that a newer pass started.</summary>
  public static IReadOnlyList<UnknownFaceGroup>? Run(FaceLearningSession session, Func<bool> cancelled)
  {
    var faces = session.Faces;
    var neighbours = session.Neighbours;
    // Kept-apart pairs are read once, so answers written while a regrouping runs never reach it half-way.
    var apart = session.Intents.SnapshotKeptApart();
    var links = session.Sets.Select(set => set.Link).ToArray();
    var averages = session.Sets.Select(set => set.Average).ToArray();
    var n = faces.Count;
    var candidate = new bool[n];
    var good = new bool[n];
    for (var face = 0; face < n; face++)
    {
      candidate[face] = session.IsFree(face) && session.SuggestionPerson[face] < 0;
      good[face] = candidate[face] && FaceQuality.IsGood(faces, face, session.SharpnessFloor);
    }

    var pairs = CandidatePairs(neighbours, good, faces, links);
    if (cancelled())
    {
      return null;
    }

    var state = new LinkageState(faces, apart, good);
    for (var p = 0; p < pairs.Length; p += 2)
    {
      if ((p & 0xFFFFF) == 0 && cancelled())
      {
        return null;
      }

      state.TryJoin(pairs[p], pairs[p + 1], averages[(int)faces.SetOf(pairs[p])]);
    }

    var built = state.Groups(MinimumGroupSize);
    if (cancelled())
    {
      return null;
    }

    return JoinWeakFaces(session, built, candidate, apart, links);
  }

  // Pairs as a flat array [a0, b0, a1, b1, ...], strongest step first; within a step in face order. A pair listed
  // by both faces is taken once. A face's pairs reach the link of its own set.
  private static int[] CandidatePairs(FaceNeighbourTable neighbours, bool[] good, FaceLearningFaces faces, float[] links)
  {
    var n = good.Length;
    var counts = new int[SimilaritySteps];
    for (var pass = 0; pass < 2; pass++)
    {
      int[]? offsets = null;
      int[]? pairs = null;
      if (pass == 1)
      {
        offsets = new int[SimilaritySteps];
        var total = 0;
        for (var step = SimilaritySteps - 1; step >= 0; step--)
        {
          offsets[step] = total;
          total += counts[step] * 2;
        }

        pairs = new int[total];
      }

      for (var a = 0; a < n; a++)
      {
        if (!good[a])
        {
          continue;
        }

        var ids = neighbours.Faces(a);
        var sims = neighbours.Similarities(a);
        var link = links[(int)faces.SetOf(a)];
        for (var j = 0; j < ids.Length; j++)
        {
          var b = ids[j];
          var s = sims[j];
          if (s < link)
          {
            break;
          }

          if (b == a || !good[b] || faces.SetOf(b) != faces.SetOf(a) || (b < a && neighbours.Faces(b).Contains(a)))
          {
            continue;
          }

          var step = Math.Clamp((int)Math.Round(s * (SimilaritySteps - 1)), 0, SimilaritySteps - 1);
          if (pass == 0)
          {
            counts[step]++;
          }
          else
          {
            pairs![offsets![step]++] = Math.Min(a, b);
            pairs[offsets[step]++] = Math.Max(a, b);
          }
        }
      }

      if (pass == 1)
      {
        return pairs!;
      }
    }

    return [];
  }

  private static List<UnknownFaceGroup> JoinWeakFaces(
          FaceLearningSession session,
          List<List<int>> built,
          bool[] candidate,
          KeptApartPairs apart,
          float[] links)
  {
    var faces = session.Faces;
    var neighbours = session.Neighbours;
    var groupOf = new int[faces.Count];
    Array.Fill(groupOf, -1);
    var photos = new HashSet<int>[built.Count];
    var kept = new List<int>[built.Count];
    for (var g = 0; g < built.Count; g++)
    {
      photos[g] = [];
      kept[g] = [];
      foreach (var face in built[g])
      {
        groupOf[face] = g;
        photos[g].Add(faces.Item[face]);
        if (apart.HasKeptApart(face))
        {
          kept[g].Add(face);
        }
      }
    }

    // Each weaker face's best group, from the groups as they were formed; the joins then commit in face order.
    var choice = new int[faces.Count];
    Array.Fill(choice, -1);
    Parallel.For(0, faces.Count, face =>
    {
      var faceSet = faces.SetOf(face);
      if (!candidate[face] || groupOf[face] >= 0 || faces.Px[face] <= 0 || (faceSet == FaceSetKind.Person && faces.Px[face] < WeakMinimumPx))
      {
        return;
      }

      var link = links[(int)faceSet];

      var ids = neighbours.Faces(face);
      var sims = neighbours.Similarities(face);
      var item = faces.Item[face];
      Span<int> seen = stackalloc int[ids.Length];
      Span<float> sum = stackalloc float[ids.Length];
      Span<int> taken = stackalloc int[ids.Length];
      var count = 0;
      for (var j = 0; j < ids.Length; j++)
      {
        var g = groupOf[ids[j]];
        if (g < 0 || faces.Item[ids[j]] == item || faces.SetOf(ids[j]) != faceSet)
        {
          continue;
        }

        var slot = seen[..count].IndexOf(g);
        if (slot < 0)
        {
          if (photos[g].Contains(item) || (apart.HasKeptApart(face) && kept[g].Exists(x => apart.AreKeptApart(x, face))))
          {
            continue;
          }

          slot = count++;
          seen[slot] = g;
          sum[slot] = 0;
          taken[slot] = 0;
        }

        if (taken[slot] < 3)
        {
          sum[slot] += sims[j];
          taken[slot]++;
        }
      }

      var best = -1f;
      var second = -1f;
      var bestGroup = -1;
      for (var slot = 0; slot < count; slot++)
      {
        var mean = sum[slot] / taken[slot];
        if (mean > best)
        {
          second = best;
          best = mean;
          bestGroup = seen[slot];
        }
        else if (mean > second)
        {
          second = mean;
        }
      }

      if (bestGroup >= 0 && best >= link && best - Math.Max(second, neighbours.Bound(face)) >= WeakMargin)
      {
        choice[face] = bestGroup;
      }
    });

    var weak = new List<int>[built.Count];
    for (var face = 0; face < faces.Count; face++)
    {
      var g = choice[face];
      if (g < 0)
      {
        continue;
      }

      // Two weaker faces of one minnex item never both join one group, and kept-apart faces never meet in one.
      if (!photos[g].Add(faces.Item[face]))
      {
        continue;
      }

      if (apart.HasKeptApart(face))
      {
        if (kept[g].Exists(x => apart.AreKeptApart(x, face)))
        {
          photos[g].Remove(faces.Item[face]);
          continue;
        }

        kept[g].Add(face);
      }

      (weak[g] ??= []).Add(face);
    }

    var result = new List<UnknownFaceGroup>(built.Count);
    for (var g = 0; g < built.Count; g++)
    {
      var extra = weak[g]?.Count ?? 0;
      var members = new int[built[g].Count + extra];
      var flags = new bool[members.Length];
      built[g].CopyTo(members);
      for (var i = 0; i < extra; i++)
      {
        members[built[g].Count + i] = weak[g]![i];
        flags[built[g].Count + i] = true;
      }

      result.Add(new UnknownFaceGroup(members, flags));
    }

    return result;
  }

  // The groups while pairs join them, indexed by each group's root face. Members are chained so that the larger
  // group takes in the smaller in order; the sum of the first 12 faces' unit vectors of each group of two or more
  // is kept, since the mean similarity of 12 × 12 faces is the dot product of those sums over the counts.
  private sealed class LinkageState
  {
    private readonly FaceLearningFaces faces;
    private readonly KeptApartPairs apart;
    private readonly int[] root;
    private readonly int[] next;
    private readonly int[] tail;
    private readonly int[] size;
    private readonly int[] version;
    private readonly Dictionary<int, HashSet<int>> photos = [];
    private readonly Dictionary<int, List<int>> kept = [];
    private readonly Dictionary<int, float[]> sums = [];
    private readonly HashSet<(int, int, int, int)> failed = [];
    private readonly Stack<float[]> spare = new();
    private readonly float[] scratchA = new float[D];
    private readonly float[] scratchB = new float[D];

    public LinkageState(FaceLearningFaces faces, KeptApartPairs apart, bool[] good)
    {
      this.faces = faces;
      this.apart = apart;
      var n = faces.Count;
      root = new int[n];
      next = new int[n];
      tail = new int[n];
      size = new int[n];
      version = new int[n];
      for (var face = 0; face < n; face++)
      {
        root[face] = good[face] ? face : -1;
        next[face] = -1;
        tail[face] = face;
        size[face] = good[face] ? 1 : 0;
        if (good[face] && apart.HasKeptApart(face))
        {
          kept[face] = [face];
        }
      }
    }

    public void TryJoin(int fa, int fb, float average)
    {
      var ra = Find(fa);
      var rb = Find(fb);
      if (ra == rb)
      {
        return;
      }

      var key = ra < rb ? (ra, version[ra], rb, version[rb]) : (rb, version[rb], ra, version[ra]);
      if (failed.Contains(key))
      {
        return;
      }

      if (SharePhoto(ra, rb) || KeptApart(ra, rb) || MeanOfFirst(ra, rb) < average)
      {
        failed.Add(key);
        return;
      }

      if (size[ra] < size[rb])
      {
        (ra, rb) = (rb, ra);
      }

      Merge(ra, rb);
    }

    public List<List<int>> Groups(int minimumSize)
    {
      var result = new List<List<int>>();
      for (var face = 0; face < root.Length; face++)
      {
        if (root[face] != face || size[face] < minimumSize)
        {
          continue;
        }

        var members = new List<int>(size[face]);
        for (var member = face; member >= 0; member = next[member])
        {
          members.Add(member);
        }

        result.Add(members);
      }

      return result;
    }

    private int Find(int face)
    {
      var r = face;
      while (root[r] != r)
      {
        r = root[r];
      }

      while (root[face] != r)
      {
        var up = root[face];
        root[face] = r;
        face = up;
      }

      return r;
    }

    private bool SharePhoto(int ra, int rb)
    {
      var a = photos.GetValueOrDefault(ra);
      var b = photos.GetValueOrDefault(rb);
      if (a is null && b is null)
      {
        return faces.Item[ra] == faces.Item[rb];
      }

      if (a is null)
      {
        return b!.Contains(faces.Item[ra]);
      }

      if (b is null)
      {
        return a.Contains(faces.Item[rb]);
      }

      var (few, many) = a.Count < b.Count ? (a, b) : (b, a);
      foreach (var item in few)
      {
        if (many.Contains(item))
        {
          return true;
        }
      }

      return false;
    }

    private bool KeptApart(int ra, int rb)
    {
      if (!kept.TryGetValue(ra, out var a) || !kept.TryGetValue(rb, out var b))
      {
        return false;
      }

      foreach (var x in a)
      {
        foreach (var y in b)
        {
          if (apart.AreKeptApart(x, y))
          {
            return true;
          }
        }
      }

      return false;
    }

    private float MeanOfFirst(int ra, int rb)
    {
      var a = SumOf(ra, scratchA);
      var b = SumOf(rb, scratchB);
      var countA = Math.Min(size[ra], LinkageSample);
      var countB = Math.Min(size[rb], LinkageSample);
      return TensorPrimitives.Dot(a, b) / (countA * countB);
    }

    private ReadOnlySpan<float> SumOf(int r, float[] scratch)
    {
      if (sums.TryGetValue(r, out var sum))
      {
        return sum;
      }

      faces.Embeddings.CopyUnit(r, scratch);
      return scratch;
    }

    private void Merge(int ra, int rb)
    {
      var sum = sums.GetValueOrDefault(ra);
      if (sum is null)
      {
        sum = spare.Count > 0 ? spare.Pop() : new float[D];
        faces.Embeddings.CopyUnit(ra, sum);
        sums[ra] = sum;
      }

      // Faces past the first 12 of the joined group do not change its sum.
      var room = LinkageSample - size[ra];
      for (var member = rb; member >= 0 && room > 0; member = next[member], room--)
      {
        faces.Embeddings.AddUnit(sum, member);
      }

      if (sums.Remove(rb, out var old))
      {
        spare.Push(old);
      }

      next[tail[ra]] = rb;
      tail[ra] = tail[rb];
      size[ra] += size[rb];
      root[rb] = ra;
      version[ra]++;

      var into = photos.GetValueOrDefault(ra) ?? [faces.Item[ra]];
      var from = photos.GetValueOrDefault(rb);
      if (from is null)
      {
        into.Add(faces.Item[rb]);
      }
      else
      {
        if (from.Count > into.Count)
        {
          (into, from) = (from, into);
        }

        into.UnionWith(from);
        photos.Remove(rb);
      }

      photos[ra] = into;

      if (kept.Remove(rb, out var keptB))
      {
        if (kept.TryGetValue(ra, out var keptA))
        {
          keptA.AddRange(keptB);
        }
        else
        {
          kept[ra] = keptB;
        }
      }
    }
  }
}
