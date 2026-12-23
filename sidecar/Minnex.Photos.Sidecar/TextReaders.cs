namespace Minnex.Photos.Sidecar;

/// <summary>A text reader, or why there is none.</summary>
internal sealed record TextReaderOpening(ITextReader? Reader, string? UnavailableReason)
{
  public static TextReaderOpening Unavailable(string reason) => new(null, reason);
}

/// <summary>
/// The text reader of every platform: PP-OCRv6 on the model runtime, the same engine and models on
/// Windows, macOS and Linux, so a library reads the same text on every machine.
/// </summary>
internal static class TextReaders
{
  public const string ModelsNotInstalledReason = "The text reading models are not installed";
  public const string ModelsDamagedReason = "The text reading models' files do not match their pins";

  /// <summary>Opens the reader on <paramref name="runtime"/>'s models. The caller owns and disposes it.</summary>
  public static TextReaderOpening Open(ModelRuntime runtime, ModelWorkPriority priority, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(runtime);
    try
    {
      return new TextReaderOpening(new PpOcrTextReader(runtime, TextReadingModels.Load(runtime.Registry, cancellationToken), priority), null);
    }
    catch (ModelUnavailableException ex)
    {
      return TextReaderOpening.Unavailable(UnavailableReason(ex.State));
    }
  }

  /// <summary>Whether the text reading models can be used, from their files' sizes and known checks; it never hashes.</summary>
  public static StageAvailabilityStatus Availability(ModelRegistry registry)
  {
    ArgumentNullException.ThrowIfNull(registry);
    foreach (var modelId in new[] { ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId })
    {
      var state = registry.Status(modelId).State;
      if (state is ModelInstallState.NotInstalled or ModelInstallState.Failed)
      {
        return new StageAvailabilityStatus(false, UnavailableReason(state));
      }
    }

    return StageAvailabilityStatus.AvailableStatus;
  }

  private static string UnavailableReason(ModelInstallState state) =>
      state == ModelInstallState.Failed ? ModelsDamagedReason : ModelsNotInstalledReason;
}
