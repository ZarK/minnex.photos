using System.Collections.Concurrent;
using System.Security.Cryptography;
using Minnex.Node.Runtime;
using Minnex.Photos.Sidecar;
using Microsoft.ML.OnnxRuntime;
using NetVips;

/// <summary>
/// A candidate copy-detection descriptor model: its ONNX file (input <c>image</c> [N, 3, size, size], float32 RGB
/// already normalised; output <c>descriptor</c> [N, D], L2-normalised), the normalisation of its source, and where
/// the model and its licences come from.
/// </summary>
internal sealed record CopyDescriptorModelSpec(
        string Id,
        int InputSize,
        float[] Mean,
        float[] Std,
        string SourceUrl,
        string SourceRevision,
        string CheckpointSha256,
        string CodeLicense,
        string WeightsLicense,
        string LicenseUrl,
        IReadOnlyList<string> GraphicsCpuNodes)
{
  public const string InputName = "image";
  public const string OutputName = "descriptor";

  /// <summary>
  /// CopyNCE at c2223d18abf3289202666a0d2b9db1c3a7f1b483: its evaluation transform
  /// (core/data/datasets/copy_dataset.py, the query and reference set) resizes to input.img_size, 224 x 224, and
  /// normalises with input.augmentation.post_process.normalize of core/configs/descriptor_default_config.yaml.
  /// </summary>
  public static CopyDescriptorModelSpec CopyNce { get; } = new(
          "copynce-vits-224",
          224,
          new[] { 0.485f, 0.456f, 0.406f },
          new[] { 0.229f, 0.224f, 0.225f },
          "https://github.com/eddielyc/CopyNCE",
          "c2223d18abf3289202666a0d2b9db1c3a7f1b483",
          "829fdf4ae032bac24b4fcc60535cfc3b53026af083b33a0b8c71f1973f2166db",
          "Apache-2.0",
          "Apache-2.0",
          "https://github.com/eddielyc/CopyNCE/blob/c2223d18abf3289202666a0d2b9db1c3a7f1b483/README.md#license",
          // On WebGPU the batch normalisation of the [N, 512] head gives wrong values (cosine 0.2 with the CPU's
          // output on an RTX 4090, every node before it agreeing), so that one node stays on the CPU.
          new[] { "/model/linear_head/bn/BatchNormalization" });

  /// <summary>
  /// SSCD at 95902662f2217a5f4aa45f2a3fc70a01dfd3b66a: the batch form of its README resizes to 320 x 320 and
  /// normalises with the ImageNet mean and standard deviation. Its README states MIT for the codebase and no licence
  /// for the pretrained weights.
  /// </summary>
  public static CopyDescriptorModelSpec Sscd { get; } = new(
          "sscd-disc-mixup",
          320,
          new[] { 0.485f, 0.456f, 0.406f },
          new[] { 0.229f, 0.224f, 0.225f },
          "https://github.com/facebookresearch/sscd-copy-detection",
          "95902662f2217a5f4aa45f2a3fc70a01dfd3b66a",
          "9f26bd4c848cc19b73d2ae92eea6e04886f61a7b764ceb7a13aeee62e6a6db56",
          "MIT",
          "not stated",
          "https://github.com/facebookresearch/sscd-copy-detection/blob/95902662f2217a5f4aa45f2a3fc70a01dfd3b66a/README.md#license",
          Array.Empty<string>());

  public static IReadOnlyList<CopyDescriptorModelSpec> All { get; } = new[] { CopyNce, Sscd };

  public int TensorLength => 3 * InputSize * InputSize;

  /// <summary>
  /// The model input of a tier picture: Lanczos3 to the square input without keeping its shape, then each RGB value
  /// as (value / 255 - mean) / std, channel by channel.
  /// </summary>
  public void Write(Image tier, Span<float> input)
  {
    using var square = tier.Resize(InputSize / (double)tier.Width, kernel: Enums.Kernel.Lanczos3, vscale: InputSize / (double)tier.Height);
    if (square.Width != InputSize || square.Height != InputSize)
    {
      throw new InvalidOperationException($"A picture resized for {Id} is {square.Width} x {square.Height}, not {InputSize} x {InputSize}.");
    }

    var pixels = square.WriteToMemory<byte>();
    var plane = InputSize * InputSize;
    for (var index = 0; index < plane; index++)
    {
      for (var channel = 0; channel < 3; channel++)
      {
        input[(channel * plane) + index] = ((pixels[(index * 3) + channel] / 255f) - Mean[channel]) / Std[channel];
      }
    }
  }
}

