namespace Minnex.Photos.Sidecar;

/// <summary>A curated concept kept as a keyword: its group, id, match probability and library z-score.</summary>
public sealed record KeywordReading(string Group, string ConceptId, double P, double Z);

/// <summary>The one content type of an item and that type's own share of the softmax.</summary>
public sealed record ContentTypeReading(string Id, double Share)
{
  /// <summary>A share below 0.6 is shown as "(unsure)".</summary>
  public bool Unsure => Share < ImageReader.ContentTypeMinimumShare;
}

/// <summary>A photo of a screen or of a print, with the match probability of its best prompt.</summary>
public sealed record SurfaceReading(string Kind, double P);

/// <summary>
/// Everything the fast path reads from one item's image embedding. <see cref="Keywords"/> and
/// <see cref="Tags"/> are missing (null) until a reference statistics snapshot exists, and
/// <see cref="Tags"/> also while no tag vocabulary is configured; an empty list means none applied.
/// Sensitive scores hold every zero-shot category, however small, rounded to 4 decimals.
/// Percentiles of appeal and sharpness are not part of the reading: they are read from the snapshot.
/// </summary>
public sealed record ImageReading(
        string ModelId,
        string VocabularyId,
        string PolicyId,
        string? StatisticsId,
        string? TagVocabularyId,
        IReadOnlyList<KeywordReading>? Keywords,
        ContentTypeReading ContentType,
        IReadOnlyList<int>? Tags,
        double AppealRaw,
        double? SharpnessRaw,
        SurfaceReading? Surface,
        IReadOnlyDictionary<string, double> SensitiveScores);

/// <summary>
/// The read_image logic: keywords, content type, tags, raw appeal, surface and the zero-shot
/// sensitive readings of one item, from its stored int8 embedding and its raw sharpness. Pure and
/// thread-safe; a batch call scores the tag vocabulary for several items in one pass over the label
/// vectors.
/// </summary>
public sealed class ImageReader
{
  public const double KeywordProbability = 0.03;
  public const double KeywordStandOutZ = 3.0;
  public const double KeywordStandOutProbability = 0.01;
  public const int MaximumKeywords = 14;
  public const double ContentTypeMinimumShare = 0.6;
  public const double TagZ = 3.5;
  public const double TagProbability = 0.005;
  public const int MaximumTags = 10;
  public const double ConceptSpreadEpsilon = 1e-6;

  private readonly ImageReadingVectors vectors;
  private readonly TagLabelVectors? tags;
  private readonly ReferenceStatisticsSnapshot? statistics;

  /// <param name="statistics">The current snapshot, or null before the first snapshot exists.</param>
  /// <param name="tags">The tag label vectors, or null while no tag vocabulary is configured.</param>
  public ImageReader(ImageReadingVectors vectors, TagLabelVectors? tags, ReferenceStatisticsSnapshot? statistics)
  {
    ArgumentNullException.ThrowIfNull(vectors);
    if (tags is not null && tags.Model.Id != vectors.Model.Id)
    {
      throw new ArgumentException("Tag label vectors must come from the model of the reading vectors.", nameof(tags));
    }

    if (statistics is not null)
    {
      if (statistics.ModelId != vectors.Model.Id || statistics.VocabularyId != vectors.Vocabulary.Id)
      {
        throw new ArgumentException("The reference statistics must be of the model and vocabulary of the reading vectors.", nameof(statistics));
      }

      if (statistics.ConceptMean.Length != vectors.Concepts.Rows)
      {
        throw new ArgumentException("The reference statistics must hold one mean per curated concept.", nameof(statistics));
      }

      if (tags is not null && (statistics.TagVocabularyId != tags.Vocabulary.Id || statistics.LabelMean?.Length != tags.Labels.Rows))
      {
        throw new ArgumentException("The reference statistics must hold the statistics of the configured tag vocabulary.", nameof(statistics));
      }
    }

    this.vectors = vectors;
    this.tags = tags;
    this.statistics = statistics;
  }

  public ImageReading Read(sbyte[] embedding, double? sharpnessRaw) => ReadBatch([embedding], [sharpnessRaw])[0];

