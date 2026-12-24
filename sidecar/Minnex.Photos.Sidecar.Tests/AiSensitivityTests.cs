using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using static AiTestSupport;

/// <summary>
/// The sensitivity assessment as a derivation of stored values: the person gate from the face state,
/// the detector's reading arriving after the assessment, the user's overrides written through the
/// intent service with the classifier state it records, a settings change that switches the stored
/// level columns and moves the pick scores by the penalty, and the AI keyword a rejection names.
/// </summary>
internal static class AiSensitivityTests
{
  private const string StatisticsId = "siglip2-base-patch16-224@test";

  private static void Require(bool condition, string message) => AiTestSupport.Require(condition, message);

  public static void Run(string repoRoot)
  {
    var fixture = ReadingsTestSupport.ReferenceFixture.Load(repoRoot);
    var vocabularies = FixtureVocabularies(fixture);
    SensitivityOffByDefaultHidesPenaltiesAndRederivesWhenTurnedOn(vocabularies);
    UpgradeMigrationPreservesExistingBlurOrHideSetting();
    PersonGateFollowsTheFaceState(vocabularies);
    DetectorReadingArrivingLaterAssessesAgain(vocabularies);
    OverridesAreRecordedWithTheClassifierStateAndApplied(vocabularies);
    SettingsChangeSwitchesTheStoredLevelsWithoutReading(vocabularies);
    RejectedLabelsAreTheItemsKeywordsAndTags(fixture, vocabularies);
    TheSetupRuleFollowsTheAssessor(vocabularies);
    Console.WriteLine("Image reading sensitivity tests passed.");
  }

  /// <summary>
  /// By default sensitivity detection is off: nothing is flagged, no pick-score penalty applies, and turning
  /// sensitivity on later immediately re-derives stored readings without re-running models; turning it back off
  /// clears penalties and veils while keeping stored overrides intact.
  /// </summary>
  private static void SensitivityOffByDefaultHidesPenaltiesAndRederivesWhenTurnedOn(ImageReadingVocabularies vocabularies)
  {
    using var library = new SyntheticLibrary(vocabularies, enableSensitivity: false);
    library.Add("clean", Scores());
    library.Add("flagged", Scores(("violence_or_threat", 0.9)));
    library.Derive("clean", "flagged");
    var rowsOff = library.Rows();
    Require(rowsOff["flagged"] is { Assessed: true, State: "not_sensitive", OutOfSight: false }, "With sensitivity off, high readings stay not_sensitive and not out of sight.");
    var scoreClean = library.PickScore("clean");
    var scoreFlagged = library.PickScore("flagged");
    Require(Math.Abs(scoreFlagged - scoreClean) < 1e-6, "With sensitivity off, no pick-score penalty applies.");

    var (intent, _) = LibraryIdentityIntent.Create(library.Database.Path, "host_test", () => Now, new AiIntentEvidence(vocabularies));
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.enabled", value = true }, surface: "settings"));
    var enabledChanges = library.ApplySettings();
    var rowsOn = library.Rows();
    Require(enabledChanges.WholeLibrary && rowsOn["flagged"] is { Assessed: true, State: "blurred", OutOfSight: false }, "Turning sensitivity on re-derives stored readings at default Standard + Blur.");
    Require(library.PickScore("flagged") == scoreFlagged - PickScores.SensitivePenalty, "Turning sensitivity on applies the pick-score penalty.");

    intent.Execute(IntentTestLibrary.Request("setSensitivity", new { state = "sensitive" }, new[] { "clean" }));
    library.Derive("clean");
    Require(library.Rows()["clean"] is { State: "blurred", OverrideState: "sensitive" }, "Manual override applies while sensitivity is on.");

    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.enabled", value = false }, surface: "settings"));
    library.ApplySettings();
    var rowsBackOff = library.Rows();
    Require(rowsBackOff["flagged"] is { State: "not_sensitive", OutOfSight: false } && rowsBackOff["clean"] is { State: "not_sensitive", OutOfSight: false }, "Turning sensitivity back off clears flagged states and overrides.");
    Require(Math.Abs(library.PickScore("flagged") - scoreFlagged) < 1e-6 && Math.Abs(library.PickScore("clean") - scoreClean) < 1e-6, "Turning sensitivity off clears all pick-score penalties.");

    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.enabled", value = true }, surface: "settings"));
    library.ApplySettings();
    Require(library.Rows()["clean"] is { State: "blurred", OverrideState: "sensitive" }, "Stored overrides return when sensitivity is enabled again.");
  }

