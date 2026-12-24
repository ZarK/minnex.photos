using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static AiTestSupport;

/// <summary>
/// The filter dimensions and the detail part of the image readings over a library the stages read:
/// keyword rows with tags and own keywords merged by label and taken-away labels removed, content
/// types, quality bands from the stored snapshot, and Sensitive rows whose default exclusions follow
/// the flagged display, so that the library query keeps veiled items out; and the photo view's part
/// with its values and its missing states.
/// </summary>
internal static class AiFacetAndDetailTests
{
  private static void Require(bool condition, string message) => AiTestSupport.Require(condition, message);

  public static async Task RunAsync(string repoRoot)
  {
    var fixture = ReadingsTestSupport.ReferenceFixture.Load(repoRoot);
    var vocabularies = FixtureVocabularies(fixture);
    var setup = await FixtureSetupAsync(fixture, vocabularies);
    using var library = ReadLibrary(fixture, vocabularies, setup, count: fixture.Items.GetArrayLength());
    FacetRowsFollowTheReadingsAndTheUsersChoices(library, fixture, vocabularies);
    DetailPartTellsWhatWasReadAndWhy(library, vocabularies);
    Console.WriteLine("Image reading facet and detail tests passed.");
  }

  private static void FacetRowsFollowTheReadingsAndTheUsersChoices(ReadLibraryState library, ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies)
  {
    var database = library.Database.Path;
    var signals = library.Signals;
    signals.Values[library.Ids[1]] = AiItemSignal.Unknown with { Lightness = 10, InNearDuplicateGroup = true };
    var source = new AiFacetSource(vocabularies, library.Stages.Statistics, signals, modelId => ModelCatalog.Models.FirstOrDefault(model => model.Id == modelId)?.DisplayName.Split(" (")[0]);
    Require(source.Dimensions.Select(dimension => dimension.Key).SequenceEqual(new[] { "ai", "content", "quality", "sensitive" }), "The source owns the ai, content, quality and sensitive dimensions.");
    Require(source.Dimensions.Single(dimension => dimension.Key == "ai").Kind == FacetDimensionKind.Grouped && source.Dimensions.Single(dimension => dimension.Key == "sensitive").Has(FacetDimensionOptions.NaturalOrder), "AI keywords are grouped; Sensitive is grouped in its designed order.");

    // When sensitivity detection is off (default), AiFacetSource emits no sensitive nodes/leaves/exclusions and AiDetailPart omits detail.ai.sensitive.
    var (offIndex, offOrdinals) = Build(source, database, library.Ids);
    Require(offIndex.Children("sensitive", null).Count == 0 && !offIndex.HasValues("sensitive") && offIndex.DefaultExclusions("sensitive").Count == 0,
        "While sensitivity is off, AiFacetSource emits no Sensitive nodes, leaves, or default exclusions.");
    var offDetailPart = new AiDetailPart(vocabularies, library.Stages.Statistics, ModelCatalog.SiglipBaseId, () => false, modelId => ModelCatalog.Models.FirstOrDefault(model => model.Id == modelId)?.DisplayName, () => new StageAvailabilityStatus(false, TextReaders.ModelsNotInstalledReason));
    using (var offDoc = Write(offDetailPart, database, library.Ids[0]))
    {
      Require(!offDoc.RootElement.TryGetProperty("sensitive", out _), "While sensitivity is off, AiDetailPart omits sensitive completely.");
    }

    // The user's choices: an own keyword named like a curated keyword, one named like nothing, and a taken-away label.
    var first = library.Ids[0];
    var reading = library.Reading(first);
    var takenAway = vocabularies.ConceptById(reading.Keywords![0].ConceptId)!;
    var (intent, _) = LibraryIdentityIntent.Create(database, "host_test", () => Now, new AiIntentEvidence(vocabularies));
    // Enable sensitivity at Strictest + Hide to test every Sensitive facet row and veil rule.
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.enabled", value = true }, surface: "settings"));
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.level", value = "strictest" }, surface: "settings"));
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "hide" }, surface: "settings"));
    using (var conn = PipelineSqlite.OpenReadWrite(database))
    using (var tx = conn.BeginTransaction())
    using (var cmd = conn.CreateCommand())
    {
      cmd.Transaction = tx;
      library.Stages.Sensitivity.ApplySettings(cmd);
      tx.Commit();
    }
    var ownCurated = vocabularies.Vocabulary.Concepts.First(concept => reading.Keywords.All(keyword => keyword.ConceptId != concept.Id));
    intent.Execute(IntentTestLibrary.Request("addKeyword", new { word = ownCurated.Label.ToUpperInvariant() }, new[] { first }));
    intent.Execute(IntentTestLibrary.Request("addKeyword", new { word = "Hytta" }, new[] { first }));
    intent.Execute(IntentTestLibrary.Request("rejectAiKeyword", new { label = takenAway.Label }, new[] { first }));

    var (index, ordinals) = Build(source, database, library.Ids);
    var leaves = index.LeavesOf(ordinals[first], "ai");
    Require(leaves.Contains(AiFacetSource.ConceptNode(ownCurated)), "An own keyword named like a curated keyword counts under that keyword.");
    Require(leaves.Contains(AiFacetSource.TagNode("hytta")) && index.FindNode("ai", AiFacetSource.TagNode("hytta"))!.Label == "Hytta", "An own keyword named like nothing has its row among the tags, with the word as typed.");
    Require(!leaves.Contains(AiFacetSource.ConceptNode(takenAway)) && !leaves.Contains(AiFacetSource.TagNode(ImageReadingVocabularies.LabelKey(takenAway.Label))), "A taken-away label leaves the item's rows, as a curated keyword and as a tag.");
    foreach (var id in library.Ids.Skip(1))
    {
      var stored = library.Reading(id);
      var expected = stored.Keywords!.Select(keyword => AiFacetSource.ConceptNode(vocabularies.ConceptById(keyword.ConceptId)!))
          .Concat(stored.Tags!.Select(tag => vocabularies.ConceptByLabel(ImageReadingVocabularies.LabelKey(vocabularies.Tags!.Labels[tag])) is { } concept
              ? AiFacetSource.ConceptNode(concept)
              : AiFacetSource.TagNode(ImageReadingVocabularies.LabelKey(vocabularies.Tags.Labels[tag]))))
          .Distinct()
          .ToHashSet(StringComparer.Ordinal);
      Require(index.LeavesOf(ordinals[id], "ai").ToHashSet(StringComparer.Ordinal).SetEquals(expected), $"{id}: the keyword rows are the curated keywords and the tags, a tag that names a curated keyword counted under it.");
      Require(index.LeavesOf(ordinals[id], "content").SequenceEqual(new[] { $"content:{stored.ContentType.Id}" }), $"{id}: one content type row.");
    }

    Require(!index.Children("ai", AiFacetSource.TagGroupId).Any(node => vocabularies.ConceptByLabel(ImageReadingVocabularies.LabelKey(node.Label)) is not null), "No tag row repeats a curated keyword's label.");

    // Quality: bands from the stored snapshot's percentiles, exposure and look-alikes only when their features gave values.
    using var connection = PipelineSqlite.OpenRead(database);
    var snapshot = library.Stages.Statistics.Current(connection, ModelCatalog.SiglipBaseId)!.Snapshot;
    var second = library.Reading(library.Ids[1]);
    var quality = index.LeavesOf(ordinals[library.Ids[1]], "quality");
    Require(quality.Contains($"quality:sharpness:{QualityBands.Sharpness(snapshot.SharpnessPercentile(second.SharpnessRaw) ?? 0)}") && quality.Contains($"quality:appeal:{QualityBands.Appeal(snapshot.AppealPercentile(second.AppealRaw)!.Value)}"), "The sharpness and appeal rows are the bands of the stored snapshot's percentiles.");
    Require(quality.Contains("quality:exposure:under") && quality.Contains("quality:lookalikes:same") && quality.Contains("quality:analysis:keywords"), "Colour lightness under 22 is too dark; a near-duplicate group is a look-alike.");
    Require(!index.LeavesOf(ordinals[library.Ids[2]], "quality").Any(leaf => leaf.StartsWith("quality:exposure", StringComparison.Ordinal) || leaf.StartsWith("quality:lookalikes", StringComparison.Ordinal)), "Without colour or similar items there are no exposure or look-alike rows.");

    // Sensitive: every state and category is a row, and the default exclusions follow the flagged display.
    foreach (var state in new[] { "not_sensitive", "blurred", "needs_review" })
    {
      Require(index.FindNode("sensitive", AiFacetSource.StateNode(state)) is not null, $"The state {state} is always a row.");
    }

    Require(index.FindNode("sensitive", AiFacetSource.StateNode("always_shown")) is null && index.FindNode("sensitive", AiFacetSource.StateNode("hidden")) is null, "Legacy display-coupled states are not rows.");
    foreach (var category in vocabularies.Policy.Categories.Select(category => category.Id).Append("sensitivity_detector").Append("unknown_sensitive"))
    {
      var node = index.FindNode("sensitive", AiFacetSource.CategoryNode(category));
      Require(node is not null, $"The category {category} is always a row.");
      Require(!node!.Label.Contains("nudity", StringComparison.OrdinalIgnoreCase), $"Category node {node.Id} does not use forbidden label wording.");
    }

    Require(index.FindNode("sensitive", "sensitive:category:adult_intimate_exposure")?.Label == "Partial or explicit adult/intimate exposure", "Exposure uses the single umbrella category node and wording.");
    Require(index.FindNode("sensitive", AiFacetSource.LowReadingNode)?.Label == "Possible match", "Low reading uses plain human wording, never 'Flagged to be safe, on a low reading'.");
    Require(index.FindNode("sensitive", AiFacetSource.CategoryNode("sensitivity_detector"))?.Label == "Sensitive content", "Detector category uses plain human wording, never 'Sensitivity detector'.");
    Require(index.FindNode("sensitive", AiFacetSource.StateNode("blurred"))?.Label == "Hidden", "Under Hide mode, sensitive:state:blurred is labeled Hidden, never Blurred.");

    var rows = ItemSensitivityRow.Find(connection, library.Ids);
    var flagged = library.Ids.Where(id => rows[id].State is "blurred" or "needs_review").ToArray();
    var clean = library.Ids.Where(id => rows[id].State == "not_sensitive").ToArray();
    Require(flagged.Length > 0 && clean.Length > 0, $"The library has flagged and clean items; states: {string.Join(", ", rows.Values.GroupBy(row => row.State ?? row.NotAssessedReason).Select(group => $"{group.Key}={group.Count()}"))}.");
    var flaggedLeaves = index.LeavesOf(ordinals[flagged[0]], "sensitive");
    var level = rows[flagged[0]].At(SensitivityLevel.Strictest)!;
    Require(flaggedLeaves.Contains(AiFacetSource.StateNode(rows[flagged[0]].State!)) && flaggedLeaves.Contains("sensitive:source:classifier") && (level.Confidence == "low"
            ? flaggedLeaves.Contains(AiFacetSource.LowReadingNode) && !level.Categories.Any(category => flaggedLeaves.Contains(AiFacetSource.CategoryNode(category)))
            : flaggedLeaves.Contains(AiFacetSource.CategoryNode(level.Top ?? level.Categories[0])))
        && flaggedLeaves.Contains($"sensitive:confidence:{level.Confidence}"), "A flagged item holds its state, the classifier and its confidence, and the category of its deciding reading unless it is flagged on a low reading only.");
    Require(index.FindNode("sensitive", $"sensitive:model:{ModelCatalog.SiglipBaseId}")!.Label == "SigLIP 2 base, 224 px, zero-shot", "The zero-shot model row is named after the model.");
    Require(!index.LeavesOf(ordinals[clean[0]], "sensitive").Any(leaf => leaf.StartsWith("sensitive:category", StringComparison.Ordinal)), "An item that is not flagged holds no category row.");
    Require(index.DefaultExclusions("sensitive").ToHashSet().SetEquals(new[] { AiFacetSource.StateNode("blurred"), AiFacetSource.StateNode("needs_review") }), "Flagged items hidden: blurred and under-review items are kept out by default.");
    var engine = new LibraryQueryEngine(index);
    var shown = engine.Query(LibraryQuery.Library).Members.ToHashSet();
    Require(flagged.All(id => !shown.Contains(ordinals[id])) && clean.All(id => shown.Contains(ordinals[id])), "The library query keeps flagged items out by default and shows the others.");
    var chosen = engine.Query(LibraryQuery.Library.WithSelection("sensitive", FacetSelection.Of(new[] { "sensitive:state" }))).Members.ToHashSet();
    Require(flagged.All(id => chosen.Contains(ordinals[id])), "A choice in the Sensitive filter brings the flagged items back.");

    // An override is You in Decided by; flagged items blurred instead of hidden are no longer kept out.
    intent.Execute(IntentTestLibrary.Request("setSensitivity", new { state = "not" }, new[] { flagged[0] }));
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "blur" }, surface: "settings"));
    var (blurIndex, blurOrdinals) = Build(source, database, library.Ids);
    Require(blurIndex.FindNode("sensitive", AiFacetSource.StateNode("blurred"))?.Label == "Blurred", "Under Blur mode, sensitive:state:blurred is labeled Blurred.");
    Require(blurIndex.LeavesOf(blurOrdinals[flagged[0]], "sensitive").Contains("sensitive:source:you") && blurIndex.LeavesOf(blurOrdinals[flagged[0]], "sensitive").Contains(AiFacetSource.StateNode("not_sensitive")), "An override puts the item under You and its state.");
    Require(blurIndex.DefaultExclusions("sensitive").Count == 0, "Flagged items blurred: nothing in Sensitive is kept out by default.");
    var blurShown = new LibraryQueryEngine(blurIndex).Query(LibraryQuery.Library).Members.ToHashSet();
    Require(flagged.All(id => blurShown.Contains(blurOrdinals[id])), "With flagged items blurred, they show in the library.");
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "show" }, surface: "settings"));
    var (showIndex, _) = Build(source, database, library.Ids);
    Require(showIndex.FindNode("sensitive", AiFacetSource.StateNode("blurred"))?.Label == "Flagged", "Under Show mode, sensitive:state:blurred is labeled Flagged, never Blurred.");
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "hide" }, surface: "settings"));
    intent.Execute(IntentTestLibrary.Request("clearSensitivity", null, new[] { flagged[0] }));

    // An item that is not assessed holds the state row of a flagged item, and no row of what the classifier read.
    Execute(database, "UPDATE item_sensitivity SET assessed = 0, state = NULL, out_of_sight = 0, not_assessed_reason = 'waiting_for_detector' WHERE minnex_item_id = $id;", ("$id", clean[0]));
    var (lastIndex, lastOrdinals) = Build(source, database, library.Ids);
    Require(lastIndex.LeavesOf(lastOrdinals[clean[0]], "sensitive").SequenceEqual(new[] { AiFacetSource.StateNode("blurred") }), $"An item that is not assessed is under Blurred, and under no other Sensitive row: {string.Join(", ", lastIndex.LeavesOf(lastOrdinals[clean[0]], "sensitive"))}.");
    Require(lastIndex.DefaultExclusions("sensitive").Contains(AiFacetSource.StateNode("blurred")) && !new LibraryQueryEngine(lastIndex).Query(LibraryQuery.Library).Members.Contains(lastOrdinals[clean[0]]), "While flagged items are hidden, an item that is not assessed is out of the library with them.");
    Require(new LibraryQueryEngine(lastIndex).Query(LibraryQuery.Library.WithSelection("sensitive", FacetSelection.Of(new[] { AiFacetSource.StateNode("blurred") }))).Members.Contains(lastOrdinals[clean[0]]), "The Sensitive filter finds it with the blurred items.");
    intent.Execute(IntentTestLibrary.Request("setSensitivity", new { state = "not" }, new[] { clean[0] }));
    var (chosenIndex, chosenOrdinals) = Build(source, database, library.Ids);
    Require(chosenIndex.LeavesOf(chosenOrdinals[clean[0]], "sensitive").Order(StringComparer.Ordinal).SequenceEqual(new[] { "sensitive:source:you", AiFacetSource.StateNode("not_sensitive") }), "The user's choice for an item that is not assessed applies at once: its state and You.");
    intent.Execute(IntentTestLibrary.Request("clearSensitivity", null, new[] { clean[0] }));
    Execute(database, "UPDATE item_sensitivity SET assessed = 1, state = 'not_sensitive', not_assessed_reason = NULL WHERE minnex_item_id = $id;", ("$id", clean[0]));
  }

  private static void DetailPartTellsWhatWasReadAndWhy(ReadLibraryState library, ImageReadingVocabularies vocabularies)
  {
    var database = library.Database.Path;
    AddItem(database, library.Database.Root, "untiered", mediumTier: null);
    AddItem(database, library.Database.Root, "waiting", WriteTier(Path.Combine(library.Database.Root, "tiers"), "waiting.jpg"));
    var part = new AiDetailPart(vocabularies, library.Stages.Statistics, ModelCatalog.SiglipBaseId, () => false, modelId => ModelCatalog.Models.FirstOrDefault(model => model.Id == modelId)?.DisplayName, () => new StageAvailabilityStatus(false, TextReaders.ModelsNotInstalledReason));
    Require(part.Include == "ai", "The part is included as ai.");
    var id = library.Ids[3];
    using var detail = Write(part, database, id);
    var root = detail.RootElement;
    var reading = library.Reading(id);
    Require(root.GetProperty("state").GetString() == "read" && root.GetProperty("revisionId").GetString() == id, "A read item says so, with the revision it read.");
    Require(root.GetProperty("contentType").GetProperty("id").GetString() == reading.ContentType.Id && root.GetProperty("contentType").GetProperty("singular").GetString() == vocabularies.ContentType(reading.ContentType.Id)!.Singular, "The content type comes with its labels.");
    var keywords = root.GetProperty("keywords").EnumerateArray().ToArray();
    Require(keywords.Length == reading.Keywords!.Count && keywords.Zip(reading.Keywords).All(pair => pair.First.GetProperty("conceptId").GetString() == pair.Second.ConceptId && pair.First.GetProperty("p").GetDouble() == pair.Second.P && pair.First.GetProperty("z").GetDouble() == pair.Second.Z), "The keywords come with p and z, strongest first.");
    Require(root.GetProperty("tags").GetArrayLength() == reading.Tags!.Count, "Every tag is listed with its label.");
    using var connection = PipelineSqlite.OpenRead(database);
    var snapshot = library.Stages.Statistics.Current(connection, ModelCatalog.SiglipBaseId)!.Snapshot;
    Require(root.GetProperty("appeal").GetProperty("percentile").GetInt32() == snapshot.AppealPercentile(reading.AppealRaw) && root.GetProperty("sharpness").GetProperty("raw").GetDouble() == reading.SharpnessRaw, "Appeal and sharpness come raw, with percentiles computed from the stored snapshot.");
    var sensitive = root.GetProperty("sensitive");
    var row = ItemSensitivityRow.Find(connection, new[] { id })[id];
    Require(sensitive.TryGetProperty("classifierState", out _) && sensitive.GetProperty("level").GetString() == "strictest" && sensitive.GetProperty("scores").EnumerateObject().Count() == 7, "The assessment shows with the level in force and every zero-shot reading.");
    Require(sensitive.GetProperty("detector").GetProperty("state").GetString() == "notInstalled" && sensitive.TryGetProperty("highestReading", out _), "The detector's missing state and the highest reading are given.");
    Require(sensitive.GetProperty("state").GetString() == Camel(row.State!), "The state is the stored state.");
    Require(root.GetProperty("textInPhoto").GetProperty("state").GetString() == "notEnabled" && root.GetProperty("textInPhoto").GetProperty("reason").GetString() == TextReaders.ModelsNotInstalledReason, "Text in the photo says why there is none.");
    Require(root.GetProperty("pickScore").GetDouble() == Scalar<double>(database, "SELECT pick_score FROM pick_scores WHERE minnex_item_id = $id;", ("$id", id)), "The pick score is given.");

    // The same photo while its check has not ended (its detector reading is awaited): the readers' stored values are
    // there, and its details write none of them.
    Execute(database, "UPDATE item_sensitivity SET assessed = 0, state = NULL, out_of_sight = 0, not_assessed_reason = 'waiting_for_detector', detector = 'pending' WHERE minnex_item_id = $id;", ("$id", id));
    using (var awaited = Write(part, database, id))
    {
      var left = awaited.RootElement.GetProperty("sensitive");
      Require(awaited.RootElement.TryGetProperty("keywords", out _), "The photo was read: its keywords are there.");
      Require(left.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).SequenceEqual(new[] { "decidedBy", "flagged", "flaggedDisplay", "level", "outOfSight", "state" }),
          $"The details of a photo whose check has not ended hold its state under the setting and nothing the readers stored: no score, highest reading, category, confidence or detector state. Got {left.GetRawText()}.");
      Require(left.GetProperty("state").GetString() == "blurred" && left.GetProperty("flagged").GetBoolean(), "Its state is a flagged photo's.");
    }

    Execute(database, "UPDATE item_sensitivity SET assessed = 1, state = $state, out_of_sight = $out, not_assessed_reason = NULL, detector = $detector WHERE minnex_item_id = $id;", ("$id", id), ("$state", row.State!), ("$out", row.OutOfSight ? 1 : 0), ("$detector", row.Detector));

    // The detector's reading, the highest of the photo: the details name it in the words of the sensitivity check.
    var shownRevision = Scalar<string>(database, "SELECT source_revision_id FROM image_readings WHERE minnex_item_id = $id;", ("$id", id));
    using (var detectorConnection = PipelineSqlite.OpenReadWrite(database))
    using (var detectorCommand = detectorConnection.CreateCommand())
    {
      ImageReadingStore.UpsertSensitivityDetector(detectorCommand, new StoredSensitivityDetectorReading(id, ImageReadingStore.ReadState, 0.99, null, ModelCatalog.SensitivityDetectorId, "8587de9", shownRevision, ThumbnailTiers.Medium, null, DetectSensitivityStageExecutor.StageVersion, "2026-09-29T11:50:00.000Z"));
    }

    using (var read = Write(part, database, id))
    {
      var highest = read.RootElement.GetProperty("sensitive").GetProperty("highestReading");
      Require(read.RootElement.GetProperty("sensitive").GetProperty("detector").GetProperty("state").GetString() == "read", "The detector's reading of the shown revision is given as read.");
      Require(highest.GetProperty("category").GetString() == "sensitivity_detector" && highest.GetProperty("label").GetString() == "Sensitive content" && highest.GetProperty("p").GetDouble() == 0.99,
          $"The highest reading is the detector's, named Sensitive content. Got {highest.GetRawText()}.");
    }

    Execute(database, "DELETE FROM sensitivity_detector_readings WHERE minnex_item_id = $id;", ("$id", id));

    using var untiered = Write(part, database, "untiered");
    Require(untiered.RootElement.GetProperty("state").GetString() == "noInput" && !untiered.RootElement.TryGetProperty("keywords", out _), "An item without its tier has no input for the fast path.");
    var unread = untiered.RootElement.GetProperty("sensitive");
    Require(unread.GetProperty("state").GetString() == "blurred" && unread.GetProperty("flagged").GetBoolean() && unread.GetProperty("decidedBy").GetString() == "classifier" && unread.GetProperty("outOfSight").GetBoolean() == (unread.GetProperty("flaggedDisplay").GetString() == "hide"), $"An item that was not read has the state of a flagged item under the setting: {unread.GetRawText()}.");
    Require(!unread.TryGetProperty("assessed", out _) && !unread.TryGetProperty("notAssessedReason", out _) && !unread.TryGetProperty("classifierState", out _) && !unread.TryGetProperty("p", out _) && !unread.TryGetProperty("detector", out _), "Its details say nothing of the check: no assessed value, no reason, no reading and no detector state.");
    using var waiting = Write(part, database, "waiting");
    Require(waiting.RootElement.GetProperty("state").GetString() == "notEnabled", "Without the image model, an item with its tier is not read: not enabled.");
  }

  private static string Camel(string value)
  {
    var parts = value.Split('_');
    return parts[0] + string.Concat(parts.Skip(1).Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
  }

  private static JsonDocument Write(AiDetailPart part, string databasePath, string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      part.Write(writer, connection, minnexItemId, CancellationToken.None);
    }

    return JsonDocument.Parse(Encoding.UTF8.GetString(buffer.ToArray()));
  }

  /// <summary>A facet index of the given minnex items, filled by the source alone.</summary>
  internal static (FacetIndex Index, Dictionary<string, int> Ordinals) Build(AiFacetSource source, string databasePath, IReadOnlyList<string> ids)
  {
    var index = new FacetIndex();
    var batch = new FacetIndexBatch();
    foreach (var dimension in source.Dimensions)
    {
      batch.DefineDimension(dimension);
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var id in ids)
    {
      var ordinal = Scalar<int>(databasePath, "SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", id));
      ordinals[id] = ordinal;
      batch.AddItem(ordinal);
      batch.SetCaptureOrder(ordinal, CaptureSortKey.Undated, (ulong)ordinal);
    }

    source.Fill(batch, connection, ids.Select(id => new FacetItem(id, ordinals[id])).ToArray(), CancellationToken.None);
    index.Apply(batch);
    return (index, ordinals);
  }

  /// <summary>The first <paramref name="count"/> fixture items read by the stages, assessed and scored.</summary>
  internal static ReadLibraryState ReadLibrary(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies, ImageReadingSetup setup, int count)
  {
    var database = ThumbnailTestSupport.CreateDatabase();
    var runtime = RuntimeWithoutModels(database.Root);
    var tier = WriteTier(Path.Combine(database.Root, "tiers"), "medium.jpg");
    var items = fixture.Items.EnumerateArray().ToArray();
    var ids = Enumerable.Range(0, count).Select(index => $"item{index:000}").ToArray();
    for (var index = 0; index < count; index++)
    {
      AddItem(database.Path, database.Root, ids[index], tier);
      AddEmbedding(database.Path, ids[index], fixture.Embeddings[index], items[index].GetProperty("sharp").GetDouble());
    }

    var signals = new FixedSignals();
    var stages = new Stages(database.Path, runtime, new FixedSetup(setup), vocabularies, signals);
    RunLaneBatch(stages.Read, database.Path, ids);
    RunLaneBatch(stages.Detect, database.Path, ids);
    RunLaneBatch(stages.Assess, database.Path, ids);
    RunLaneBatch(stages.Update, database.Path, ids);
    RunLaneBatch(stages.Score, database.Path, ids);
    return new ReadLibraryState(database, runtime, stages, signals, ids, vocabularies);
  }

  internal sealed class ReadLibraryState(ThumbnailTestSupport.TestDatabase database, ModelRuntime runtime, Stages stages, FixedSignals signals, IReadOnlyList<string> ids, ImageReadingVocabularies vocabularies) : IDisposable
  {
    public ThumbnailTestSupport.TestDatabase Database { get; } = database;

    public Stages Stages { get; } = stages;

    public FixedSignals Signals { get; } = signals;

    public IReadOnlyList<string> Ids { get; } = ids;

    public ImageReading Reading(string id)
    {
      using var connection = PipelineSqlite.OpenRead(Database.Path);
      return ImageReadingStore.FindReading(connection, id, vocabularies)!.Reading;
    }

    public void Dispose()
    {
      runtime.Dispose();
      Database.Dispose();
    }
  }
}
