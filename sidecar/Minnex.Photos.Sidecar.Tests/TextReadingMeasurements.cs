using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.ML.OnnxRuntime;
using NetVips;

/// <summary>
/// Measurements of text reading over lists of pictures, opt-in with the filter
/// <c>text-reading-measure</c>. MINNEX_TEXT_READING_ACTION picks one:
/// <list type="bullet">
/// <item><c>tiers</c>: large tiers (1,024 px, JPEG quality 88) of the pictures in MINNEX_TEXT_READING_LIST, written to the folder MINNEX_TEXT_READING_OUT with a list of them.</item>
/// <item><c>read</c>: every line the text reader reads in each picture of the list, as JSON lines in MINNEX_TEXT_READING_OUT, on the device of MINNEX_MODEL_DEVICE; MINNEX_TEXT_READING_DETECTOR and MINNEX_TEXT_READING_RECOGNIZER name another installed detector or recognizer folder under the models root's pp-ocrv6 folder.</item>
/// <item><c>timing</c>: how long single runs of each model take on the device of MINNEX_MODEL_DEVICE, for the input shapes text reading gives it; it needs no list.</item>
/// <item><c>map</c>: the detector's probability map of each picture, as raw floats in the folder MINNEX_TEXT_READING_OUT.</item>
/// <item><c>decoded</c>: each picture as the text reader decodes it (blue, green, red), as lossless PNG files in the folder MINNEX_TEXT_READING_OUT.</item>
/// <item><c>windows</c>: the lines Windows' own OCR engine reads in each picture, as JSON lines.</item>
/// </list>
/// Pictures are read by MINNEX_TEXT_READING_THREADS threads (default 4). Only public pictures are
/// read with the text; for other pictures use the counts the read action prints.
/// </summary>
internal static class TextReadingMeasurements
{
  private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

  public static void Run()
  {
    var action = Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_ACTION") ?? throw new InvalidOperationException("Set MINNEX_TEXT_READING_ACTION to tiers, read, timing, map, decoded or windows.");
    if (action == "timing")
    {
      TimeModelRuns();
      return;
    }

    var list = File.ReadAllLines(Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_LIST") ?? throw new InvalidOperationException("Set MINNEX_TEXT_READING_LIST to a file of picture paths."))
        .Where(line => line.Trim().Length > 0)
        .Select(line => line.Trim())
        .ToList();
    var output = Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_OUT") ?? throw new InvalidOperationException("Set MINNEX_TEXT_READING_OUT.");
    var threads = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_THREADS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var configured) ? configured : 4;
    switch (action)
    {
      case "tiers":
        MakeTiers(list, output, threads);
        break;
      case "read":
        Read(list, output, threads);
        break;
      case "map":
        WriteMaps(list, output);
        break;
      case "decoded":
        WriteDecoded(list, output);
        break;
      case "windows":
        if (!OperatingSystem.IsWindows())
        {
          throw new PlatformNotSupportedException("Windows' own OCR engine runs on Windows only.");
        }

        ReadWithWindows(list, output, threads);
        break;
      default:
        throw new InvalidOperationException($"Unknown action '{action}'.");
    }
  }

  /// <summary>The detector, orientation classifier and recognizer of the models root, or the named alternatives.</summary>
  public static TextReadingModels LoadModels(ModelRegistry registry)
  {
    var detector = Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_DETECTOR");
    var recognizer = Environment.GetEnvironmentVariable("MINNEX_TEXT_READING_RECOGNIZER");
    if (string.IsNullOrWhiteSpace(detector) && string.IsNullOrWhiteSpace(recognizer))
    {
      return TextReadingModels.Load(registry);
    }

    var catalog = ModelCatalog.Models.Concat(ComparisonModels).ToList();
    var local = new ModelRegistry(registry.Root, catalog);
    var detectorModel = local.Verify(string.IsNullOrWhiteSpace(detector) ? ModelCatalog.TextDetectorId : detector);
    var recognizerModel = local.Verify(string.IsNullOrWhiteSpace(recognizer) ? ModelCatalog.TextRecognizerId : recognizer);
    return TextReadingModels.Load(detectorModel, local.Verify(ModelCatalog.TextLineOrientationId), recognizerModel, local.Verify(ModelCatalog.TextRecognizerId));
  }

