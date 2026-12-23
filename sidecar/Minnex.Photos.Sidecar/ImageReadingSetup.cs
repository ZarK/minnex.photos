using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The text side of the readings for one image model: the prompt vectors of the curated vocabulary
/// and the sensitive policy, and the label vectors of the tag vocabulary when it is installed.
/// </summary>
internal sealed record ImageReadingSetup(ImageReadingVectors Vectors, TagLabelVectors? Tags)
{
  public string ModelId => Vectors.Model.Id;

  public string VocabularyId => Vectors.Vocabulary.Id;

  public string PolicyId => Vectors.Policy.Id;

  public string? TagVocabularyId => Tags?.Vocabulary.Id;

  /// <summary>Whether a snapshot measures readings of this setup's model and curated vocabulary.</summary>
  public bool Reads(ReferenceStatisticsSnapshot? snapshot) =>
      snapshot is not null && snapshot.ModelId == ModelId && snapshot.VocabularyId == VocabularyId;

  /// <summary>
  /// The reader of this setup against a snapshot: keywords need a snapshot of the model and curated
  /// vocabulary, and tags also need the snapshot to hold the statistics of the installed tag vocabulary.
  /// </summary>
  public ImageReadingPlan ReaderFor(ReferenceStatisticsSnapshot? snapshot)
  {
    var usable = Reads(snapshot) ? snapshot : null;
    var tags = usable is not null && Tags is not null && usable.TagVocabularyId == Tags.Vocabulary.Id ? Tags : null;
    return new ImageReadingPlan(new ImageReader(Vectors, tags, usable), ModelId, VocabularyId, PolicyId, usable?.Id, tags?.Vocabulary.Id);
  }
}

/// <summary>A reader and the ids every reading it makes records.</summary>
internal sealed record ImageReadingPlan(ImageReader Reader, string ModelId, string VocabularyId, string PolicyId, string? StatisticsId, string? TagVocabularyId)
{
  /// <summary>Whether a stored reading was made under these ids; its embedding is compared by the caller.</summary>
  public bool Made(ImageReading reading) =>
      reading.ModelId == ModelId
      && reading.VocabularyId == VocabularyId
      && reading.PolicyId == PolicyId
      && reading.StatisticsId == StatisticsId
      && reading.TagVocabularyId == TagVocabularyId;
}

/// <summary>Gives the setup of the configured image model, built once and kept for the process.</summary>
internal interface IImageReadingSetupSource
{
  /// <summary>The image model whose embeddings the readings read.</summary>
  string ModelId { get; }

  /// <summary>
  /// The setup; throws <see cref="ModelUnavailableException"/> while the model is not installed.
  /// While the label vectors of the installed tag vocabulary are still prepared, the setup has no
  /// tags: items are read at once with their keywords, and <see cref="TagsPrepared"/> completes
  /// when a setup with tags is available.
  /// </summary>
  ImageReadingSetup Get(CancellationToken cancellationToken);

  /// <summary>The setup with the label vectors of the installed tag vocabulary; waits while they are prepared.</summary>
  ImageReadingSetup GetWithTags(CancellationToken cancellationToken) => Get(cancellationToken);

  /// <summary>Completes once the setups this source gives have the tag vocabulary's label vectors, or have no tag vocabulary.</summary>
  Task TagsPrepared => Task.CompletedTask;
}

/// <summary>
/// The setup of the configured SigLIP 2 model, embedded with its own text encoder on the graphics
/// adapter when there is one: the curated and policy prompts, and the roughly 23,000 tag prompts.
/// The vectors are cached as files, so they are computed once per model and prompt list. The
/// curated prompts run as preparation work on the model lanes, ahead of the image batches of the
/// model stages, because no item can be read before they are done. The tag prompts run beside the
/// image batches, at the priority of read_image, and no reading waits for them: until they are
/// done, items are read without tags, and read_image adds the tags afterwards.
/// </summary>
internal sealed class SiglipReadingSetup : IImageReadingSetupSource
{
  public static ModelWorkPriority Priority { get; } = ModelWorkPriority.Preparation(AiStages.ReadImageStageId.Value);

