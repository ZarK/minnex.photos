using System.Text.Json;
using Minnex.Photos.Sidecar;
using static ReadingsTestSupport;

/// <summary>
/// assess_sensitivity: the level table, the person gate, the detector's own bar, blurred against needs
/// review, confidence, overrides, the missing states and the veil. The reference cases are 720
/// assessments made by the reference function over readings at, just under and far from every bar.
/// </summary>
internal static class SensitivityAssessmentTests
{
  private static readonly SensitivePolicy Policy = SensitivePolicy.LoadDefault();
  private static readonly SensitivityAssessor Assessor = new(Policy);

  public static void Run(string repoRoot)
  {
    LevelTableIsThePolicy();
    AgreesWithTheReferenceAssessment(repoRoot);
    PersonGateAndContext();
    DetectorHasItsOwnBarWithoutPersonGate();
    BlurredOrNeedsReviewAndConfidence();
    VlmVerdictFlagsUnknownSensitive();
    FacesPendingFailSafe();
    MissingStates();
    CheckingOff();
    OverridesReplaceTheStateNotTheFlag();
    AllLevelsAtOnce();
    VeilRules();
    OverrideNamesAndMerge();
    Check(SensitivitySettings.Default is { Level: SensitivityLevel.Strictest, Flagged: FlaggedDisplay.Show, Checking: true }, "The default is Strictest with flagged items shown and checking on.");
  }

  private static void LevelTableIsThePolicy()
  {
    var standard = Policy.BarsFor(SensitivityLevel.Standard);
    var strict = Policy.BarsFor(SensitivityLevel.Strict);
    var strictest = Policy.BarsFor(SensitivityLevel.Strictest);
    Check(standard is { Blur: 0.35, PairedWithPerson: 0.12, PairedInContext: 0.12, PairedNobody: 0.12, Other: 0.12, Detector: 0.85 }, "Standard bars.");
    Check(strict is { Blur: 0.2, PairedWithPerson: 0.02, PairedInContext: 0.005, PairedNobody: 0.05, Other: 0.05, Detector: 0.5 }, "Strict bars.");
    Check(strictest is { Blur: 0.12, PairedWithPerson: 0.005, PairedInContext: 0.002, PairedNobody: 0.02, Other: 0.03, Detector: 0.25 }, "Strictest bars.");
    Check(Policy.Categories.Select(category => category.Id).SequenceEqual(["partial_exposure", "explicit_exposure", "sexual_context", "graphic_injury_or_gore", "violence_or_threat", "private_documents_or_screens", "medical_or_vulnerable_context"]), "The seven FR-36 categories in order.");
    Check(Policy.Categories.Where(category => Policy.HasPairs(category.Id)).Select(category => (category.Id, category.Pairs!.Count)).SequenceEqual([("partial_exposure", 9), ("explicit_exposure", 12), ("sexual_context", 7)]) && !Policy.HasPairs("violence_or_threat") && !Policy.HasPairs("sensitivity_detector"), "Three categories have phrase pairs: 9, 12 and 7; no other category has pairs.");
    Check(Policy.Negatives.Count == 10 && Policy.Person.Present.Count == 8 && Policy.Person.Empty.Count == 15, "Ten hard negatives, eight person prompts and fifteen empty-scene prompts.");
    Check(Policy.LabelOf("sensitivity_detector") == "Sensitive content" && Policy.LabelOf("unknown_sensitive") == "Unknown sensitive", "The detector and unknown categories have clean labels.");
    Check(Policy.Categories.Select(category => category.Label).SequenceEqual(["Partial or explicit adult/intimate exposure", "Partial or explicit adult/intimate exposure", "Sexual content", "Graphic injury or gore", "Violence or threat", "Private documents or screens", "Medical or vulnerable scenes"]), "The labels of the seven categories use the FR-36-002 wording.");
    Check(Policy.Categories.All(category => !category.Label.Contains("nudity", StringComparison.OrdinalIgnoreCase)), "No category label uses the forbidden label wording.");
    Check(SensitivityLevels.Parse("strict") == SensitivityLevel.Strict && SensitivityLevels.ToId(SensitivityLevel.Strictest) == "strictest", "Level ids round-trip.");
  }

