using System.Numerics.Tensors;

namespace Minnex.Photos.Sidecar.People;

public enum ImportFaceOutcomeKind : byte
{
  /// <summary>Not recognised and not grouped (a face that is not good, with no clear person).</summary>
  Alone,

  /// <summary>Set aside: it looks clearly more like faces the user set aside than like anyone named.</summary>
  SetAside,

  /// <summary>Recognised as a named person: a suggestion for the user to confirm, never an assignment.</summary>
  Recognised,

  /// <summary>In one of the import's new groups.</summary>
  Grouped,
}

/// <summary>What happened to one face of an import: its person and score when recognised, or its group.</summary>
public readonly record struct ImportFaceOutcome(ImportFaceOutcomeKind Kind, int Person = -1, float Score = 0, int Group = -1);

/// <summary>
/// A face found during an import: the caller's key, its minnex item, its embedding (scaled to unit length in place),
/// whether it is good, and its quality (px × score × (1 − head turn)).
/// </summary>
public readonly record struct ImportFace(long Key, int Item, float[] Embedding, bool Good, float Quality);

public sealed record ImportRecognisedPerson(int Person, int Faces, int Items, long BestFace);

public sealed record ImportNewPerson(int Group, int Faces, int Items, long BestFace);

/// <summary>The import's status: faces set aside, the recognised persons and the new persons (groups in 3 or more minnex items, the 16 largest listed).</summary>
public sealed record ImportFaceSummary(
        int Faces,
        int ItemsWithFaces,
        int SetAside,
        IReadOnlyList<ImportRecognisedPerson> Recognised,
        int NewPeople,
        IReadOnlyList<ImportNewPerson> LargestNewPeople);

/// <summary>
/// Sorts each face as an import finds it, newest photo first. Set aside: the mean of its three most similar faces
/// among those the user set aside is at least link + 0.02 and at least 0.05 above its best named person. Recognised:
/// else, per named person, the mean of its three most similar reference faces (compared with all of them); the best
/// at max(link, 0.40) and 0.05 above the next person. New groups: else a good face is compared with the import's
/// groups by their normalised mean faces, trying the 5 most similar and stopping at the first below the average
/// threshold; it joins the first tried group with no face of its minnex item whose last 40 faces it matches with a
/// mean at the average threshold and a maximum at the link; otherwise it starts a group. Faces that are not good are
/// not grouped. References are faces the user named or a metadata region names, and set-aside faces are the ones
/// the user set aside: automatic names and look-alike set-asides never take part. When the user's answers change,
/// every face of the import is sorted again from the start.
/// </summary>
public sealed class ImportFaceRecognition
{
  public const float SetAsideAboveLink = 0.02f;
  public const float SetAsideMargin = 0.05f;
  public const float RecogniseMargin = 0.05f;
  public const int GroupsTried = 5;
  public const int GroupSample = 40;
  public const int MinimumNewPersonItems = 3;
  public const int LargestNewPeopleListed = 16;
  private const int ParallelGroupScan = 8192;
  private const int D = FaceEmbeddingMatrix.Dimensions;

  private readonly FaceCalibrationResult calibration;
  private readonly List<ImportFace> faces = [];
  private readonly List<ImportFaceOutcome> outcomes = [];
  private readonly List<Group> groups = [];
  private float[] centres = new float[64 * D];
  private float[] sums = new float[64 * D];
  private float[] references = [];
  private int[] personStarts = [0];
  private int[] persons = [];
  private float[] setAside = [];

  public ImportFaceRecognition(FaceCalibrationResult calibration)
  {
    this.calibration = calibration;
  }

  public IReadOnlyList<ImportFaceOutcome> Outcomes => outcomes;

  /// <summary>
  /// Takes the library's reference faces (unit vectors of faces named by the user or by metadata, with their
  /// persons) and the faces the user set aside, and sorts every face of the import again from the start.
  /// </summary>
  public void UseReferences(FaceEmbeddingMatrix embeddings, IReadOnlyList<(int Face, int Person)> referenceFaces, IReadOnlyList<int> setAsideFaces)
  {
    var ordered = referenceFaces.OrderBy(entry => entry.Person).ThenBy(entry => entry.Face).ToArray();
    references = new float[ordered.Length * D];
    var starts = new List<int> { 0 };
    var who = new List<int>();
    for (var i = 0; i < ordered.Length; i++)
    {
      embeddings.CopyUnit(ordered[i].Face, references.AsSpan(i * D, D));
      if (i > 0 && ordered[i].Person != ordered[i - 1].Person)
      {
        starts.Add(i);
      }

      if (i == 0 || ordered[i].Person != ordered[i - 1].Person)
      {
        who.Add(ordered[i].Person);
      }
    }

    starts.Add(ordered.Length);
    personStarts = ordered.Length == 0 ? [0] : [.. starts];
    persons = [.. who];
    setAside = new float[setAsideFaces.Count * D];
    for (var i = 0; i < setAsideFaces.Count; i++)
    {
      embeddings.CopyUnit(setAsideFaces[i], setAside.AsSpan(i * D, D));
    }

    Resort();
  }