  /// <summary>
  /// Libraries upgraded from releases prior to <c>sensitive.enabled</c> keep sensitivity checking on if the user
  /// had explicitly configured <c>sensitive.flagged</c> to <c>blur</c> or <c>hide</c>, while <c>show</c> or fresh
  /// libraries stay off by default.
  /// </summary>
  private static void UpgradeMigrationPreservesExistingBlurOrHideSetting()
  {
    foreach (var (flaggedValue, existingEnabled, expectedChecking) in new (string, string?, bool)[]
    {
      ("\"hide\"", null, true),
      ("\"blur\"", null, true),
      ("\"show\"", null, false),
      ("\"blur\"", "false", false),
    })
    {
      using var database = ThumbnailTestSupport.CreateDatabase();
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using (var tx = connection.BeginTransaction())
      using (var command = connection.CreateCommand())
      {
        command.Transaction = tx;
        command.CommandText = """
            DELETE FROM library_settings WHERE key IN ('sensitive.enabled', 'sensitive.flagged');
            INSERT INTO library_settings (key, value, change_id, updated_at)
            VALUES ('sensitive.flagged', $flagged, 'upgrade', '2026-01-01T00:00:00Z');
            """;
        command.Parameters.AddWithValue("$flagged", flaggedValue);
        command.ExecuteNonQuery();
        if (existingEnabled is not null)
        {
          command.Parameters.Clear();
          command.CommandText = "INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', $enabled, 'upgrade', '2026-01-01T00:00:00Z');";
          command.Parameters.AddWithValue("$enabled", existingEnabled);
          command.ExecuteNonQuery();
        }

        // Re-running LibrarySchema.Apply simulates upgrading an existing library on boot.
        LibrarySchema.Apply(command);
        tx.Commit();
      }

      var settings = SensitivitySettingsStore.Read(connection);
      Require(settings.Checking == expectedChecking,
          $"Library with sensitive.flagged={flaggedValue}, sensitive.enabled={existingEnabled ?? "<unset>"} should resolve to Checking={expectedChecking}, got {settings.Checking}.");
    }
  }

  /// <summary>
  /// Faces detected, or face detection pending for the revision, lower the paired bar to the person
  /// bar; nobody in the photo keeps the higher bar; a context keyword lowers it further.
  /// </summary>
  private static void PersonGateFollowsTheFaceState(ImageReadingVocabularies vocabularies)
  {
    using var library = new SyntheticLibrary(vocabularies);
    library.Add("nobody", Scores(("explicit_exposure", 0.006)));
    library.Add("faces", Scores(("explicit_exposure", 0.006)));
    library.Add("pending", Scores(("explicit_exposure", 0.01)));
    library.Add("beach", Scores(("partial_exposure", 0.003)), ("subject", "selfie"), ("scene", "beach"));
    library.Signals.Values["faces"] = AiItemSignal.Unknown with { Faces = FaceDetectionState.Faces };
    library.Signals.Values["pending"] = AiItemSignal.Unknown with { Faces = FaceDetectionState.Pending };
    library.Derive("nobody", "faces", "pending", "beach");
    var rows = library.Rows();
    Require(rows["nobody"].At(SensitivityLevel.Strictest)!.ClassifierState == "not_sensitive", "Nobody in the photo: 0.006 stays under the nobody bar of 0.02 at Strictest.");
    Require(rows["faces"].At(SensitivityLevel.Strictest)!.ClassifierState == "needs_review" && rows["faces"].PersonPresent == true && rows["faces"].Faces == "faces", "A detected face: 0.006 reaches the person bar of 0.005 and the item needs review.");
    Require(rows["pending"].At(SensitivityLevel.Strictest)!.ClassifierState != "not_sensitive" && rows["pending"].Faces == "pending", "Face detection that has not run counts as someone in the photo.");
    Require(rows["beach"].At(SensitivityLevel.Strictest)!.Categories.SequenceEqual(new[] { "partial_exposure" }) && rows["beach"].ContextPresent == true, "A person in a context: 0.003 reaches the context bar of 0.002.");
    Require(rows["beach"].At(SensitivityLevel.Standard)!.ClassifierState == "not_sensitive", "At Standard the same reading is under every bar.");
    Require(rows.Values.All(row => row.State == row.At(SensitivityLevel.Strictest)!.ClassifierState), "Without overrides the state is the classifier's at the default level.");
  }

