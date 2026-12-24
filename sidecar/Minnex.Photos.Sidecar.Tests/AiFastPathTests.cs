using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static AiTestSupport;

/// <summary>
/// The image reading stages on real library records: the public reference fixture's embeddings go
/// through the engine's lanes and writer to stored readings, assessments and pick scores that equal
/// the reference formulas; with the model's prior every item is read and assessed as it arrives, and
/// the library's first snapshot replaces the prior at the end of an import, writing again only the
/// readings whose decisions it changes; without any statistics items are still assessed at once;
/// stored products are not read again; the model stages block or complete without their models as
/// the contract says.
/// </summary>
internal static class AiFastPathTests
{
  private static readonly StageId TierSourceStageId = new("ai_test_tiers");

  private const int ReferenceStatisticsPriorItems = (int)ReferenceStatisticsSchedule.PriorReplacementItems;

  private static void Require(bool condition, string message) => AiTestSupport.Require(condition, message);

  public static async Task RunAsync(string repoRoot)
  {
    var fixture = ReadingsTestSupport.ReferenceFixture.Load(repoRoot);
    var vocabularies = FixtureVocabularies(fixture);
    var setup = await FixtureSetupAsync(fixture, vocabularies);
    ContractsResolveIntoOneImportGraph();
    ImportThroughTheEngineReadsEveryItemLikeTheReference(fixture, vocabularies, setup);
    ImportReadsAndAssessesEveryItemAgainstThePrior(fixture, vocabularies, setup);
    TheSweepWaitsForTheTagVectorsOnlyWhenItUsesThem(fixture, vocabularies, setup);
    WithoutStatisticsItemsAreAssessedAndNotReadTwice(fixture, vocabularies, setup);
    ReadingsMadeAgainstAReplacedSnapshotReturnToTheQueue(fixture, vocabularies, setup);
    ReadingsWrittenDuringASweepPassAreCheckedAgain(fixture, vocabularies, setup);
    RenewalWritesAgainOnlyTheReadingsWhoseDecisionsChange(fixture, vocabularies, setup);
    ModelStagesWithoutTheirModels(fixture, vocabularies, setup);
    CheckThemNowChecksThePhotosTheClassifierMissed(fixture, vocabularies, setup);
    ImageTagsRouteAndStatisticsDeadlockRecoveryBreaksNullTagSnapshotLoop(fixture, vocabularies, setup);
    Console.WriteLine("Image reading stage tests passed.");
  }

