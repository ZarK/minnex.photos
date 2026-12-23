namespace Minnex.Photos.Sidecar;

/// <summary>
/// The vocabularies the image readings are made and shown with, loaded once per process: the curated
/// vocabulary and the sensitive policy, which the product carries as versioned data, and the open tag
/// vocabulary, read from its label files when they are installed. Stored readings refer to curated
/// concepts and tags by their index in these vocabularies, under the vocabulary ids they record.
/// </summary>
internal sealed class ImageReadingVocabularies
{
  private readonly Dictionary<string, int> conceptIndexes = new(StringComparer.Ordinal);
  private readonly Dictionary<string, CuratedConcept> conceptsByLabel = new(StringComparer.Ordinal);
  private readonly Lazy<TagState> tags;

  public ImageReadingVocabularies(ImageVocabulary vocabulary, SensitivePolicy policy, Func<TagVocabulary?> loadTags)
  {
    ArgumentNullException.ThrowIfNull(vocabulary);
    ArgumentNullException.ThrowIfNull(policy);
    ArgumentNullException.ThrowIfNull(loadTags);
    Vocabulary = vocabulary;
    Policy = policy;
    for (var index = 0; index < vocabulary.Concepts.Count; index++)
    {
      var concept = vocabulary.Concepts[index];
      conceptIndexes[concept.Id] = index;
      conceptsByLabel.TryAdd(LabelKey(concept.Label), concept);
    }

    tags = new Lazy<TagState>(() => LoadTags(loadTags), LazyThreadSafetyMode.ExecutionAndPublication);
  }

  public ImageVocabulary Vocabulary { get; }

  public SensitivePolicy Policy { get; }

  /// <summary>The open tag vocabulary, or none while its label files are not installed.</summary>
  public TagVocabulary? Tags => tags.Value.Vocabulary;

  /// <summary>Why there is no tag vocabulary, or none when there is one.</summary>
  public string? TagsProblem => tags.Value.Problem;

  /// <summary>The tags whose label names a curated concept (letter case ignored), by label index.</summary>
  public IReadOnlyDictionary<int, CuratedConcept> CuratedMatches => tags.Value.CuratedMatches;

  /// <summary>
  /// The vocabularies of the product: the embedded curated vocabulary and sensitive policy, and the tag
  /// labels from <see cref="TagVocabularyOptions.LabelsDirectoryVariable"/> or else the <c>labels</c>
  /// folder of the models root.
  /// </summary>
  public static ImageReadingVocabularies Load(string modelsRoot, Func<string, string?> getEnvironmentVariable)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
    ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
    var configured = getEnvironmentVariable(TagVocabularyOptions.LabelsDirectoryVariable);
    var options = TagVocabularyOptions.FromEnvironment(getEnvironmentVariable);
    return new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.Load(options));
  }

  /// <summary>The lower-case form labels are compared in: letter case ignored, as a taken-away keyword is matched.</summary>
  public static string LabelKey(string label) => label.Trim().ToLowerInvariant();

  public int ConceptIndex(string conceptId) =>
      conceptIndexes.TryGetValue(conceptId, out var index)
          ? index
          : throw new ArgumentException($"Concept '{conceptId}' is not in vocabulary '{Vocabulary.Id}'.", nameof(conceptId));

  public CuratedConcept Concept(int index) => Vocabulary.Concepts[index];

  public CuratedConcept? ConceptById(string conceptId) =>
      conceptIndexes.TryGetValue(conceptId, out var index) ? Vocabulary.Concepts[index] : null;

  /// <summary>The curated concept whose label is <paramref name="labelKey"/> (see <see cref="LabelKey"/>), or none.</summary>
  public CuratedConcept? ConceptByLabel(string labelKey) => conceptsByLabel.GetValueOrDefault(labelKey);

  /// <summary>The label of a tag of the installed tag vocabulary, or none for another vocabulary or an index out of range.</summary>
  public string? TagLabel(string? tagVocabularyId, int index) =>
      Tags is { } vocabulary && tagVocabularyId == vocabulary.Id && index >= 0 && index < vocabulary.Labels.Count ? vocabulary.Labels[index] : null;

  public string GroupLabel(string groupId) =>
      Vocabulary.Groups.FirstOrDefault(group => group.Id == groupId)?.Label ?? groupId;

  public ContentTypeDefinition? ContentType(string id) => Vocabulary.ContentTypes.FirstOrDefault(contentType => contentType.Id == id);

  private TagState LoadTags(Func<TagVocabulary?> loadTags)
  {
    try
    {
      var vocabulary = loadTags();
      return vocabulary is null
          ? new TagState(null, "No tag vocabulary is configured.", new Dictionary<int, CuratedConcept>())
          : new TagState(vocabulary, null, vocabulary.CuratedMatches(Vocabulary));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
    {
      return new TagState(null, ex.Message, new Dictionary<int, CuratedConcept>());
    }
  }

  private sealed record TagState(TagVocabulary? Vocabulary, string? Problem, IReadOnlyDictionary<int, CuratedConcept> CuratedMatches);
}