/// <summary>A descriptor model open in one session, on the CPU or on the graphics device.</summary>
internal sealed class CopyDescriptorSession : IDisposable
{
  public const int BatchSize = 16;

  private readonly ModelDevice device;

  public CopyDescriptorSession(CopyDescriptorModelSpec spec, string modelPath, ModelDevice device)
  {
    Spec = spec;
    this.device = device;
    Session = ModelSessions.Open(device, modelPath, cpuThreads: 0, cpuNodes: device.IsGpu ? spec.GraphicsCpuNodes : null);
    var output = Session.OutputMetadata[CopyDescriptorModelSpec.OutputName].Dimensions;
    Dimension = output.Length == 2 && output[1] > 0
            ? output[1]
            : throw new InvalidOperationException($"{modelPath} must have the output {CopyDescriptorModelSpec.OutputName} of shape [N, D].");
    if (!Session.InputMetadata.ContainsKey(CopyDescriptorModelSpec.InputName))
    {
      throw new InvalidOperationException($"{modelPath} must have the input {CopyDescriptorModelSpec.InputName}.");
    }
  }

  public CopyDescriptorModelSpec Spec { get; }
  public InferenceSession Session { get; }
  public int Dimension { get; }
  public string DeviceName => device.Name;

  /// <summary>The descriptors of prepared inputs (each <see cref="CopyDescriptorModelSpec.TensorLength"/> values), in batches.</summary>
  public float[][] Describe(IReadOnlyList<float[]> inputs)
  {
    var result = new float[inputs.Count][];
    var batch = new float[BatchSize * Spec.TensorLength];
    for (var start = 0; start < inputs.Count; start += BatchSize)
    {
      var count = Math.Min(BatchSize, inputs.Count - start);
      for (var index = 0; index < count; index++)
      {
        inputs[start + index].CopyTo(batch, index * Spec.TensorLength);
      }

      using var value = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, batch.AsMemory(0, count * Spec.TensorLength), new long[] { count, 3, Spec.InputSize, Spec.InputSize });
      using var runOptions = new RunOptions();
      var gate = ModelSessions.RunGate(device);
      IDisposableReadOnlyCollection<OrtValue> outputs;
      if (gate is null)
      {
        outputs = Session.Run(runOptions, new[] { CopyDescriptorModelSpec.InputName }, new[] { value }, new[] { CopyDescriptorModelSpec.OutputName });
      }
      else
      {
        lock (gate)
        {
          outputs = Session.Run(runOptions, new[] { CopyDescriptorModelSpec.InputName }, new[] { value }, new[] { CopyDescriptorModelSpec.OutputName });
        }
      }

      using (outputs)
      {
        var values = outputs[0].GetTensorDataAsSpan<float>();
        for (var index = 0; index < count; index++)
        {
          result[start + index] = values.Slice(index * Dimension, Dimension).ToArray();
        }
      }
    }

    return result;
  }

  public void Dispose() => ModelSessions.Close(device, Session);

  public static string Sha256(string path)
  {
    using var stream = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA256.HashData(stream));
  }
}

/// <summary>
/// A picture of the measurement: a file opened upright, with a change made in memory or none, as a tier of the
/// thumbnail stage makes it (Lanczos3 to at most <see cref="CopyDescriptorTier.MaxSide"/> pixels on the long side,
/// JPEG at the tier's quality).
/// </summary>
internal sealed record CopyDescriptorPicture(string Path, string? Change = null)
{
  public const string Rot90 = "rot90";
  public const string Rot180 = "rot180";
  public const string Rot270 = "rot270";

  public byte[] Tier(CopyDescriptorTier tier)
  {
    using var opened = LibvipsRuntime.Open(Path, Enums.Access.Random);
    using var upright = opened.Autorot();
    using var changed = Changed(upright);
    var scale = Math.Min(1.0, tier.MaxSide / (double)Math.Max(changed.Width, changed.Height));
    using var sized = scale < 1 ? changed.Resize(scale, kernel: Enums.Kernel.Lanczos3) : changed.Copy();
    return sized.JpegsaveBuffer(q: tier.Quality, keep: Enums.ForeignKeep.None);
  }

