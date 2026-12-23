namespace Minnex.Photos.Sidecar;

/// <summary>
/// The text side of every image reading for one model, vocabulary and policy: concept and content
/// type vectors (the normalised mean of their prompts in every template), the sensitive category
/// prompts, the hard negatives, the phrase pairs, the person and empty-scene prompts, the
/// appeal direction and the surface prompts. All prompts are embedded in one pass and cached.
/// </summary>
public sealed class ImageReadingVectors
{
  private ImageReadingVectors(
          ImageTextModel model,
          ImageVocabulary vocabulary,
          SensitivePolicy policy,
          VectorMatrix concepts,
          VectorMatrix contentTypes,
          IReadOnlyList<VectorMatrix> categoryPrompts,
          VectorMatrix negatives,
          IReadOnlyDictionary<string, PairVectors> pairs,
          VectorMatrix personPresent,
          VectorMatrix personEmpty,
          float[] appealDirection,
          IReadOnlyList<VectorMatrix> surfaces)
  {
    Model = model;
    Vocabulary = vocabulary;
    Policy = policy;
    Concepts = concepts;
    ContentTypes = contentTypes;
    CategoryPrompts = categoryPrompts;
    Negatives = negatives;
    Pairs = pairs;
    PersonPresent = personPresent;
    PersonEmpty = personEmpty;
    AppealDirection = appealDirection;
    Surfaces = surfaces;
    PhotoContentIndex = vocabulary.ContentTypes
            .Select((contentType, index) => (contentType, index))
            .Single(entry => entry.contentType.Id == ImageVocabulary.PhotoContentType).index;
  }

  public ImageTextModel Model { get; }

  public ImageVocabulary Vocabulary { get; }

  public SensitivePolicy Policy { get; }

  /// <summary>One row per curated concept, in <see cref="ImageVocabulary.Concepts"/> order.</summary>
  public VectorMatrix Concepts { get; }

  /// <summary>One row per content type, in vocabulary order.</summary>
  public VectorMatrix ContentTypes { get; }

  public int PhotoContentIndex { get; }

  /// <summary>Per policy category, one row per prompt and template.</summary>
  public IReadOnlyList<VectorMatrix> CategoryPrompts { get; }

  public VectorMatrix Negatives { get; }

  public IReadOnlyDictionary<string, PairVectors> Pairs { get; }

  public VectorMatrix PersonPresent { get; }

  public VectorMatrix PersonEmpty { get; }

  /// <summary>The good-photo direction minus the bad-snapshot direction; not normalised.</summary>
  public float[] AppealDirection { get; }

  /// <summary>Per surface kind, one row per prompt (no templates).</summary>
  public IReadOnlyList<VectorMatrix> Surfaces { get; }

  public static async Task<ImageReadingVectors> BuildAsync(
          IImageTextEncoder encoder,
          ImageVocabulary vocabulary,
          SensitivePolicy policy,
          TextVectorCache? cache,
          CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(encoder);
    ArgumentNullException.ThrowIfNull(vocabulary);
    ArgumentNullException.ThrowIfNull(policy);
    var model = encoder.Model.Validate();
    var templates = vocabulary.Templates;
    var policyTemplates = policy.Templates;

    var conceptPrompts = vocabulary.Concepts.Select(concept => ImageVocabulary.Templated(templates, concept.Prompts)).ToArray();
    var contentPrompts = vocabulary.ContentTypes.Select(contentType => ImageVocabulary.Templated(templates, contentType.Prompts)).ToArray();
    var categoryPrompts = policy.Categories.Select(category => ImageVocabulary.Templated(policyTemplates, category.Prompts)).ToArray();
    var negativePrompts = ImageVocabulary.Templated(policyTemplates, policy.Negatives);
    var pairPrompts = policy.Categories
            .Where(category => category.Pairs is { Count: > 0 })
            .Select(category => (
              category.Id,
              Phrases: ImageVocabulary.Templated(policyTemplates, category.Pairs!.Select(pair => pair.Phrase)),
              Clothed: ImageVocabulary.Templated(policyTemplates, category.Pairs!.Select(pair => pair.Clothed)),
              Count: category.Pairs!.Count))
            .ToArray();
    var presentPrompts = ImageVocabulary.Templated(policyTemplates, policy.Person.Present);
    var emptyPrompts = ImageVocabulary.Templated(policyTemplates, policy.Person.Empty);
    var goodPrompts = Lower(vocabulary.Appeal.Good);
    var badPrompts = Lower(vocabulary.Appeal.Bad);
    var surfacePrompts = vocabulary.Surfaces.Kinds.Select(kind => Lower(kind.Prompts)).ToArray();

    var unique = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var text in conceptPrompts.SelectMany(prompts => prompts)
                     .Concat(contentPrompts.SelectMany(prompts => prompts))
                     .Concat(categoryPrompts.SelectMany(prompts => prompts))
                     .Concat(negativePrompts)
                     .Concat(pairPrompts.SelectMany(pair => pair.Phrases.Concat(pair.Clothed)))
                     .Concat(presentPrompts)
                     .Concat(emptyPrompts)
                     .Concat(goodPrompts)
                     .Concat(badPrompts)
                     .Concat(surfacePrompts.SelectMany(prompts => prompts)))
    {
      if (seen.Add(text))
      {
        unique.Add(text);
      }
    }