  /// <summary>
  /// An item assessed while the detector was not installed stays assessed after it is installed, and
  /// is assessed again with the reading when it arrives; an item that arrives later waits for it.
  /// </summary>
  private static void DetectorReadingArrivingLaterAssessesAgain(ImageReadingVocabularies vocabularies)
  {
    using var library = new SyntheticLibrary(vocabularies);
    library.Add("early", Scores());
    library.Derive("early");
    Require(library.Rows()["early"] is { Assessed: true, Detector: "not_installed" }, "Without the detector an item is assessed without it.");
    library.DetectorInstalled = true;
    library.Derive("early");
    Require(library.Rows()["early"] is { Assessed: true, Detector: "not_installed" }, "Installing the detector does not take an assessed item back to not assessed.");
    library.Add("late", Scores());
    library.Derive("late");
    Require(library.Rows()["late"] is { Assessed: false, NotAssessedReason: "waiting_for_detector" }, "An item that arrives after the detector is installed waits for its reading.");

    library.AddDetectorReading("early", 0.3);
    library.AddDetectorReading("late", 0.3);
    library.Derive("early", "late");
    var rows = library.Rows();
    foreach (var id in new[] { "early", "late" })
    {
      Require(rows[id] is { Assessed: true, Detector: "read" } && rows[id].DetectorModelId == ModelCatalog.SensitivityDetectorId, $"{id}: the detector's reading is used once it arrives.");
      Require(rows[id].At(SensitivityLevel.Strictest)!.Categories.SequenceEqual(new[] { "sensitivity_detector" }), $"{id}: a detector reading of 0.3 flags at Strictest (bar 0.25).");
      Require(rows[id].At(SensitivityLevel.Strict)!.ClassifierState == "not_sensitive", $"{id}: a detector reading of 0.3 does not flag at Strict (bar 0.5).");
      Require(rows[id].At(SensitivityLevel.Strictest)!.ClassifierState == "blurred", $"{id}: 0.3 is over the blur bar of 0.12.");
    }
  }