  /// <summary>The production registry resolves the image readings after the thumbnails, each stage in its execution class.</summary>
  private static void ContractsResolveIntoOneImportGraph()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var stages = new[]
    {
      PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.MetadataExtractionStageId, PipelineReferenceStages.ResolveMetadataStageId,
      PipelineReferenceStages.FingerprintStageId, PipelineReferenceStages.GenerateThumbnailsStageId,
    }.Concat(AiStages.CreateContracts().Select(contract => contract.StageId)).ToArray();
    var dag = new PipelineDagResolver(registry).Resolve(new PipelineDagResolutionRequest(stages));
    int Tier(StageId stageId) => dag.Nodes.Single(node => node.StageId == stageId).Tier;
    Require(Tier(AiStages.EmbedImageStageId) > Tier(PipelineReferenceStages.GenerateThumbnailsStageId), "embed_image runs on the tiers generate_thumbnails makes.");
    Require(Tier(AiStages.DetectSensitivityStageId) == Tier(AiStages.EmbedImageStageId) && Tier(AiStages.ReadTextStageId) == Tier(AiStages.EmbedImageStageId), "The pixel stages are peers after the thumbnails.");
    Require(Tier(AiStages.ReadImageStageId) > Tier(AiStages.EmbedImageStageId), "read_image reads the stored embedding.");
    Require(Tier(AiStages.AssessSensitivityStageId) > Tier(AiStages.ReadImageStageId), "The assessment needs the zero-shot readings and the detector's reading.");
    Require(Tier(AiStages.ScoreItemsStageId) > Tier(AiStages.AssessSensitivityStageId), "The pick score needs the sensitive state.");
    Require(Tier(AiStages.UpdateStatisticsStageId) > Tier(AiStages.ReadImageStageId), "The statistics sweep follows the readings.");
    Require(dag.Edges.Any(edge => edge.FromStageId == AiStages.DetectSensitivityStageId && edge.ToStageId == AiStages.AssessSensitivityStageId), "The assessment waits for the detector's reading of each item.");
    var classes = AiStages.CreateContracts().ToDictionary(contract => contract.StageId.Value, contract => contract.ExecutionClass);
    Require(classes["embed_image"] == PipelineExecutionClass.ModelBoundBatch && classes["detect_sensitivity"] == PipelineExecutionClass.ModelBoundBatch && classes["read_text"] == PipelineExecutionClass.ModelBoundBatch, "The model stages, text in photos among them, share the model lane as model-bound batches.");
    Require(classes["read_image"] == PipelineExecutionClass.StreamingItemWorker && classes["assess_sensitivity"] == PipelineExecutionClass.StreamingItemWorker && classes["score_items"] == PipelineExecutionClass.StreamingItemWorker, "The readings, the assessment and the pick score stream on the CPU budget.");
    Require(classes["update_statistics"] == PipelineExecutionClass.ConvergenceSweep && AiStages.CreateUpdateStatisticsContract().ScopePolicy == ScopePolicy.LibraryWide, "The statistics are a library-wide convergence sweep.");
    Require(AiFastPath.ConvergenceThresholds[AiStages.UpdateStatisticsStageId] == 10_000, "The sweep runs when 10,000 new items are read or its upstream stages are done.");
  }

  /// <summary>
  /// A whole import of the 260 public reference images through the engine's scheduler, lanes and
  /// writer: the stored readings, assessments and pick scores equal the reference formulas on the
  /// same vectors, the first snapshot is made at the end of the import, and its keywords and tags are
  /// written in several passes of the sweep.
  /// </summary>
  private static void ImportThroughTheEngineReadsEveryItemLikeTheReference(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    Execute(database.Path, """
        INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES
          ('sensitive.enabled', 'true', 'c_ref', '2026-01-01T00:00:00.000Z'),
          ('sensitive.level', '"strictest"', 'c_ref', '2026-01-01T00:00:00.000Z'),
          ('sensitive.flagged', '"show"', 'c_ref', '2026-01-01T00:00:00.000Z');
        """);
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var items = fixture.Items.EnumerateArray().ToArray();
    var ids = new List<string>();
    for (var index = 0; index < items.Length; index++)
    {
      var id = $"item{index:000}";
      ids.Add(id);
      AddItem(database.Path, database.Root, id, tier);
      AddEmbedding(database.Path, id, fixture.Embeddings[index], items[index].GetProperty("sharp").GetDouble());
    }

    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies, readingsPerPass: 50);
    RunImport(database.Path, stages, tier, ids);

    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_ai_import';") == "completed", "The import completes.");
    foreach (var stage in new[] { "embed_image", "read_image", "detect_sensitivity", "assess_sensitivity", "score_items", "update_statistics" })
    {
      Require(Scalar<long>(database.Path, "SELECT completed_items FROM job_subtasks WHERE job_id = 'job_ai_import' AND stage_id = $stage;", ("$stage", stage)) == items.Length, $"{stage} completes every item.");
    }

    using var connection = PipelineSqlite.OpenRead(database.Path);
    var current = stages.Statistics.Current(connection, ModelCatalog.SiglipBaseId) ?? throw new InvalidOperationException("The sweep must make the first snapshot at the end of the import.");
    Require(current.Snapshot.ItemCount == items.Length && current.RederivedThrough is null, "The first snapshot counts every item, and every reading was checked against it.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM reference_statistics;") == 1, "One import makes one snapshot.");

    // The stored readings equal the reader's output on the same inputs and the reference formulas.
    var reader = setup.ReaderFor(current.Snapshot).Reader;
    var expected = reader.ReadBatch(fixture.Embeddings, items.Select(item => (double?)item.GetProperty("sharp").GetDouble()).ToArray());
    var stored = ImageReadingStore.FindReadings(connection, ids, vocabularies);
    for (var index = 0; index < items.Length; index++)
    {
      var reading = stored[ids[index]].Reading;
      Require(JsonSerializer.Serialize(reading) == JsonSerializer.Serialize(expected[index]), $"{ids[index]}: the stored reading must equal the reader's output.");
      var file = items[index].GetProperty("file").GetString();
      Require(ReadingsTestSupport.KeywordsAgree(reading.Keywords!.Select(keyword => keyword.ConceptId).ToArray(), items[index]), $"{file}: the stored keywords must be the reference's under today's rule.");
      Require(ReadingsTestSupport.TagsWithin(reading.Tags!, items[index].GetProperty("tags").EnumerateArray().Select(tag => tag.GetInt32()).ToArray()), $"{file}: the stored tags must be among the reference's.");
      Require(reading.ContentType.Id == items[index].GetProperty("ct")[0].GetString(), $"{file}: the content type must be the reference's.");
      foreach (var category in items[index].GetProperty("sens").EnumerateObject())
      {
        RequireClose(reading.SensitiveScores[category.Name], category.Value.GetDouble(), 0.00011, $"{file}: the {category.Name} reading must be the reference's.");
      }

      Require(current.Snapshot.AppealPercentile(reading.AppealRaw) == items[index].GetProperty("aestPct").GetInt32(), $"{file}: the appeal percentile read from the stored snapshot must be the reference's.");
    }

    // The assessments and pick scores equal the assessor and the pick rule on the stored values.
    var assessor = new SensitivityAssessor(vocabularies.Policy);
    var rows = ItemSensitivityRow.Find(connection, ids);
    foreach (var id in ids)
    {
      var reading = stored[id].Reading;
      var outcomes = assessor.AssessAllLevels(new SensitivityInputs(reading, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), checking: true);
      var row = rows[id];
      Require(row.Assessed && row.Detector == "not_installed" && row.Faces == "not_enabled", $"{id}: every item is assessed, without the detector and without faces.");
      foreach (var (level, outcome) in outcomes)
      {
        var at = row.At(level)!;
        Require(at.ClassifierState == SensitivityNames.State(outcome.Assessment!.ClassifierState) && at.Categories.SequenceEqual(outcome.Assessment.FlaggedCategories) && at.P == outcome.Assessment.P, $"{id}: the {level} assessment must equal the assessor's.");
      }

      Require(row.State == SensitivityNames.State(outcomes[SensitivityLevel.Strictest].Assessment!.State), $"{id}: the state follows the default level, strictest.");
      Require(row.OutOfSight == SensitivityVeil.SensitiveVeil(outcomes[SensitivityLevel.Strictest].Assessment!.State, FlaggedDisplay.Show), $"{id}: flagged items stay in the library, shown, by default.");
      var pick = PickScores.Of(new PickScoreInputs(current.Snapshot.AppealPercentile(reading.AppealRaw), current.Snapshot.SharpnessPercentile(reading.SharpnessRaw), reading.ContentType.Id, outcomes[SensitivityLevel.Strictest].Assessment!.State, null, 0, false));
      Require(Scalar<double>(database.Path, "SELECT pick_score FROM pick_scores WHERE minnex_item_id = $id;", ("$id", id)) == pick, $"{id}: the stored pick score must equal the pick rule.");
    }

    Require(rows.Values.Any(row => row.State is "blurred" or "needs_review") && rows.Values.Any(row => row.State == "not_sensitive"), "The public images exercise flagged and clean items.");
    Require(stages.Sink.ItemsWith(AiDimensions.Ai).SetEquals(ids) && stages.Sink.ItemsWith(AiDimensions.Sensitive).SetEquals(ids), "Every item's readings and assessment are published after their commits.");
    Require(stages.Sink.Changes.Any(change => change.WholeLibrary && change.Dimensions!.Contains(AiDimensions.Quality) && change.Cause == LibraryChangeCause.Sweep), "A new snapshot publishes the quality rows of the whole library.");
  }

  /// <summary>
  /// With the model's prior, nothing waits for the library: the first item alone is read with its
  /// keywords and tags, assessed and scored against the prior, and an import through the engine reads
  /// and assesses every item as it arrives and numbers it in the arrival feed. A first import of a
  /// few photos keeps the prior; the library's first snapshot replaces it at the end of the import
  /// that takes the library past 1,000 read items. The snapshot writes again only the readings whose
  /// decisions it changes, assesses those items again and moves every pick score to its percentiles.
  /// </summary>
  private static void ImportReadsAndAssessesEveryItemAgainstThePrior(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    // The prior: the statistics of the second half of the public images; the library is the first half.
    var items = fixture.Items.EnumerateArray().ToArray();
    double Sharp(int index) => items[index].GetProperty("sharp").GetDouble();
    var half = items.Length / 2;
    var accumulator = new ReferenceStatisticsAccumulator(setup.Vectors, setup.Tags);
    accumulator.AddAll(Enumerable.Range(half, items.Length - half).Select(index => new ReferenceSample(fixture.Embeddings[index], Sharp(index))).ToArray(), 2);
    var prior = accumulator.ToSnapshot(Now, ReferenceStatisticsPriors.IdOf(setup.ModelId, 1, accumulator.Count));
    using var database = ThumbnailTestSupport.CreateDatabase();
    Execute(database.Path, """
        INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES
          ('sensitive.enabled', 'true', 'c_prior', '2026-01-01T00:00:00.000Z'),
          ('sensitive.level', '"strictest"', 'c_prior', '2026-01-01T00:00:00.000Z'),
          ('sensitive.flagged', '"show"', 'c_prior', '2026-01-01T00:00:00.000Z');
        """);
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var ids = Enumerable.Range(0, half).Select(index => $"item{index:000}").ToArray();
    for (var index = 0; index < ids.Length; index++)
    {
      AddItem(database.Path, database.Root, ids[index], tier);
      AddEmbedding(database.Path, ids[index], fixture.Embeddings[index], Sharp(index));
    }

    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies, readingsPerPass: 50, prior: prior);
    var fromPrior = setup.ReaderFor(prior).Reader;

    // The first item of a new library, alone: read, assessed and scored against the prior.
    var first = ids[0];
    var read = RunLane(stages.Read, database.Path, first)[first];
    Require(read.Success && read.OutputFields![AiStages.AiKeywordsField.Value] != "waiting_for_reference_statistics" && read.OutputFields[AiStages.TagsField.Value] != "none", "The first item of a library is read with its keywords and tags.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var stored = ImageReadingStore.FindReading(connection, first, vocabularies)!.Reading;
      Require(stored.StatisticsId == prior.Id && JsonSerializer.Serialize(stored) == JsonSerializer.Serialize(fromPrior.Read(fixture.Embeddings[0], Sharp(0))), "The first reading is the reading against the prior.");
      var current = stages.Statistics.Current(connection, setup.ModelId)!;
      Require(current.Prior && current.Snapshot.Id == prior.Id && current.RederivedThrough is null, "Before the library has a snapshot of its own, the prior is its current statistics.");
    }

    RunLane(stages.Detect, database.Path, first);
    var assessed = RunLane(stages.Assess, database.Path, first)[first];
    Require(!assessed.OutputFields![AiStages.SensitivityStateField.Value].StartsWith("not_assessed", StringComparison.Ordinal), "The first item is assessed at once.");
    var scored = RunLane(stages.Score, database.Path, first)[first];
    var firstReading = fromPrior.Read(fixture.Embeddings[0], Sharp(0));
    var firstState = new SensitivityAssessor(vocabularies.Policy).Assess(new SensitivityInputs(firstReading, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), SensitivityLevel.Strictest, true).Assessment!.State;
    var firstScore = PickScores.Of(new PickScoreInputs(prior.AppealPercentile(firstReading.AppealRaw), prior.SharpnessPercentile(firstReading.SharpnessRaw), firstReading.ContentType.Id, firstState, null, 0, false));
    Require(scored.OutputFields![AiStages.PickScoreField.Value] == firstScore.ToString("R", System.Globalization.CultureInfo.InvariantCulture), "The first item's pick score reads its percentiles from the prior.");

    // The whole import through the engine: nothing waits for the library.
    RunImport(database.Path, stages, tier, ids);
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_ai_import';") == "completed", "The import completes.");
    var readOutputs = ItemOutputs(database.Path, "job_ai_import", AiStages.ReadImageStageId);
    var assessOutputs = ItemOutputs(database.Path, "job_ai_import", AiStages.AssessSensitivityStageId);
    Require(readOutputs.Count == ids.Length && readOutputs.Values.All(output => output[AiStages.AiKeywordsField.Value] != "waiting_for_reference_statistics" && output[AiStages.TagsField.Value] != "none"), "Every item was read with its keywords and tags as it arrived.");
    Require(assessOutputs.Count == ids.Length && assessOutputs.Values.All(output => !output[AiStages.SensitivityStateField.Value].StartsWith("not_assessed", StringComparison.Ordinal)), "Every item was assessed as it arrived.");

    // A small library keeps the prior: the statistics of a few photos are no yardstick.
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var small = stages.Statistics.Current(connection, setup.ModelId)!;
      Require(small.Prior && small.Snapshot.Id == prior.Id && Scalar<long>(database.Path, "SELECT COUNT(*) FROM reference_statistics;") == 0, $"After a first import of {ids.Length} items the prior is still the library's statistics.");
      Require(ImageReadingStore.FindReadings(connection, ids, vocabularies).Values.All(stored => stored.Reading.StatisticsId == prior.Id), "Every reading of the small library is against the prior.");
    }

    // A second import takes the library past 1,000 read items: at its end the library's first
    // snapshot replaces the prior and checks every reading. Its items reuse the embeddings.
    var more = Enumerable.Range(ids.Length, ReferenceStatisticsPriorItems - ids.Length + 40).Select(index => $"item{index:0000}").ToArray();
    for (var index = 0; index < more.Length; index++)
    {
      AddItem(database.Path, database.Root, more[index], tier);
      AddEmbedding(database.Path, more[index], fixture.Embeddings[(ids.Length + index) % half], Sharp((ids.Length + index) % half));
    }

    RunImport(database.Path, stages, tier, more, "job_ai_import_more");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_ai_import_more';") == "completed", "The second import completes.");
    var all = ids.Concat(more).ToArray();
    int EmbeddingOf(int index) => index % half;
    using var read2 = PipelineSqlite.OpenRead(database.Path);
    var library = stages.Statistics.Current(read2, setup.ModelId)!;
    Require(!library.Prior && library.Snapshot.ItemCount == all.Length && library.RederivedThrough is null && Scalar<long>(database.Path, "SELECT COUNT(*) FROM reference_statistics;") == 1, "The library's first snapshot counts every read item, and every reading was checked against it.");
    var fromLibrary = setup.ReaderFor(library.Snapshot).Reader;
    var readings = ImageReadingStore.FindReadings(read2, all, vocabularies);
    var rows = ItemSensitivityRow.Find(read2, all);
    var assessor = new SensitivityAssessor(vocabularies.Policy);
    int rewritten = 0, kept = 0;
    for (var index = 0; index < all.Length; index++)
    {
      var stored = readings[all[index]].Reading;
      var expected = fromLibrary.Read(fixture.Embeddings[EmbeddingOf(index)], Sharp(EmbeddingOf(index)));
      Require(stored.Keywords!.Select(keyword => keyword.ConceptId).SequenceEqual(expected.Keywords!.Select(keyword => keyword.ConceptId)) && stored.Tags!.SequenceEqual(expected.Tags!), $"{all[index]}: the stored reading holds the decisions of the library's snapshot.");
      if (stored.StatisticsId == library.Snapshot.Id)
      {
        rewritten++;
        Require(JsonSerializer.Serialize(stored) == JsonSerializer.Serialize(expected), $"{all[index]}: a reading written again is the reading against the library's snapshot.");
      }
      else
      {
        kept++;
        Require(stored.StatisticsId == prior.Id && JsonSerializer.Serialize(stored) == JsonSerializer.Serialize(fromPrior.Read(fixture.Embeddings[EmbeddingOf(index)], Sharp(EmbeddingOf(index)))), $"{all[index]}: a reading whose decisions stay keeps the reading against the prior.");
      }

      var outcomes = assessor.AssessAllLevels(new SensitivityInputs(stored, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), checking: true);
      Require(rows[all[index]].At(SensitivityLevel.Strictest)!.ClassifierState == SensitivityNames.State(outcomes[SensitivityLevel.Strictest].Assessment!.ClassifierState) && rows[all[index]].PersonPresent == outcomes[SensitivityLevel.Strictest].Assessment!.PersonPresent, $"{all[index]}: the assessment follows the stored reading.");
    }

    Require(rewritten > 0 && kept > 0, $"The library's snapshot writes again only the readings whose decisions it changes; {rewritten} written again, {kept} kept.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM pick_scores WHERE statistics_id = $id;", ("$id", library.Snapshot.Id)) == all.Length, "Every pick score reads its percentiles from the library's snapshot after it replaced the prior.");
  }

  /// <summary>
  /// The sweep waits for the tag vectors only when a pass uses them. While they are prepared, a pass
  /// over a small library with the prior, or over a library whose stored snapshot has nothing to renew
  /// or check, completes its items at once against those statistics. The pass that makes the library's
  /// first snapshot waits for the tag vectors and stores the statistics of the tag vocabulary.
  /// </summary>
  private static void TheSweepWaitsForTheTagVectorsOnlyWhenItUsesThem(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    var items = fixture.Items.EnumerateArray().ToArray();
    double Sharp(int index) => items[index].GetProperty("sharp").GetDouble();
    var accumulator = new ReferenceStatisticsAccumulator(setup.Vectors, setup.Tags);
    accumulator.AddAll(Enumerable.Range(0, items.Length).Select(index => new ReferenceSample(fixture.Embeddings[index], Sharp(index))).ToArray(), 2);
    var prior = accumulator.ToSnapshot(Now, ReferenceStatisticsPriors.IdOf(setup.ModelId, 1, accumulator.Count));
    var ids = Enumerable.Range(0, 10).Select(index => $"item{index:00}").ToArray();
    var timeout = TimeSpan.FromSeconds(30);

    IReadOnlyList<StageItemResult> RunWithin(UpdateStatisticsStageExecutor update, string databasePath, PendingTagsSetup pending, string message)
    {
      var pass = Task.Run(() => RunLaneBatch(update, databasePath, ids));
      if (!pass.Wait(timeout))
      {
        pending.Prepare();
        pass.Wait();
        Require(false, message);
      }

      return pass.Result;
    }

    void RequireCompletedAgainst(IReadOnlyList<StageItemResult> results, string statisticsId, string message) =>
        Require(results.Count == ids.Length && results.All(result => result.Result.Success && result.Result.OutputFields![AiStages.ReferenceStatisticsField.Value] == statisticsId), message);

    void AddLibrary(string databasePath, string root)
    {
      var tier = WriteTier(Path.Combine(root, "tiers"), "medium.jpg");
      for (var index = 0; index < ids.Length; index++)
      {
        AddItem(databasePath, root, ids[index], tier);
        AddEmbedding(databasePath, ids[index], fixture.Embeddings[index], Sharp(index));
      }
    }

    // A small library with the prior: the pass keeps the prior and uses no tags, so it does not wait.
    using (var database = ThumbnailTestSupport.CreateDatabase())
    using (var runtime = RuntimeWithoutModels(database.Root))
    {
      AddLibrary(database.Path, database.Root);
      var pending = new PendingTagsSetup(setup);
      var stages = new Stages(database.Path, runtime, pending, vocabularies, prior: prior);
      var results = RunWithin(stages.Update, database.Path, pending, "A pass over a small library with the prior must not wait for the tag vectors it does not use.");
      RequireCompletedAgainst(results, prior.Id, "Every item of the pass completes against the prior.");
      Require(pending.Waits == 0 && Scalar<long>(database.Path, "SELECT COUNT(*) FROM reference_statistics;") == 0, "The pass neither waits for the tag vectors nor makes a snapshot.");
    }

    // Without a prior, the library's first snapshot is due: that pass waits for the tag vectors.
    using (var database = ThumbnailTestSupport.CreateDatabase())
    using (var runtime = RuntimeWithoutModels(database.Root))
    {
      AddLibrary(database.Path, database.Root);
      var pending = new PendingTagsSetup(setup);
      var stages = new Stages(database.Path, runtime, pending, vocabularies);
      var pass = Task.Run(() => RunLaneBatch(stages.Update, database.Path, ids));
      var waited = SpinWait.SpinUntil(() => pending.Waits > 0 || pass.IsCompleted, timeout);
      Require(waited && pending.Waits == 1 && !pass.IsCompleted, "The pass that makes the first snapshot waits for the tag vectors.");
      pending.Prepare();
      Require(pass.Wait(timeout), "Once the tag vectors are prepared, the pass that waited for them completes.");
      CurrentStatistics first;
      using (var connection = PipelineSqlite.OpenRead(database.Path))
      {
        first = stages.Statistics.Current(connection, setup.ModelId)!;
      }

      Require(first is { Prior: false, RederivedThrough: null } && first.Snapshot.TagVocabularyId == vocabularies.Tags!.Id, "The first snapshot holds the statistics of the installed tag vocabulary.");
      RequireCompletedAgainst(pass.Result, first.Snapshot.Id, "Every item of the pass completes against the first snapshot.");

      // The tag vectors are prepared again, as after a restart: a pass with nothing to renew or check
      // does not wait for them, and the snapshot is not renewed because the setup has no tags yet.
      var again = new PendingTagsSetup(setup);
      var restarted = new Stages(database.Path, runtime, again, vocabularies);
      var results = RunWithin(restarted.Update, database.Path, again, "A pass with nothing to renew or check must not wait for the tag vectors.");
      RequireCompletedAgainst(results, first.Snapshot.Id, "Every item of the pass completes against the stored snapshot.");
      Require(again.Waits == 0 && Scalar<long>(database.Path, "SELECT COUNT(*) FROM reference_statistics;") == 1, "The stored snapshot is not renewed while the tag vectors are prepared.");
    }
  }

  /// <summary>
  /// Without any reference statistics for the model (no prior, no snapshot), readings have no
  /// keywords and tags, and items are still assessed at once, with the person signal failed safe; a
  /// stored product whose inputs did not change is not made again; the library's first snapshot
  /// writes the keywords and assesses the items again; a new revision is read again.
  /// </summary>
  private static void WithoutStatisticsItemsAreAssessedAndNotReadTwice(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var ids = Enumerable.Range(0, 12).Select(index => $"item{index:00}").ToArray();
    for (var index = 0; index < ids.Length; index++)
    {
      AddItem(database.Path, database.Root, ids[index], tier);
      AddEmbedding(database.Path, ids[index], fixture.Embeddings[index], 100 + index);
    }

    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies);
    var embedded = RunLane(stages.Embed, database.Path, ids);
    Require(embedded.Values.All(result => result.Success && result.OutputFields![AiStages.ImageEmbeddingField.Value] == ModelCatalog.SiglipBaseId), "An item whose embedding of its tier is stored completes without the model.");
    var read = RunLane(stages.Read, database.Path, ids);
    Require(read.Values.All(result => result.Success && result.OutputFields![AiStages.AiKeywordsField.Value] == "waiting_for_reference_statistics" && result.OutputFields[AiStages.TagsField.Value] == "none"), "Without statistics for the model, readings have no keywords and no tags.");
    RunLane(stages.Detect, database.Path, ids);
    var assessed = RunLane(stages.Assess, database.Path, ids);
    Require(assessed.Values.All(result => !result.OutputFields![AiStages.SensitivityStateField.Value].StartsWith("not_assessed", StringComparison.Ordinal)), "No item waits for reference statistics: items without keywords are assessed at once.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM item_sensitivity WHERE assessed = 1 AND person_present = 1 AND context_present = 0;") == ids.Length, "Without keywords the person signal fails safe and no context is known.");

    var readAt = Scalar<string>(database.Path, "SELECT read_at FROM image_readings WHERE minnex_item_id = 'item00';");
    var again = RunLane(stages.Read, database.Path, "item00");
    Require(again["item00"].Success && Scalar<string>(database.Path, "SELECT read_at FROM image_readings WHERE minnex_item_id = 'item00';") == readAt, "A reading of the same embedding under the same setup is not made again.");

    // The sweep at the end of the import makes the first snapshot, writes the keywords and assesses again.
    var swept = RunLaneBatch(stages.Update, database.Path, ids);
    Require(swept.Count == ids.Length && swept.All(result => result.Result.Success), "One pass handles the first snapshot of a small import.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM image_readings WHERE keywords IS NULL;") == 0, "Every reading has its keywords after the first snapshot.");
    var assessor = new SensitivityAssessor(vocabularies.Policy);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var rows = ItemSensitivityRow.Find(connection, ids);
      var readings = ImageReadingStore.FindReadings(connection, ids, vocabularies);
      foreach (var id in ids)
      {
        var person = assessor.PersonPresent(new SensitivityInputs(readings[id].Reading, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null));
        Require(rows[id].Assessed && rows[id].PersonPresent == person, $"{id}: assessed again with the person signal of its keywords.");
      }
    }

    // A new revision of an item is not assessed until the fast path read it.
    var newTier = WriteTier(Path.Combine(database.Root, "tiers"), "medium-v2.jpg", gray: 30);
    Execute(database.Path, """
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ('item00_v2', 'file_copy_item00', 2, 'active', 1, 1, '2026-09-29T12:00:00.000Z');
        UPDATE file_copy_revisions SET state = 'superseded' WHERE id = 'item00';
        UPDATE file_copies SET active_revision_id = 'item00_v2' WHERE id = 'file_copy_item00';
        UPDATE minnex_items SET shown_revision_id = 'item00_v2' WHERE id = 'item00';
        """);
    AddTier(database.Path, "item00_v2", ThumbnailTiers.Medium, newTier);
    Require(Scalar<long>(database.Path, "SELECT assessed FROM item_sensitivity WHERE minnex_item_id = 'item00';") == 0 && Scalar<string>(database.Path, "SELECT not_assessed_reason FROM item_sensitivity WHERE minnex_item_id = 'item00';") == "waiting_for_fast_path", "An item that shows another revision is not assessed any longer.");
    var blocked = RunLane(stages.Embed, database.Path, "item00");
    Require(blocked["item00"].BlockedReason == AiResults.ImageModelNotInstalledReason, "The new revision needs the image model, which is not installed: the item is blocked with that reason.");
    Require(RunLane(stages.Read, database.Path, "item00")["item00"].BlockedReason == AiResults.MissingEmbeddingReason, "Without an embedding of the revision it shows, an item cannot be read.");
  }

  /// <summary>A reading made against a snapshot that a commit replaced is not stored; its items return to the queue.</summary>
  private static void ReadingsMadeAgainstAReplacedSnapshotReturnToTheQueue(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    AddItem(database.Path, database.Root, "early", tier);
    AddEmbedding(database.Path, "early", fixture.Embeddings[0], 10);
    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies);
    using var lane = stages.Read.OpenLane(new StageLaneContext(database.Path, "job_ai", "subtask_read", stages.Read.StageId, PipelineExecutionClass.StreamingItemWorker, NoJobParams, 0, (_, _) => { }));
    var commit = lane.ExecuteBatch(new[] { new PipelineWorkItem("item_early", 0, null, null, "early") }, CancellationToken.None);

    // Meanwhile the sweep stores the first snapshot.
    Require(RunLaneBatch(stages.Update, database.Path, new[] { "early" }).All(result => result.Result.Success), "The sweep stores a snapshot.");
    using var connection = PipelineSqlite.OpenReadWrite(database.Path);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    Require(commit(command).Count == 0, "A reading made before the snapshot was stored returns its item to the queue instead of storing a reading without keywords.");
    transaction.Commit();
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM image_readings;") == 0, "The reading made against no snapshot is not stored.");
    var again = RunLane(stages.Read, database.Path, "early");
    Require(again["early"].OutputFields![AiStages.AiKeywordsField.Value] != "waiting_for_reference_statistics" && Scalar<string>(database.Path, "SELECT statistics_id FROM image_readings WHERE minnex_item_id = 'early';") == Scalar<string>(database.Path, "SELECT id FROM reference_statistics WHERE current = 1;"), "Read again, the item gets its keywords against the stored snapshot.");
  }

  /// <summary>
  /// A reading that read_image writes again while a sweep pass is under way (here: the minnex item
  /// shows a new revision) is not overwritten by the pass, which returns its items to the queue; the
  /// next pass checks that reading against the snapshot.
  /// </summary>
  private static void ReadingsWrittenDuringASweepPassAreCheckedAgain(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var ids = Enumerable.Range(0, 12).Select(index => $"item{index:00}").ToArray();
    for (var index = 0; index < ids.Length; index++)
    {
      AddItem(database.Path, database.Root, ids[index], tier);
      AddEmbedding(database.Path, ids[index], fixture.Embeddings[index], 100 + index);
    }

    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies);
    RunLaneBatch(stages.Read, database.Path, ids);
    using var lane = stages.Update.OpenLane(new StageLaneContext(database.Path, "job_ai", "subtask_update", stages.Update.StageId, PipelineExecutionClass.ConvergenceSweep, NoJobParams, 0, (_, _) => { }));
    var commit = lane.ExecuteBatch(ids.Select((id, index) => new PipelineWorkItem($"item_{id}", index, null, null, id)).ToArray(), CancellationToken.None);

    // Meanwhile item03 shows a new revision, which embed_image and read_image read.
    var newTier = WriteTier(Path.Combine(database.Root, "tiers"), "medium-v2.jpg", gray: 30);
    Execute(database.Path, """
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ('item03_v2', 'file_copy_item03', 2, 'active', 1, 1, '2026-09-29T12:00:00.000Z');
        UPDATE file_copy_revisions SET state = 'superseded' WHERE id = 'item03';
        UPDATE file_copies SET active_revision_id = 'item03_v2' WHERE id = 'file_copy_item03';
        UPDATE minnex_items SET shown_revision_id = 'item03_v2' WHERE id = 'item03';
        """);
    AddTier(database.Path, "item03_v2", ThumbnailTiers.Medium, newTier);
    AddEmbedding(database.Path, "item03", fixture.Embeddings[20], 50);
    Require(RunLane(stages.Read, database.Path, "item03")["item03"].Success, "read_image reads the new revision.");

    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    {
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      Require(commit(command).Count == 0, "A pass whose readings were written again meanwhile returns its items to the queue.");
      transaction.Commit();
    }

    Require(Scalar<string>(database.Path, "SELECT source_revision_id FROM image_readings WHERE minnex_item_id = 'item03';") == "item03_v2", "The pass does not write its reading of the old revision over the new one.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM image_readings WHERE keywords IS NULL;") == 1, "The pass writes the other readings against its snapshot.");
    var swept = RunLaneBatch(stages.Update, database.Path, ids);
    Require(swept.Count == ids.Length && swept.All(result => result.Result.Success), "The next pass checks the reading again and completes the items.");
    using var read = PipelineSqlite.OpenRead(database.Path);
    var snapshot = stages.Statistics.Current(read, ModelCatalog.SiglipBaseId)!.Snapshot;
    var stored = ImageReadingStore.FindReading(read, "item03", vocabularies)!;
    var expected = setup.ReaderFor(snapshot).Reader.Read(fixture.Embeddings[20], 50);
    Require(stored.SourceRevisionId == "item03_v2" && JsonSerializer.Serialize(stored.Reading) == JsonSerializer.Serialize(expected), "The new revision's reading gets its keywords against the snapshot.");
  }

  /// <summary>
  /// A renewal comes when the library grew by 10%; it writes again only the readings whose keywords
  /// or tags change, assesses those items again, and checks the readings in passes that return their
  /// items to the queue until every reading was checked.
  /// </summary>
  private static void RenewalWritesAgainOnlyTheReadingsWhoseDecisionsChange(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    Execute(database.Path, """
        INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES
          ('sensitive.enabled', 'true', 'c_ref', '2026-01-01T00:00:00.000Z'),
          ('sensitive.level', '"strictest"', 'c_ref', '2026-01-01T00:00:00.000Z'),
          ('sensitive.flagged', '"show"', 'c_ref', '2026-01-01T00:00:00.000Z');
        """);
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var items = fixture.Items.EnumerateArray().ToArray();
    string Id(int index) => $"item{index:000}";
    void Seed(int from, int to)
    {
      for (var index = from; index < to; index++)
      {
        AddItem(database.Path, database.Root, Id(index), tier);
        AddEmbedding(database.Path, Id(index), fixture.Embeddings[index], items[index].GetProperty("sharp").GetDouble());
      }
    }

    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies, readingsPerPass: 40);
    Seed(0, 100);
    var first = Enumerable.Range(0, 100).Select(Id).ToArray();
    RunLaneBatch(stages.Read, database.Path, first);
    var passes = SweepUntilDone(stages, database.Path, first);
    Require(passes == 3, $"100 readings checked 40 per pass take 3 passes; took {passes}.");
    var firstSnapshot = Scalar<string>(database.Path, "SELECT id FROM reference_statistics WHERE current = 1;");

    // 9 more items are under 10% growth: no renewal.
    Seed(100, 109);
    var nine = Enumerable.Range(100, 9).Select(Id).ToArray();
    RunLaneBatch(stages.Read, database.Path, nine);
    SweepUntilDone(stages, database.Path, nine);
    Require(Scalar<string>(database.Path, "SELECT id FROM reference_statistics WHERE current = 1;") == firstSnapshot, "Growth under 10% and under 10,000 items keeps the snapshot.");

    // 160 more are over 10%: a renewal that rewrites only the changed decisions.
    Seed(109, items.Length);
    var rest = Enumerable.Range(109, items.Length - 109).Select(Id).ToArray();
    RunLaneBatch(stages.Read, database.Path, rest);
    var before = ReadingRows(database.Path);
    SweepUntilDone(stages, database.Path, rest);
    var renewed = Scalar<string>(database.Path, "SELECT id FROM reference_statistics WHERE current = 1;");
    Require(renewed != firstSnapshot && Scalar<long>(database.Path, "SELECT item_count FROM reference_statistics WHERE current = 1;") == items.Length, "Growth by 10% renews the snapshot over every item.");
    var after = ReadingRows(database.Path);
    using var connection = PipelineSqlite.OpenRead(database.Path);
    var reader = setup.ReaderFor(new ReferenceStatisticsStore().Current(connection, ModelCatalog.SiglipBaseId)!.Snapshot).Reader;
    var changed = 0;
    var kept = 0;
    foreach (var (id, row) in after)
    {
      var index = int.Parse(id[4..], System.Globalization.CultureInfo.InvariantCulture);
      var fresh = reader.Read(fixture.Embeddings[index], items[index].GetProperty("sharp").GetDouble());
      var stored = ImageReadingStore.FindReading(connection, id, vocabularies)!.Reading;
      Require(stored.Keywords!.Select(keyword => keyword.ConceptId).SequenceEqual(fresh.Keywords!.Select(keyword => keyword.ConceptId)) && stored.Tags!.SequenceEqual(fresh.Tags!), $"{id}: after the renewal every reading holds the decisions of the new snapshot.");
      if (row.StatisticsId == renewed)
      {
        changed++;
      }
      else
      {
        kept++;
        Require(before[id].ReadAt == row.ReadAt && before[id].StatisticsId == row.StatisticsId, $"{id}: a reading whose decisions stay is not written again.");
      }
    }

    Require(changed > 0 && kept > 0, $"A renewal changes some decisions and keeps others; {changed} changed, {kept} kept.");
  }

  /// <summary>
  /// Without their models: embed_image blocks items with the reason, read_image blocks items without
  /// an embedding, and detect_sensitivity completes items with a warning, so they are assessed without it.
  /// </summary>
  private static void ModelStagesWithoutTheirModels(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    AddItem(database.Path, database.Root, "photo", tier);
    AddItem(database.Path, database.Root, "untiered", mediumTier: null);
    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies);
    var embedded = RunLane(stages.Embed, database.Path, "photo", "untiered", "unknown");
    Require(embedded["photo"].BlockedReason == AiResults.ImageModelNotInstalledReason, "Without the image model, items are blocked with the reason.");
    Require(embedded["untiered"].BlockedReason == EmbedImageStageExecutor.MissingTierReason, "An item without its medium tier is blocked with the reason.");
    Require(embedded["unknown"].BlockedReason == AiResults.MissingMinnexItemReason, "A work item without a minnex item is blocked.");
    // While sensitivity detection is off (default), detect_sensitivity skips cleanly with zero warnings and no reads.
    var disabledDetected = RunLane(stages.Detect, database.Path, "photo");
    Require(disabledDetected["photo"].Success && disabledDetected["photo"].OutputFields![AiStages.SensitivityDetectorScoreField.Value] == DetectSensitivityStageExecutor.DisabledOutput && (disabledDetected["photo"].Warnings is null || disabledDetected["photo"].Warnings!.Count == 0), "With sensitivity off, detect_sensitivity completes with disabled and no warnings.");

    Execute(database.Path, "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c_test', '2026-01-01T00:00:00.000Z');");
    var detected = RunLane(stages.Detect, database.Path, "photo", "untiered");
    Require(detected["photo"].Success && detected["photo"].OutputFields![AiStages.SensitivityDetectorScoreField.Value] == DetectSensitivityStageExecutor.NotInstalledOutput && detected["photo"].Warnings!.Single().Message == DetectSensitivityStageExecutor.NotInstalledWarning, "Without the detector, items complete with a warning and no reading.");
    Require(detected["untiered"].BlockedReason == DetectSensitivityStageExecutor.MissingTierReason, "The detector blocks an item without its tier.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM sensitivity_detector_readings;") == 0, "No reading is stored without the detector.");
    var missing = new Stages(database.Path, runtime, new MissingSetup(), vocabularies);
    AddEmbedding(database.Path, "photo", fixture.Embeddings[0], 10);
    Require(RunLane(missing.Read, database.Path, "photo")["photo"].BlockedReason == AiResults.ImageModelNotInstalledReason, "Without the image model's text side, read_image is blocked with the reason.");
  }

  /// <summary>
  /// Photos imported while the classifier was not installed stay not checked: the import ended, and nothing takes them
  /// up again by itself. Once the classifier is there, Check them now asks for them alone, and the job that runs the
  /// sensitivity check's steps for them checks every one; the photo checked before is not in it.
  /// </summary>
  private static void CheckThemNowChecksThePhotosTheClassifierMissed(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    AddItem(database.Path, database.Root, "seen", tier);
    AddEmbedding(database.Path, "seen", fixture.Embeddings[0], 10);
    RunImport(database.Path, new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies), tier, ["seen"], "job_with_classifier");
    var left = Enumerable.Range(0, 6).Select(index => $"left{index}").ToArray();
    foreach (var id in left)
    {
      AddItem(database.Path, database.Root, id, tier);
    }

    RunImport(database.Path, new Stages(database.Path, runtime, new MissingSetup(), vocabularies), tier, left, "job_without_classifier");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM item_sensitivity WHERE assessed = 1;") == 1 && Scalar<string>(database.Path, "SELECT minnex_item_id FROM item_sensitivity WHERE assessed = 1;") == "seen", "Without the classifier the photos of the import are not checked.");

    // The classifier arrives: its reading of each photo is there for the steps to read.
    for (var index = 0; index < left.Length; index++)
    {
      AddEmbedding(database.Path, left[index], fixture.Embeddings[index + 1], 10);
    }

    var requests = new EngineDerivationRequests();
    Require(new UncheckedPhotos(database.Path, requests, () => false).Ask() == 0, "With sensitivity off, UncheckedPhotos asks for nothing.");
    Execute(database.Path, "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c_test', '2026-01-01T00:00:00.000Z');");
    Require(new UncheckedPhotos(database.Path, requests, () => false).Ask() == left.Length, "The photos not checked are asked for, and no other.");
    var batch = requests.Take(_ => false).Single();
    var route = IntentDerivationRoutes.For(batch.Derivation)!;
    var contracts = new Dictionary<string, StageContract>(StringComparer.Ordinal)
    {
      ["embed_image"] = AiStages.CreateEmbedImageContract(),
      ["read_image"] = AiStages.CreateReadImageContract(),
      ["detect_sensitivity"] = AiStages.CreateDetectSensitivityContract(),
      ["assess_sensitivity"] = AiStages.CreateAssessSensitivityContract(),
      ["score_items"] = AiStages.CreateScoreItemsContract(),
    };
    var registry = new InMemoryStageRegistry(new[] { TierSource() }.Concat(route.StageIds.Select(stage => contracts[stage.Value])));
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_check_them_now").Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Check them now",
        registry.ListStages().Select(stage => stage.StageId).ToArray(),
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
        SeedItems: batch.MinnexItemIds.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies);
    new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, LaneBudget: 8, ConvergenceTriggerThresholds: AiFastPath.ConvergenceThresholds),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new TierSourceExecutor(tier) }.Concat(stages.All))).Tick();
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_check_them_now';") is "completed" or "completed_with_errors", "The check of the photos left ends.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM item_sensitivity WHERE assessed = 1;") == left.Length + 1, "Every photo the classifier missed is checked now.");
    Require(Scalar<long>(database.Path, "SELECT COUNT(DISTINCT minnex_item_id) FROM job_subtask_items WHERE job_id = 'job_check_them_now';") == left.Length, "The job runs for the photos left alone: the photo checked before is not read again.");
  }

  /// <summary>
  /// Reproduces the library-wide <c>ImageTags</c> / <c>UpdateStatistics</c> deadlock where a stored non-prior
  /// <c>reference_statistics</c> snapshot was built with <c>tag_vocabulary_id IS NULL</c>: verifies that
  /// <see cref="EngineDerivationRequests.ImageTags"/> routes through <c>read_image</c> and <c>update_statistics</c>,
  /// seeds one active embedded item, builds the tag-aware snapshot, writes tags for every reading, and leaves zero
  /// pending tag requests on the next startup.
  /// </summary>
  private static void ImageTagsRouteAndStatisticsDeadlockRecoveryBreaksNullTagSnapshotLoop(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup)
  {
    var route = IntentDerivationRoutes.For(EngineDerivationRequests.ImageTags);
    Require(route is { Kind: DerivationRouteKind.Stages }
            && route.StageIds.SequenceEqual(new[] { AiStages.ReadImageStageId, AiStages.UpdateStatisticsStageId }),
        "ImageTags must route through read_image followed by update_statistics.");

    using var database = ThumbnailTestSupport.CreateDatabase();
    using var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var ids = Enumerable.Range(0, 10).Select(index => $"item{index:00}").ToArray();
    var items = fixture.Items.EnumerateArray().ToArray();
    double Sharp(int index) => items[index].GetProperty("sharp").GetDouble();
    for (var index = 0; index < ids.Length; index++)
    {
      AddItem(database.Path, database.Root, ids[index], tier);
      AddEmbedding(database.Path, ids[index], fixture.Embeddings[index], Sharp(index));
    }

    // Seed a stored non-prior snapshot built WITHOUT tags (tag_vocabulary_id IS NULL), matching the live deadlock state.
    var noTagsAcc = new ReferenceStatisticsAccumulator(setup.Vectors, tags: null);
    noTagsAcc.AddAll(Enumerable.Range(0, ids.Length).Select(index => new ReferenceSample(fixture.Embeddings[index], Sharp(index))).ToArray(), 1);
    var nullTagSnapshot = noTagsAcc.ToSnapshot(Now.AddHours(-1));
    Require(nullTagSnapshot.TagVocabularyId is null, "Fixture snapshot without tags has null TagVocabularyId.");
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      ReferenceStatisticsStore.Insert(command, nullTagSnapshot, setup.PolicyId, ReferenceStatisticsStore.Format(Now));
      ReferenceStatisticsStore.SetRederivedThrough(command, nullTagSnapshot.Id, null, ReferenceStatisticsStore.Format(Now));
      transaction.Commit();
    }

    // Initial read_image pass against the null-tag snapshot writes keywords with tag_vocabulary_id IS NULL.
    var derivations = new EngineDerivationRequests();
    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies, readingsPerPass: 4);
    var readWithDerivations = new ReadImageStageExecutor(database.Path, new FixedSetup(setup), vocabularies, stages.Statistics, utcNow: () => Now) { Derivations = derivations };
    RunLane(readWithDerivations, database.Path, ids);
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      Require(ImageReadingStore.ReadWithoutTags(connection, setup.ModelId, vocabularies.Tags!.Id).Count == ids.Length,
          "Against a null-tag snapshot, read_image writes readings without tags.");
    }

    // RequestTagsWhenPrepared detects the non-prior snapshot lacking TagVocabularyId and seeds a single item.
    readWithDerivations.RequestTagsWhenPrepared();
    var deadline = DateTime.UtcNow.AddSeconds(10);
    while (!derivations.AnyPending && DateTime.UtcNow < deadline)
    {
      Thread.Sleep(20);
    }

    var queued = derivations.Take(_ => false);
    Require(queued.Count == 1 && queued[0].Derivation == EngineDerivationRequests.ImageTags && queued[0].MinnexItemIds.Count == 1,
        $"Expected one ImageTags sweep request seeded with 1 item, got count={queued.Count}, items={(queued.Count > 0 ? queued[0].MinnexItemIds.Count : 0)}.");

    // Run a real pipeline job with the exact ImageTags route stages seeded only with the single requested item.
    var registry = new InMemoryStageRegistry(new[]
    {
      TierSource(),
      AiStages.CreateEmbedImageContract(),
      AiStages.CreateReadImageContract(),
      AiStages.CreateUpdateStatisticsContract(),
    });
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_image_tags_recovery").Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Adding search tags",
        route!.StageIds,
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 4),
        SeedItems: queued[0].MinnexItemIds.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(4, LaneBudget: 4, ConvergenceTriggerThresholds: AiFastPath.ConvergenceThresholds),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { readWithDerivations, stages.Update })).Tick();

    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_image_tags_recovery';") == "completed",
        "The ImageTags recovery job completes cleanly.");
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      var after = stages.Statistics.Current(connection, setup.ModelId)!;
      Require(!after.Prior && after.Snapshot.TagVocabularyId == vocabularies.Tags!.Id && after.RederivedThrough is null,
          "UpdateStatistics replaced the null-tag snapshot with a tag-aware snapshot and finished re-deriving.");
      var readings = ImageReadingStore.FindReadings(connection, ids, vocabularies).Values.ToArray();
      Require(readings.Length == ids.Length && readings.All(row => row.Reading.TagVocabularyId == vocabularies.Tags.Id && row.Reading.Tags is not null),
          "Every image reading now carries the installed tag vocabulary and tags.");
      Require(ImageReadingStore.ReadWithoutTags(connection, setup.ModelId, vocabularies.Tags.Id).Count == 0,
          "Zero readings remain without the installed tag vocabulary.");
    }

    // Restart simulation: a fresh ReadImageStageExecutor queues zero follow-up ImageTags work.
    var restarted = new EngineDerivationRequests();
    var afterRestart = new ReadImageStageExecutor(database.Path, new FixedSetup(setup), vocabularies, new ReferenceStatisticsStore(), utcNow: () => Now) { Derivations = restarted };
    afterRestart.RequestTagsWhenPrepared();
    Thread.Sleep(100);
    Require(!restarted.AnyPending, "After recovery, subsequent startups queue zero ImageTags work.");

    // Verify every ReadWithoutTagsPage phase uses covering index idx_image_readings_model_tag_vocab in index order
    // with zero full image_readings scan and zero temp B-tree sort.
    using (var connection = PipelineSqlite.OpenRead(database.Path))
    {
      foreach (var phase in new[] { 0, 1, 2 })
      {
        foreach (var hasAfter in new[] { false, true })
        {
          using var planCmd = connection.CreateCommand();
          planCmd.CommandText = "EXPLAIN QUERY PLAN " + ImageReadingStore.ReadWithoutTagsPhaseSql(phase, hasAfter);
          planCmd.Parameters.AddWithValue("$modelId", setup.ModelId);
          if (phase > 0)
          {
            planCmd.Parameters.AddWithValue("$tagVocabularyId", vocabularies.Tags!.Id);
          }

          if (hasAfter)
          {
            if (phase > 0)
            {
              planCmd.Parameters.AddWithValue("$afterVocab", "old-vocab");
            }

            planCmd.Parameters.AddWithValue("$afterItem", string.Empty);
          }

          planCmd.Parameters.AddWithValue("$limit", 2);
          var planLines = new List<string>();
          using (var reader = planCmd.ExecuteReader())
          {
            while (reader.Read())
            {
              planLines.Add(reader.GetString(3));
            }
          }

          var planText = string.Join(" | ", planLines);
          Require(planLines.Any(line => line.Contains("idx_image_readings_model_tag_vocab", StringComparison.Ordinal)),
              $"ReadWithoutTagsPhaseSql(phase={phase}, hasAfter={hasAfter}) must use index idx_image_readings_model_tag_vocab: {planText}");
          Require(planLines.All(line => !line.Contains("SCAN image_readings", StringComparison.Ordinal)),
              $"ReadWithoutTagsPhaseSql(phase={phase}, hasAfter={hasAfter}) must never perform SCAN image_readings: {planText}");
          Require(planLines.All(line => !line.Contains("TEMP B-TREE", StringComparison.Ordinal)),
              $"ReadWithoutTagsPhaseSql(phase={phase}, hasAfter={hasAfter}) must walk the covering index without a temp B-tree sort: {planText}");
        }
      }
    }

    // Verify bounded O(N) keyset paging returns every NULL, < vocab, and > vocab row across multiple pages without duplicates.
    using (var writeConn = PipelineSqlite.OpenReadWrite(database.Path))
    using (var updateCmd = writeConn.CreateCommand())
    {
      updateCmd.CommandText = """
          UPDATE image_readings SET tag_vocabulary_id = NULL WHERE minnex_item_id IN ($a, $b);
          UPDATE image_readings SET tag_vocabulary_id = 'old-vocab-a' WHERE minnex_item_id IN ($c, $d);
          UPDATE image_readings SET tag_vocabulary_id = 'zzz-vocab-z' WHERE minnex_item_id IN ($e, $f);
          """;
      updateCmd.Parameters.AddWithValue("$a", ids[0]);
      updateCmd.Parameters.AddWithValue("$b", ids[1]);
      updateCmd.Parameters.AddWithValue("$c", ids[2]);
      updateCmd.Parameters.AddWithValue("$d", ids[3]);
      updateCmd.Parameters.AddWithValue("$e", ids[4]);
      updateCmd.Parameters.AddWithValue("$f", ids[5]);
      updateCmd.ExecuteNonQuery();
    }

    using (var readConn = PipelineSqlite.OpenRead(database.Path))
    {
      var paged = new List<string>();
      var pageCount = 0;
      ImageReadingStore.TagReadCursor? cursor = ImageReadingStore.TagReadCursor.Start;
      while (cursor is { } current)
      {
        var (chunk, next) = ImageReadingStore.ReadWithoutTagsPage(readConn, setup.ModelId, vocabularies.Tags!.Id, current, limit: 2);
        Require(chunk.Count <= 2, $"Page size must never exceed limit=2 (got {chunk.Count}).");
        paged.AddRange(chunk);
        pageCount++;
        cursor = next;
      }

      var expectedStale = ids.Take(6).Order(StringComparer.Ordinal).ToArray();
      Require(pageCount >= 3 && paged.Count == expectedStale.Length && paged.Order(StringComparer.Ordinal).SequenceEqual(expectedStale),
          $"Bounded keyset ReadWithoutTagsPage must return all 6 stale/null items across pages without duplicates; got [{string.Join(", ", paged)}] in {pageCount} pages.");
    }
  }
  /// <summary>An import job of the minnex items through the engine's scheduler, lanes and writer: the tiers, then every image reading stage.</summary>
  private static void RunImport(string databasePath, Stages stages, string tier, IReadOnlyList<string> ids, string jobId = "job_ai_import")
  {
    var registry = new InMemoryStageRegistry(new[] { TierSource() }.Concat(new[]
    {
      AiStages.CreateEmbedImageContract(), AiStages.CreateReadImageContract(), AiStages.CreateDetectSensitivityContract(),
      AiStages.CreateAssessSensitivityContract(), AiStages.CreateScoreItemsContract(), AiStages.CreateUpdateStatisticsContract(),
    }));
    new PipelineJobCreationService(databasePath, registry, jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "AI import",
        registry.ListStages().Select(stage => stage.StageId).ToArray(),
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
        SeedItems: ids.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    var scheduler = new PipelineSchedulerService(
        databasePath,
        new PipelineSchedulerOptions(8, LaneBudget: 8, ConvergenceTriggerThresholds: AiFastPath.ConvergenceThresholds),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new TierSourceExecutor(tier) }.Concat(stages.All)));
    scheduler.Tick();
  }

  /// <summary>The output fields a stage gave each of the job's items when it completed them.</summary>
  private static Dictionary<string, Dictionary<string, string>> ItemOutputs(string databasePath, string jobId, StageId stageId)
  {
    var outputs = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT item.minnex_item_id, item.output_fields
        FROM job_subtask_items AS item JOIN job_subtasks AS subtask ON subtask.id = item.subtask_id
        WHERE item.job_id = $jobId AND subtask.stage_id = $stageId AND item.state = 'completed';
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$stageId", stageId.Value);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      outputs[reader.GetString(0)] = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(1))!;
    }

    return outputs;
  }

  /// <summary>Runs sweep passes over the same items until a pass completes them; returns the number of passes.</summary>
  private static int SweepUntilDone(Stages stages, string databasePath, IReadOnlyList<string> ids)
  {
    for (var pass = 1; pass <= 50; pass++)
    {
      var results = RunLaneBatch(stages.Update, databasePath, ids);
      if (results.Count == ids.Count)
      {
        return pass;
      }

      Require(results.Count == 0, "A pass that leaves readings to check returns every item to the queue.");
    }

    throw new InvalidOperationException("The sweep must finish checking the readings.");
  }

  private static Dictionary<string, (string? StatisticsId, string ReadAt)> ReadingRows(string databasePath)
  {
    var rows = new Dictionary<string, (string?, string)>(StringComparer.Ordinal);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, statistics_id, read_at FROM image_readings;";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[reader.GetString(0)] = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2));
    }

    return rows;
  }

  internal static StageContract TierSource() => new(
      TierSourceStageId,
      Array.Empty<FieldName>(),
      new[] { PipelineReferenceStages.ThumbnailPathField, CopyStageContracts.NearDuplicateDecisionField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      "Tiers",
      "Hands each minnex item on with its stored tiers, as a photo of its own.",
      StageCategory.Core,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  /// <summary>
  /// Stands for the thumbnail stage and the near-duplicate decision after it: every seeded minnex item already has its
  /// tiers and is a photo of its own.
  /// </summary>
  internal sealed class TierSourceExecutor(string tierPath) : ItemStageExecutor
  {
    public override StageId StageId => TierSourceStageId;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken) =>
        new(new StageExecutionResult(
            Success: true,
            OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
            {
              [PipelineReferenceStages.ThumbnailPathField.Value] = tierPath,
              [CopyStageContracts.NearDuplicateDecisionField.Value] = CopyDecisions.Photo,
            },
            MinnexItemId: item.MinnexItemId));
  }
}