  /// <summary>The priority of the tag prompts: beside the image batches of the readings, before faces.</summary>
  public static ModelWorkPriority TagPriority { get; } = ModelWorkPriority.Background(AiStages.ReadImageStageId.Value, AiStages.ReadImagePriority);

  private readonly ModelRuntime runtime;
  private readonly ImageReadingVocabularies vocabularies;
  private readonly TextVectorCache cache;
  private readonly object gate = new();
  private readonly TaskCompletionSource tagsPrepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private ImageReadingVectors? vectors;
  private SiglipTextEncoder? text;
  private Task<TagLabelVectors>? tags;

  public SiglipReadingSetup(ModelRuntime runtime, ImageReadingVocabularies vocabularies, TextVectorCache cache)
  {
    this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.cache = cache ?? throw new ArgumentNullException(nameof(cache));
  }

  public string ModelId => runtime.Options.ImageModelId;

  public Task TagsPrepared => tagsPrepared.Task;

  public ImageReadingSetup Get(CancellationToken cancellationToken)
  {
    lock (gate)
    {
      if (vectors is null)
      {
        var model = SiglipModel.Load(runtime.Registry.Verify(ModelId, cancellationToken));
        text = new SiglipTextEncoder(runtime, model);
        vectors = ImageReadingVectors.BuildAsync(new SiglipPromptEncoder(text, Priority, onCpu: false), vocabularies.Vocabulary, vocabularies.Policy, cache, cancellationToken)
            .GetAwaiter().GetResult();
      }

      if (vocabularies.Tags is not { } tagVocabulary)
      {
        tagsPrepared.TrySetResult();
        return new ImageReadingSetup(vectors, null);
      }

      if (tags is null || tags.IsFaulted || tags.IsCanceled)
      {
        // The tag prompts are built for the process, not for the batch that asked first; a failed
        // build is started again by the next demand.
        if (tags?.Exception is { } failure)
        {
          Console.Error.WriteLine($"The tag vectors of the image readings could not be prepared: {failure.GetBaseException().Message}");
        }

        tags = TagLabelVectors.BuildAsync(new SiglipPromptEncoder(text!, TagPriority, onCpu: false), tagVocabulary, vocabularies.Vocabulary.Templates, cache, CancellationToken.None);
        tags.ContinueWith(built => tagsPrepared.TrySetResult(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
      }

      return new ImageReadingSetup(vectors, tags.IsCompletedSuccessfully ? tags.Result : null);
    }
  }

  public ImageReadingSetup GetWithTags(CancellationToken cancellationToken)
  {
    var setup = Get(cancellationToken);
    Task<TagLabelVectors>? building;
    lock (gate)
    {
      building = vocabularies.Tags is null ? null : tags;
    }

    if (building is null || setup.Tags is not null)
    {
      return setup;
    }

    building.WaitAsync(cancellationToken).GetAwaiter().GetResult();
    return Get(cancellationToken);
  }
}

/// <summary>The SigLIP 2 text encoder as the readings embed their prompts through it.</summary>
internal sealed class SiglipPromptEncoder : IImageTextEncoder
{
  private readonly SiglipTextEncoder encoder;
  private readonly ModelWorkPriority priority;
  private readonly bool onCpu;

  public SiglipPromptEncoder(SiglipTextEncoder encoder, ModelWorkPriority priority, bool onCpu)
  {
    this.encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
    this.priority = priority;
    this.onCpu = onCpu;
    var model = encoder.Model;
    Model = new ImageTextModel(model.Id, model.Dimension, model.LogitScale, model.LogitBias, RevisionOf(model.Definition)).Validate();
  }

  /// <summary>The pinned upstream revision and the SHA-256 of every file the text side reads.</summary>
  public static string RevisionOf(ModelDefinition definition)
  {
    ArgumentNullException.ThrowIfNull(definition);
    var files = definition.Files
        .Where(file => file.Role is ModelFileRole.TextModel or ModelFileRole.ExternalData or ModelFileRole.Tokenizer)
        .Select(file => file.Sha256);
    return string.Join('+', files.Prepend(definition.Revision ?? "unrecorded"));
  }

  public ImageTextModel Model { get; }

  public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken) =>
      await encoder.EmbedAsync(texts, priority, cancellationToken, onCpu).ConfigureAwait(false);
}