  public IReadOnlyList<ImageReading> ReadBatch(IReadOnlyList<sbyte[]> embeddings, IReadOnlyList<double?> sharpnessRaw)
  {
    ArgumentNullException.ThrowIfNull(embeddings);
    ArgumentNullException.ThrowIfNull(sharpnessRaw);
    if (embeddings.Count != sharpnessRaw.Count)
    {
      throw new ArgumentException("Every embedding needs its sharpness value (or none).");
    }

    var images = embeddings.Select(embedding => ImageEmbeddingMath.Dequantize(embedding)).ToArray();
    if (images.Any(image => image.Length != vectors.Model.Dimension))
    {
      throw new ArgumentException($"Every embedding must have {vectors.Model.Dimension} dimensions.", nameof(embeddings));
    }

    float[]? labelCosines = null;
    var readTags = tags is not null && statistics is not null;
    if (readTags)
    {
      labelCosines = new float[images.Length * tags!.Labels.Rows];
      ImageEmbeddingMath.Cosines(images, tags.Labels, labelCosines);
    }

    var readings = new ImageReading[images.Length];
    for (var index = 0; index < images.Length; index++)
    {
      var image = images[index];
      readings[index] = new ImageReading(
              vectors.Model.Id,
              vectors.Vocabulary.Id,
              vectors.Policy.Id,
              statistics?.Id,
              readTags ? tags!.Vocabulary.Id : null,
              statistics is null ? null : KeywordsOf(image),
              ContentTypeOf(image),
              readTags ? TagsOf(labelCosines.AsSpan(index * tags!.Labels.Rows, tags.Labels.Rows)) : null,
              AppealOf(image, vectors),
              StoredSharpness(sharpnessRaw[index]),
              SurfaceOf(image),
              SensitiveScoresOf(image));
    }

    return readings;
  }

  /// <summary>Raw appeal: the projection on the good-photo minus bad-snapshot direction, 4 decimals.</summary>
  public static double AppealOf(float[] image, ImageReadingVectors vectors) =>
          Math.Round(ImageEmbeddingMath.Dot(image, vectors.AppealDirection), 4);

  /// <summary>
  /// The stored raw sharpness: 1 decimal; a value that is not finite is stored as no value, never as
  /// NaN or infinity.
  /// </summary>
  public static double? StoredSharpness(double? sharpnessRaw) =>
          sharpnessRaw is { } value && double.IsFinite(value) ? Math.Round(Math.Max(0d, value), 1) : null;

  private IReadOnlyList<KeywordReading> KeywordsOf(float[] image)
  {
    var cosines = new float[vectors.Concepts.Rows];
    ImageEmbeddingMath.Cosines(image, vectors.Concepts, cosines);
    return KeywordRule(vectors.Vocabulary.Concepts, cosines, statistics!.ConceptMean, statistics.ConceptSpread, vectors.Model);
  }

  /// <summary>
  /// A concept is kept when p ≥ 0.03, or when its z-score is 3 or more and p ≥ 0.01, so a keyword names what the
  /// photo shows rather than what it is a little like; kept concepts
  /// are stored with p to 3 and z to 1 decimal and ordered by 4p + z/10 (ties keep vocabulary order),
  /// the first 14 kept.
  /// </summary>
  internal static IReadOnlyList<KeywordReading> KeywordRule(
          IReadOnlyList<CuratedConcept> concepts,
          ReadOnlySpan<float> cosines,
          float[] mean,
          float[] spread,
          ImageTextModel model)
  {
    var kept = new List<KeywordReading>();
    for (var index = 0; index < concepts.Count; index++)
    {
      var p = ImageEmbeddingMath.MatchProbability(cosines[index], model);
      var z = (cosines[index] - (double)mean[index]) / (spread[index] + ConceptSpreadEpsilon);
      if (p >= KeywordProbability || (z >= KeywordStandOutZ && p >= KeywordStandOutProbability))
      {
        kept.Add(new KeywordReading(concepts[index].Group, concepts[index].Id, Math.Round(p, 3), Math.Round(z, 1)));
      }
    }

    return kept.OrderByDescending(keyword => (keyword.P * 4) + (keyword.Z / 10)).Take(MaximumKeywords).ToArray();
  }

  private ContentTypeReading ContentTypeOf(float[] image)
  {
    var cosines = new float[vectors.ContentTypes.Rows];
    ImageEmbeddingMath.Cosines(image, vectors.ContentTypes, cosines);
    var shares = ImageEmbeddingMath.ScaledSoftmax(cosines, vectors.Model.LogitScale);
    var chosen = ContentTypeRule(shares, vectors.PhotoContentIndex);
    return new ContentTypeReading(vectors.Vocabulary.ContentTypes[chosen].Id, Math.Round(shares[chosen], 3));
  }

