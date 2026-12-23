using System.Diagnostics;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// Time per face of the face expression reader on public faces, on the CPU and on the graphics adapter:
/// the whole reading of prepared crops, and each part alone (the crop, the samples, the three models and
/// the geometry). Each measurement is repeated; the report gives the median and the spread.
/// </summary>
internal static class FaceExpressionBenchmark
{
  private const string ReferencePath = "testdata/expected/faces/expressions-reference.json";
  private const int Faces = 240;
  private const int Rounds = 5;

  public static void Run(string repoRoot)
  {
    var registry = new ModelRegistry(PackStoreRoot.Resolve());
    if (registry.Status(ModelCatalog.FaceLandmarkerId).State == ModelInstallState.NotInstalled)
    {
      throw new InvalidOperationException("The face expression benchmark needs the face landmarker bundle.");
    }

    var (pictures, crops) = LoadCrops(repoRoot);
    Console.WriteLine($"Face expression benchmark: {crops.Count} public faces, {Rounds} rounds, {Environment.ProcessorCount} logical processors.");
    Time("crop (cut and resize to 320 px)", () =>
    {
      foreach (var (picture, rectangle) in pictures)
      {
        ExpressionCrop.Cut(picture, rectangle);
      }
    });
    Time("detector sample (128 px)", () => crops.ForEach(crop => FaceExpressionReader.DetectorSample(crop)));
    var region = new FaceExpressionReader.Region(160, 160, 190, 190, 0.1);
    Time("face mesh sample (256 px)", () => crops.ForEach(crop => BilinearWarp.Sample(crop, ExpressionCrop.Size, ExpressionCrop.Size, FaceExpressionReader.RegionMap(region), FaceExpressionReader.LandmarkSize, FaceExpressionReader.LandmarkSize, replicateEdges: true)));
    foreach (var device in new[] { "cpu", "auto" })
    {
      using var runtime = new ModelRuntime(new ModelRuntimeOptions(registry.Root, device, ModelCatalog.DefaultImageModelId, TimeSpan.FromMinutes(5), 0), registry);
      if (device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
      {
        continue;
      }

      var model = FaceLandmarkerModel.Load(runtime, registry.Verify(ModelCatalog.FaceLandmarkerId));
      var reader = new FaceExpressionReader(runtime, model);
      var priority = ModelWorkPriority.Background("read_faces", 55);
      reader.ReadCrops(crops.Take(8).ToList(), priority, CancellationToken.None);
      Time($"whole reading, {runtime.DeviceChoice.Device.Key} (detector on the CPU)", () => reader.ReadCrops(crops, priority, CancellationToken.None));
      TimeModel(runtime, model.Detector, new long[] { 1, 128, 128, 3 }, onCpu: true);
      TimeModel(runtime, model.Landmarks, new long[] { 1, 256, 256, 3 }, onCpu: device == "cpu");
      TimeModel(runtime, model.Blendshapes, new long[] { 1, 146, 2 }, onCpu: device == "cpu");
    }
  }

  private static void TimeModel(ModelRuntime runtime, LandmarkerGraph graph, long[] shape, bool onCpu)
  {
    var input = new float[shape.Aggregate(1L, (product, value) => product * value)];
    var random = new Random(3);
    for (var index = 0; index < input.Length; index++)
    {
      input[index] = (float)random.NextDouble();
    }

    void RunOnce() => runtime.RunAsync(
        graph.Path,
        ModelWorkPriority.Background("read_faces", 55),
        (session, options) =>
        {
          for (var face = 0; face < Faces; face++)
          {
            using var tensor = Microsoft.ML.OnnxRuntime.OrtValue.CreateTensorValueFromMemory(input, shape);
            using var outputs = session.Run(options, new[] { graph.Input }, new[] { tensor }, graph.Outputs);
          }

          return 0;
        },
        CancellationToken.None,
        onCpu).GetAwaiter().GetResult();
    RunOnce();
    Time($"{Path.GetFileName(graph.Path)} on {(onCpu ? "cpu" : runtime.DeviceChoice.Device.Key)}", RunOnce);
  }

  /// <summary>Runs <paramref name="work"/> over the faces <see cref="Rounds"/> times and reports ms per face: median and range.</summary>
  private static void Time(string label, Action work)
  {
    var perFace = new List<double>();
    for (var round = 0; round < Rounds; round++)
    {
      var watch = Stopwatch.StartNew();
      work();
      perFace.Add(watch.Elapsed.TotalMilliseconds / Faces);
    }

    perFace.Sort();
    Console.WriteLine(System.FormattableString.Invariant($"  {label}: {perFace[Rounds / 2]:F3} ms per face (range {perFace[0]:F3} to {perFace[^1]:F3})"));
  }

  /// <summary>The first <see cref="Faces"/> fitted faces of the reference with their pictures, rectangles and crops.</summary>
  private static (List<(FacePicture Picture, PixelRectangle Rectangle)> Pictures, List<byte[]> Crops) LoadCrops(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repoRoot, ReferencePath)));
    var pictures = new List<(FacePicture, PixelRectangle)>();
    var crops = new List<byte[]>();
    foreach (var entry in document.RootElement.GetProperty("pictures").EnumerateArray())
    {
      var picture = PhotoPixels.Face(Path.Combine(repoRoot, "testdata", "corpora", entry.GetProperty("source").GetString()!));
      foreach (var face in entry.GetProperty("faces").EnumerateArray().Where(face => face.GetProperty("mediapipe").ValueKind != JsonValueKind.Null))
      {
        var box = face.GetProperty("box").EnumerateArray().Select(value => (float)value.GetDouble()).ToArray();
        var centreX = box[0] + (box[2] / 2);
        var centreY = box[1] + (box[3] / 2);
        var half = MathF.Max(box[2], box[3]);
        var rectangle = new PixelRectangle((int)(centreX - half), (int)(centreY - half), (int)(centreX + half), (int)(centreY + half));
        pictures.Add((picture, rectangle));
        crops.Add(ExpressionCrop.Cut(picture, rectangle));
        if (crops.Count == Faces)
        {
          return (pictures, crops);
        }
      }
    }

    return (pictures, crops);
  }
}