  /// <summary>
  /// The detector and recognizer the default pair was compared with, pinned by size and SHA-256.
  /// Their inference.yml files are not installed: the small recognizer's dictionary is the medium
  /// recognizer's, entry for entry.
  /// </summary>
  public static IReadOnlyList<ModelDefinition> ComparisonModels { get; } = new[]
  {
    new ModelDefinition(
        "pp-ocrv6-medium-det",
        "PP-OCRv6 medium text detector",
        ModelKind.TextDetector,
        "pp-ocrv6",
        "Apache-2.0",
        "PaddlePaddle/PP-OCRv6_medium_det_onnx",
        "61323801669c338b7891481ec7bac61ce31b576a",
        new[] { new ModelFileDefinition("PP-OCRv6_medium_det_onnx/inference.onnx", ModelFileRole.Model, 62_032_837, "eb13b44b25bb36f89528b68720af8a61d9cf381176107f465db1757b65d086e1") }),
    new ModelDefinition(
        "pp-ocrv6-small-rec",
        "PP-OCRv6 small text recognizer",
        ModelKind.TextRecognizer,
        "pp-ocrv6",
        "Apache-2.0",
        "PaddlePaddle/PP-OCRv6_small_rec_onnx",
        "b8f84f0b80c529de40b4fbb3544b84fa7233a513",
        new[] { new ModelFileDefinition("PP-OCRv6_small_rec_onnx/inference.onnx", ModelFileRole.Model, 21_159_378, "5435fd747c9e0efe15a96d0b378d5bd157e9492ed8fd80edf08f30d02fa24634") }),
  };

  private static void MakeTiers(IReadOnlyList<string> pictures, string folder, int threads)
  {
    Directory.CreateDirectory(folder);
    var tiers = new string[pictures.Count];
    Parallel.For(0, pictures.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, index =>
    {
      var tier = Path.Combine(folder, $"tier_{index:D5}.jpg");
      using (var image = Image.Thumbnail(pictures[index], 1024, height: 1024, size: Enums.Size.Down))
      {
        image.Jpegsave(tier, q: 88);
      }

      tiers[index] = tier;
    });
    File.WriteAllLines(Path.Combine(folder, "tiers.txt"), tiers);
    File.WriteAllLines(Path.Combine(folder, "sources.txt"), pictures);
    Console.WriteLine($"text reading tiers: {tiers.Length} written to {folder}");
  }

