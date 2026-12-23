using System.Reflection;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The reference statistics the product carries for each image model: made once from public photos,
/// one sample per distinct picture, and kept as versioned data files
/// (<c>ReferencePriors/&lt;model id&gt;.prior</c>, in the form of <see cref="ReferenceStatisticsCodec"/>).
/// A library reads its items against its model's prior until it has a snapshot of its own, so
/// keywords, tags, appeal and sharpness percentiles and the sensitivity assessment exist from the
/// first item of the first import. A prior serves only the curated vocabulary it was made for, and
/// its tags only the tag vocabulary it holds statistics of.
/// </summary>
public static class ReferenceStatisticsPriors
{
  /// <summary>The folder of the data files in the sidecar project.</summary>
  public const string Folder = "ReferencePriors";

  public const string Extension = ".prior";

  private const string ResourcePrefix = "Minnex.Photos.Sidecar." + Folder + ".";

  private static readonly Lazy<IReadOnlyList<ReferenceStatisticsSnapshot>> ShippedPriors = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

  /// <summary>Every prior the product carries.</summary>
  public static IReadOnlyList<ReferenceStatisticsSnapshot> Shipped => ShippedPriors.Value;

  /// <summary>The file name of a model's prior.</summary>
  public static string FileName(string modelId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
    return modelId + Extension;
  }

  /// <summary>The id of a prior: its model, its version and the number of photos it was made from.</summary>
  public static string IdOf(string modelId, int version, long itemCount)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(itemCount);
    return $"{modelId}@prior-{version}-{itemCount}";
  }

  /// <summary>The priors made for the curated vocabulary <paramref name="vocabularyId"/>, by image model id.</summary>
  public static IReadOnlyDictionary<string, ReferenceStatisticsSnapshot> For(string vocabularyId) => From(Shipped, vocabularyId);

  /// <summary>The priors of <paramref name="priors"/> made for the curated vocabulary <paramref name="vocabularyId"/>, by image model id.</summary>
  public static IReadOnlyDictionary<string, ReferenceStatisticsSnapshot> From(IEnumerable<ReferenceStatisticsSnapshot> priors, string vocabularyId)
  {
    ArgumentNullException.ThrowIfNull(priors);
    ArgumentException.ThrowIfNullOrWhiteSpace(vocabularyId);
    var byModel = new Dictionary<string, ReferenceStatisticsSnapshot>(StringComparer.Ordinal);
    foreach (var prior in priors.Where(prior => prior.VocabularyId == vocabularyId))
    {
      if (!byModel.TryAdd(prior.ModelId, prior))
      {
        throw new InvalidDataException($"Two priors serve model '{prior.ModelId}' and vocabulary '{vocabularyId}': '{byModel[prior.ModelId].Id}' and '{prior.Id}'.");
      }
    }

    return byModel;
  }

  private static IReadOnlyList<ReferenceStatisticsSnapshot> Load()
  {
    var assembly = typeof(ReferenceStatisticsPriors).Assembly;
    var priors = new List<ReferenceStatisticsSnapshot>();
    foreach (var name in assembly.GetManifestResourceNames().Where(IsPrior).Order(StringComparer.Ordinal))
    {
      priors.Add(Read(assembly, name));
    }

    return priors;
  }

  private static bool IsPrior(string resourceName) =>
      resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal) && resourceName.EndsWith(Extension, StringComparison.Ordinal);

  private static ReferenceStatisticsSnapshot Read(Assembly assembly, string resourceName)
  {
    using var stream = assembly.GetManifestResourceStream(resourceName)
        ?? throw new InvalidOperationException($"The embedded prior '{resourceName}' is missing.");
    using var memory = new MemoryStream();
    stream.CopyTo(memory);
    var prior = ReferenceStatisticsCodec.Decode(memory.ToArray());
    var modelId = resourceName[ResourcePrefix.Length..^Extension.Length];
    if (prior.ModelId != modelId || !prior.Id.StartsWith(modelId + "@prior-", StringComparison.Ordinal))
    {
      throw new InvalidDataException($"The prior '{resourceName}' holds statistics '{prior.Id}' of model '{prior.ModelId}'.");
    }

    return prior;
  }
}
