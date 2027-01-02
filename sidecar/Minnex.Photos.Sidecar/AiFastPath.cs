using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The image readings of a library, made once per process: their stages, the derivations that the
/// intent writes and other features call to assess items again, the filter dimensions, the photo
/// view's part and the evidence of the intent commands. The stages share the vocabularies, the
/// reference statistics and the model runtime's lanes.
/// </summary>
internal sealed class AiFastPath
{
  private readonly IImageReadingSetupSource setups;
  private readonly Func<string?> runtimeUnavailable;

  private AiFastPath(
      IImageReadingSetupSource setups,
      Func<string?> runtimeUnavailable,
      ImageReadingVocabularies vocabularies,
      ReferenceStatisticsStore statistics,
      SensitivityDerivation sensitivity,
      PickScoreDerivation pickScores,
      AiChangePublisher changes,
      IReadOnlyList<IPipelineStageExecutor> stageExecutors,
      AiFacetSource facetSource,
      AiDetailPart detailPart,
      AiIntentEvidence evidence)
  {
    this.setups = setups;
    this.runtimeUnavailable = runtimeUnavailable;
    Vocabularies = vocabularies;
    Statistics = statistics;
    Sensitivity = sensitivity;
    PickScores = pickScores;
    Changes = changes;
    StageExecutors = stageExecutors;
    FacetSource = facetSource;
    DetailPart = detailPart;
    Evidence = evidence;
  }

  /// <summary>
  /// The engine's convergence threshold of the statistics sweep: it runs when 10,000 new items are
  /// read or its upstream stages are done, which is the schedule of the library's own snapshots. No
  /// reading waits for it: items are read against the model's prior until the first one exists.
  /// </summary>
  public static IReadOnlyDictionary<StageId, int> ConvergenceThresholds { get; } = new Dictionary<StageId, int>
  {
    [AiStages.UpdateStatisticsStageId] = UpdateStatisticsStageExecutor.ItemsPerPass,
  };

  public ImageReadingVocabularies Vocabularies { get; }

  public ReferenceStatisticsStore Statistics { get; }

  /// <summary>Assesses minnex items again: after an override, a settings change, or a reading that arrives later.</summary>
  public SensitivityDerivation Sensitivity { get; }

  /// <summary>Scores minnex items again: after their people, colour or state changed.</summary>
  public PickScoreDerivation PickScores { get; }

  public AiChangePublisher Changes { get; }

  public IReadOnlyList<IPipelineStageExecutor> StageExecutors { get; }

  public AiFacetSource FacetSource { get; }

  public AiDetailPart DetailPart { get; }

  public AiIntentEvidence Evidence { get; }

  /// <summary>
  /// Builds the text side of the readings in the background when the image model is installed, so
  /// read_image can take its first item as soon as the first embeddings are stored, and asks for the
  /// tags of the items read without them once the tag vectors are ready. Without the model it does
  /// nothing; read_image builds the text side on its first demand.
  /// </summary>
  public Task PrepareReadingsAsync(CancellationToken cancellationToken) =>
      Task.Run(
          () =>
          {
            using var _ = PipelineSqlite.BeginBackgroundScope();
            if (runtimeUnavailable() is not null)
            {
              // No model runs in this process; the model stages report why.
              return;
            }

            try
            {
              setups.Get(cancellationToken);
              StageExecutors.OfType<ReadImageStageExecutor>().FirstOrDefault()?.RequestTagsWhenPrepared();
            }
            catch (ModelUnavailableException)
            {
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
              // read_image builds the text side again on its first demand and reports the failure there.
              Console.Error.WriteLine($"The text side of the image readings could not be prepared: {ex.Message}");
            }
          },
          CancellationToken.None);

