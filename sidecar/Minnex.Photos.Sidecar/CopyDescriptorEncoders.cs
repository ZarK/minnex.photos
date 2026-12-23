using Minnex.Node.Runtime;

namespace Minnex.Photos.Sidecar;

/// <summary>Encodes decoded medium-tier pixels into L2-normalized copy-detection descriptors.</summary>
public interface ICopyDescriptorEncoder
{
  string ModelId { get; }

  /// <summary>Why the encoder cannot run in this runtime, or null when it can.</summary>
  string? Unavailable { get; }

  /// <summary>Starts preparing the model session ahead of the first batch when available.</summary>
  void PrepareSession()
  {
  }

  /// <summary>Verifies that the model is installed and ready before decoding a batch of tiers.</summary>
  void EnsureReady(CancellationToken cancellationToken)
  {
  }

  /// <summary>Returns one L2-normalized descriptor per picture in order.</summary>
  float[][] Describe(IReadOnlyList<RgbPixels> pictures, ModelWorkPriority priority, CancellationToken cancellationToken);
}

/// <summary>
/// Production copy-detection encoder backed by <see cref="CopyDescriptorEncoder"/> on the shared model runtime.
/// Verification stays lazy and retries after an unavailable state so a pack installed later is picked up.
/// </summary>
public sealed class RuntimeCopyDescriptorEncoder : ICopyDescriptorEncoder
{
  private readonly ModelRuntime runtime;
  private readonly LoadedModel<CopyDescriptorEncoder> encoder;

  public RuntimeCopyDescriptorEncoder(ModelRuntime runtime)
  {
    ArgumentNullException.ThrowIfNull(runtime);
    this.runtime = runtime;
    encoder = new LoadedModel<CopyDescriptorEncoder>(token => new CopyDescriptorEncoder(runtime, runtime.Registry.Verify(ModelCatalog.CopyNceId, token)));
  }

  public string ModelId => ModelCatalog.CopyNceId;

  public string? Unavailable => runtime.UnavailableReason;

  public void PrepareSession() => encoder.Get(CancellationToken.None).PrepareSession();

  public void EnsureReady(CancellationToken cancellationToken) => _ = encoder.Get(cancellationToken);

  public float[][] Describe(IReadOnlyList<RgbPixels> pictures, ModelWorkPriority priority, CancellationToken cancellationToken) =>
      encoder.Get(cancellationToken).Describe(pictures, priority, cancellationToken);
}
