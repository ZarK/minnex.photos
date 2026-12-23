using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// The result file of the copy-detection descriptor measurement, one per model, and the choice of the model, the
/// tier it reads, the stored number type and the default distance. The last run's files lie in
/// testdata/expected/generated; MINNEX_COPY_DESCRIPTOR_PIN=1 also writes the pinned files of testdata/expected/benchmarks.
/// </summary>
internal static class CopyDescriptorResult
{
  public const int SchemaVersion = 1;
  public const string Kind = "copy-descriptor";
  public const string Medium = "medium";
  public const string Large = "large";
  public const string Float32 = "float32";
  public const string Int8 = "int8";
  public const string All = "all";
  public const string Strong = "strong";

  /// <summary>The engine's limit for the first page of results of a filter, in milliseconds.</summary>
  public const double FilterLimitMs = 200;

  public static readonly string[] Tiers = { Medium, Large };
  public static readonly string[] NumberTypes = { Float32, Int8 };

  /// <summary>The six kinds of change of the choice, with the true pairs of each in Copydays.</summary>
  public static readonly IReadOnlyList<(string Kind, int TruePairs)> ChangeKinds = new[]
  {
    ("crop", 1413), ("turn", 471), ("recompression", 1413), ("colour_change", 157), ("black_and_white", 157), ("thumbnail", 157),
  };

  /// <summary>The Copydays strong attacks, recorded and left out of <see cref="All"/> and of the choice.</summary>
  public const int StrongTruePairs = 229;

  public static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public static string PinnedPath(string repoRoot, string modelId) =>
          Path.Combine(repoRoot, "testdata", "expected", "benchmarks", $"copy-descriptor-{modelId}.json");

  public static string LastRunPath(string repoRoot, string modelId) =>
          Path.Combine(repoRoot, "testdata", "expected", "generated", $"copy-descriptor-{modelId}.last.json");

  public static void Write(string path, CopyDescriptorDocument document)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, JsonSerializer.Serialize(document, JsonOptions) + "\n");
  }

  public static CopyDescriptorDocument Read(string path) =>
          JsonSerializer.Deserialize<CopyDescriptorDocument>(File.ReadAllText(path), JsonOptions)
          ?? throw new InvalidOperationException($"The copy descriptor result {path} is empty.");

  /// <summary>
  /// Sets <c>chosen</c> and <c>choice</c> of each document: the tier and number type of each model first, then the
  /// model, then the default distance.
  /// </summary>
  public static void Choose(IReadOnlyList<CopyDescriptorDocument> documents)
  {
    var candidates = documents.Select(document => (Document: document, Tier: TierOf(document), Type: NumberTypeOf(document, TierOf(document)))).ToArray();
    var best = candidates[0];
    foreach (var candidate in candidates.Skip(1))
    {
      var recall = Recall(candidate.Document, candidate.Tier, candidate.Type, All);
      var bestRecall = Recall(best.Document, best.Tier, best.Type, All);
      var faster = CpuPhotosPerSecond(candidate.Document, candidate.Tier) > CpuPhotosPerSecond(best.Document, best.Tier);
      if (Math.Abs(recall - bestRecall) < 0.01 ? faster : recall > bestRecall)
      {
        best = candidate;
      }
    }

    foreach (var (document, tier, type) in candidates)
    {
      document.Chosen = ReferenceEquals(document, best.Document);
      document.Choice = document.Chosen
              ? new CopyDescriptorChoice
              {
                Tier = tier,
                NumberType = type,
                Dimension = document.Performance.Dimension,
                DefaultDistance = Accuracy(document, tier, type, All).DistanceAtPrecision099,
                QueryP50MsAt1000000 = document.Performance.QueryMsAt1000000[type].AllCores.P50Ms,
                Within200Ms = document.Performance.QueryMsAt1000000[type].AllCores.P50Ms <= FilterLimitMs,
              }
              : null;
    }
  }

  /// <summary>Rule 1: medium when its recall at precision 0.99 of all (float32) is at most 0.01 under large's.</summary>
  public static string TierOf(CopyDescriptorDocument document) =>
          Recall(document, Medium, Float32, All) >= Recall(document, Large, Float32, All) - 0.01 ? Medium : Large;

  /// <summary>Rule 2: int8 when, on the tier, no kind of change loses more than 0.01 of recall at precision 0.99.</summary>
  public static string NumberTypeOf(CopyDescriptorDocument document, string tier) =>
          ChangeKinds.All(kind => Recall(document, tier, Int8, kind.Kind) >= Recall(document, tier, Float32, kind.Kind) - 0.01) ? Int8 : Float32;

  public static PairAccuracy Accuracy(CopyDescriptorDocument document, string tier, string type, string kind) =>
          document.Copydays.Tiers[tier][type].Kinds[kind];

  private static double Recall(CopyDescriptorDocument document, string tier, string type, string kind) =>
          Accuracy(document, tier, type, kind).RecallAtPrecision099;

  private static double CpuPhotosPerSecond(CopyDescriptorDocument document, string tier) =>
          document.Performance.PhotosPerSecond[tier].Single(rate => rate.Device == Minnex.Node.Runtime.ModelDevice.Cpu.Name).PhotosPerSecond;
}