  /// <summary>
  /// How long single model runs take on the runtime's device for the shapes text reading gives each
  /// model: the detector at the picture sizes of large tiers, the recognizer at the widths of its
  /// batches, each shape run 10 times after 2 unmeasured runs, in the order listed.
  /// </summary>
  private static void TimeModelRuns()
  {
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment());
    var models = LoadModels(runtime.Registry);
    var priority = ModelWorkPriority.Background("read_text", 45);
    void Time(string name, string path, long[] shape)
    {
      var values = new float[shape.Aggregate(1L, (product, dimension) => product * dimension)];
      for (var index = 0; index < values.Length; index++)
      {
        values[index] = (index % 17) / 17f;
      }

      double Run() => runtime.RunAsync(path, priority, (session, options) =>
      {
        var clock = Stopwatch.StartNew();
        using var input = OrtValue.CreateTensorValueFromMemory(values, shape);
        using var outputs = session.Run(options, new[] { session.InputNames[0] }, new[] { input }, new[] { session.OutputNames[0] });
        return clock.Elapsed.TotalMilliseconds;
      }).GetAwaiter().GetResult();
      var first = Run();
      Run();
      var times = Enumerable.Range(0, 10).Select(_ => Run()).Order().ToList();
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name} [{string.Join(" x ", shape)}] on {runtime.DeviceFor(path).Name}: first {first:F1} ms, median {times[5]:F1} ms, fastest {times[0]:F1} ms"));
    }

    var detector = models.Detector.PathOf(ModelFileRole.Model);
    foreach (var (width, height) in new[] { (1024, 1024), (1024, 768), (1024, 672), (768, 1024), (1024, 1024) })
    {
      Time("detector", detector, new long[] { 1, 3, height, width });
    }

    var recognizer = models.Recognizer.PathOf(ModelFileRole.Model);
    foreach (var (rows, width) in new[] { (6, 960), (6, 320), (6, 640), (1, 320), (6, 1600), (6, 960) })
    {
      Time("recognizer", recognizer, new long[] { rows, 3, 48, width });
    }

    Time("orientation", models.Orientation.PathOf(ModelFileRole.Model), new long[] { 8, 3, 80, 160 });
  }

  /// <summary>The detector's probability map of each picture, as raw little-endian floats after the map's width and height.</summary>
  private static void WriteMaps(IReadOnlyList<string> pictures, string folder)
  {
    Directory.CreateDirectory(folder);
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment());
    using var reader = new PpOcrTextReader(runtime, LoadModels(runtime.Registry), ModelWorkPriority.Background("read_text", 45));
    for (var index = 0; index < pictures.Count; index++)
    {
      var (map, width, height) = reader.Detect(TierPixels.ReadBgr(pictures[index]), CancellationToken.None);
      using var file = new BinaryWriter(File.Create(Path.Combine(folder, $"map_{index:D5}.bin")));
      file.Write(width);
      file.Write(height);
      foreach (var value in map)
      {
        file.Write(value);
      }
    }

    Console.WriteLine($"text reading: {pictures.Count} detection maps written to {folder}");
  }

  /// <summary>Each picture as the text reader decodes it, written losslessly, to check another decoder against.</summary>
  private static void WriteDecoded(IReadOnlyList<string> pictures, string folder)
  {
    Directory.CreateDirectory(folder);
    for (var index = 0; index < pictures.Count; index++)
    {
      var pixels = TierPixels.ReadBgr(pictures[index]);
      using var image = Image.NewFromMemory(pixels.Data, pixels.Width, pixels.Height, 3, Enums.BandFormat.Uchar);
      image.Pngsave(Path.Combine(folder, $"decoded_{index:D5}.png"), compression: 1);
    }

    Console.WriteLine($"text reading: {pictures.Count} decoded pictures written to {folder}");
  }

  private static void Read(IReadOnlyList<string> pictures, string outputPath, int threads)
  {
    var options = ModelRuntimeOptions.FromEnvironment();
    using var runtime = new ModelRuntime(options);
    var models = LoadModels(runtime.Registry);
    using var reader = new PpOcrTextReader(runtime, models, ModelWorkPriority.Background("read_text", 45));
    var lines = new string[pictures.Count];
    var withText = 0;
    var lineCount = 0;
    var clock = Stopwatch.StartNew();
    Parallel.For(0, pictures.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, index =>
    {
      var pixels = TierPixels.ReadBgr(pictures[index]);
      var reading = reader.Read(pixels, CancellationToken.None);
      var kept = reading.Lines.Count(reader.IsText);
      Interlocked.Add(ref lineCount, kept);
      if (kept > 0)
      {
        Interlocked.Increment(ref withText);
      }

      lines[index] = JsonSerializer.Serialize(
          new
          {
            path = pictures[index],
            width = pixels.Width,
            height = pixels.Height,
            det_input = new[] { reading.DetectionWidth, reading.DetectionHeight },
            lines = reading.Lines.Select(line => new
            {
              box = Enumerable.Range(0, 4).Select(corner => new[] { (int)line.Box[corner].X, (int)line.Box[corner].Y }).ToArray(),
              det_score = Math.Round(line.Box.Score, 6),
              p180 = Math.Round(line.TurnProbability, 6),
              upright = new object[] { line.UprightText, Math.Round(line.UprightScore, 6) },
              turned = line.TurnedText is null ? null : new object[] { line.TurnedText, Math.Round(line.TurnedScore!.Value, 6) },
              flip = line.Turned,
              text = line.Text,
              score = Math.Round(line.Score, 6),
              angle = Math.Round(line.Angle, 3),
            }),
          },
          Json);
    });
    var seconds = clock.Elapsed.TotalSeconds;
    File.WriteAllLines(outputPath, lines, new UTF8Encoding(false));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"text reading: {pictures.Count} pictures in {seconds:F1} s ({pictures.Count / seconds:F1} per second, {threads} threads, {runtime.DeviceFor(models.Detector.PathOf(ModelFileRole.Model)).Name}); {withText} with text, {lineCount} lines kept; {models.Identity}"));
  }

  [System.Runtime.Versioning.SupportedOSPlatform("windows")]
  private static void ReadWithWindows(IReadOnlyList<string> pictures, string outputPath, int threads)
  {
    var lines = new string[pictures.Count];
    var readers = new ConcurrentBag<WindowsTextRecognizer>();
    var withText = 0;
    var clock = Stopwatch.StartNew();
    try
    {
      Parallel.For(0, pictures.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, () => WindowsTextRecognizer.TryCreate() ?? throw new InvalidOperationException("No OCR language of the user's profile is installed."), (index, _, recognizer) =>
      {
        var pixels = TierPixels.ReadBgr(pictures[index]);
        var recognition = recognizer.Recognize(pixels);
        var read = recognition.Lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
        if (read.Count > 0)
        {
          Interlocked.Increment(ref withText);
        }

        lines[index] = JsonSerializer.Serialize(new { path = pictures[index], lines = read, angle = recognition.Angle, language = recognizer.LanguageTag }, Json);
        return recognizer;
      }, readers.Add);
    }
    finally
    {
      foreach (var reader in readers)
      {
        reader.Dispose();
      }
    }

    File.WriteAllLines(outputPath, lines, new UTF8Encoding(false));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Windows OCR: {pictures.Count} pictures in {clock.Elapsed.TotalSeconds:F1} s; {withText} with text"));
  }
}