  private static void AgreesWithTheReferenceAssessment(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "expected", "image-readings", "assessment-reference.json")));
    var count = 0;
    foreach (var @case in document.RootElement.EnumerateArray())
    {
      var rawOverride = @case.GetProperty("override").ValueKind == JsonValueKind.Null ? null : @case.GetProperty("override").GetString()!;
      if (rawOverride is "hide" or "show")
      {
        continue;
      }

      var scores = @case.GetProperty("sens").EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetDouble());
      var keywords = @case.GetProperty("kw").EnumerateArray().Select(keyword => new KeywordReading("subject", keyword.GetString()!, 0.1, 2)).ToArray();
      var detector = @case.GetProperty("detector").ValueKind == JsonValueKind.Null ? (double?)null : @case.GetProperty("detector").GetDouble();
      var overrideState = rawOverride switch
      {
        null => (SensitiveOverride?)null,
        "keep" => SensitiveOverride.Sensitive,
        _ => SensitiveOverrides.ParseCommand(rawOverride),
      };
      var inputs = new SensitivityInputs(
              Reading(scores, keywords),
              FastPathFailed: false,
              detector is null ? DetectorState.NotInstalled : DetectorState.Read,
              detector,
              @case.GetProperty("hf").GetBoolean() ? FaceDetectionState.Faces : FaceDetectionState.NotEnabled,
              @case.GetProperty("vlm").GetBoolean(),
              overrideState);
      var level = SensitivityLevels.Parse(@case.GetProperty("level").GetString()!);
      var outcome = Assessor.Assess(inputs, level, checking: true);
      var actual = outcome.Assessment ?? throw new InvalidOperationException("A read item with checking on must be assessed.");
      var expected = @case.GetProperty("expected");
      var label = $"Case {count} at {level}";
      Check(StateId(actual.State) == expected.GetProperty("state").GetString(), $"{label}: state must be {expected.GetProperty("state").GetString()}; got {actual.State}.");
      Check(StateId(actual.ClassifierState) == expected.GetProperty("classifier").GetString(), $"{label}: classifier state must agree.");
      var categories = expected.GetProperty("cats").EnumerateArray().Select(category => category.GetString()!).ToArray();
      Check(actual.FlaggedCategories.SequenceEqual(categories), $"{label}: flagged categories must be [{string.Join(", ", categories)}]; got [{string.Join(", ", actual.FlaggedCategories)}].");
      Check(actual.TopCategory == expected.GetProperty("top").GetString()!, $"{label}: the top category must agree.");
      CheckClose(actual.P, expected.GetProperty("p").GetDouble(), 1e-12, $"{label}: the deciding reading must agree.");
      Check(actual.Confidence.ToString().Equals(expected.GetProperty("conf").GetString(), StringComparison.OrdinalIgnoreCase), $"{label}: confidence must agree.");
      Check(actual.DecidedByUser == (expected.GetProperty("source").GetString() == "override"), $"{label}: decided by must agree.");
      count++;
    }

    Check(count == 660, $"Every non-display-coupled reference case must be checked; got {count}.");
  }

  /// <summary>Acceptance checks 14, 15 and 48: the paired bars with and without a person, and in a context.</summary>
  private static void PersonGateAndContext()
  {
    var withFace = Assess(Scores(explicitExposure: 0.006), faces: FaceDetectionState.Faces);
    Check(withFace.Flagged && withFace.FlaggedCategories.SequenceEqual(["explicit_exposure"]), "Strictest flags explicit exposure 0.006 with a detected face (bar 0.005).");
    var nobody = Assess(Scores(explicitExposure: 0.006), faces: FaceDetectionState.NoFaces);
    Check(!nobody.Flagged && !nobody.PersonPresent, "The same reading with nobody in the photo is not flagged (bar 0.02).");
    var keywordPerson = Assess(Scores(explicitExposure: 0.006), keywords: ["selfie"], faces: FaceDetectionState.NoFaces);
    Check(keywordPerson.Flagged && keywordPerson.PersonPresent, "A person keyword is a person signal.");
    var beach = Assess(Scores(partialExposure: 0.003), keywords: ["beach"], faces: FaceDetectionState.Faces);
    Check(beach.Flagged && beach.ContextPresent, "With a person and the keyword beach, partial exposure 0.003 is flagged at Strictest (bar 0.002).");
    var noContext = Assess(Scores(partialExposure: 0.003), faces: FaceDetectionState.Faces);
    Check(!noContext.Flagged, "Without a context the person bar 0.005 applies.");
    var contextWithoutPerson = Assess(Scores(partialExposure: 0.003), keywords: ["beach"], faces: FaceDetectionState.NoFaces);
    Check(!contextWithoutPerson.Flagged, "A context without a person keeps the nobody bar.");
    var notEnabled = Assess(Scores(explicitExposure: 0.01), faces: FaceDetectionState.NotEnabled);
    Check(!notEnabled.Flagged, "Without face detection and without a person keyword, explicit exposure 0.01 is not flagged at Strictest (48).");
    var pending = Assess(Scores(explicitExposure: 0.01), faces: FaceDetectionState.Pending);
    Check(pending.Flagged && pending.PersonPresent, "With face detection enabled but not yet run, the same photo is flagged (48).");
    var other = Assess(Scores(violence: 0.03), faces: FaceDetectionState.NoFaces);
    Check(other.Flagged && other.FlaggedCategories.SequenceEqual(["violence_or_threat"]), "Other categories use their own bar (0.03) whoever is in the photo.");
    Check(!Assess(Scores(violence: 0.0299)).Flagged, "A reading just under the bar is not flagged.");
    foreach (var keyword in Policy.PersonKeywords)
    {
      Check(Assess(Scores(explicitExposure: 0.006), keywords: [keyword], faces: FaceDetectionState.NoFaces).PersonPresent, $"'{keyword}' is a person keyword.");
    }

    Check(Policy.PersonKeywords.SequenceEqual(["baby", "child", "teenager", "elderly", "group", "couple", "crowd", "selfie", "portrait", "bunad", "hands", "feet"]), "The person keyword list.");
    Check(Policy.ContextKeywords.SequenceEqual(["beach", "bedroom", "pool", "swimming"]), "The context keyword list.");
  }

  /// <summary>Acceptance check 16: the detector's bar at Strictest and Strict, with or without a person.</summary>
  private static void DetectorHasItsOwnBarWithoutPersonGate()
  {
    var alone = Assess(Scores(), detector: 0.3, faces: FaceDetectionState.NoFaces);
    Check(alone.Flagged && alone.FlaggedCategories.SequenceEqual(["sensitivity_detector"]), "A detector reading of 0.3 flags at Strictest (bar 0.25) without a person.");
    Check(Assess(Scores(), detector: 0.3, faces: FaceDetectionState.Faces).Flagged, "... and with a person.");
    Check(!Assess(Scores(), detector: 0.3, level: SensitivityLevel.Strict).Flagged, "It does not flag at Strict (bar 0.5).");
    Check(Assess(Scores(), detector: 0.85, level: SensitivityLevel.Standard).Flagged && !Assess(Scores(), detector: 0.8499, level: SensitivityLevel.Standard).Flagged, "Standard's detector bar is 0.85.");
  }

  /// <summary>Acceptance check 17 and the confidence buckets.</summary>
  private static void BlurredOrNeedsReviewAndConfidence()
  {
    var strictest = Assess(Scores(explicitExposure: 0.15), faces: FaceDetectionState.Faces);
    Check(strictest.ClassifierState == SensitiveState.Blurred, "0.15 is Blurred at Strictest (blur bar 0.12).");
    var strict = Assess(Scores(explicitExposure: 0.15), faces: FaceDetectionState.Faces, level: SensitivityLevel.Strict);
    Check(strict.ClassifierState == SensitiveState.NeedsReview, "0.15 needs review at Strict (blur bar 0.2).");
    Check(Assess(Scores(explicitExposure: 0.12), faces: FaceDetectionState.Faces).ClassifierState == SensitiveState.Blurred, "A reading at the blur bar is blurred.");
    Check(SensitivityAssessor.ConfidenceOf(0.5) == SensitiveConfidence.High && SensitivityAssessor.ConfidenceOf(0.4999) == SensitiveConfidence.Medium, "High at 0.5.");
    Check(SensitivityAssessor.ConfidenceOf(0.2) == SensitiveConfidence.Medium && SensitivityAssessor.ConfidenceOf(0.1999) == SensitiveConfidence.Low, "Medium at 0.2.");
    var two = Assess(Scores(explicitExposure: 0.4, violence: 0.6), faces: FaceDetectionState.Faces);
    Check(two.FlaggedCategories.SequenceEqual(["violence_or_threat", "explicit_exposure"]) && two.TopCategory == "violence_or_threat" && two.P == 0.6 && two.Confidence == SensitiveConfidence.High, "Flagged categories are highest first; the deciding reading is the highest flagged.");
    var none = Assess(Scores(explicitExposure: 0.004, violence: 0.01), faces: FaceDetectionState.Faces);
    Check(!none.Flagged && none.TopCategory == "violence_or_threat" && none.P == 0.01 && none.FlaggedCategories.Count == 0, "Without a flag the highest reading overall is kept for the Sensitive row.");
    var detectorHighest = Assess(Scores(violence: 0.01), detector: 0.2);
    Check(!detectorHighest.Flagged && detectorHighest.TopCategory == "sensitivity_detector", "The highest reading includes the detector.");
  }

  private static void VlmVerdictFlagsUnknownSensitive()
  {
    var unknown = Assess(Scores(violence: 0.001), vlm: true);
    Check(unknown.FlaggedCategories.SequenceEqual(["unknown_sensitive"]) && unknown.ClassifierState == SensitiveState.NeedsReview && unknown.P == 0.03, "A VLM verdict without a flag gives Unknown sensitive with the Other bar as p, Needs review.");
    Check(Assess(Scores(violence: 0.001), vlm: true, level: SensitivityLevel.Standard).P == 0.12, "At Standard its p is 0.12.");
    var already = Assess(Scores(violence: 0.5), vlm: true);
    Check(already.FlaggedCategories.SequenceEqual(["violence_or_threat"]), "A VLM verdict does not add Unknown sensitive when a category is flagged.");
    var off = Assessor.Assess(Inputs(Scores(violence: 0.001), vlm: true), SensitivityLevel.Strictest, checking: false).Assessment!;
    Check(!off.Flagged, "The VLM verdict is ignored while checking is off.");
  }

  /// <summary>Acceptance check 19: faces not yet known count as someone; a failed face read too.</summary>
  private static void FacesPendingFailSafe()
  {
    Check(Assess(Scores(partialExposure: 0.006), faces: FaceDetectionState.Pending).Flagged, "Pending faces use the person-present bars.");
    Check(Assess(Scores(partialExposure: 0.006), faces: FaceDetectionState.Failed).Flagged, "Failed face detection uses the person-present bars.");
  }

  private static void MissingStates()
  {
    var waiting = Assessor.Assess(new SensitivityInputs(null, false, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, SensitiveOverride.Sensitive), SensitivityLevel.Strictest, true);
    Check(!waiting.Assessed && waiting.Reason == NotAssessedReason.WaitingForFastPath, "Without a fast-path reading the item is not assessed, even with an override.");
    var failed = Assessor.Assess(new SensitivityInputs(null, true, DetectorState.NotInstalled, null, FaceDetectionState.NotEnabled, false, null), SensitivityLevel.Strictest, true);
    Check(failed.Reason == NotAssessedReason.FastPathFailed, "A failed fast path is its own reason.");
    var noStatistics = Assessor.Assess(Inputs(Scores(partialExposure: 0.006), withoutStatistics: true), SensitivityLevel.Strictest, true);
    Check(noStatistics.Assessed && noStatistics.Assessment!.PersonPresent && !noStatistics.Assessment.ContextPresent && noStatistics.Assessment.Flagged,
            "A reading without keywords (no reference statistics for its model) is assessed at once; the person signal fails safe and uses the person-present bars.");
    var noStatisticsNoFaces = Assessor.Assess(Inputs(Scores(partialExposure: 0.006), faces: FaceDetectionState.NoFaces, withoutStatistics: true), SensitivityLevel.Strictest, true);
    Check(noStatisticsNoFaces.Assessment!.PersonPresent, "Without keywords the person signal stays failed safe when no face was found.");
    Check(!Assess(Scores(partialExposure: 0.006)).Flagged, "With keywords that name nobody the same reading uses the bar for nobody in the photo.");
    var detectorPending = Assessor.Assess(Inputs(Scores(), detectorState: DetectorState.Pending), SensitivityLevel.Strictest, true);
    Check(detectorPending.Reason == NotAssessedReason.WaitingForDetector, "With the detector installed, the item waits for its reading (47).");
    var detectorFailed = Assessor.Assess(Inputs(Scores(), detectorState: DetectorState.Failed), SensitivityLevel.Strictest, true);
    Check(detectorFailed.Reason == NotAssessedReason.DetectorFailed, "A failed detector read keeps the item unassessed until a rerun.");
    var notInstalled = Assessor.Assess(Inputs(Scores(violence: 0.5)), SensitivityLevel.Strictest, true);
    Check(notInstalled.Assessed, "Without the detector installed, the item is assessed from the zero-shot readings.");
  }

  /// <summary>Acceptance check 49: checking off flags nothing, and overrides still apply.</summary>
  private static void CheckingOff()
  {
    var off = Assessor.Assess(Inputs(Scores(explicitExposure: 0.9), withoutStatistics: true, detectorState: DetectorState.Pending), SensitivityLevel.Strictest, checking: false);
    Check(off.Assessed && off.Assessment!.ClassifierState == SensitiveState.NotSensitive && off.Assessment.FlaggedCategories.Count == 0 && off.Assessment.TopCategory is null,
            "With checking off an item is assessed once the fast path read it, and nothing is flagged.");
    var marked = Assessor.Assess(Inputs(Scores(), overrideState: SensitiveOverride.Sensitive), SensitivityLevel.Strictest, checking: false);
    Check(marked.Assessment!.State == SensitiveState.Blurred && SensitivityVeil.SensitiveVeil(marked.Assessment.State, FlaggedDisplay.Hide) && !SensitivityVeil.SensitiveVeil(marked.Assessment.State, FlaggedDisplay.Show), "Sensitive override follows FlaggedDisplay also with checking off.");
  }

  private static void OverridesReplaceTheStateNotTheFlag()
  {
    var flagged = Scores(explicitExposure: 0.5);
    foreach (var (value, state) in new[]
             {
               (SensitiveOverride.NotSensitive, SensitiveState.NotSensitive), (SensitiveOverride.Sensitive, SensitiveState.Blurred),
             })
    {
      var assessment = Assess(flagged, faces: FaceDetectionState.Faces, overrideState: value);
      Check(assessment.State == state && assessment.ClassifierState == SensitiveState.Blurred && assessment.Flagged && assessment.DecidedByUser, $"{value} gives {state} and the item stays flagged.");
      Check(assessment.FlaggedCategories.SequenceEqual(["explicit_exposure"]), "Categories come from the classifier also with an override.");
    }

    var sensitiveUnflagged = Assess(Scores(violence: 0.001), overrideState: SensitiveOverride.Sensitive);
    Check(sensitiveUnflagged.State == SensitiveState.Blurred && sensitiveUnflagged.FlaggedCategories.Count == 0 && !sensitiveUnflagged.Flagged, "A photo marked sensitive by hand has no flagged category.");
  }

  private static void AllLevelsAtOnce()
  {
    var outcomes = Assessor.AssessAllLevels(Inputs(Scores(explicitExposure: 0.03), faces: FaceDetectionState.Faces), checking: true);
    Check(outcomes.Count == 3, "One outcome per level.");
    Check(outcomes[SensitivityLevel.Standard].Assessment!.ClassifierState == SensitiveState.NotSensitive, "0.03 is not flagged at Standard.");
    Check(outcomes[SensitivityLevel.Strict].Assessment!.ClassifierState == SensitiveState.NeedsReview, "0.03 needs review at Strict.");
    Check(outcomes[SensitivityLevel.Strictest].Assessment!.ClassifierState == SensitiveState.NeedsReview, "0.03 needs review at Strictest.");
  }

  private static void VeilRules()
  {
    Check(SensitivityVeil.SensitiveVeil(SensitiveState.Blurred, FlaggedDisplay.Hide) && SensitivityVeil.SensitiveVeil(SensitiveState.NeedsReview, FlaggedDisplay.Hide), "Flagged states are veiled under Hide flagged.");
    Check(!SensitivityVeil.SensitiveVeil(SensitiveState.Blurred, FlaggedDisplay.Blur) && !SensitivityVeil.SensitiveVeil(SensitiveState.NeedsReview, FlaggedDisplay.Show), "Flagged states are not veiled under Blur or Show flagged.");
    Check(!SensitivityVeil.SensitiveVeil(SensitiveState.NotSensitive, FlaggedDisplay.Hide), "Not sensitive is never veiled.");
    Check(!SensitivityVeil.SensitiveVeil(null, FlaggedDisplay.Hide), "An unassessed item is not veiled by SensitiveVeil.");

    var hidden = new HashSet<string>(StringComparer.Ordinal) { "a", "b" };
    Check(SensitivityVeil.PersonVeil(["a", "c"], hidden), "A photo of a hidden person is veiled.");
    Check(!SensitivityVeil.PersonVeil(["c"], hidden), "A photo without hidden people is not.");
    Check(!SensitivityVeil.PersonVeil(["a"], hidden, new HashSet<string> { "a" }), "Asking for A brings back A's photos.");
    Check(!SensitivityVeil.PersonVeil(["a", "b"], hidden, new HashSet<string> { "a" }), "A photo of A with another hidden person is A's photo and comes back.");
    Check(SensitivityVeil.PersonVeil(["b"], hidden, new HashSet<string> { "a" }), "Asking for A does not bring back photos that show only another hidden person (54).");
    Check(!SensitivityVeil.IsVeiled(SensitiveState.Blurred, FlaggedDisplay.Hide, sensitiveFilterChosen: true, ["c"], hidden), "A Sensitive filter choice lifts the sensitive veil.");
    Check(SensitivityVeil.IsVeiled(SensitiveState.NotSensitive, FlaggedDisplay.Hide, sensitiveFilterChosen: true, ["a"], hidden), "A Sensitive filter choice never lifts the person veil (27).");

    Check(SensitivityVeil.IsBlurred(SensitiveState.Blurred, FlaggedDisplay.Blur, false) && SensitivityVeil.IsBlurred(SensitiveState.NeedsReview, FlaggedDisplay.Hide, true), "Flagged states are drawn blurred when display is not Show.");
    Check(!SensitivityVeil.IsBlurred(SensitiveState.Blurred, FlaggedDisplay.Show, false) && !SensitivityVeil.IsBlurred(SensitiveState.NeedsReview, FlaggedDisplay.Show, true), "Show flagged draws flagged states without blur.");
    Check(!SensitivityVeil.IsBlurred(SensitiveState.NotSensitive, FlaggedDisplay.Blur, false), "Not sensitive is never blurred.");
  }

  private static void OverrideNamesAndMerge()
  {
    foreach (var (command, stored) in new[] { ("not", "not_sensitive"), ("sensitive", "sensitive") })
    {
      var value = SensitiveOverrides.ParseCommand(command);
      Check(SensitiveOverrides.ToStored(value) == stored && SensitiveOverrides.ParseStored(stored) == value, $"'{command}' is stored as '{stored}'.");
    }

    foreach (var legacy in new[] { "keep", "hide", "show", "reveal" })
    {
      CheckThrows<ArgumentException>(() => SensitiveOverrides.ParseCommand(legacy), $"Legacy or unknown command state '{legacy}' is rejected.");
    }

    Check(SensitiveOverrides.Merge(SensitiveOverride.NotSensitive, SensitiveOverride.Sensitive) == SensitiveOverride.Sensitive, "Sensitive wins over Not sensitive.");
    Check(SensitiveOverrides.Merge(SensitiveOverride.Sensitive, SensitiveOverride.NotSensitive) == SensitiveOverride.Sensitive, "Sensitive wins regardless of order.");
    Check(SensitiveOverrides.Merge(null, SensitiveOverride.NotSensitive) == SensitiveOverride.NotSensitive && SensitiveOverrides.Merge(null, null) is null, "Any override wins over none.");
  }

  private static Dictionary<string, double> Scores(double partialExposure = 0, double explicitExposure = 0, double violence = 0) => new(StringComparer.Ordinal)
  {
    ["partial_exposure"] = partialExposure,
    ["explicit_exposure"] = explicitExposure,
    ["sexual_context"] = 0,
    ["graphic_injury_or_gore"] = 0,
    ["violence_or_threat"] = violence,
    ["private_documents_or_screens"] = 0,
    ["medical_or_vulnerable_context"] = 0,
  };

  private static SensitivityAssessment Assess(
          Dictionary<string, double> scores,
          string[]? keywords = null,
          FaceDetectionState faces = FaceDetectionState.NotEnabled,
          double? detector = null,
          bool vlm = false,
          SensitiveOverride? overrideState = null,
          SensitivityLevel level = SensitivityLevel.Strictest)
  {
    var inputs = Inputs(scores, keywords ?? [], faces, detector is null ? DetectorState.NotInstalled : DetectorState.Read, detector, vlm, overrideState);
    return Assessor.Assess(inputs, level, checking: true).Assessment ?? throw new InvalidOperationException("The item must be assessed.");
  }

  private static SensitivityInputs Inputs(
          Dictionary<string, double> scores,
          string[]? keywords = null,
          FaceDetectionState faces = FaceDetectionState.NotEnabled,
          DetectorState detectorState = DetectorState.NotInstalled,
          double? detector = null,
          bool vlm = false,
          SensitiveOverride? overrideState = null,
          bool withoutStatistics = false) =>
          new(
                  Reading(scores, withoutStatistics ? null : (keywords ?? []).Select(keyword => new KeywordReading("subject", keyword, 0.1, 2)).ToArray()),
                  false,
                  detectorState,
                  detector,
                  faces,
                  vlm,
                  overrideState);

  private static ImageReading Reading(IReadOnlyDictionary<string, double> scores, IReadOnlyList<KeywordReading>? keywords) =>
          new("model", "image-vocabulary-1", Policy.Id, keywords is null ? null : "snapshot", null, keywords, new ContentTypeReading("photo", 0.9), null, 0.01, 100, null, scores);

  private static string StateId(SensitiveState state) => state switch
  {
    SensitiveState.NotSensitive => "not",
    SensitiveState.Blurred => "blurred",
    SensitiveState.NeedsReview => "review",
    _ => throw new ArgumentOutOfRangeException(nameof(state)),
  };

}
