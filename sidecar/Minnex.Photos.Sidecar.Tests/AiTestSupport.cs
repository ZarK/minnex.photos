using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using NetVips;

/// <summary>
/// Libraries for the tests of the image reading stages: minnex items with a stored medium tier, the
/// public reference fixture's embeddings stored as the fast path stores them, the fixture's text
/// side as a reading setup, and a sink that records the published library changes.
/// </summary>
internal static class AiTestSupport
{
  public static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();
  public static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

  public static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static void RequireClose(double actual, double expected, double tolerance, string message)
  {
    if (!(Math.Abs(actual - expected) <= tolerance))
    {
      throw new InvalidOperationException($"{message} Expected {expected}, got {actual} (tolerance {tolerance}).");
    }
  }

  /// <summary>A model runtime whose models root holds no model: every model is not installed.</summary>
  public static ModelRuntime RuntimeWithoutModels(string root)
  {
    var models = Path.Combine(root, "no-models");
    Directory.CreateDirectory(models);
    return new ModelRuntime(new ModelRuntimeOptions(models, "cpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromSeconds(30), 0));
  }

  /// <summary>A small JPEG that stands for a stored medium tier; returns its path.</summary>
  public static string WriteTier(string directory, string name, int width = 64, int height = 48, double gray = 128)
  {
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, name);
    using var image = Image.Black(width, height, bands: 3) + gray;
    using var bytes = image.Cast(Enums.BandFormat.Uchar);
    bytes.Jpegsave(path, q: 90);
    return path;
  }

  public static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

  /// <summary>
  /// Seeds a minnex item as a first scan and thumbnails leave it: minnex item, file copy and revision
  /// all named after <paramref name="key"/>, and, with a tier, its medium tier row.
  /// </summary>
  public static void AddItem(string databasePath, string root, string key, string? mediumTier, string extension = "jpg")
  {
    LibraryTestRecords.AddFile(databasePath, null, Path.Combine(root, "photos"), $"{key}.{extension}", key: key, revisionId: key, minnexItemId: key);
    if (mediumTier is not null)
    {
      AddTier(databasePath, key, ThumbnailTiers.Medium, mediumTier);
    }
  }

  public static void AddTier(string databasePath, string revisionId, string tier, string path)
  {
    using var header = Image.NewFromFile(path);
    Execute(
        databasePath,
        """
        INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at,
                artifact_class, decode_path, encode_path, quality, settings, source_lineage, content_sha256)
        VALUES ($id, $revisionId, $tier, $path, $width, $height, $bytes, 'jpeg', '2026-09-29T11:00:00.000Z',
                'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 90, '{}', '{}', $sha256)
        ON CONFLICT (revision_id, size_tier) DO UPDATE SET file_path = excluded.file_path, content_sha256 = excluded.content_sha256;
        """,
        ("$id", $"thumb_{revisionId}_{tier}"),
        ("$revisionId", revisionId),
        ("$tier", tier),
        ("$path", path),
        ("$width", header.Width),
        ("$height", header.Height),
        ("$bytes", new FileInfo(path).Length),
        ("$sha256", Sha256(path)));
  }

  /// <summary>Stores an embedding as embed_image stores it for the item's medium tier.</summary>
  public static void AddEmbedding(string databasePath, string minnexItemId, sbyte[] embedding, double? sharpness, string modelId = ModelCatalog.SiglipBaseId)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    string? tierSha = null;
    string revisionId;
    using (var read = connection.CreateCommand())
    {
      read.CommandText = """
          SELECT item.shown_revision_id, tier.content_sha256
          FROM minnex_items AS item
          LEFT JOIN thumbnail_artifacts AS tier ON tier.revision_id = item.shown_revision_id AND tier.size_tier = 'medium'
          WHERE item.id = $id;
          """;
      read.Parameters.AddWithValue("$id", minnexItemId);
      using var reader = read.ExecuteReader();
      Require(reader.Read(), $"Minnex item '{minnexItemId}' must exist.");
      revisionId = reader.GetString(0);
      tierSha = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    ImageReadingStore.UpsertEmbedding(command, new StoredImageEmbedding(
        minnexItemId, ImageReadingStore.ReadState, modelId, embedding.Length, embedding, ImageReader.StoredSharpness(sharpness), null,
        revisionId, ThumbnailTiers.Medium, tierSha, EmbedImageStageExecutor.StageVersion, "2026-09-29T11:30:00.000Z"));
    transaction.Commit();
  }

  public static void Execute(string databasePath, string sql, params (string Name, object Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    command.ExecuteNonQuery();
  }

  public static T Scalar<T>(string databasePath, string sql, params (string Name, object Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    var scalar = command.ExecuteScalar();
    return scalar is null or DBNull ? default! : (T)Convert.ChangeType(scalar, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>Runs one batch of a stage through a lane and its commit, as the engine does, and returns the results by minnex item id.</summary>
  public static Dictionary<string, StageExecutionResult> RunLane(IBatchStageExecutor executor, string databasePath, params string[] minnexItemIds) =>
      RunLaneBatch(executor, databasePath, minnexItemIds).ToDictionary(result => result.ItemId["item_".Length..], result => result.Result, StringComparer.Ordinal);

  public static IReadOnlyList<StageItemResult> RunLaneBatch(IBatchStageExecutor executor, string databasePath, IReadOnlyList<string> minnexItemIds, string jobId = "job_ai")
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{id}", index, FilePath: null, DiscoveredFileId: null, id)).ToList();
    return PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, jobId, $"subtask_{executor.StageId.Value}", executor.StageId, items, NoJobParams);
  }

  public static ImageReadingVocabularies FixtureVocabularies(ReadingsTestSupport.ReferenceFixture fixture) =>
      new(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.FromLabels(fixture.Labels));

  /// <summary>The fixture's text side (SigLIP 2 base prompt and label vectors, quantised) as the setup of the base model.</summary>
  public static async Task<ImageReadingSetup> FixtureSetupAsync(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies)
  {
    var vectors = await ImageReadingVectors.BuildAsync(fixture.Encoder, vocabularies.Vocabulary, vocabularies.Policy, cache: null, CancellationToken.None);
    var tags = await TagLabelVectors.BuildAsync(fixture.Encoder, vocabularies.Tags!, vocabularies.Vocabulary.Templates, cache: null, CancellationToken.None);
    return new ImageReadingSetup(vectors, tags);
  }

  /// <summary>A reading setup that is always ready.</summary>
  public sealed class FixedSetup(ImageReadingSetup setup) : IImageReadingSetupSource
  {
    public string ModelId => setup.ModelId;

    public int Calls { get; private set; }

    public ImageReadingSetup Get(CancellationToken cancellationToken)
    {
      Calls++;
      return setup;
    }
  }

  /// <summary>
  /// A reading setup whose tag vectors are prepared until <see cref="Prepare"/>: until then it gives the
  /// setup without tags, and a caller that waits for the tags is held, as the real setup holds it.
  /// </summary>
  public sealed class PendingTagsSetup(ImageReadingSetup setup) : IImageReadingSetupSource
  {
    private readonly TaskCompletionSource prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int waits;

    public string ModelId => setup.ModelId;

    /// <summary>The callers that asked for the setup with tags.</summary>
    public int Waits => Volatile.Read(ref waits);

    public Task TagsPrepared => prepared.Task;

    public void Prepare() => prepared.TrySetResult();

    public ImageReadingSetup Get(CancellationToken cancellationToken) => prepared.Task.IsCompleted ? setup : setup with { Tags = null };

    public ImageReadingSetup GetWithTags(CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref waits);
      prepared.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
      return setup;
    }
  }

  /// <summary>A reading setup whose model is not installed.</summary>
  public sealed class MissingSetup : IImageReadingSetupSource
  {
    public string ModelId => ModelCatalog.SiglipBaseId;

    public ImageReadingSetup Get(CancellationToken cancellationToken) =>
        throw new ModelUnavailableException(ModelId, ModelInstallState.NotInstalled, "The model's files are not installed.");
  }

  /// <summary>Records every published change.</summary>
  public sealed class RecordingSink : ILibraryChangeSink
  {
    private readonly object gate = new();
    private readonly List<LibraryChange> changes = new();

    public IReadOnlyList<LibraryChange> Changes
    {
      get
      {
        lock (gate)
        {
          return changes.ToArray();
        }
      }
    }

    public void Publish(LibraryChange change)
    {
      lock (gate)
      {
        changes.Add(change);
      }
    }

    /// <summary>The minnex items published with a dimension (or, for none, without any dimension).</summary>
    public IReadOnlySet<string> ItemsWith(string? dimension) => Changes
        .Where(change => dimension is null ? change.Dimensions is { Count: 0 } : change.Dimensions?.Contains(dimension) == true)
        .SelectMany(change => change.MinnexItemIds)
        .ToHashSet(StringComparer.Ordinal);
  }

  /// <summary>Signals of other features, set per minnex item.</summary>
  public sealed class FixedSignals : IAiItemSignals
  {
    public Dictionary<string, AiItemSignal> Values { get; } = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, AiItemSignal> Read(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> minnexItemIds) =>
        minnexItemIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => Values.GetValueOrDefault(id) ?? AiItemSignal.Unknown, StringComparer.Ordinal);
  }

  /// <summary>
  /// The stages of the image readings over a fixed setup and the model runtime given, with every
  /// derivation, as <see cref="AiFastPath"/> makes them for a library.
  /// </summary>
  internal sealed class Stages
  {
    /// <param name="prior">The prior of the setup's model, read until the library has a snapshot of its own; none when not given.</param>
    public Stages(string databasePath, ModelRuntime runtime, IImageReadingSetupSource setups, ImageReadingVocabularies vocabularies, IAiItemSignals? signals = null, int readingsPerPass = UpdateStatisticsStageExecutor.ReadingsPerPass, Func<bool>? detectorInstalled = null, ReferenceStatisticsSnapshot? prior = null)
    {
      Sink = new RecordingSink();
      var publisher = new AiChangePublisher(() => Sink);
      var itemSignals = signals ?? AiItemSignals.None;
      Statistics = new ReferenceStatisticsStore(prior is null ? null : new Dictionary<string, ReferenceStatisticsSnapshot>(StringComparer.Ordinal) { [prior.ModelId] = prior });
      PickScores = new PickScoreDerivation(Statistics, itemSignals, () => Now);
      Sensitivity = new SensitivityDerivation(vocabularies, detectorInstalled ?? (() => DetectSensitivityStageExecutor.IsInstalled(runtime)), itemSignals, PickScores, () => Now);
      Embed = new EmbedImageStageExecutor(databasePath, runtime, Sensitivity, publisher, () => Now);
      Read = new ReadImageStageExecutor(databasePath, setups, vocabularies, Statistics, publisher, () => Now);
      Detect = new DetectSensitivityStageExecutor(databasePath, runtime, Sensitivity, publisher, () => Now);
      Assess = new AssessSensitivityStageExecutor(databasePath, Sensitivity, publisher);
      Score = new ScoreItemsStageExecutor(databasePath, Sensitivity, PickScores, publisher);
      Update = new UpdateStatisticsStageExecutor(databasePath, setups, vocabularies, Statistics, Sensitivity, PickScores, publisher, () => Now, parallelism: 2, readingsPerPass: readingsPerPass);
    }

    public RecordingSink Sink { get; }

    public ReferenceStatisticsStore Statistics { get; }

    public PickScoreDerivation PickScores { get; }

    public SensitivityDerivation Sensitivity { get; }

    public EmbedImageStageExecutor Embed { get; }

    public ReadImageStageExecutor Read { get; }

    public DetectSensitivityStageExecutor Detect { get; }

    public AssessSensitivityStageExecutor Assess { get; }

    public ScoreItemsStageExecutor Score { get; }

    public UpdateStatisticsStageExecutor Update { get; }

    public IPipelineStageExecutor[] All => new IPipelineStageExecutor[] { Embed, Read, Detect, Assess, Score, Update };
  }
}