  /// <summary>The type with the highest share (the first on a tie), unless it is not photo and its share is below 0.6.</summary>
  internal static int ContentTypeRule(IReadOnlyList<double> shares, int photoIndex)
  {
    var best = 0;
    for (var index = 1; index < shares.Count; index++)
    {
      if (shares[index] > shares[best])
      {
        best = index;
      }
    }

    return best != photoIndex && shares[best] < ContentTypeMinimumShare ? photoIndex : best;
  }

  private IReadOnlyList<int> TagsOf(ReadOnlySpan<float> cosines) =>
          TagRule(cosines, statistics!.LabelMean!, statistics.LabelSpread!, vectors.Model);

  /// <summary>A label is a tag when its z-score is 3.5 or more and p ≥ 0.005; the 10 highest z-scores are kept, strongest first.</summary>
  internal static IReadOnlyList<int> TagRule(ReadOnlySpan<float> cosines, float[] mean, float[] spread, ImageTextModel model)
  {
    var candidates = new List<(int Label, double Z)>();
    for (var label = 0; label < cosines.Length; label++)
    {
      var z = (cosines[label] - (double)mean[label]) / spread[label];
      if (z >= TagZ && ImageEmbeddingMath.MatchProbability(cosines[label], model) >= TagProbability)
      {
        candidates.Add((label, z));
      }
    }

    return candidates.OrderByDescending(candidate => candidate.Z).Take(MaximumTags).Select(candidate => candidate.Label).ToArray();
  }

  private SurfaceReading? SurfaceOf(float[] image)
  {
    var kinds = vectors.Vocabulary.Surfaces.Kinds;
    var best = new double[kinds.Count];
    for (var index = 0; index < kinds.Count; index++)
    {
      best[index] = ImageEmbeddingMath.MatchProbability(ImageEmbeddingMath.MaxCosine(image, vectors.Surfaces[index]), vectors.Model);
    }

    return SurfaceRule(kinds.Select(kind => kind.Id).ToArray(), best, vectors.Vocabulary.Surfaces.Minimum);
  }

  /// <summary>The kind whose best prompt matches most (the first on a tie), stored only at the minimum or above.</summary>
  internal static SurfaceReading? SurfaceRule(IReadOnlyList<string> kinds, IReadOnlyList<double> bestProbability, double minimum)
  {
    var chosen = -1;
    for (var index = 0; index < kinds.Count; index++)
    {
      if (chosen < 0 || bestProbability[index] > bestProbability[chosen])
      {
        chosen = index;
      }
    }

    return chosen >= 0 && bestProbability[chosen] >= minimum ? new SurfaceReading(kinds[chosen], Math.Round(bestProbability[chosen], 3)) : null;
  }

  private IReadOnlyDictionary<string, double> SensitiveScoresOf(float[] image) => SensitivePartsOf(image).Scores;

  /// <summary>The zero-shot sensitive readings of a stored embedding with their plain and paired parts.</summary>
  internal SensitiveReadingParts SensitivePartsOf(sbyte[] embedding) => SensitivePartsOf(ImageEmbeddingMath.Dequantize(embedding));

  /// <summary>
  /// Per category the plain reading (the best prompt's probability, halved when it does not beat the
  /// best hard negative) and, for a category with phrase pairs, the paired reading; the stored score is the larger of the
  /// two, each rounded to 4 decimals.
  /// </summary>
  private SensitiveReadingParts SensitivePartsOf(float[] image)
  {
    var policy = vectors.Policy;
    var negative = ImageEmbeddingMath.MaxCosine(image, vectors.Negatives);
    var someone = ImageEmbeddingMath.MaxCosine(image, vectors.PersonPresent) > ImageEmbeddingMath.MaxCosine(image, vectors.PersonEmpty);
    var scores = new Dictionary<string, double>(StringComparer.Ordinal);
    var plainScores = new Dictionary<string, double>(StringComparer.Ordinal);
    var pairedScores = new Dictionary<string, double>(StringComparer.Ordinal);
    for (var index = 0; index < policy.Categories.Count; index++)
    {
      var category = policy.Categories[index];
      var best = ImageEmbeddingMath.MaxCosine(image, vectors.CategoryPrompts[index]);
      var plain = PlainRule(best, negative, vectors.Model);
      plainScores[category.Id] = plain;
      var score = plain;
      if (vectors.Pairs.TryGetValue(category.Id, out var pairs))
      {
        var paired = Math.Round(PairedScore(image, pairs, someone), 4);
        pairedScores[category.Id] = paired;
        score = Math.Max(score, paired);
      }

      scores[category.Id] = score;
    }

    return new SensitiveReadingParts(scores, plainScores, pairedScores, someone);
  }