  /// <summary>
  /// setSensitivity records the classifier's state at the library's level; the derivation applies the
  /// override on top of the classifier, keeps the flagged categories, veils a hidden item and moves
  /// its pick score by the penalty; clearSensitivity gives the classifier's state back.
  /// </summary>
  private static void OverridesAreRecordedWithTheClassifierStateAndApplied(ImageReadingVocabularies vocabularies)
  {
    using var library = new SyntheticLibrary(vocabularies);
    library.Add("clean", Scores());
    library.Add("flagged", Scores(("graphic_injury_or_gore", 0.15)));
    library.Add("unread", scores: null);
    library.Derive("clean", "flagged", "unread");
    var (intent, _) = LibraryIdentityIntent.Create(library.Database.Path, "host_test", () => Now, new AiIntentEvidence(vocabularies));
    var cleanScore = library.PickScore("clean");

    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "hide" }, surface: "settings"));
    intent.Execute(IntentTestLibrary.Request("setSensitivity", new { state = "sensitive" }, new[] { "clean", "unread" }));
    Require(Scalar<string>(library.Database.Path, "SELECT classifier_state_at_override FROM sensitive_content_overrides WHERE minnex_item_id = 'clean';") == "not", "The override records the classifier's state at the time.");
    Require(Scalar<string>(library.Database.Path, "SELECT classifier_state_at_override FROM sensitive_content_overrides WHERE minnex_item_id = 'unread';") is null, "An item that is not assessed has no classifier state to record.");
    intent.Execute(IntentTestLibrary.Request("setSensitivity", new { state = "not" }, new[] { "flagged" }));
    Require(Scalar<string>(library.Database.Path, "SELECT classifier_state_at_override FROM sensitive_content_overrides WHERE minnex_item_id = 'flagged';") == "blurred", "A flagged item's override records blurred.");
    var changes = library.Derive("clean", "flagged", "unread");
    var rows = library.Rows();
    Require(rows["clean"] is { State: "blurred", OutOfSight: true, OverrideState: "sensitive" }, "Sensitive under Hide: the state is blurred and the item is out of sight.");
    Require(rows["flagged"] is { State: "not_sensitive", OutOfSight: false } && rows["flagged"].At(SensitivityLevel.Strictest)!.Categories.SequenceEqual(new[] { "graphic_injury_or_gore" }), "Not sensitive wins over the classifier, and the flagged category stays.");
    Require(rows["unread"] is { Assessed: false, OutOfSight: false, State: null }, "An override on an item that is not assessed takes effect when it is assessed.");
    Require(library.PickScore("clean") == cleanScore - PickScores.SensitivePenalty, "A sensitive-overridden item carries the pick penalty.");
    Require(changes.Sensitive.Contains("clean") && changes.Sensitive.Contains("flagged") && changes.PickScores.Contains("clean"), "The changed states and pick scores are reported for publishing.");

    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "show" }, surface: "settings"));
    library.ApplySettings();
    Require(library.Rows()["clean"] is { State: "blurred", OutOfSight: false, OverrideState: "sensitive" }, "Sensitive under Show: display follows Settings, so it is no longer out of sight.");

    intent.Execute(IntentTestLibrary.Request("clearSensitivity", null, new[] { "clean" }));
    library.Derive("clean");
    Require(library.Rows()["clean"] is { State: "not_sensitive", OutOfSight: false, OverrideState: null } && library.PickScore("clean") == cleanScore, "Reset: the classifier's state and the score come back.");
  }

  /// <summary>
  /// A level change switches every item to the stored columns of the new level and writes only the
  /// items whose state changes; a flagged display change veils or unveils the flagged items; the pick
  /// scores move by exactly the penalty. The next stage batch applies a change the dispatcher has not.
  /// </summary>
  private static void SettingsChangeSwitchesTheStoredLevelsWithoutReading(ImageReadingVocabularies vocabularies)
  {
    using var library = new SyntheticLibrary(vocabularies);
    library.Add("strictest_only", Scores(("violence_or_threat", 0.04)));
    library.Add("everywhere", Scores(("violence_or_threat", 0.9)));
    library.Add("clean", Scores());
    // Flagged items blur by default; this test starts with them hidden.
    var (setup, _) = LibraryIdentityIntent.Create(library.Database.Path, "host_test", () => Now, new AiIntentEvidence(vocabularies));
    setup.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "hide" }, surface: "settings"));
    library.Derive("strictest_only", "everywhere", "clean");
    var before = library.Rows();
    var scores = new[] { "strictest_only", "everywhere", "clean" }.ToDictionary(id => id, library.PickScore);
    Require(before["strictest_only"] is { State: "needs_review", OutOfSight: true } && before["everywhere"] is { State: "blurred", OutOfSight: true }, "Flagged items are out of sight at Strictest with flagged items hidden.");
    var (intent, _) = LibraryIdentityIntent.Create(library.Database.Path, "host_test", () => Now, new AiIntentEvidence(vocabularies));

    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.level", value = "standard" }, surface: "settings"));
    var changes = library.ApplySettings();
    var rows = library.Rows();
    Require(rows["strictest_only"] is { State: "not_sensitive", OutOfSight: false } && rows["everywhere"] is { State: "blurred", OutOfSight: true }, "At Standard, 0.04 is not flagged and 0.9 still is.");
    Require(changes.Sensitive.SequenceEqual(new[] { "strictest_only" }) && changes.WholeLibrary, "Only the item whose state changed is written, and the change is library-wide.");
    Require(library.PickScore("strictest_only") == scores["strictest_only"] + PickScores.SensitivePenalty && library.PickScore("everywhere") == scores["everywhere"], "The pick scores move by the penalty where the state moved, and only there.");
    Require(library.ApplySettings() is { Any: false }, "Settings that were applied change nothing when applied again.");

    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "blur" }, surface: "settings"));

    // The next assessment batch applies the new settings before it assesses.
    library.Derive("clean");
    Require(library.Rows()["everywhere"] is { State: "blurred", OutOfSight: false }, "With flagged items blurred, a blurred item is no longer out of sight.");
    intent.Execute(IntentTestLibrary.Request("setSensitivity", new { state = "sensitive" }, new[] { "clean" }));
    library.Derive("clean");
    Require(library.Rows()["clean"] is { State: "blurred", OutOfSight: false, OverrideState: "sensitive" }, "A sensitive-overridden item follows Blur display (not out of sight).");
    Require(Scalar<string>(library.Database.Path, "SELECT level_at_override FROM sensitive_content_overrides WHERE minnex_item_id = 'clean';") == "standard", "The override records the level in force.");
    intent.Execute(IntentTestLibrary.Request("settings.set", new { key = "sensitive.flagged", value = "hide" }, surface: "settings"));
    library.ApplySettings();
    Require(library.Rows()["clean"] is { State: "blurred", OutOfSight: true, OverrideState: "sensitive" }, "Under Hide display, the sensitive-overridden item is out of sight.");
  }

  /// <summary>rejectAiKeyword takes away a curated keyword or a tag of the item by its label, letter case ignored, and nothing else.</summary>
  private static void RejectedLabelsAreTheItemsKeywordsAndTags(ReadingsTestSupport.ReferenceFixture fixture, ImageReadingVocabularies vocabularies)
  {
    using var library = new SyntheticLibrary(vocabularies);
    var tags = vocabularies.Tags!;
    var carTag = tags.Labels.Select((label, index) => (label, index)).First(entry => vocabularies.ConceptByLabel(ImageReadingVocabularies.LabelKey(entry.label)) is not null);
    var openTag = tags.Labels.Select((label, index) => (label, index)).First(entry => vocabularies.ConceptByLabel(ImageReadingVocabularies.LabelKey(entry.label)) is null);
    library.Add("photo", Scores(), new[] { ("subject", "dog") }, new[] { carTag.index, openTag.index });
    var evidence = new AiIntentEvidence(vocabularies);
    using var connection = PipelineSqlite.OpenRead(library.Database.Path);
    using var ctx = new IntentSqlContext(connection);
    Require(evidence.AiLabel(ctx, "photo", "DOG") == new IntentAiLabel("Dog", "dog"), "A curated keyword is found by its label, letter case ignored.");
    var concept = vocabularies.ConceptByLabel(ImageReadingVocabularies.LabelKey(carTag.label))!;
    Require(evidence.AiLabel(ctx, "photo", carTag.label.ToUpperInvariant()) == new IntentAiLabel(concept.Label, concept.Id), "A tag that names a curated keyword is that keyword.");
    Require(evidence.AiLabel(ctx, "photo", openTag.label) == new IntentAiLabel(openTag.label, null), "An open tag is found by its label.");
    Require(evidence.AiLabel(ctx, "photo", "no such label") is null, "A label the item does not have is not found.");

    var (intent, _) = LibraryIdentityIntent.Create(library.Database.Path, "host_test", () => Now, evidence);
    intent.Execute(IntentTestLibrary.Request("rejectAiKeyword", new { label = "dog" }, new[] { "photo" }));
    Require(Scalar<string>(library.Database.Path, "SELECT concept_id FROM media_keywords WHERE minnex_item_id = 'photo' AND removed_by_user = 1;") == "dog", "The rejection records the curated keyword's concept.");
    var failed = false;
    try
    {
      intent.Execute(IntentTestLibrary.Request("rejectAiKeyword", new { label = "no such label" }, new[] { "photo" }));
    }
    catch (IntentValidationException)
    {
      failed = true;
    }

    Require(failed, "A label that is not an AI keyword or tag of the item is refused.");
  }

  /// <summary>
  /// What the setup page says of a missing pack of the check is what the assessor does: without the classifier's
  /// reading no photo is assessed, and without the detector a photo with a reading is.
  /// </summary>
  private static void TheSetupRuleFollowsTheAssessor(ImageReadingVocabularies vocabularies)
  {
    var assessor = new SensitivityAssessor(vocabularies.Policy);
    var reading = new ImageReading(
        ModelCatalog.SiglipBaseId, vocabularies.Vocabulary.Id, vocabularies.Policy.Id, StatisticsId, vocabularies.Tags?.Id,
        Array.Empty<KeywordReading>(), new ContentTypeReading("photo", 0.9), Array.Empty<int>(), 0.01, 100, null, Scores(("explicit_exposure", 0.001)));
    var withoutClassifier = assessor.Assess(new SensitivityInputs(null, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), SensitivityLevel.Strictest, checking: true);
    var withoutDetector = assessor.Assess(new SensitivityInputs(reading, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), SensitivityLevel.Strictest, checking: true);
    Require(!withoutClassifier.Assessed, "Without the classifier photos are not checked.");
    Require(withoutDetector.Assessed, "Without the detector photos are checked.");
  }

  private static IReadOnlyDictionary<string, double> Scores(params (string Category, double Score)[] scores)
  {
    var all = SensitivePolicy.LoadDefault().Categories.ToDictionary(category => category.Id, _ => 0.0001, StringComparer.Ordinal);
    foreach (var (category, score) in scores)
    {
      all[category] = score;
    }

    return all;
  }

  /// <summary>A library of minnex items whose readings are written directly, to assess them under chosen inputs.</summary>
  internal sealed class SyntheticLibrary : IDisposable
  {
    private readonly ImageReadingVocabularies vocabularies;
    private readonly SensitivityDerivation derivation;
    private readonly string tier;

    /// <param name="signals">What the assessment reads of faces and look-alikes; the test's own <see cref="Signals"/> when not given.</param>
    public SyntheticLibrary(ImageReadingVocabularies vocabularies, IAiItemSignals? signals = null, bool enableSensitivity = true, string level = "strictest", string flagged = "show")
    {
      this.vocabularies = vocabularies;
      Database = ThumbnailTestSupport.CreateDatabase();
      if (enableSensitivity)
      {
        Execute(Database.Path, """
            INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES
              ('sensitive.enabled', 'true', 'c_init', '2026-01-01T00:00:00.000Z'),
              ('sensitive.level', $level, 'c_init', '2026-01-01T00:00:00.000Z'),
              ('sensitive.flagged', $flagged, 'c_init', '2026-01-01T00:00:00.000Z');
            """, ("$level", $"\"{level}\""), ("$flagged", $"\"{flagged}\""));
      }
      tier = WriteTier(Path.Combine(Database.Root, "tiers"), "medium.jpg");
      var statistics = new ReferenceStatisticsStore();
      var pickScores = new PickScoreDerivation(statistics, signals ?? Signals, () => Now);
      derivation = new SensitivityDerivation(vocabularies, () => DetectorInstalled, signals ?? Signals, pickScores, () => Now);
    }

    public ThumbnailTestSupport.TestDatabase Database { get; }

    public SensitivityDerivation Derivation => derivation;

    public FixedSignals Signals { get; } = new();

    public bool DetectorInstalled { get; set; }

    /// <summary>Adds a minnex item with a reading of its shown revision (none when <paramref name="scores"/> is none).</summary>
    public void Add(string id, IReadOnlyDictionary<string, double>? scores, params (string Group, string ConceptId)[] keywords) =>
        Add(id, scores, keywords, Array.Empty<int>());

    public void Add(string id, IReadOnlyDictionary<string, double>? scores, (string Group, string ConceptId)[] keywords, int[] tags)
    {
      AddItem(Database.Path, Database.Root, id, tier);
      if (scores is null)
      {
        return;
      }

      AddEmbedding(Database.Path, id, new sbyte[768], 100);
      var reading = new ImageReading(
          ModelCatalog.SiglipBaseId,
          vocabularies.Vocabulary.Id,
          vocabularies.Policy.Id,
          StatisticsId,
          vocabularies.Tags?.Id,
          keywords.Select(keyword => new KeywordReading(keyword.Group, keyword.ConceptId, 0.05, 2.5)).ToArray(),
          new ContentTypeReading("photo", 0.9),
          tags,
          0.01,
          100,
          null,
          scores);
      using var connection = PipelineSqlite.OpenReadWrite(Database.Path);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      ImageReadingStore.UpsertReading(command, id, id, reading, vocabularies, ReadImageStageExecutor.StageVersion, "2026-09-29T11:45:00.000Z");
      transaction.Commit();
    }

    public void AddDetectorReading(string id, double score)
    {
      using var connection = PipelineSqlite.OpenReadWrite(Database.Path);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      ImageReadingStore.UpsertSensitivityDetector(command, new StoredSensitivityDetectorReading(id, ImageReadingStore.ReadState, score, null, ModelCatalog.SensitivityDetectorId, "8587de9", id, ThumbnailTiers.Medium, null, DetectSensitivityStageExecutor.StageVersion, "2026-09-29T11:50:00.000Z"));
      transaction.Commit();
    }

    public SensitivityChanges Derive(params string[] ids) => Write(command => derivation.Derive(command, ids));

    public SensitivityChanges ApplySettings() => Write(derivation.ApplySettings);

    public IReadOnlyDictionary<string, ItemSensitivityRow> Rows()
    {
      using var connection = PipelineSqlite.OpenRead(Database.Path);
      using var command = connection.CreateCommand();
      command.CommandText = $"{ItemSensitivityRow.Select};";
      var rows = new Dictionary<string, ItemSensitivityRow>(StringComparer.Ordinal);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var row = ItemSensitivityRow.Read(reader);
        rows[row.MinnexItemId] = row;
      }

      return rows;
    }

    public double PickScore(string id) => Scalar<double>(Database.Path, "SELECT pick_score FROM pick_scores WHERE minnex_item_id = $id;", ("$id", id));

    public void Dispose() => Database.Dispose();

    private SensitivityChanges Write(Func<SqliteCommand, SensitivityChanges> write)
    {
      using var connection = PipelineSqlite.OpenReadWrite(Database.Path);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var changes = write(command);
      transaction.Commit();
      return changes;
    }
  }
}
