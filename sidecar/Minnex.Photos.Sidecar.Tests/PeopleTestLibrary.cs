using Minnex.Photos.Sidecar.People;

/// <summary>
/// Builds small face libraries for the people tests: faces from constructed unit vectors whose cosines are known,
/// with exact nearest-face lists computed by comparing every pair.
/// </summary>
internal sealed class PeopleTestLibrary
{
  private const int D = FaceEmbeddingMatrix.Dimensions;
  private readonly List<float[]> vectors = [];
  private readonly List<int> faceItem = [];
  private readonly List<int> px = [];
  private readonly List<float> score = [];
  private readonly List<float> sharpness = [];
  private readonly List<float> yaw = [];
  private readonly List<float> boxes = [];
  private readonly List<FaceVisualQuality> visualQualities = [];
  private readonly List<float> ageEst = [];
  private readonly List<float> ageSd = [];
  private readonly List<FaceLearningItem> items = [];
  private readonly List<FaceItemNames> names = [];
  private readonly List<LearningPerson> persons = [];
  private int nextAxis = 1;

  public static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public int ItemCount => items.Count;

  public int FaceCount => vectors.Count;

  public int AddPerson(string? born = null, string? died = null, bool active = true)
  {
    persons.Add(new LearningPerson(active, LifeDate.Parse(born), LifeDate.Parse(died)));
    return persons.Count - 1;
  }

  public int AddItem(DateTime? time = null, long? stack = null, long? duplicateGroup = null, long? second = null, CaptureSurface surface = CaptureSurface.None, float lightness = float.NaN, float pickScore = float.NaN)
  {
    items.Add(new FaceLearningItem(time, second, stack, duplicateGroup, surface, ReliableCaptureTime: true, Lightness: lightness, PickScore: pickScore));
    names.Add(new FaceItemNames());
    return items.Count - 1;
  }

  public void SetNames(int item, FaceItemNames value) => names[item] = value;

  /// <summary>A fresh axis no other vector uses.</summary>
  public int NewAxis() => nextAxis++ < D ? nextAxis - 1 : throw new InvalidOperationException("Out of axes.");

  /// <summary>A unit vector from weighted axes; the weights are normalised.</summary>
  public static float[] Mix(params (int Axis, double Weight)[] parts)
  {
    var v = new float[D];
    foreach (var (axis, weight) in parts)
    {
      v[axis] += (float)weight;
    }

    FaceEmbeddingMatrix.Normalize(v);
    return v;
  }

  /// <summary>A vector with cosine c to the unit axis <paramref name="toward"/> and its own fresh axis for the rest.</summary>
  public float[] Toward(int toward, double c) => Mix((toward, c), (NewAxis(), Math.Sqrt(1 - (c * c))));

  public int AddFace(int item, float[] vector, int facePx = 120, float faceScore = 0.95f, float faceSharpness = 200f, float faceYaw = 0.05f, float[]? box = null, FaceVisualQuality? visualQuality = null, float faceAgeEst = float.NaN, float faceAgeSd = float.NaN)
  {
    vectors.Add(vector);
    faceItem.Add(item);
    px.Add(facePx);
    score.Add(faceScore);
    sharpness.Add(faceSharpness);
    yaw.Add(faceYaw);
    boxes.AddRange(box ?? [0.5f, 0.5f, 0.1f, 0.1f]);
    visualQualities.Add(visualQuality ?? default);
    ageEst.Add(faceAgeEst);
    ageSd.Add(faceAgeSd);
    return vectors.Count - 1;
  }

  /// <summary>Adds a face in a new undated minnex item of its own.</summary>
  public int AddFaceInOwnItem(float[] vector, int facePx = 120) => AddFace(AddItem(), vector, facePx);

  public FaceLearningFaces BuildFaces()
  {
    var values = new sbyte[vectors.Count * D];
    for (var i = 0; i < vectors.Count; i++)
    {
      FaceEmbeddingMatrix.Quantize(vectors[i], values.AsSpan(i * D, D));
    }

    var hasAges = ageEst.Any(float.IsFinite);
    return new FaceLearningFaces(
            new FaceEmbeddingMatrix(values),
            [.. faceItem],
            [.. px],
            [.. score],
            [.. sharpness],
            [.. yaw],
            [.. boxes],
            ageEst: hasAges ? [.. ageEst] : null,
            ageSd: hasAges ? [.. ageSd] : null,
            isTier2Age: hasAges ? ageEst.Select(float.IsFinite).ToArray() : null,
            visualQuality: visualQualities.Any(q => q.HasExpression || q.Sunglasses) ? [.. visualQualities] : null);
  }

  /// <summary>Exact nearest faces: every other face by cosine, nearest first, the first K.</summary>
  public static FaceNeighbourTable ExactNeighbours(FaceLearningFaces faces, int k)
  {
    var n = faces.Count;
    var ids = new int[n * k];
    var sims = new float[n * k];
    Array.Fill(ids, -1);
    for (var face = 0; face < n; face++)
    {
      var ranked = Enumerable.Range(0, n)
              .Where(other => other != face)
              .Select(other => (Other: other, Sim: faces.Embeddings.Cosine(face, other)))
              .OrderByDescending(entry => entry.Sim)
              .ThenBy(entry => entry.Other)
              .Take(k)
              .ToArray();
      for (var j = 0; j < ranked.Length; j++)
      {
        ids[(face * k) + j] = ranked[j].Other;
        sims[(face * k) + j] = ranked[j].Sim;
      }
    }

    return new FaceNeighbourTable(n, k, ids, sims);
  }

  public FaceLearningSession Build(
          Action<FaceIntentState>? intents = null,
          float link = 0.40f,
          int k = FaceNeighbourTable.DefaultK,
          IReadOnlyDictionary<int, AutomaticFaceName>? automaticNames = null)
  {
    var faces = BuildFaces();
    var state = new FaceIntentState(faces.Count);
    intents?.Invoke(state);
    return new FaceLearningSession(
            faces,
            ExactNeighbours(faces, k),
            items,
            persons,
            names,
            state,
            FaceCalibrationResult.FromLink(link),
            automaticNames);
  }

  public IReadOnlyList<FaceLearningItem> Items => items;
}
