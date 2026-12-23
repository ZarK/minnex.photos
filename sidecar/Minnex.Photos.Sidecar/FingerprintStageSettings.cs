using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Current fingerprint execution settings. Missing keys keep the product defaults, and keys this
/// stage does not read are ignored. The stage's lane count comes from the job's itemWorkers; the
/// adaptive I/O throttle lowers it on slow storage.
/// </summary>
public sealed record FingerprintStageSettings(
        int ChunkSize = FingerprintStageSettings.DefaultChunkSize,
        bool AdaptiveIoThrottling = true,
        int MinThroughputMbPerSec = FingerprintStageSettings.DefaultMinThroughputMbPerSec)
{
  public const int DefaultChunkSize = ContentHashOptions.DefaultChunkSize;
  public const int DefaultMinThroughputMbPerSec = 20;
  public const int RecoveryThroughputMbPerSec = 50;
  public const int ThroughputWindowSize = 10;

  public static FingerprintStageSettings CreateDefault() => new();

  public static FingerprintStageSettings FromJobParams(JsonElement jobParams)
  {
    if (jobParams.ValueKind != JsonValueKind.Object
            || !jobParams.TryGetProperty("fingerprint", out var fingerprint)
            || fingerprint.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return CreateDefault();
    }

    if (fingerprint.ValueKind != JsonValueKind.Object)
    {
      throw new ArgumentException("fingerprint job parameters must be an object.", nameof(jobParams));
    }

    return new FingerprintStageSettings(
            ReadInt(fingerprint, "chunkSize", DefaultChunkSize, nameof(jobParams)),
            ReadBoolean(fingerprint, "adaptiveIoThrottling", true, nameof(jobParams)),
            ReadInt(fingerprint, "minThroughputMbPerSec", DefaultMinThroughputMbPerSec, nameof(jobParams))).Validate();
  }

  public ContentHashOptions ToContentHashOptions() => new ContentHashOptions(ChunkSize).Validate();

  public FingerprintStageSettings Validate()
  {
    _ = new ContentHashOptions(ChunkSize).Validate();
    if (MinThroughputMbPerSec is <= 0 or > 10_000)
    {
      throw new ArgumentOutOfRangeException(
              nameof(MinThroughputMbPerSec),
              "fingerprint.minThroughputMbPerSec must be between 1 and 10000.");
    }

    return this;
  }

  private static int ReadInt(JsonElement fingerprint, string name, int fallback, string paramName)
  {
    if (!fingerprint.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
    {
      throw new ArgumentException($"fingerprint.{name} must be an integer.", paramName);
    }

    return parsed;
  }

  private static bool ReadBoolean(JsonElement fingerprint, string name, bool fallback, string paramName)
  {
    if (!fingerprint.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
    {
      return fallback;
    }

    if (value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
    {
      throw new ArgumentException($"fingerprint.{name} must be a boolean.", paramName);
    }

    return value.GetBoolean();
  }

  public override string ToString() =>
          string.Create(
                  CultureInfo.InvariantCulture,
                  $"chunkSize={ChunkSize}, adaptiveIoThrottling={AdaptiveIoThrottling}, minThroughputMbPerSec={MinThroughputMbPerSec}");
}