  /// <summary>Sorts a batch of new faces: who each is, in parallel, then the groups, in the order given.</summary>
  public IReadOnlyList<ImportFaceOutcome> Add(IReadOnlyList<ImportFace> batch)
  {
    foreach (var face in batch)
    {
      FaceEmbeddingMatrix.Normalize(face.Embedding);
    }

    var known = new ImportFaceOutcome[batch.Count];
    Parallel.For(0, batch.Count, i => known[i] = Who(batch[i].Embedding));
    var result = new ImportFaceOutcome[batch.Count];
    for (var i = 0; i < batch.Count; i++)
    {
      faces.Add(batch[i]);
      result[i] = known[i].Kind == ImportFaceOutcomeKind.Alone && batch[i].Good ? Join(faces.Count - 1) : known[i];
      outcomes.Add(result[i]);
    }

    return result;
  }

  public ImportFaceSummary Summary()
  {
    var recognised = new Dictionary<int, Tally>();
    for (var i = 0; i < faces.Count; i++)
    {
      var outcome = outcomes[i];
      if (outcome.Kind != ImportFaceOutcomeKind.Recognised)
      {
        continue;
      }

      if (!recognised.TryGetValue(outcome.Person, out var tally))
      {
        tally = new Tally();
        recognised[outcome.Person] = tally;
      }

      tally.Faces++;
      tally.Items.Add(faces[i].Item);
      if (faces[i].Quality > tally.BestQuality)
      {
        tally.BestQuality = faces[i].Quality;
        tally.BestFace = faces[i].Key;
      }
    }

    var newPeople = groups
            .Select((group, index) => (Group: group, Index: index))
            .Where(entry => entry.Group.Items.Count >= MinimumNewPersonItems)
            .OrderByDescending(entry => entry.Group.Members.Count)
            .ThenBy(entry => entry.Index)
            .ToArray();
    return new ImportFaceSummary(
            faces.Count,
            faces.Select(face => face.Item).Distinct().Count(),
            outcomes.Count(outcome => outcome.Kind == ImportFaceOutcomeKind.SetAside),
            [.. recognised.OrderByDescending(entry => entry.Value.Faces).ThenBy(entry => entry.Key)
                    .Select(entry => new ImportRecognisedPerson(entry.Key, entry.Value.Faces, entry.Value.Items.Count, entry.Value.BestFace))],
            newPeople.Length,
            [.. newPeople.Take(LargestNewPeopleListed)
                    .Select(entry => new ImportNewPerson(entry.Index, entry.Group.Members.Count, entry.Group.Items.Count, faces[entry.Group.BestFace].Key))]);
  }

  private void Resort()
  {
    groups.Clear();
    Array.Clear(sums);
    outcomes.Clear();
    var known = new ImportFaceOutcome[faces.Count];
    Parallel.For(0, faces.Count, i => known[i] = Who(faces[i].Embedding));
    for (var i = 0; i < faces.Count; i++)
    {
      outcomes.Add(known[i].Kind == ImportFaceOutcomeKind.Alone && faces[i].Good ? Join(i) : known[i]);
    }
  }

  private ImportFaceOutcome Who(float[] unit)
  {
    var best = -1f;
    var second = -1f;
    var who = -1;
    for (var p = 0; p < persons.Length; p++)
    {
      var mean = TopThreeMean(unit, references, personStarts[p], personStarts[p + 1]);
      if (mean > best)
      {
        second = best;
        best = mean;
        who = persons[p];
      }
      else if (mean > second)
      {
        second = mean;
      }
    }

    if (setAside.Length > 0)
    {
      var aside = TopThreeMean(unit, setAside, 0, setAside.Length / D);
      if (aside >= calibration.Link + SetAsideAboveLink && aside >= best + SetAsideMargin)
      {
        return new ImportFaceOutcome(ImportFaceOutcomeKind.SetAside, Score: aside);
      }
    }

    return who >= 0 && best >= calibration.ImportNamingFloor && best - second >= RecogniseMargin
            ? new ImportFaceOutcome(ImportFaceOutcomeKind.Recognised, who, best)
            : new ImportFaceOutcome(ImportFaceOutcomeKind.Alone, Score: best);
  }

