using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static AiTestSupport;
using static ModelTestSupport;

/// <summary>
/// The model stages with the local models, on public corpus images: embed_image stores embeddings
/// whose cosine with the reference embeddings in their stored int8 form is at least 0.999, no value
/// more than one step apart, and the sharpness of the pixels it decoded; detect_sensitivity stores the
/// reference detector readings; the prompt vectors the readings build with the SigLIP text encoder
/// equal the reference prompt vectors; the model lane runs a job's model work in the job's step order. Without the
/// local models these checks are skipped.
/// </summary>
internal static class AiModelStageTests
{
  private const double MinimumCosine = 0.999;

  private static void Require(bool condition, string message) => AiTestSupport.Require(condition, message);

  public static async Task RunAsync(string repoRoot)
  {
    var registry = LocalModels();
    if (registry is null)
    {
      TestGroups.Skip("AiModelStageTests: image reading model stages", $"the model pack {ModelCatalog.SiglipBaseId}");
      return;
    }

    using var references = ReadReferences(repoRoot);
    var fixture = ReadingsTestSupport.ReferenceFixture.Load(repoRoot);
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment(Environment.GetEnvironmentVariable), registry);
    EmbedImageStoresTheReferenceEmbeddings(runtime, references.RootElement, repoRoot);
    DetectSensitivityStoresTheReferenceReadings(runtime, references.RootElement, repoRoot);
    await TextSideEqualsTheReferencePromptVectorsAsync(runtime, fixture);
    await LibrariesShareTheMachineTextVectorsAsync(runtime);
    await ReadingsDoNotWaitForTheTagVectorsAsync(runtime, fixture);
    if (DetectSensitivityStageExecutor.IsInstalled(runtime))
    {
      await StepOrderTests.TheModelLaneRunsAJobsModelWorkInTheJobsOrderAsync();
    }
    else
    {
      TestGroups.Skip("AiModelStageTests: step order of the model lane", $"the model pack {ModelCatalog.SensitivityDetectorId}");
    }
  }

  /// <summary>
  /// On a machine without cached text vectors, read_image does not wait for the roughly 23,000 tag
  /// prompts: while they are still embedded (held behind other work on the graphics adapter here),
  /// items are read with their keywords and without tags. Once the tag vectors are ready, the items
  /// read without them are asked for again, and reading them again adds the tags.
  /// </summary>
  private static async Task ReadingsDoNotWaitForTheTagVectorsAsync(ModelRuntime runtime, ReadingsTestSupport.ReferenceFixture fixture)
  {
    var machine = CreateTempDirectory("ai-new-machine-vectors");
    using var database = ThumbnailTestSupport.CreateDatabase();
    var derivations = new EngineDerivationRequests();
    var ai = AiFastPath.Create(database.Path, runtime, () => null, derivations: derivations, textVectorsFolder: machine);
    if (ai.Vocabularies.Tags is not { } tagVocabulary)
    {
      TestGroups.Skip("AiModelStageTests: readings without waiting for the tag vectors", $"the model pack {ModelCatalog.ImageTagLabelsId}");
      TestFileSystem.DeleteDirectoryWithRetry(machine);
      return;
    }

    var read = (ReadImageStageExecutor)ai.StageExecutors.Single(executor => executor.StageId == AiStages.ReadImageStageId);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var ids = Enumerable.Range(0, 12).Select(index => $"item{index:00}").ToArray();
    for (var index = 0; index < ids.Length; index++)
    {
      AddItem(database.Path, database.Root, ids[index], tier);
      AddEmbedding(database.Path, ids[index], fixture.Embeddings[index], 10);
    }

    // The curated prompts are embedded first, which starts the tag prompts beside them; then other
    // work holds the graphics adapter, so the tag prompts, which run there, cannot finish.
    await ai.PrepareReadingsAsync(CancellationToken.None);
    using var release = new ManualResetEventSlim();
    Task<int>? hold = null;
    if (runtime.Status().BatchDevice.IsGpu)
    {
      var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      hold = runtime.RunAsync(WriteIdentityModel(machine), ModelWorkPriority.Background("hold", 0), (session, options) =>
      {
        started.SetResult();
        release.Wait();
        return 0;
      });
      await started.Task;
    }

    Dictionary<string, StageExecutionResult> first;
    try
    {
      var reading = Task.Run(() => RunLane(read, database.Path, ids));
      Require(reading.Wait(TimeSpan.FromMinutes(3)), "read_image must read the items without waiting for the tag vectors.");
      first = reading.Result;
    }
    finally
    {
      release.Set();
    }

    if (hold is not null)
    {
      await hold;
    }

    Require(first.Values.All(result => result.Success && result.OutputFields![AiStages.AiKeywordsField.Value] != "waiting_for_reference_statistics" && result.OutputFields[AiStages.TagsField.Value] == "none"), "Items are read at once with their keywords and without tags.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(ImageReadingStore.FindReadings(connection, ids, ai.Vocabularies).Values.All(stored => stored.Reading.Keywords is not null && stored.Reading.TagVocabularyId is null), "The stored readings have keywords and no tag vocabulary.");
    }

    var deadline = DateTime.UtcNow.AddMinutes(10);
    while (!derivations.AnyPending && DateTime.UtcNow < deadline)
    {
      await Task.Delay(100);
    }

    var requested = derivations.Take(_ => false);
    Require(requested.Count == 1 && requested[0].Derivation == EngineDerivationRequests.ImageTags && requested[0].MinnexItemIds.SequenceEqual(ids), "Once the tag vectors are ready, the items read without them are asked for again.");

    // A process that ended before those items were read again leaves them without tags; the next
    // one asks for them when it prepares the readings, with the tag vectors now in the cache and
    // no import running.
    var restarted = new EngineDerivationRequests();
    await AiFastPath.Create(database.Path, runtime, () => null, derivations: restarted, textVectorsFolder: machine).PrepareReadingsAsync(CancellationToken.None);
    deadline = DateTime.UtcNow.AddMinutes(2);
    while (!restarted.AnyPending && DateTime.UtcNow < deadline)
    {
      await Task.Delay(100);
    }

    var afterRestart = restarted.Take(_ => false);
    Require(afterRestart.Count == 1 && afterRestart[0].Derivation == EngineDerivationRequests.ImageTags && afterRestart[0].MinnexItemIds.SequenceEqual(ids), "After a restart, the items still without tags are asked for again once the tag vectors are ready.");
    var again = RunLane(read, database.Path, ids);
    Require(again.Values.All(result => result.Success), "Reading the items again succeeds.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var readings = ImageReadingStore.FindReadings(connection, ids, ai.Vocabularies).Values.ToArray();
      Require(readings.All(stored => stored.Reading.TagVocabularyId == tagVocabulary.Id) && readings.Any(stored => stored.Reading.Tags is { Count: > 0 }), "Read again, the items have the tags of the installed tag vocabulary.");
    }

    Require(!derivations.AnyPending, "Items read with tags are not asked for again.");
    Console.WriteLine($"Readings without waiting for the tag vectors: {ids.Length} items read with keywords at once, tagged after the vectors were ready.");
    TestFileSystem.DeleteDirectoryWithRetry(machine);
  }

  /// <summary>
  /// Two libraries on one machine share the text side: the first builds its vectors once into the
  /// machine's cache folder, not next to its database, and the second reads them there without
  /// running the text model.
  /// </summary>
  private static async Task LibrariesShareTheMachineTextVectorsAsync(ModelRuntime runtime)
  {
    var machine = CreateTempDirectory("ai-machine-vectors");
    var labels = CreateTempDirectory("ai-no-labels");
    string? Get(string name) => name switch
    {
      TagVocabularyOptions.LabelsDirectoryVariable => labels,
      _ => Environment.GetEnvironmentVariable(name),
    };

    using var first = ThumbnailTestSupport.CreateDatabase();
    using var second = ThumbnailTestSupport.CreateDatabase();
    long Runs() => runtime.Status().Lanes.Sum(lane => lane.CompletedRuns);
    var beforeFirst = Runs();
    await AiFastPath.Create(first.Path, runtime, () => null, getEnvironmentVariable: Get, textVectorsFolder: machine).PrepareReadingsAsync(CancellationToken.None);
    var firstRuns = Runs() - beforeFirst;
    Require(firstRuns > 0 && Directory.EnumerateFiles(machine, "*.vec").Any(), "The first library builds the text side into the machine's cache folder.");
    Require(!Directory.Exists(Path.Combine(Path.GetDirectoryName(first.Path)!, "text-vectors")), "No text vectors are kept next to a library's database.");

    var beforeSecond = Runs();
    var files = Directory.GetFiles(machine, "*.vec").Select(File.GetLastWriteTimeUtc).ToArray();
    await AiFastPath.Create(second.Path, runtime, () => null, getEnvironmentVariable: Get, textVectorsFolder: machine).PrepareReadingsAsync(CancellationToken.None);
    Require(Runs() == beforeSecond, $"A second library must read the machine's text vectors without running the text model; it ran {Runs() - beforeSecond} batches.");
    Require(Directory.GetFiles(machine, "*.vec").Select(File.GetLastWriteTimeUtc).SequenceEqual(files), "The second library leaves the cached vectors as they are.");
    Console.WriteLine($"Text side: {firstRuns} text model batches for the first library, none for the second.");
    TestFileSystem.DeleteDirectoryWithRetry(machine);
    TestFileSystem.DeleteDirectoryWithRetry(labels);
  }

  private static void EmbedImageStoresTheReferenceEmbeddings(ModelRuntime runtime, System.Text.Json.JsonElement references, string repoRoot)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var expected = references.GetProperty("models").GetProperty(ModelCatalog.SiglipBaseId).GetProperty("images").EnumerateArray().ToArray();
    var ids = new List<string>();
    for (var index = 0; index < expected.Length; index++)
    {
      var id = $"reference{index}";
      ids.Add(id);

      // The public image itself stands as the item's medium tier, so the stage reads exactly the reference's input.
      AddItem(database.Path, database.Root, id, Path.Combine(repoRoot, expected[index].GetProperty("path").GetString()!));
    }

    // A tier that cannot be decoded, in the middle of the batch.
    AddItem(database.Path, database.Root, "broken", WriteTier(Path.Combine(database.Root, "tiers"), "whole.jpg"));
    var broken = Path.Combine(database.Root, "tiers", "broken.jpg");
    File.WriteAllBytes(broken, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 });
    Execute(database.Path, "UPDATE thumbnail_artifacts SET file_path = $path WHERE revision_id = 'broken';", ("$path", broken));

    var vocabularies = new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);
    var stages = new Stages(database.Path, runtime, new MissingSetup(), vocabularies);
    var results = RunLane(stages.Embed, database.Path, ids.Take(ids.Count / 2).Append("broken").Concat(ids.Skip(ids.Count / 2)).ToArray());
    using var connection = PipelineSqlite.OpenRead(database.Path);
    var failed = ImageReadingStore.FindEmbedding(connection, "broken");
    Require(!results["broken"].Success && failed is { IsRead: false, Embedding: null } && failed.Problem!.StartsWith("The medium tier could not be decoded", StringComparison.Ordinal), "A tier that cannot be decoded fails its item with the reason, and the other items of the batch are embedded.");
    var lowest = 1.0;
    for (var index = 0; index < expected.Length; index++)
    {
      Require(results[ids[index]].Success, $"{ids[index]} must be embedded.");
      var stored = ImageReadingStore.FindEmbedding(connection, ids[index])!;
      Require(stored is { IsRead: true, ModelId: ModelCatalog.SiglipBaseId, Dimension: 768, SourceTier: "medium" } && stored.SourceRevisionId == ids[index], $"{ids[index]}: the embedding records the model, the dimension, the tier and the revision it read.");
      // The embedding is stored as int8, so it is compared with the reference in the same stored form.
      var reference = EmbeddingVectors.Quantize(Float16Vector(expected[index].GetProperty("embedding").GetString()!));
      var cosine = EmbeddingVectors.Cosine(ImageEmbeddingMath.Dequantize(stored.Embedding!), ImageEmbeddingMath.Dequantize(reference));
      lowest = Math.Min(lowest, cosine);
      Require(cosine >= MinimumCosine, $"{expected[index].GetProperty("path").GetString()}: the stored embedding has cosine {cosine:F6} with the reference in its stored form.");
      var differing = stored.Embedding!.Zip(reference).Count(pair => Math.Abs(pair.First - pair.Second) > 1);
      Require(differing == 0, $"{expected[index].GetProperty("path").GetString()}: {differing} stored values differ from the reference's by more than one step.");
      var path = expected[index].GetProperty("path").GetString()!;
      if (path.EndsWith(".jpg", StringComparison.Ordinal))
      {
        var sharpness = ImageReader.StoredSharpness(ImageSharpness.Measure(Path.Combine(repoRoot, path), CancellationToken.None));
        Require(stored.SharpnessRaw == sharpness, $"{path}: the stored sharpness {stored.SharpnessRaw} must be the sharpness of the tier's pixels, {sharpness}.");
      }
    }

    var readAt = Scalar<string>(database.Path, "SELECT read_at FROM image_embeddings WHERE minnex_item_id = 'reference0';");
    var later = new EmbedImageStageExecutor(database.Path, runtime, () => Now.AddHours(1));
    Require(RunLane(later, database.Path, "reference0")["reference0"].Success && Scalar<string>(database.Path, "SELECT read_at FROM image_embeddings WHERE minnex_item_id = 'reference0';") == readAt, "An item whose tier was embedded by the model is not embedded again.");
    var device = runtime.DeviceFor(SiglipModel.Load(runtime.Registry.Verify(ModelCatalog.SiglipBaseId)).VisionModelPath).Key;
    Console.WriteLine($"embed_image on {device}: lowest cosine of the stored embeddings with the reference {lowest:F6}.");
  }

  private static void DetectSensitivityStoresTheReferenceReadings(ModelRuntime runtime, System.Text.Json.JsonElement references, string repoRoot)
  {
    if (!DetectSensitivityStageExecutor.IsInstalled(runtime))
    {
      TestGroups.Skip("AiModelStageTests: detect_sensitivity reference checks", $"the model pack {ModelCatalog.SensitivityDetectorId}");
      return;
    }

    using var database = ThumbnailTestSupport.CreateDatabase();
    var expected = references.GetProperty("sensitivityDetector").EnumerateArray().ToArray();
    var ids = expected.Select((_, index) => $"reference{index}").ToArray();
    for (var index = 0; index < expected.Length; index++)
    {
      AddItem(database.Path, database.Root, ids[index], Path.Combine(repoRoot, expected[index].GetProperty("path").GetString()!));
    }

    var vocabularies = new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);
    var stages = new Stages(database.Path, runtime, new MissingSetup(), vocabularies);
    var results = RunLane(stages.Detect, database.Path, ids);
    var largest = 0.0;
    using var connection = PipelineSqlite.OpenRead(database.Path);
    for (var index = 0; index < expected.Length; index++)
    {
      var stored = ImageReadingStore.FindSensitivityDetector(connection, ids[index])!;
      var reference = expected[index].GetProperty("probability").GetDouble();
      largest = Math.Max(largest, Math.Abs(stored.Score!.Value - reference));
      Require(results[ids[index]].Success && stored is { IsRead: true, ModelId: ModelCatalog.SensitivityDetectorId } && stored.ModelRevision == ModelCatalog.Find(ModelCatalog.SensitivityDetectorId).Revision, $"{ids[index]}: the reading records the detector and its revision.");
      Require(Math.Abs(stored.Score.Value - reference) <= 0.002, $"{expected[index].GetProperty("path").GetString()}: the stored reading {stored.Score:F6} must be the reference's {reference:F6}.");
    }

    Console.WriteLine($"detect_sensitivity: largest difference of the stored readings from the reference {largest:E2}.");
  }

  /// <summary>
  /// Every prompt of the readings, embedded by the SigLIP text encoder on the CPU as the setup embeds
  /// them, equals the reference prompt vector in the reference's stored int8 form; the setup builds
  /// its text side from those vectors and caches them as files, so a second build reads them
  /// without the model.
  /// </summary>
  private static async Task TextSideEqualsTheReferencePromptVectorsAsync(ModelRuntime runtime, ReadingsTestSupport.ReferenceFixture fixture)
  {
    var cacheDirectory = CreateTempDirectory("ai-text-vectors");
    var vocabularies = new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);
    var setup = new SiglipReadingSetup(runtime, vocabularies, new TextVectorCache(cacheDirectory)).Get(CancellationToken.None);
    var model = SiglipModel.Load(runtime.Registry.Verify(ModelCatalog.SiglipBaseId));
    var encoder = new SiglipPromptEncoder(new SiglipTextEncoder(runtime, model), ModelWorkPriority.Background(AiStages.ReadImageStageId.Value, AiStages.ReadImagePriority), onCpu: true);

    var prompts = fixture.Document.RootElement.GetProperty("prompts").EnumerateArray().Select(prompt => prompt.GetString()!).ToArray();
    var actual = await encoder.EmbedAsync(prompts, CancellationToken.None);
    var expected = await fixture.Encoder.EmbedAsync(prompts, CancellationToken.None);
    var lowest = 1.0;
    for (var index = 0; index < prompts.Length; index++)
    {
      var stored = EmbeddingVectors.Quantize(actual[index]);
      var reference = EmbeddingVectors.Quantize(expected[index]);
      var cosine = EmbeddingVectors.Cosine(ImageEmbeddingMath.Dequantize(stored), ImageEmbeddingMath.Dequantize(reference));
      lowest = Math.Min(lowest, cosine);
      Require(cosine >= MinimumCosine, $"Prompt '{prompts[index]}': cosine {cosine:F6} with the reference prompt vector in its stored form.");
      var differing = stored.Zip(reference).Count(pair => Math.Abs(pair.First - pair.Second) > 1);
      Require(differing == 0, $"Prompt '{prompts[index]}': {differing} values differ from the reference's by more than one step.");
    }

    var built = await ImageReadingVectors.BuildAsync(encoder, vocabularies.Vocabulary, vocabularies.Policy, cache: null, CancellationToken.None);
    var cached = await ImageReadingVectors.BuildAsync(new UnusableEncoder(encoder.Model), vocabularies.Vocabulary, vocabularies.Policy, new TextVectorCache(cacheDirectory), CancellationToken.None);
    void Same(VectorMatrix actualRows, VectorMatrix expectedRows, string what)
    {
      Require(actualRows.Rows == expectedRows.Rows, $"{what}: one vector per row.");
      for (var row = 0; row < actualRows.Rows; row++)
      {
        Require(EmbeddingVectors.Cosine(actualRows.Row(row), expectedRows.Row(row)) >= 0.99999, $"{what} row {row} must be built from the text encoder's prompt vectors.");
      }
    }

    foreach (var (vectors, source) in new[] { (setup.Vectors, "The setup"), (cached, "The cached build") })
    {
      Same(vectors.Concepts, built.Concepts, $"{source}: concepts");
      Same(vectors.ContentTypes, built.ContentTypes, $"{source}: content types");
      Same(vectors.Negatives, built.Negatives, $"{source}: hard negatives");
      for (var category = 0; category < built.CategoryPrompts.Count; category++)
      {
        Same(vectors.CategoryPrompts[category], built.CategoryPrompts[category], $"{source}: category {vocabularies.Policy.Categories[category].Id}");
      }
    }

    Require(setup.ModelId == ModelCatalog.SiglipBaseId && Math.Abs(setup.Vectors.Model.LogitScale - 112.669) < 0.01, "The setup records the model and its logit scale.");
    Require(Directory.EnumerateFiles(cacheDirectory, "*.vec").Any(), "The prompt vectors are cached as files.");
    Console.WriteLine($"read_image prompt vectors from the text encoder: {prompts.Length} prompts, lowest cosine with the reference in its stored form {lowest:F6}.");
    TestFileSystem.DeleteDirectoryWithRetry(cacheDirectory);
  }

  /// <summary>A text encoder that must not be asked: the vectors come from the cache.</summary>
  private sealed class UnusableEncoder(ImageTextModel model) : IImageTextEncoder
  {
    public ImageTextModel Model { get; } = model;

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("The prompt vectors must be read from the cache.");
  }
}
