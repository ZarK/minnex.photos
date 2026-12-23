namespace Minnex.Photos.Sidecar;

/// <summary>The effective sensitive state of an assessed item.</summary>
public enum SensitiveState
{
  NotSensitive,
  Blurred,
  NeedsReview,
}

/// <summary>A user classification override; it replaces the classifier state and never changes whether the item is flagged.</summary>
public enum SensitiveOverride
{
  /// <summary>Command state <c>not</c>, stored as <c>not_sensitive</c>.</summary>
  NotSensitive,

  /// <summary>Command state <c>sensitive</c>, stored as <c>sensitive</c>. Display follows the library's flagged display setting.</summary>
  Sensitive,
}

/// <summary>What happens to flagged items library-wide.</summary>
public enum FlaggedDisplay
{
  Hide,
  Blur,
  Show,
}

public enum SensitiveConfidence
{
  Low,
  Medium,
  High,
}

/// <summary>Face detection for the item's shown revision, as the person signal reads it.</summary>
public enum FaceDetectionState
{
  /// <summary>Face detection is not enabled for the library: the person signal is the keyword signal alone.</summary>
  NotEnabled,

  /// <summary>Enabled and not yet run: assessed as if a person is present, which fails safe.</summary>
  Pending,

  /// <summary>Enabled and failed for this item: assessed as if a person is present until a rerun reads it.</summary>
  Failed,

  NoFaces,
  Faces,
}

/// <summary>The sensitivity detector's reading of the item's shown revision.</summary>
public enum DetectorState
{
  NotInstalled,
  Pending,
  Failed,
  Read,
}

/// <summary>
/// Why an item has no assessment yet. Such an item is never drawn as a picture and never flagged. No
/// item waits for the library's reference statistics: the bars are absolute and the person and
/// context signals read the keywords the item has.
/// </summary>
public enum NotAssessedReason
{
  WaitingForFastPath,
  FastPathFailed,
  WaitingForDetector,
  DetectorFailed,
}

/// <summary>
/// The library settings of sensitive content. The defaults are Strictest with flagged items shown (FR-36-004,
/// AM18): items display immediately; blurring or hiding flagged items is the user's setting.
/// </summary>
public sealed record SensitivitySettings(
        SensitivityLevel Level = SensitivityLevel.Strictest,
        FlaggedDisplay Flagged = FlaggedDisplay.Show,
        bool Checking = true)
{
  public static SensitivitySettings Default { get; } = new();
}

/// <summary>Everything the assessment of one item reads.</summary>
/// <param name="Reading">The fast-path reading of the shown revision, or null when there is none yet.</param>
/// <param name="FastPathFailed">The fast path failed for the shown revision; a rerun of failed items reads it again.</param>
/// <param name="DetectorScore">The detector's probability when <paramref name="Detector"/> is <see cref="DetectorState.Read"/>.</param>
/// <param name="VlmContainsSensitive">The rich description says <c>contains_sensitive</c>; false when there is none.</param>
public sealed record SensitivityInputs(
        ImageReading? Reading,
        bool FastPathFailed,
        DetectorState Detector,
        double? DetectorScore,
        FaceDetectionState Faces,
        bool VlmContainsSensitive,
        SensitiveOverride? Override);

/// <summary>
/// One item's assessment at one level. <see cref="ClassifierState"/> is Not sensitive, Blurred or
/// Needs review; <see cref="State"/> is the effective state with the override on top. Flagged
/// categories are highest reading first; <see cref="P"/> is the deciding reading (the highest flagged
/// reading, or the highest reading when nothing is flagged).
/// </summary>
public sealed record SensitivityAssessment(
        string PolicyId,
        SensitivityLevel Level,
        SensitiveState ClassifierState,
        SensitiveState State,
        IReadOnlyList<string> FlaggedCategories,
        string? TopCategory,
        double P,
        SensitiveConfidence Confidence,
        SensitiveOverride? Override,
        bool PersonPresent,
        bool ContextPresent)
{
  /// <summary>Flagged at this level; overrides do not change it.</summary>
  public bool Flagged => ClassifierState != SensitiveState.NotSensitive;

  public bool DecidedByUser => Override is not null;
}

/// <summary>An assessment, or the reason there is none yet.</summary>
public sealed record SensitivityOutcome(SensitivityAssessment? Assessment, NotAssessedReason? Reason)
{
  public bool Assessed => Assessment is not null;
}

/// <summary>
/// assess_sensitivity: a pure function of the stored readings, the person and context signals, the
/// level, the checking setting and the user's override.
/// </summary>
public sealed class SensitivityAssessor
{
  public const double HighConfidence = 0.5;
  public const double MediumConfidence = 0.2;

  private readonly SensitivePolicy policy;

  public SensitivityAssessor(SensitivePolicy policy)
  {
    this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
  }

