using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// The face landmarker in ONNX Runtime: the translation of the pinned bundle's TFLite models, the
/// expression pipeline against MediaPipe's own readings of public faces, and the stages that store
/// and use the readings.
/// </summary>
internal static class FaceExpressionTests
{
  private const string ReferencePath = "testdata/expected/faces/expressions-reference.json";
  private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("read_faces", 55);

  /// <param name="everyNthPicture">Reads every picture of the reference with 1; the whole suite reads a sample to keep its time.</param>
  public static async Task RunAsync(string repoRoot, bool requireModels, int everyNthPicture = 1)
  {
    FaceReadingStageTests.Run();
    // The models are where the app reads them: MINNEX_PACKS_DIR, else the user's application data folder.
    var registry = new ModelRegistry(PackStoreRoot.Resolve());
    if (registry.Status(ModelCatalog.FaceLandmarkerId).State == ModelInstallState.NotInstalled)
    {
      Require(!requireModels, "The face expression tests with models need the face landmarker bundle.");
      TestGroups.Skip("FaceExpressionTests", $"the model pack {ModelCatalog.FaceLandmarkerId}");
      return;
    }

    // Reading faces gives each face its attributes with the image model, so the group needs that pack as well.
    if (registry.Status(ModelCatalog.SiglipBaseId).State == ModelInstallState.NotInstalled)
    {
      Require(!requireModels, $"The face expression tests with models need the image model {ModelCatalog.SiglipBaseId}.");
      TestGroups.Skip("FaceExpressionTests", $"the model pack {ModelCatalog.SiglipBaseId}");
      return;
    }

    var reference = LoadReference(repoRoot).Where((_, index) => index % everyNthPicture == 0).ToList();
    IReadOnlyList<FaceExpression>? cpuReadings = null;
    foreach (var device in new[] { "cpu", "auto" })
    {
      using var runtime = new ModelRuntime(new ModelRuntimeOptions(registry.Root, device, ModelCatalog.DefaultImageModelId, TimeSpan.FromMinutes(1), 0), registry);
      if (device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
      {
        TestGroups.Skip("FaceExpressionTests: on a graphics adapter", $"a graphics adapter ({runtime.DeviceChoice.Note})");
        continue;
      }

      var watch = Stopwatch.StartNew();
      var landmarker = FaceLandmarkerModel.Load(runtime, registry.Verify(ModelCatalog.FaceLandmarkerId));
      Console.WriteLine($"Face landmarker graphs translated and matched their pins in {watch.ElapsedMilliseconds} ms.");
      Require(landmarker.Canonical.Count == FaceLandmarkerModel.MeshPoints, "The canonical face has 468 vertices.");
      var reader = new FaceExpressionReader(runtime, landmarker);
      var readings = ReadingsAgreeWithMediaPipe(repoRoot, reference, reader, runtime.DeviceChoice.Device.Key);
      if (cpuReadings is null)
      {
        cpuReadings = readings;
        FaceReadingStageTests.RunWithModels(repoRoot, runtime);
      }
      else
      {
        GraphicsAdapterAgreesWithTheCpu(cpuReadings, readings, runtime.DeviceChoice.Device.Key);
      }
    }

    await Task.CompletedTask;
    Console.WriteLine("Face expression tests passed.");
  }

  /// <summary>
  /// Every public face of the reference, decoded, cut and resized to the byte as MediaPipe read it and
  /// sampled for the models to the byte as OpenCV samples, read by the pipeline: the faces MediaPipe
  /// fitted are fitted, and eyes closed, smiling and looking at the camera agree on at least 99% of the
  /// faces read by both.
  /// </summary>
  private static IReadOnlyList<FaceExpression> ReadingsAgreeWithMediaPipe(string repoRoot, IReadOnlyList<ReferencePicture> reference, FaceExpressionReader reader, string device)
  {
    var decodeMismatches = 0;
    var cropMismatches = 0;
    var sampleMismatches = 0;
    var readings = new List<FaceExpression>();
    var expected = new List<double[]?>();
    var watch = new Stopwatch();
    foreach (var picture in reference)
    {
      var decoded = PhotoPixels.Face(Path.Combine(repoRoot, "testdata", "corpora", picture.Source));
      Require(decoded.Width == picture.Width && decoded.Height == picture.Height, $"{picture.Source} decodes to {decoded.Width}x{decoded.Height}.");
      if (!string.Equals(Md5(decoded.Rgb), picture.RgbMd5, StringComparison.Ordinal))
      {
        decodeMismatches++;
      }

      var crops = new List<byte[]>();
      for (var number = 1; number <= picture.Faces.Count; number++)
      {
        var face = picture.Faces[number - 1];
        // The reference cut its crops in float32 from YuNet's box, as its harness did.
        var centreX = face.Box[0] + (face.Box[2] / 2);
        var centreY = face.Box[1] + (face.Box[3] / 2);
        var half = MathF.Max(face.Box[2], face.Box[3]);
        var crop = ExpressionCrop.Cut(decoded, new PixelRectangle((int)(centreX - half), (int)(centreY - half), (int)(centreX + half), (int)(centreY + half)));
        if (!string.Equals(Md5(crop), face.CropMd5, StringComparison.Ordinal))
        {
          cropMismatches++;
        }

        const double side = ExpressionCrop.Size * 0.6;
        var region = new FaceExpressionReader.Region(ExpressionCrop.Size / 2.0, ExpressionCrop.Size / 2.0, side, side, 0.05 * number);
        var regionSample = BilinearWarp.Sample(crop, ExpressionCrop.Size, ExpressionCrop.Size, FaceExpressionReader.RegionMap(region), FaceExpressionReader.LandmarkSize, FaceExpressionReader.LandmarkSize, replicateEdges: true);
        if (!string.Equals(Md5(FaceExpressionReader.DetectorSample(crop)), face.DetectorMd5, StringComparison.Ordinal)
            || !string.Equals(Md5(regionSample), face.RegionMd5, StringComparison.Ordinal))
        {
          sampleMismatches++;
        }

        crops.Add(crop);
        expected.Add(face.MediaPipe);
      }

      watch.Start();
      readings.AddRange(reader.ReadCrops(crops, Stage, CancellationToken.None));
      watch.Stop();
    }

    var faces = readings.Count;
    Require(decodeMismatches == 0, $"{decodeMismatches} of {reference.Count} pictures decode to other pixels than the reference's.");
    Require(cropMismatches == 0, $"{cropMismatches} of {faces} crops differ from the reference's crops.");
    Require(sampleMismatches == 0, $"{sampleMismatches} of {faces} model input samples differ from OpenCV's.");
    var both = Enumerable.Range(0, faces).Where(index => readings[index].Fitted && expected[index] is not null).ToArray();
    var onlyMediaPipe = Enumerable.Range(0, faces).Count(index => !readings[index].Fitted && expected[index] is not null);
    var onlyHere = Enumerable.Range(0, faces).Count(index => readings[index].Fitted && expected[index] is null);
    double Agreement(Func<double[], bool> answer) => both.Count(index => answer(readings[index].Values!) == answer(expected[index]!)) / (double)both.Length;
    int Positives(Func<double[], bool> answer) => both.Count(index => answer(expected[index]!));
    static bool Closed(double[] values) => Math.Min(values[0], values[1]) >= 50;
    static bool Smiling(double[] values) => values[2] >= 45;
    static bool AtCamera(double[] values) => Look(values) >= 0.6;
    var closed = Agreement(Closed);
    var smiling = Agreement(Smiling);
    var atCamera = Agreement(AtCamera);
    var medians = Enumerable.Range(0, 7).Select(value => Median(both.Select(index => Math.Abs(readings[index].Values![value] - expected[index]![value])))).ToArray();
    Console.WriteLine(
        $"Face expressions on {device}: {faces} public faces, {both.Length} read by both, {onlyMediaPipe} only by MediaPipe, {onlyHere} only here; "
        + $"eyes closed {closed:P2} the same ({Positives(Closed)} closed), smiling {smiling:P2} ({Positives(Smiling)}), at the camera {atCamera:P2} ({Positives(AtCamera)}); "
        + $"median differences {string.Join(" ", medians.Select(value => value.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)))}; "
        + $"{watch.Elapsed.TotalMilliseconds / faces:F2} ms per face.");
    Require(both.Length >= 0.99 * expected.Count(value => value is not null), "The pipeline fits at least 99% of the faces MediaPipe fitted.");
    Require(onlyHere <= 0.01 * faces, "The pipeline fits hardly any face MediaPipe did not.");
    Require(closed >= 0.99 && smiling >= 0.99 && atCamera >= 0.99, "Eyes closed, smiling and looking at the camera agree with MediaPipe on at least 99% of the faces.");
    Require(medians.All(value => value <= 0.1), "The readings differ from MediaPipe's by a median of 0.1 points or less.");
    return readings;
  }

  /// <summary>The readings on the graphics adapter differ from the CPU's by at most 0.2 points.</summary>
  private static void GraphicsAdapterAgreesWithTheCpu(IReadOnlyList<FaceExpression> cpu, IReadOnlyList<FaceExpression> gpu, string device)
  {
    Require(cpu.Count == gpu.Count, "Both devices read every face.");
    var largest = 0.0;
    var fittedDiffer = 0;
    for (var index = 0; index < cpu.Count; index++)
    {
      if (cpu[index].Fitted != gpu[index].Fitted)
      {
        fittedDiffer++;
        continue;
      }

      if (cpu[index].Values is { } a && gpu[index].Values is { } b)
      {
        largest = Math.Max(largest, Enumerable.Range(0, 7).Max(value => Math.Abs(a[value] - b[value])));
      }
    }

    Console.WriteLine($"Face expressions on {device} against the CPU: {fittedDiffer} faces fitted on one only, largest difference {largest:F3} points.");
    Require(fittedDiffer <= cpu.Count / 500, "The devices fit the same faces.");
    Require(largest <= 0.2, "The graphics adapter's readings are within 0.2 points of the CPU's.");
  }

  /// <summary>How much a face looks at the camera, 0 to 1 (the reading rule the stack covers use).</summary>
  private static double Look(double[] values)
  {
    static double Clamp(double value) => Math.Min(1, Math.Max(0, value));
    var head = (1 - Clamp((Math.Abs(values[5]) - 8) / 25)) * (1 - Clamp((Math.Abs(values[6] - 4) - 10) / 25));
    var gaze = 1 - Clamp(Math.Max(Math.Max((Math.Abs(values[3] - 8) - 22) / 35, (-40 - values[4]) / 30), (values[4] - 25) / 30));
    return head * gaze;
  }

  private static double Median(IEnumerable<double> values)
  {
    var sorted = values.Order().ToArray();
    return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
  }

  /// <summary>The first 16 hex digits of the MD5 of the bytes, as the reference records them.</summary>
  private static string Md5(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes))[..16];