  private Image Changed(Image upright) => Change switch
  {
    null => upright.Copy(),
    Rot90 => Reencoded(upright.Rot90()),
    Rot180 => Reencoded(upright.Rot180()),
    Rot270 => Reencoded(upright.Rot270()),
    _ => SameShotBenchmark.MakeCopy(upright, Change),
  };

  /// <summary>Saved as JPEG quality 85 and read again, as the same-shot benchmark makes its copies.</summary>
  private static Image Reencoded(Image image)
  {
    using (image)
    {
      return Image.NewFromBuffer(image.JpegsaveBuffer(q: 85, keep: Enums.ForeignKeep.None));
    }
  }
}

internal sealed record CopyDescriptorTier(string Name, int MaxSide, int Quality)
{
  /// <summary>The thumbnail stage's medium and large tiers (ThumbnailTiers.MaxDimension and DefaultQuality).</summary>
  public static IReadOnlyList<CopyDescriptorTier> All { get; } = new[]
  {
    new CopyDescriptorTier(CopyDescriptorResult.Medium, ThumbnailTiers.MaxDimension(ThumbnailTiers.Medium), ThumbnailTiers.DefaultQuality(ThumbnailTiers.Medium)),
    new CopyDescriptorTier(CopyDescriptorResult.Large, ThumbnailTiers.MaxDimension(ThumbnailTiers.Large), ThumbnailTiers.DefaultQuality(ThumbnailTiers.Large)),
  };
}

/// <summary>Describes picture sets with every model: pictures are made and prepared on all cores while the models run.</summary>
internal static class CopyDescriptorDescriber
{
  private const int ChunkSize = 128;

  /// <summary>
  /// The descriptors of each model ([model][picture]) for the tier pictures that <paramref name="tier"/> makes.
  /// <paramref name="hideFailures"/> replaces a failure's message, which could name the picture, with a plain one.
  /// </summary>
  public static float[][][] Describe(IReadOnlyList<CopyDescriptorSession> sessions, int count, Func<int, byte[]> tier, string label, bool hideFailures)
  {
    var result = sessions.Select(_ => new float[count][]).ToArray();
    using var chunks = new BlockingCollection<(int Start, float[][][] Inputs)>(boundedCapacity: 2);
    var producer = Task.Run(() =>
    {
      try
      {
        for (var start = 0; start < count; start += ChunkSize)
        {
          var size = Math.Min(ChunkSize, count - start);
          var inputs = sessions.Select(_ => new float[size][]).ToArray();
          var first = start;
          Parallel.For(0, size, index =>
          {
            try
            {
              using var picture = Rgb(Image.NewFromBuffer(tier(first + index)));
              for (var model = 0; model < sessions.Count; model++)
              {
                inputs[model][index] = new float[sessions[model].Spec.TensorLength];
                sessions[model].Spec.Write(picture, inputs[model][index]);
              }
            }
            catch (Exception) when (hideFailures)
            {
              throw new InvalidOperationException($"A {label} picture could not be read.");
            }
          });
          chunks.Add((start, inputs));
        }
      }
      finally
      {
        chunks.CompleteAdding();
      }
    });

    var done = 0;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    foreach (var (start, inputs) in chunks.GetConsumingEnumerable())
    {
      for (var model = 0; model < sessions.Count; model++)
      {
        var descriptors = sessions[model].Describe(inputs[model]);
        descriptors.CopyTo(result[model], start);
      }

      done += inputs[0].Length;
      if (done % 10_240 < ChunkSize || done == count)
      {
        Console.WriteLine(FormattableString.Invariant($"  {label}: {done:N0} of {count:N0} pictures described ({done / clock.Elapsed.TotalSeconds:F0} pictures/s)."));
      }
    }

    producer.GetAwaiter().GetResult();
    return result;
  }

  /// <summary>Three-band 8-bit sRGB: a black-and-white tier has one band.</summary>
  public static Image Rgb(Image image)
  {
    if (image.Bands >= 3 && image.Format == Enums.BandFormat.Uchar && image.Interpretation == Enums.Interpretation.Srgb)
    {
      return image.Bands == 3 ? image : Replace(image, image.ExtractBand(0, n: 3));
    }

    using (image)
    {
      using var srgb = image.Colourspace(Enums.Interpretation.Srgb);
      using var three = srgb.Bands > 3 ? srgb.ExtractBand(0, n: 3) : srgb.Copy();
      return three.Cast(Enums.BandFormat.Uchar);
    }
  }

  private static Image Replace(Image old, Image replacement)
  {
    old.Dispose();
    return replacement;
  }
}