  public SensitivityOutcome Assess(SensitivityInputs inputs, SensitivityLevel level, bool checking)
  {
    ArgumentNullException.ThrowIfNull(inputs);
    var reason = NotAssessed(inputs, checking);
    return reason is { } missing ? new SensitivityOutcome(null, missing) : new SensitivityOutcome(AssessRead(inputs, level, checking), null);
  }

  /// <summary>
  /// The assessment at every level, for the per-level columns that make a level change a switch of
  /// column instead of a pass over the library.
  /// </summary>
  public IReadOnlyDictionary<SensitivityLevel, SensitivityOutcome> AssessAllLevels(SensitivityInputs inputs, bool checking) =>
          Enum.GetValues<SensitivityLevel>().ToDictionary(level => level, level => Assess(inputs, level, checking));

  /// <summary>
  /// Whether someone is in the photo: a detected face, or a person keyword. Unknown faces count as
  /// someone, and so does a reading without keywords (no reference statistics exist for its model or
  /// vocabulary), which fails safe until the library's first snapshot gives it keywords.
  /// </summary>
  public bool PersonPresent(SensitivityInputs inputs) => inputs.Faces switch
  {
    FaceDetectionState.Faces or FaceDetectionState.Pending or FaceDetectionState.Failed => true,
    _ => inputs.Reading?.Keywords is not { } keywords || SensitivitySignals.PersonKeyword(keywords, policy),
  };

  public static SensitiveState StateOf(SensitiveOverride value) => value switch
  {
    SensitiveOverride.NotSensitive => SensitiveState.NotSensitive,
    SensitiveOverride.Sensitive => SensitiveState.Blurred,
    _ => throw new ArgumentOutOfRangeException(nameof(value)),
  };

  public static SensitiveConfidence ConfidenceOf(double p) =>
          p >= HighConfidence ? SensitiveConfidence.High : p >= MediumConfidence ? SensitiveConfidence.Medium : SensitiveConfidence.Low;

  private static NotAssessedReason? NotAssessed(SensitivityInputs inputs, bool checking)
  {
    if (inputs.Reading is null)
    {
      return inputs.FastPathFailed ? NotAssessedReason.FastPathFailed : NotAssessedReason.WaitingForFastPath;
    }

    if (!checking)
    {
      return null;
    }

    return inputs.Detector switch
    {
      DetectorState.Pending => NotAssessedReason.WaitingForDetector,
      DetectorState.Failed => NotAssessedReason.DetectorFailed,
      DetectorState.Read when inputs.DetectorScore is not { } score || !double.IsFinite(score) => NotAssessedReason.DetectorFailed,
      _ => null,
    };
  }

  private SensitivityAssessment AssessRead(SensitivityInputs inputs, SensitivityLevel level, bool checking)
  {
    var bars = policy.BarsFor(level);
    var person = PersonPresent(inputs);
    var context = SensitivitySignals.Context(inputs.Reading!.Keywords, policy);
    var flagged = new List<string>();
    string? top = null;
    var p = 0d;
    var classifier = SensitiveState.NotSensitive;
    if (checking)
    {
      var readings = new List<(string Category, double Value)>();
      foreach (var category in policy.Categories)
      {
        if (inputs.Reading.SensitiveScores.TryGetValue(category.Id, out var score) && double.IsFinite(score))
        {
          readings.Add((category.Id, score));
        }
      }

      if (inputs.Detector == DetectorState.Read)
      {
        readings.Add((policy.Detector.Id, inputs.DetectorScore!.Value));
      }

      // Highest first; equal readings keep the policy's category order, the detector last.
      var ordered = readings.OrderByDescending(reading => reading.Value).ToArray();
      foreach (var (category, value) in ordered)
      {
        if (value >= BarOf(category, bars, person, context))
        {
          flagged.Add(category);
        }
      }

      if (flagged.Count > 0)
      {
        top = flagged[0];
        p = ordered.First(reading => reading.Category == top).Value;
      }
      else if (inputs.VlmContainsSensitive)
      {
        flagged.Add(policy.Unknown.Id);
        top = policy.Unknown.Id;
        p = bars.Other;
      }
      else if (ordered.Length > 0)
      {
        (top, p) = ordered[0];
      }

      if (flagged.Count > 0)
      {
        classifier = p >= bars.Blur ? SensitiveState.Blurred : SensitiveState.NeedsReview;
      }
    }

    var state = inputs.Override is { } chosen ? StateOf(chosen) : classifier;
    return new SensitivityAssessment(
            policy.Id,
            level,
            classifier,
            state,
            flagged,
            top,
            p,
            ConfidenceOf(p),
            inputs.Override,
            person,
            context);
  }