  private sealed record ReferenceFace(float[] Box, string CropMd5, string DetectorMd5, string RegionMd5, double[]? MediaPipe);

  private sealed record ReferencePicture(string Source, int Width, int Height, string RgbMd5, IReadOnlyList<ReferenceFace> Faces);

  private static IReadOnlyList<ReferencePicture> LoadReference(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repoRoot, ReferencePath)));
    return document.RootElement.GetProperty("pictures").EnumerateArray().Select(picture => new ReferencePicture(
        picture.GetProperty("source").GetString()!,
        picture.GetProperty("width").GetInt32(),
        picture.GetProperty("height").GetInt32(),
        picture.GetProperty("rgb_md5").GetString()!,
        picture.GetProperty("faces").EnumerateArray().Select(face => new ReferenceFace(
            face.GetProperty("box").EnumerateArray().Select(value => (float)value.GetDouble()).ToArray(),
            face.GetProperty("crop_md5").GetString()!,
            face.GetProperty("detector_md5").GetString()!,
            face.GetProperty("region_md5").GetString()!,
            face.GetProperty("mediapipe").ValueKind == JsonValueKind.Null ? null : face.GetProperty("mediapipe").EnumerateArray().Select(value => value.GetDouble()).ToArray())).ToArray())).ToArray();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