internal sealed class CopyDescriptorDocument
{
  public int SchemaVersion { get; set; } = CopyDescriptorResult.SchemaVersion;
  public string Kind { get; set; } = CopyDescriptorResult.Kind;
  public CopyDescriptorModelRecord Model { get; set; } = new();
  public CopyDescriptorMachine Machine { get; set; } = new();
  public CopyDescriptorCopydays Copydays { get; set; } = new();
  public CopyDescriptorHolidays Holidays { get; set; } = new();
  public CopyDescriptorDisc21? Disc21 { get; set; }
  public CopyDescriptorPerformance Performance { get; set; } = new();
  public bool Chosen { get; set; }
  public CopyDescriptorChoice? Choice { get; set; }
}

internal sealed class CopyDescriptorModelRecord
{
  public string Id { get; set; } = string.Empty;
  public string SourceUrl { get; set; } = string.Empty;
  public string SourceRevision { get; set; } = string.Empty;
  [JsonPropertyName("checkpoint_sha256")]
  public string CheckpointSha256 { get; set; } = string.Empty;
  [JsonPropertyName("onnx_sha256")]
  public string OnnxSha256 { get; set; } = string.Empty;
  public string CodeLicense { get; set; } = string.Empty;
  public string WeightsLicense { get; set; } = string.Empty;
  public string LicenseUrl { get; set; } = string.Empty;
}

internal sealed class CopyDescriptorMachine
{
  public string OperatingSystem { get; set; } = string.Empty;
  public int ProcessorCount { get; set; }
  public string Runtime { get; set; } = string.Empty;
}

/// <summary>Copydays accuracy: tier, then number type, then kind of change.</summary>
internal sealed class CopyDescriptorCopydays
{
  public Dictionary<string, Dictionary<string, CopyDescriptorKinds>> Tiers { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class CopyDescriptorKinds
{
  public Dictionary<string, PairAccuracy> Kinds { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>The accuracy of one set of pairs: the distance and recall at two precisions, and the distance distributions.</summary>
internal sealed class PairAccuracy
{
  public long TruePairs { get; set; }
  public long FalsePairs { get; set; }
  [JsonPropertyName("distance_at_precision_099")]
  public double DistanceAtPrecision099 { get; set; }
  [JsonPropertyName("recall_at_precision_099")]
  public double RecallAtPrecision099 { get; set; }
  [JsonPropertyName("distance_at_precision_0999")]
  public double DistanceAtPrecision0999 { get; set; }
  [JsonPropertyName("recall_at_precision_0999")]
  public double RecallAtPrecision0999 { get; set; }
  public DistanceDistribution TrueDistances { get; set; } = new();
  public DistanceDistribution FalseDistances { get; set; } = new();

  /// <summary>Crop and recompression only: the same fields for each level of the change.</summary>
  public Dictionary<string, PairAccuracy>? Levels { get; set; }
}

internal sealed class DistanceDistribution
{
  public double Min { get; set; }
  public double P01 { get; set; }
  public double P05 { get; set; }
  public double P25 { get; set; }
  public double P50 { get; set; }
  public double P75 { get; set; }
  public double P95 { get; set; }
  public double P99 { get; set; }
  public double Max { get; set; }
}

/// <summary>Holidays: pairs of two photos of one scene, which are other shots and not copies.</summary>
internal sealed class CopyDescriptorHolidays
{
  public Dictionary<string, Dictionary<string, HolidaysScenes>> Tiers { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class HolidaysScenes
{
  public long SameScenePairs { get; set; }
  public DistanceDistribution Distances { get; set; } = new();
  public double ShareWithinDefaultDistance { get; set; }
}

/// <summary>DISC21: numbers only. DISC21 does not label the kind of change, so each configuration has one row.</summary>
internal sealed class CopyDescriptorDisc21
{
  public long Queries { get; set; }
  public long References { get; set; }
  public Dictionary<string, Dictionary<string, PairAccuracy>> Tiers { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class CopyDescriptorPerformance
{
  public int Dimension { get; set; }
  public long ModelFileBytes { get; set; }
  [JsonPropertyName("descriptor_bytes_float32")]
  public int DescriptorBytesFloat32 { get; set; }
  [JsonPropertyName("descriptor_bytes_int8")]
  public int DescriptorBytesInt8 { get; set; }
  public Dictionary<string, List<DeviceRate>> PhotosPerSecond { get; set; } = new(StringComparer.Ordinal);
  [JsonPropertyName("query_ms_at_1000000")]
  public Dictionary<string, QueryTimes> QueryMsAt1000000 { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class DeviceRate
{
  /// <summary>The device's name, as <c>ModelDevice.Name</c> gives it ("CPU" for the CPU session).</summary>
  public string Device { get; set; } = string.Empty;
  public double PhotosPerSecond { get; set; }
}

internal sealed class QueryTimes
{
  public Latency SingleThread { get; set; } = new();
  public Latency AllCores { get; set; } = new();
}

internal sealed class Latency
{
  public double P50Ms { get; set; }
  public double P99Ms { get; set; }
}

internal sealed class CopyDescriptorChoice
{
  public string Tier { get; set; } = string.Empty;
  public string NumberType { get; set; } = string.Empty;
  public int Dimension { get; set; }
  public double DefaultDistance { get; set; }
  [JsonPropertyName("query_p50_ms_at_1000000")]
  public double QueryP50MsAt1000000 { get; set; }
  [JsonPropertyName("within_200_ms")]
  public bool Within200Ms { get; set; }
}