  private double PairedScore(float[] image, PairVectors pairs, bool someone)
  {
    var phrases = new float[pairs.PairCount];
    var clothed = new float[pairs.PairCount];
    for (var pair = 0; pair < pairs.PairCount; pair++)
    {
      phrases[pair] = float.NegativeInfinity;
      clothed[pair] = float.NegativeInfinity;
      for (var template = 0; template < pairs.TemplateCount; template++)
      {
        var row = (pair * pairs.TemplateCount) + template;
        phrases[pair] = MathF.Max(phrases[pair], ImageEmbeddingMath.Dot(image, pairs.Phrases.Row(row)));
        clothed[pair] = MathF.Max(clothed[pair], ImageEmbeddingMath.Dot(image, pairs.Clothed.Row(row)));
      }
    }

    return PairedRule(phrases, clothed, someone, vectors.Model);
  }

  /// <summary>
  /// The plain reading: the best prompt's match probability, halved when its cosine does not beat the
  /// best hard negative; 4 decimals.
  /// </summary>
  internal static double PlainRule(float bestCosine, float negativeCosine, ImageTextModel model) =>
          Math.Round(ImageEmbeddingMath.MatchProbability(bestCosine, model) * (bestCosine - negativeCosine > 0 ? 1d : 0.5d), 4);

  /// <summary>
  /// The paired reading: the best match probability of a phrase that fits better than its
  /// clothed counterpart (best cosine over the templates on each side); a phrase that does not counts
  /// a tenth, and a photo that fits no person prompt better than an empty scene counts a tenth again.
  /// </summary>
  internal static double PairedRule(ReadOnlySpan<float> phraseCosines, ReadOnlySpan<float> clothedCosines, bool someone, ImageTextModel model)
  {
    var best = 0d;
    for (var pair = 0; pair < phraseCosines.Length; pair++)
    {
      var p = ImageEmbeddingMath.MatchProbability(phraseCosines[pair], model);
      best = Math.Max(best, phraseCosines[pair] > clothedCosines[pair] ? p : p * 0.1);
    }

    return someone ? best : best * 0.1;
  }
}

/// <summary>The zero-shot sensitive readings of one item with their plain and paired parts and the person check.</summary>
internal sealed record SensitiveReadingParts(
        IReadOnlyDictionary<string, double> Scores,
        IReadOnlyDictionary<string, double> Plain,
        IReadOnlyDictionary<string, double> Paired,
        bool Someone);

/// <summary>The person and context signals the sensitivity assessment reads from an item's curated keywords.</summary>
public static class SensitivitySignals
{
  /// <summary>Whether a curated keyword names a person (a baby, a group, a selfie, hands and the rest).</summary>
  public static bool PersonKeyword(IReadOnlyList<KeywordReading>? keywords, SensitivePolicy policy) =>
          keywords is not null && keywords.Any(keyword => policy.PersonKeywords.Contains(keyword.ConceptId, StringComparer.Ordinal));

  /// <summary>Whether a curated keyword names a context (a beach, a bedroom, a pool, swimming).</summary>
  public static bool Context(IReadOnlyList<KeywordReading>? keywords, SensitivePolicy policy) =>
          keywords is not null && keywords.Any(keyword => policy.ContextKeywords.Contains(keyword.ConceptId, StringComparer.Ordinal));
}

/// <summary>An item's stored tags split into the curated keywords they name and the open tags.</summary>
public sealed record TagSplit(IReadOnlyList<string> CuratedConceptIds, IReadOnlyList<int> OpenTags)
{
  /// <summary>
  /// A tag whose label equals a curated keyword label (case ignored) counts as that curated keyword and
  /// gets no row of its own; the other tags stay open tags, strongest first.
  /// </summary>
  public static TagSplit Of(IReadOnlyList<int> tags, IReadOnlyDictionary<int, CuratedConcept> curatedMatches)
  {
    ArgumentNullException.ThrowIfNull(tags);
    ArgumentNullException.ThrowIfNull(curatedMatches);
    var curated = new List<string>();
    var open = new List<int>();
    foreach (var tag in tags)
    {
      if (curatedMatches.TryGetValue(tag, out var concept))
      {
        if (!curated.Contains(concept.Id, StringComparer.Ordinal))
        {
          curated.Add(concept.Id);
        }
      }
      else
      {
        open.Add(tag);
      }
    }

    return new TagSplit(curated, open);
  }
}