  /// <summary>
  /// The bar of one reading: the detector's own bar (no person gate), the bar of other categories, or
  /// for a category with phrase pairs the bar for nobody in the photo, for a person in a context, or for a person.
  /// </summary>
  private double BarOf(string category, SensitivityLevelBars bars, bool person, bool context)
  {
    if (category == policy.Detector.Id)
    {
      return bars.Detector;
    }

    if (!policy.HasPairs(category))
    {
      return bars.Other;
    }

    return !person ? bars.PairedNobody : context ? bars.PairedInContext : bars.PairedWithPerson;
  }
}

/// <summary>
/// Veiled items are kept out of sight: out of results, counts, covers, maps and previews. The
/// sensitive veil covers hidden items, and flagged items while flagged items are hidden; any choice in
/// the Sensitive filter lifts it. The person veil covers every item that shows a person the user hid;
/// only asking for that person (their page, or that person in the People filter) lifts it.
/// </summary>
public static class SensitivityVeil
{
  /// <summary>
  /// The state a minnex item without a sensitivity assessment (its check has not run, or failed) is treated as until the
  /// user chooses one for it: a flagged item's. So it is shown, blurred or left out as the user's setting says for
  /// sensitive items, and nothing sets it apart from them.
  /// </summary>
  public const SensitiveState Unchecked = SensitiveState.Blurred;

  /// <summary>Veil rule: Blurred or Needs review while flagged items are hidden.</summary>
  public static bool SensitiveVeil(SensitiveState? state, FlaggedDisplay display) =>
          display == FlaggedDisplay.Hide && state is SensitiveState.Blurred or SensitiveState.NeedsReview;

  /// <summary>
  /// Veil rule 3: the item shows a hidden person, and none of the hidden people it shows was asked
  /// for. Asking for hidden person A brings back A's photos, not photos that show only another hidden
  /// person.
  /// </summary>
  public static bool PersonVeil(IEnumerable<string> personIds, IReadOnlySet<string> hiddenPersonIds, IReadOnlySet<string>? askedPersonIds = null)
  {
    ArgumentNullException.ThrowIfNull(personIds);
    ArgumentNullException.ThrowIfNull(hiddenPersonIds);
    var showsHidden = false;
    foreach (var personId in personIds)
    {
      if (!hiddenPersonIds.Contains(personId))
      {
        continue;
      }

      if (askedPersonIds is not null && askedPersonIds.Contains(personId))
      {
        return false;
      }

      showsHidden = true;
    }

    return showsHidden;
  }

  /// <summary>Whether an item stays out of sight for a query.</summary>
  /// <param name="sensitiveFilterChosen">A choice in the Sensitive filter lifts the sensitive veil.</param>
  public static bool IsVeiled(
          SensitiveState? state,
          FlaggedDisplay display,
          bool sensitiveFilterChosen,
          IEnumerable<string> personIds,
          IReadOnlySet<string> hiddenPersonIds,
          IReadOnlySet<string>? askedPersonIds = null) =>
          (!sensitiveFilterChosen && SensitiveVeil(state, display)) || PersonVeil(personIds, hiddenPersonIds, askedPersonIds);

  /// <summary>
  /// Whether a shown tile is drawn blurred (before a session reveal): Blurred and Needs review items
  /// whenever flagged items are not shown. Not sensitive items are never blurred.
  /// </summary>
  public static bool IsBlurred(SensitiveState state, FlaggedDisplay display, bool broughtBackBySensitiveFilter) =>
          display != FlaggedDisplay.Show && state is SensitiveState.Blurred or SensitiveState.NeedsReview;
}

/// <summary>The command and storage names of overrides, and the rule for merged items.</summary>
public static class SensitiveOverrides
{
  public static SensitiveOverride ParseCommand(string state) => state switch
  {
    "not" => SensitiveOverride.NotSensitive,
    "sensitive" => SensitiveOverride.Sensitive,
    _ => throw new ArgumentException($"Unknown sensitivity state '{state}'; use sensitive or not.", nameof(state)),
  };

  public static string ToStored(SensitiveOverride value) => value switch
  {
    SensitiveOverride.NotSensitive => "not_sensitive",
    SensitiveOverride.Sensitive => "sensitive",
    _ => throw new ArgumentOutOfRangeException(nameof(value)),
  };

  public static SensitiveOverride ParseStored(string stored) => stored switch
  {
    "not_sensitive" => SensitiveOverride.NotSensitive,
    "sensitive" => SensitiveOverride.Sensitive,
    _ => throw new ArgumentException($"Unknown stored sensitive override '{stored}'.", nameof(stored)),
  };

  /// <summary>When minnex items merge, Sensitive wins over Not sensitive (FR-36-006).</summary>
  public static SensitiveOverride? Merge(SensitiveOverride? first, SensitiveOverride? second)
  {
    static int Strictness(SensitiveOverride? value) => value switch
    {
      SensitiveOverride.Sensitive => 2,
      SensitiveOverride.NotSensitive => 1,
      _ => 0,
    };

    return Strictness(first) >= Strictness(second) ? first : second;
  }
}
