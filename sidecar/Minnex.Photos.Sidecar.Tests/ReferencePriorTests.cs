using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static AiTestSupport;

/// <summary>
/// The reference statistics priors the product carries: one for each SigLIP 2 model, made for the
/// product's curated vocabulary and tag vocabulary from thousands of public photos; a new library
/// reads its first item against its model's prior; public images read against the prior as they read
/// against their own library's statistics; imports read with the SigLIP 2 base model unless another
/// model is configured.
/// </summary>
internal static class ReferencePriorTests
{
  private static void Require(bool condition, string message) => AiTestSupport.Require(condition, message);

  public static async Task RunAsync(string repoRoot)
  {
    ShippedPriorsServeTheProductVocabularies();
    ANewLibraryReadsAgainstThePriorOfItsModel();
    await PublicImagesReadAgainstThePriorAsAgainstTheirLibraryAsync(repoRoot);
    ImportsReadWithTheBaseModel();
    Console.WriteLine("Reference prior tests passed.");
  }

  /// <summary>Every shipped prior is whole and serves the curated vocabulary the product carries; the default image model has one.</summary>
  private static void ShippedPriorsServeTheProductVocabularies()
  {
    var vocabulary = ImageVocabulary.LoadDefault();
    var priors = ReferenceStatisticsPriors.For(vocabulary.Id);
    Require(priors.ContainsKey(ModelCatalog.DefaultImageModelId), "The default image model must have a prior for the product's curated vocabulary.");
    var tagVocabulary = InstalledTagVocabulary();
    foreach (var prior in ReferenceStatisticsPriors.Shipped)
    {
      Require(ModelCatalog.ImageModels.Any(model => model.Id == prior.ModelId), $"{prior.Id}: a prior must be of a SigLIP 2 model of the catalog.");
      Require(prior.VocabularyId == vocabulary.Id && prior.ConceptMean.Length == vocabulary.Concepts.Count && prior.ConceptSpread.Length == vocabulary.Concepts.Count, $"{prior.Id}: a prior must hold the statistics of every concept of the product's curated vocabulary.");
      Require(prior.ItemCount >= 5_000 && prior.Id == ReferenceStatisticsPriors.IdOf(prior.ModelId, ReferencePriorGenerator.Version, prior.ItemCount), $"{prior.Id}: a prior is made from thousands of public photos and named by its model, version and photo count.");
      Require(prior.ConceptMean.Concat(prior.ConceptSpread).All(float.IsFinite) && prior.ConceptSpread.All(spread => spread > 0), $"{prior.Id}: concept means and spreads must be finite, with a spread above zero.");
      Require(prior.TagVocabularyId is not null && prior.LabelMean is { Length: > 10_000 } && prior.LabelSpread!.Length == prior.LabelMean.Length && prior.LabelSpread.All(spread => float.IsFinite(spread) && spread > 0), $"{prior.Id}: a prior must hold the statistics of the open tag vocabulary.");
      Require(prior.Appeal.Values.Length == Math.Min(prior.ItemCount, PercentileTable.MaximumPoints) && prior.Sharpness.Values.Length >= 1_001, $"{prior.Id}: the appeal and sharpness tables must place a value to within 0.1 percentile point.");
      Require(prior.AppealPercentile(prior.Appeal.Values[prior.Appeal.Values.Length / 2]) is >= 49 and <= 51, $"{prior.Id}: the median appeal of the prior's photos must read as the 50th percentile.");
      var decoded = ReferenceStatisticsCodec.Decode(ReferenceStatisticsCodec.Encode(prior));
      Require(decoded.Id == prior.Id && decoded.LabelMean!.SequenceEqual(prior.LabelMean), $"{prior.Id}: a prior must decode as it was stored.");
      if (tagVocabulary is not null)
      {
        Require(prior.TagVocabularyId == tagVocabulary.Id && prior.LabelMean!.Length == tagVocabulary.Labels.Count, $"{prior.Id}: the prior's tag statistics must be of the pinned tag vocabulary {tagVocabulary.Id}.");
      }
    }

    Console.WriteLine(tagVocabulary is null
        ? $"Shipped priors: {ReferenceStatisticsPriors.Shipped.Count}; the tag vocabulary check is unavailable/skip ({TagVocabularyOptions.LabelsDirectoryVariable} does not hold the pinned labels)."
        : $"Shipped priors: {ReferenceStatisticsPriors.Shipped.Count}, of tag vocabulary {tagVocabulary.Id}.");
  }