    var embedded = cache is null
            ? await TextVectorCache.EmbedAsync(encoder, unique, cancellationToken).ConfigureAwait(false)
            : await cache.GetOrEmbedAsync(encoder, $"readings-{vocabulary.Id}-{policy.Id}", unique, cancellationToken).ConfigureAwait(false);
    var rowOf = unique.Select((text, index) => (text, index)).ToDictionary(entry => entry.text, entry => entry.index, StringComparer.Ordinal);
    var dimension = model.Dimension;
    float[] Vector(string text) => embedded.Row(rowOf[text]).ToArray();
    VectorMatrix Rows(IReadOnlyList<string> texts) => VectorMatrix.FromRows(texts.Select(Vector).ToArray(), dimension);
    float[] Mean(IReadOnlyList<string> texts) => ImageEmbeddingMath.NormalizedMean(texts.Select(Vector).ToArray());

    var appeal = new float[dimension];
    var good = Mean(goodPrompts);
    var bad = Mean(badPrompts);
    for (var index = 0; index < dimension; index++)
    {
      appeal[index] = good[index] - bad[index];
    }

    return new ImageReadingVectors(
            model,
            vocabulary,
            policy,
            VectorMatrix.FromRows(conceptPrompts.Select(Mean).ToArray(), dimension),
            VectorMatrix.FromRows(contentPrompts.Select(Mean).ToArray(), dimension),
            categoryPrompts.Select(Rows).ToArray(),
            Rows(negativePrompts),
            pairPrompts.ToDictionary(
                    pair => pair.Id,
                    pair => new PairVectors(Rows(pair.Phrases), Rows(pair.Clothed), pair.Count, policyTemplates.Count),
                    StringComparer.Ordinal),
            Rows(presentPrompts),
            Rows(emptyPrompts),
            appeal,
            surfacePrompts.Select(Rows).ToArray());
  }

  private static IReadOnlyList<string> Lower(IEnumerable<string> prompts) => prompts.Select(prompt => prompt.ToLowerInvariant()).ToArray();
}

/// <summary>
/// The paired phrases of one category and their clothed counterparts: row
/// <c>pair × templates + template</c> in both matrices.
/// </summary>
public sealed record PairVectors(VectorMatrix Phrases, VectorMatrix Clothed, int PairCount, int TemplateCount);

/// <summary>The label vectors of a tag vocabulary for one model: the normalised mean of each label's templates.</summary>
public sealed class TagLabelVectors
{
  private TagLabelVectors(TagVocabulary vocabulary, ImageTextModel model, VectorMatrix labels)
  {
    Vocabulary = vocabulary;
    Model = model;
    Labels = labels;
  }

  public TagVocabulary Vocabulary { get; }

  public ImageTextModel Model { get; }

  public VectorMatrix Labels { get; }

  public static async Task<TagLabelVectors> BuildAsync(
          IImageTextEncoder encoder,
          TagVocabulary vocabulary,
          IReadOnlyList<string> templates,
          TextVectorCache? cache,
          CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(encoder);
    ArgumentNullException.ThrowIfNull(vocabulary);
    var model = encoder.Model.Validate();
    var prompts = vocabulary.Labels.SelectMany(label => TagVocabulary.PromptsOf(label, templates)).ToArray();
    var embedded = cache is null
            ? await TextVectorCache.EmbedAsync(encoder, prompts, cancellationToken).ConfigureAwait(false)
            : await cache.GetOrEmbedAsync(encoder, $"tags-{vocabulary.Id}", prompts, cancellationToken).ConfigureAwait(false);
    var dimension = model.Dimension;
    var values = new float[checked(vocabulary.Labels.Count * dimension)];
    var perLabel = templates.Count;
    for (var label = 0; label < vocabulary.Labels.Count; label++)
    {
      var rows = new float[perLabel][];
      for (var template = 0; template < perLabel; template++)
      {
        rows[template] = embedded.Row((label * perLabel) + template).ToArray();
      }

      ImageEmbeddingMath.NormalizedMean(rows).CopyTo(values, label * dimension);
    }

    return new TagLabelVectors(vocabulary, model, new VectorMatrix(values, vocabulary.Labels.Count, dimension));
  }
}