  private static float TopThreeMean(ReadOnlySpan<float> unit, float[] vectors, int from, int to)
  {
    Span<float> top = [-2f, -2f, -2f];
    for (var i = from; i < to; i++)
    {
      var value = TensorPrimitives.Dot(unit, vectors.AsSpan(i * D, D));
      if (value > top[2])
      {
        top[2] = value;
        if (top[2] > top[1])
        {
          (top[1], top[2]) = (top[2], top[1]);
        }

        if (top[1] > top[0])
        {
          (top[0], top[1]) = (top[1], top[0]);
        }
      }
    }

    var count = Math.Min(3, to - from);
    var sum = 0f;
    for (var t = 0; t < count; t++)
    {
      sum += top[t];
    }

    return count == 0 ? -1f : sum / count;
  }

  private ImportFaceOutcome Join(int index)
  {
    var face = faces[index];
    var unit = face.Embedding;
    foreach (var g in MostSimilarGroups(unit))
    {
      if (TensorPrimitives.Dot(unit, Centre(g)) < calibration.Average)
      {
        break;
      }

      var group = groups[g];
      if (group.Items.Contains(face.Item))
      {
        continue;
      }

      var sum = 0f;
      var max = float.NegativeInfinity;
      var from = Math.Max(0, group.Members.Count - GroupSample);
      for (var m = from; m < group.Members.Count; m++)
      {
        var value = TensorPrimitives.Dot(unit, faces[group.Members[m]].Embedding);
        sum += value;
        max = Math.Max(max, value);
      }

      if (sum / (group.Members.Count - from) >= calibration.Average && max >= calibration.Link)
      {
        AddToGroup(g, index);
        return new ImportFaceOutcome(ImportFaceOutcomeKind.Grouped, Group: g);
      }
    }

    groups.Add(new Group());
    if (centres.Length < groups.Count * D)
    {
      Array.Resize(ref centres, Math.Max(groups.Count, groups.Count * 2) * D);
      Array.Resize(ref sums, centres.Length);
    }

    AddToGroup(groups.Count - 1, index);
    return new ImportFaceOutcome(ImportFaceOutcomeKind.Grouped, Group: groups.Count - 1);
  }

  private Span<float> Centre(int group) => centres.AsSpan(group * D, D);

  // The groups whose mean faces are most like this face, most alike first (ties by group number). Many groups are
  // compared in parallel slices.
  private int[] MostSimilarGroups(float[] unit)
  {
    var count = groups.Count;
    if (count == 0)
    {
      return [];
    }

    var sims = new float[count];
    if (count < ParallelGroupScan)
    {
      for (var g = 0; g < count; g++)
      {
        sims[g] = TensorPrimitives.Dot(unit, Centre(g));
      }
    }
    else
    {
      Parallel.For(0, (count + ParallelGroupScan - 1) / ParallelGroupScan, slice =>
      {
        var end = Math.Min(count, (slice + 1) * ParallelGroupScan);
        for (var g = slice * ParallelGroupScan; g < end; g++)
        {
          sims[g] = TensorPrimitives.Dot(unit, centres.AsSpan(g * D, D));
        }
      });
    }

    var top = new List<int>(GroupsTried + 1);
    for (var g = 0; g < count; g++)
    {
      if (top.Count == GroupsTried && sims[g] <= sims[top[^1]])
      {
        continue;
      }

      var at = top.Count;
      while (at > 0 && sims[top[at - 1]] < sims[g])
      {
        at--;
      }

      top.Insert(at, g);
      if (top.Count > GroupsTried)
      {
        top.RemoveAt(GroupsTried);
      }
    }

    return [.. top];
  }

  private void AddToGroup(int g, int index)
  {
    var face = faces[index];
    var group = groups[g];
    group.Members.Add(index);
    group.Items.Add(face.Item);
    var sum = sums.AsSpan(g * D, D);
    TensorPrimitives.Add(sum, face.Embedding, sum);
    sum.CopyTo(Centre(g));
    FaceEmbeddingMatrix.Normalize(Centre(g));
    if (face.Quality > group.BestQuality)
    {
      group.BestQuality = face.Quality;
      group.BestFace = index;
    }
  }

  private sealed class Tally
  {
    public int Faces { get; set; }

    public HashSet<int> Items { get; } = [];

    public float BestQuality { get; set; } = float.NegativeInfinity;

    public long BestFace { get; set; } = -1;
  }

  private sealed class Group
  {
    public List<int> Members { get; } = [];

    public HashSet<int> Items { get; } = [];

    public int BestFace { get; set; } = -1;

    public float BestQuality { get; set; } = float.NegativeInfinity;
  }
}