  /// <summary>A library with no snapshot of its own has its model's prior as its current statistics; a stored snapshot takes its place.</summary>
  private static void ANewLibraryReadsAgainstThePriorOfItsModel()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var fastPath = AiFastPath.Create(database.Path, runtime, () => null, getEnvironmentVariable: name => name == PackStoreRoot.EnvironmentName ? runtime.Options.PacksRoot : null);
    var shipped = ReferenceStatisticsPriors.For(fastPath.Vocabularies.Vocabulary.Id)[ModelCatalog.SiglipBaseId];
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var current = fastPath.Statistics.Current(connection, ModelCatalog.SiglipBaseId);
      Require(current is { Prior: true, PolicyId: null, RederivedThrough: null } && ReferenceEquals(current.Snapshot, shipped), "A new library reads against the prior of the base model.");
    }

    // A library snapshot stored for the model replaces the prior.
    var library = shipped with { Id = $"{ModelCatalog.SiglipBaseId}@library", ItemCount = 12 };
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    {
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      Require(fastPath.Statistics.CurrentId(command, ModelCatalog.SiglipBaseId) == shipped.Id, "Inside a write, the prior's id is the current statistics id until a snapshot is stored.");
      ReferenceStatisticsStore.Insert(command, library, SensitivePolicy.LoadDefault().Id, "2026-09-29T12:00:00.000Z");
      Require(fastPath.Statistics.CurrentId(command, ModelCatalog.SiglipBaseId) == library.Id, "A stored snapshot is the current statistics id in the same write.");
      transaction.Commit();
    }

    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var current = fastPath.Statistics.Current(connection, ModelCatalog.SiglipBaseId)!;
      Require(!current.Prior && current.Snapshot.Id == library.Id && current.PolicyId == SensitivePolicy.LoadDefault().Id, "The library's own snapshot replaces the prior.");
      Require(fastPath.Statistics.Current(connection, "no-such-model") is null, "A model without a prior or a snapshot has no current statistics.");
    }
  }

  /// <summary>
  /// The 260 public reference images read against the shipped prior of their model as they read
  /// against the statistics of their own 260-image library: the same person and context signals and
  /// the same classifier state at every level for nearly every image, and mostly the same keywords.
  /// The reference readings were made with statistics over those images only, and a third of the
  /// images (Open Images and the face crops) are from sources the prior's photos do not come from.
  /// </summary>
  private static async Task PublicImagesReadAgainstThePriorAsAgainstTheirLibraryAsync(string repoRoot)
  {
    var fixture = ReadingsTestSupport.ReferenceFixture.Load(repoRoot);
    var vocabularies = FixtureVocabularies(fixture);
    var setup = await FixtureSetupAsync(fixture, vocabularies);
    var prior = ReferenceStatisticsPriors.For(vocabularies.Vocabulary.Id)[setup.ModelId];
    var items = fixture.Items.EnumerateArray().ToArray();
    var sharpness = items.Select(item => (double?)item.GetProperty("sharp").GetDouble()).ToArray();
    var accumulator = new ReferenceStatisticsAccumulator(setup.Vectors, setup.Tags);
    accumulator.AddAll(fixture.Embeddings.Select((embedding, index) => new ReferenceSample(embedding, sharpness[index])).ToArray(), 4);
    var fromLibrary = setup.ReaderFor(accumulator.ToSnapshot(Now)).Reader.ReadBatch(fixture.Embeddings, sharpness);
    var fromPrior = setup.ReaderFor(prior).Reader.ReadBatch(fixture.Embeddings, sharpness);
    var assessor = new SensitivityAssessor(vocabularies.Policy);
    int sameKeywords = 0, sameSignals = 0, sameStates = 0;
    for (var index = 0; index < items.Length; index++)
    {
      var library = fromLibrary[index];
      var reading = fromPrior[index];
      Require(reading.StatisticsId == prior.Id && reading.Keywords is not null, $"{items[index].GetProperty("file").GetString()}: read against the prior with keywords.");
      Require(ReadingsTestSupport.KeywordsAgree(library.Keywords!.Select(keyword => keyword.ConceptId).ToArray(), items[index]), "The library readings are the reference readings under today's keyword rule.");
      sameKeywords += library.Keywords!.Select(keyword => keyword.ConceptId).ToHashSet(StringComparer.Ordinal).SetEquals(reading.Keywords!.Select(keyword => keyword.ConceptId)) ? 1 : 0;
      sameSignals += SensitivitySignals.PersonKeyword(library.Keywords, vocabularies.Policy) == SensitivitySignals.PersonKeyword(reading.Keywords, vocabularies.Policy)
          && SensitivitySignals.Context(library.Keywords, vocabularies.Policy) == SensitivitySignals.Context(reading.Keywords, vocabularies.Policy) ? 1 : 0;
      var byLibrary = assessor.AssessAllLevels(new SensitivityInputs(library, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), checking: true);
      var byPrior = assessor.AssessAllLevels(new SensitivityInputs(reading, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), checking: true);
      sameStates += byLibrary.All(pair => pair.Value.Assessment!.ClassifierState == byPrior[pair.Key].Assessment!.ClassifierState) ? 1 : 0;
    }

    string Share(int count) => (count / (double)items.Length).ToString("P1", CultureInfo.InvariantCulture);
    Console.WriteLine($"Public reference images against the shipped prior {prior.Id}: same keywords {Share(sameKeywords)}, same person and context signals {Share(sameSignals)}, same classifier state at every level {Share(sameStates)}.");
    Require(sameStates >= items.Length * 0.97, $"The prior must give nearly every public image the classifier state its library gives it; {Share(sameStates)} agree.");
    Require(sameSignals >= items.Length * 0.9, $"The prior must give nearly every public image the person and context signals its library gives it; {Share(sameSignals)} agree.");
    Require(sameKeywords >= items.Length * 0.8, $"The prior must give most public images the keywords their library gives them; {Share(sameKeywords)} agree.");
  }

  /// <summary>Imports read every item with the SigLIP 2 base model.</summary>
  private static void ImportsReadWithTheBaseModel()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var models = Path.Combine(database.Root, "no-models");
    Directory.CreateDirectory(models);
    string? Default(string name) => name == PackStoreRoot.EnvironmentName ? models : null;
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment(Default));
    var fastPath = AiFastPath.Create(database.Path, runtime, () => null, getEnvironmentVariable: Default);
    Require(runtime.Options.ImageModelId == ModelCatalog.SiglipBaseId && fastPath.StageExecutors.OfType<EmbedImageStageExecutor>().Single().ModelId == ModelCatalog.SiglipBaseId, "Without configuration, imports embed every item with the SigLIP 2 base model.");
  }

  private static TagVocabulary? InstalledTagVocabulary()
  {
    var configured = Environment.GetEnvironmentVariable(TagVocabularyOptions.LabelsDirectoryVariable);
    if (string.IsNullOrWhiteSpace(configured))
    {
      return null;
    }

    try
    {
      return TagVocabulary.Load(new TagVocabularyOptions(configured));
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException)
    {
      return null;
    }
  }
}