  /// <summary>
  /// The image readings of the library in <paramref name="databasePath"/>. The prompt and label
  /// vectors are cached once per machine (<see cref="TextVectorCache.ResolveDirectory"/>), so every
  /// library reuses them; the tag labels are read from MINNEX_TAG_LABELS_DIR, else from the models
  /// root's <c>labels</c> folder.
  /// </summary>
  /// <param name="changes">The engine's change sink, looked up when a change is published.</param>
  /// <param name="signals">What other features give the readings; none when not given.</param>
  /// <param name="derivations">Where read_image asks for the items read before the tag vectors were ready.</param>
  public static AiFastPath Create(
      string databasePath,
      ModelRuntime runtime,
      Func<ILibraryChangeSink?> changes,
      IAiItemSignals? signals = null,
      Func<string, string?>? getEnvironmentVariable = null,
      Func<DateTimeOffset>? utcNow = null,
      EngineDerivationRequests? derivations = null,
      string? textVectorsFolder = null,
      INodeComputePool? computePool = null,
      IAiExecutionPolicy? aiPolicy = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(runtime);
    var get = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    var vocabularies = ImageReadingVocabularies.Load(runtime.Options.PacksRoot, get);
    var setups = new SiglipReadingSetup(runtime, vocabularies, new TextVectorCache(textVectorsFolder ?? TextVectorCache.ResolveDirectory()));
    return Create(databasePath, runtime, setups, vocabularies, changes, signals, utcNow, derivations: derivations, computePool: computePool, aiPolicy: aiPolicy);
  }

  /// <summary>
  /// The image readings with the given text side, for example one built from stored prompt vectors.
  /// Items are read against the prior the product carries for the model and the curated vocabulary
  /// until the library has a snapshot of its own; <paramref name="priors"/> replaces those priors.
  /// </summary>
  internal static AiFastPath Create(
      string databasePath,
      ModelRuntime runtime,
      IImageReadingSetupSource setups,
      ImageReadingVocabularies vocabularies,
      Func<ILibraryChangeSink?> changes,
      IAiItemSignals? signals = null,
      Func<DateTimeOffset>? utcNow = null,
      IReadOnlyDictionary<string, ReferenceStatisticsSnapshot>? priors = null,
      EngineDerivationRequests? derivations = null,
      INodeComputePool? computePool = null,
      IAiExecutionPolicy? aiPolicy = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(runtime);
    ArgumentNullException.ThrowIfNull(setups);
    ArgumentNullException.ThrowIfNull(vocabularies);
    ArgumentNullException.ThrowIfNull(changes);
    var itemSignals = signals ?? AiItemSignals.None;
    var statistics = new ReferenceStatisticsStore(priors ?? ReferenceStatisticsPriors.For(vocabularies.Vocabulary.Id));
    var publisher = new AiChangePublisher(changes);
    var pickScores = new PickScoreDerivation(statistics, itemSignals, utcNow);
    var sensitivity = new SensitivityDerivation(vocabularies, () => DetectSensitivityStageExecutor.IsInstalled(runtime), itemSignals, pickScores, utcNow, new StoredItemReadings(statistics));
    // A pack's title says what it holds in brackets; the filters name the model alone.
    string? ModelName(string modelId) => ModelCatalog.Models.FirstOrDefault(model => model.Id == modelId)?.DisplayName.Split(" (")[0];
    var readText = new ReadTextStageExecutor(databasePath, runtime, publisher, utcNow) { ComputePool = computePool, AiPolicy = aiPolicy };
    var executors = new IPipelineStageExecutor[]
    {
      new EmbedImageStageExecutor(databasePath, runtime, sensitivity, publisher, utcNow) { ComputePool = computePool, AiPolicy = aiPolicy },
      new ReadImageStageExecutor(databasePath, setups, vocabularies, statistics, publisher, utcNow) { Derivations = derivations },
      new DetectSensitivityStageExecutor(databasePath, runtime, sensitivity, publisher, utcNow) { ComputePool = computePool, AiPolicy = aiPolicy },
      new AssessSensitivityStageExecutor(databasePath, sensitivity, publisher),
      new ScoreItemsStageExecutor(databasePath, sensitivity, pickScores, publisher),
      readText,
      new UpdateStatisticsStageExecutor(databasePath, setups, vocabularies, statistics, sensitivity, pickScores, publisher, utcNow),
    };
    return new AiFastPath(
        setups,
        () => runtime.UnavailableReason,
        vocabularies,
        statistics,
        sensitivity,
        pickScores,
        publisher,
        executors,
        new AiFacetSource(vocabularies, statistics, itemSignals, ModelName),
        new AiDetailPart(
            vocabularies,
            statistics,
            runtime.Options.ImageModelId,
            () => runtime.UnavailableReason is null && runtime.Registry.Status(runtime.Options.ImageModelId).State is ModelInstallState.Installed or ModelInstallState.Verifying or ModelInstallState.Ready,
            ModelName,
            readText.Availability),
        new AiIntentEvidence(vocabularies));
  }
}
