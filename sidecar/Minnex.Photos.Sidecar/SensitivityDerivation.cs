using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The stored names of the sensitive states, levels, flagged displays and the other assessment values.</summary>
internal static class SensitivityNames
{
  public static string State(SensitiveState state) => state switch
  {
    SensitiveState.NotSensitive => "not_sensitive",
    SensitiveState.Blurred => "blurred",
    SensitiveState.NeedsReview => "needs_review",
    _ => throw new ArgumentOutOfRangeException(nameof(state)),
  };

  public static SensitiveState ParseState(string state) => state switch
  {
    "not_sensitive" => SensitiveState.NotSensitive,
    "blurred" => SensitiveState.Blurred,
    "needs_review" => SensitiveState.NeedsReview,
    _ => throw new ArgumentException($"Unknown sensitive state '{state}'.", nameof(state)),
  };

  public static string Display(FlaggedDisplay display) => display switch
  {
    FlaggedDisplay.Hide => "hide",
    FlaggedDisplay.Blur => "blur",
    FlaggedDisplay.Show => "show",
    _ => throw new ArgumentOutOfRangeException(nameof(display)),
  };

  public static FlaggedDisplay ParseDisplay(string display) => display switch
  {
    "hide" => FlaggedDisplay.Hide,
    "blur" => FlaggedDisplay.Blur,
    "show" => FlaggedDisplay.Show,
    _ => throw new ArgumentException($"Unknown flagged display '{display}'.", nameof(display)),
  };

  public static string Confidence(SensitiveConfidence confidence) => confidence switch
  {
    SensitiveConfidence.High => "high",
    SensitiveConfidence.Medium => "medium",
    SensitiveConfidence.Low => "low",
    _ => throw new ArgumentOutOfRangeException(nameof(confidence)),
  };

  public static string Faces(FaceDetectionState faces) => faces switch
  {
    FaceDetectionState.NotEnabled => "not_enabled",
    FaceDetectionState.Pending => "pending",
    FaceDetectionState.Failed => "failed",
    FaceDetectionState.NoFaces => "no_faces",
    FaceDetectionState.Faces => "faces",
    _ => throw new ArgumentOutOfRangeException(nameof(faces)),
  };

  public static string Detector(DetectorState detector) => detector switch
  {
    DetectorState.NotInstalled => "not_installed",
    DetectorState.Pending => "pending",
    DetectorState.Failed => "failed",
    DetectorState.Read => "read",
    _ => throw new ArgumentOutOfRangeException(nameof(detector)),
  };

  public static string Reason(NotAssessedReason reason) => reason switch
  {
    NotAssessedReason.WaitingForFastPath => "waiting_for_fast_path",
    NotAssessedReason.FastPathFailed => "fast_path_failed",
    NotAssessedReason.WaitingForDetector => "waiting_for_detector",
    NotAssessedReason.DetectorFailed => "detector_failed",
    _ => throw new ArgumentOutOfRangeException(nameof(reason)),
  };

  /// <summary>The classifier state as the intent service records it with an override: not, blurred or review.</summary>
  public static string ClassifierForIntent(SensitiveState classifier) => classifier switch
  {
    SensitiveState.Blurred => "blurred",
    SensitiveState.NeedsReview => "review",
    _ => "not",
  };

  /// <summary>The effective state of an override, as it replaces the classifier state.</summary>
  public static string OverrideState(string storedOverride) => State(SensitivityAssessor.StateOf(SensitiveOverrides.ParseStored(storedOverride)));

  /// <summary>Blurred and needs review items carry the pick score penalty.</summary>
  public static bool Penalized(string? state) => state is "blurred" or "needs_review";
}

/// <summary>
/// The library settings of sensitive content (engine contract 4.3.14): whether sensitivity detection
/// is enabled, the strictness level, and what happens to flagged items, read from the intent
/// settings store. Off by default; when enabled, Standard and blurred by default.
/// </summary>
internal static class SensitivitySettingsStore
{
  public static SensitivitySettings Read(SqliteConnection connection, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var checking = SensitivitySettings.Default.Checking;
    var level = SensitivitySettings.Default.Level;
    var flagged = SensitivitySettings.Default.Flagged;
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT key, value FROM library_settings WHERE key IN ($enabled, $level, $flagged);";
    command.Parameters.AddWithValue("$enabled", IntentSettings.SensitiveEnabled);
    command.Parameters.AddWithValue("$level", IntentSettings.SensitiveLevel);
    command.Parameters.AddWithValue("$flagged", IntentSettings.SensitiveFlagged);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (JsonNode.Parse(reader.GetString(1)) is not JsonValue value)
      {
        continue;
      }

      var key = reader.GetString(0);
      if (key == IntentSettings.SensitiveEnabled)
      {
        if (value.TryGetValue<bool>(out var enabled))
        {
          checking = enabled;
        }
      }
      else if (value.TryGetValue<string>(out var text))
      {
        if (key == IntentSettings.SensitiveLevel)
        {
          level = SensitivityLevels.Parse(text);
        }
        else if (key == IntentSettings.SensitiveFlagged)
        {
          flagged = SensitivityNames.ParseDisplay(text);
        }
      }
    }

    return new SensitivitySettings(level, flagged, Checking: checking);
  }

  /// <summary>The settings the stored states and veils follow, or none before the first assessment.</summary>
  public static SensitivitySettings? ReadApplied(SqliteConnection connection, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT level, flagged_display, checking FROM item_sensitivity_settings WHERE id = 1;";
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new SensitivitySettings(
            SensitivityLevels.Parse(reader.GetString(0)),
            SensitivityNames.ParseDisplay(reader.GetString(1)),
            Checking: reader.GetInt64(2) != 0)
        : null;
  }
}

/// <summary>What a derivation changed: the minnex items whose sensitive values changed and those whose pick score changed.</summary>
internal sealed record SensitivityChanges(IReadOnlyList<string> Sensitive, IReadOnlyList<string> PickScores, bool WholeLibrary)
{
  public static SensitivityChanges None { get; } = new(Array.Empty<string>(), Array.Empty<string>(), false);

  public bool Any => WholeLibrary || Sensitive.Count > 0 || PickScores.Count > 0;

  public SensitivityChanges With(SensitivityChanges other) => new(
      Sensitive.Concat(other.Sensitive).Distinct(StringComparer.Ordinal).ToArray(),
      PickScores.Concat(other.PickScores).Distinct(StringComparer.Ordinal).ToArray(),
      WholeLibrary || other.WholeLibrary);
}

/// <summary>
/// assess_sensitivity as a derivation: the assessment of minnex items from their stored readings, the
/// detector's reading, the face state and the user's override, at every level, with the state and
/// the veil under the library's settings, and their pick scores. It runs inside a write transaction
/// on the caller's command and reads only stored values, so it is cheap: the assessment stage, a
/// reader whose reading arrives later (the detector, faces), a new reference snapshot, an override
/// and a settings change all call it.
/// </summary>
internal sealed class SensitivityDerivation
{
  private readonly ImageReadingVocabularies vocabularies;
  private readonly SensitivityAssessor assessor;
  private readonly Func<bool> detectorInstalled;
  private readonly IAiItemSignals signals;
  private readonly PickScoreDerivation pickScores;
  private readonly IItemReadings? readings;
  private readonly Func<DateTimeOffset> utcNow;

  /// <param name="detectorInstalled">Whether the sensitivity detector's files are installed; items then wait for its reading.</param>
  public SensitivityDerivation(
      ImageReadingVocabularies vocabularies,
      Func<bool> detectorInstalled,
      IAiItemSignals signals,
      PickScoreDerivation pickScores,
      Func<DateTimeOffset>? utcNow = null,
      IItemReadings? readings = null)
  {
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.detectorInstalled = detectorInstalled ?? throw new ArgumentNullException(nameof(detectorInstalled));
    this.signals = signals ?? throw new ArgumentNullException(nameof(signals));
    this.pickScores = pickScores ?? throw new ArgumentNullException(nameof(pickScores));
    this.readings = readings;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    assessor = new SensitivityAssessor(vocabularies.Policy);
  }

  public SensitivePolicy Policy => vocabularies.Policy;

  /// <summary>
  /// Assesses the minnex items again and refreshes their pick scores, after bringing every stored state
  /// to the current settings. Unknown and deleted minnex items are skipped.
  /// </summary>
  public SensitivityChanges Derive(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var changes = ApplySettings(command);
    var ids = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    if (ids.Length == 0)
    {
      return changes;
    }

    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var transaction = command.Transaction;
    var settings = SensitivitySettingsStore.Read(connection, transaction);
    var items = ReadItems(connection, transaction, ids);
    var embeddings = ImageReadingStore.FindEmbeddings(connection, ids, transaction);
    var readings = ImageReadingStore.FindReadings(connection, ids, vocabularies, transaction);
    var detector = ImageReadingStore.FindSensitivityDetectorReadings(connection, ids, transaction);
    var overrides = ItemSensitivityRow.Overrides(connection, ids, transaction);
    var previous = ReadRows(connection, transaction, ids);
    var itemSignals = signals.Read(connection, transaction, ids);
    var installed = detectorInstalled();
    var now = ReferenceStatisticsStore.Format(utcNow());
    var changed = new List<string>();
    foreach (var id in ids)
    {
      if (!items.TryGetValue(id, out var shownRevisionId))
      {
        continue;
      }

      var row = Assess(
          id,
          shownRevisionId,
          embeddings.GetValueOrDefault(id),
          readings.GetValueOrDefault(id),
          detector.GetValueOrDefault(id),
          overrides.GetValueOrDefault(id),
          previous.GetValueOrDefault(id),
          itemSignals.GetValueOrDefault(id) ?? AiItemSignal.Unknown,
          installed,
          settings);
      if (previous.GetValueOrDefault(id) is not { } before || before.Fingerprint != row.Fingerprint)
      {
        changed.Add(id);
      }

      Upsert(command, row, now);
    }

    var picked = pickScores.Refresh(command, ids);
    return changes.With(new SensitivityChanges(changed, picked, false));
  }

  /// <summary>
  /// Brings every stored state and veil to the library's current level and flagged display, reading
  /// no model and no reading: the level switches which stored column set is in use. Only the rows
  /// whose state or veil changes are written, their pick scores move by the sensitive penalty, and the stacks that hold
  /// those photos choose their covers again.
  /// </summary>
  public SensitivityChanges ApplySettings(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var settings = SensitivitySettingsStore.Read(connection, command.Transaction);
    var applied = SensitivitySettingsStore.ReadApplied(connection, command.Transaction);
    if (applied is not null
        && applied.Level == settings.Level
        && applied.Flagged == settings.Flagged
        && applied.Checking == settings.Checking)
    {
      return SensitivityChanges.None;
    }

    var level = SensitivityLevels.ToId(settings.Level);
    var display = SensitivityNames.Display(settings.Flagged);
    var changed = new HashSet<string>(StringComparer.Ordinal);
    if (!settings.Checking)
    {
      command.Parameters.Clear();
      command.CommandText = """
          UPDATE item_sensitivity
          SET state = CASE WHEN assessed = 1 THEN 'not_sensitive' ELSE state END,
              out_of_sight = 0
          WHERE (assessed = 1 AND state IS NOT 'not_sensitive') OR out_of_sight <> 0
          RETURNING minnex_item_id;
          """;
      Collect(command, changed);
    }
    else
    {
      if (applied is { Checking: false })
      {
        RederiveStoredReadings(command, settings, changed);
      }

      command.Parameters.Clear();
      command.CommandText = $"""
          UPDATE item_sensitivity SET state = {StateExpression}
          WHERE assessed = 1 AND state IS NOT {StateExpression}
          RETURNING minnex_item_id;
          """;
      command.Parameters.AddWithValue("$level", level);
      Collect(command, changed);
      command.Parameters.Clear();
      command.CommandText = $"""
          UPDATE item_sensitivity SET out_of_sight = {VeilExpression}
          WHERE out_of_sight IS NOT {VeilExpression}
          RETURNING minnex_item_id;
          """;
      command.Parameters.AddWithValue("$display", display);
      Collect(command, changed);
    }

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO item_sensitivity_settings (id, level, flagged_display, checking, applied_at) VALUES (1, $level, $display, $checking, $now)
        ON CONFLICT (id) DO UPDATE SET
            level = excluded.level,
            flagged_display = excluded.flagged_display,
            checking = excluded.checking,
            applied_at = excluded.applied_at;
        """;
    command.Parameters.AddWithValue("$level", level);
    command.Parameters.AddWithValue("$display", display);
    command.Parameters.AddWithValue("$checking", settings.Checking ? 1 : 0);
    command.Parameters.AddWithValue("$now", ReferenceStatisticsStore.Format(utcNow()));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    var picked = PickScoreDerivation.ApplySensitivePenalty(command);
    var covers = StackSweep.RefreshCoversOf(command, picked, readings);

    // The flagged display or enabled toggle changes which rows the Sensitive filter keeps out by default, for every item.
    return new SensitivityChanges(
        changed.ToArray(),
        picked.Concat(covers).Distinct(StringComparer.Ordinal).ToArray(),
        WholeLibrary: applied is null || applied.Flagged != settings.Flagged || applied.Level != settings.Level || applied.Checking != settings.Checking);
  }

  /// <summary>
  /// Re-assesses every active item with stored readings after sensitivity checking transitions from off to on,
  /// so per-level classifier columns written while checking was off are recomputed immediately.
  /// </summary>
  private void RederiveStoredReadings(SqliteCommand command, SensitivitySettings settings, HashSet<string> changed)
  {
    var connection = command.Connection!;
    var transaction = command.Transaction;
    var candidateIds = new List<string>();
    command.Parameters.Clear();
    command.CommandText = """
        SELECT m.id FROM minnex_items AS m
        JOIN image_readings AS r ON r.minnex_item_id = m.id AND r.source_revision_id = m.shown_revision_id
        WHERE m.state = 'active';
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        candidateIds.Add(reader.GetString(0));
      }
    }

    if (candidateIds.Count == 0)
    {
      return;
    }

    var installed = detectorInstalled();
    var now = ReferenceStatisticsStore.Format(utcNow());
    const int chunkSize = 2_000;
    foreach (var chunk in candidateIds.Chunk(chunkSize))
    {
      var items = ReadItems(connection, transaction, chunk);
      var embeddings = ImageReadingStore.FindEmbeddings(connection, chunk, transaction);
      var storedReadings = ImageReadingStore.FindReadings(connection, chunk, vocabularies, transaction);
      var detector = ImageReadingStore.FindSensitivityDetectorReadings(connection, chunk, transaction);
      var overrides = ItemSensitivityRow.Overrides(connection, chunk, transaction);
      var previous = ReadRows(connection, transaction, chunk);
      var itemSignals = signals.Read(connection, transaction, chunk);
      foreach (var id in chunk)
      {
        if (!items.TryGetValue(id, out var shownRevisionId))
        {
          continue;
        }

        var row = Assess(
            id,
            shownRevisionId,
            embeddings.GetValueOrDefault(id),
            storedReadings.GetValueOrDefault(id),
            detector.GetValueOrDefault(id),
            overrides.GetValueOrDefault(id),
            previous.GetValueOrDefault(id),
            itemSignals.GetValueOrDefault(id) ?? AiItemSignal.Unknown,
            installed,
            settings);
        if (previous.GetValueOrDefault(id) is not { } before || before.Fingerprint != row.Fingerprint)
        {
          changed.Add(id);
        }

        Upsert(command, row, now);
      }
    }
  }

  /// <summary>The effective state: the override, else the classifier at the level of <c>$level</c>.</summary>
  private const string StateExpression = """
      (CASE override_state
          WHEN 'not_sensitive' THEN 'not_sensitive'
          WHEN 'sensitive' THEN 'blurred'
          ELSE CASE $level WHEN 'standard' THEN standard_state WHEN 'strict' THEN strict_state ELSE strictest_state END
       END)
      """;

  /// <summary>Veil rule: flagged while flagged items are hidden (<c>$display</c>).</summary>
  private const string VeilExpression = """
      (CASE WHEN assessed = 1 AND $display = 'hide' AND state IN ('blurred', 'needs_review') THEN 1 ELSE 0 END)
      """;

  private static void Collect(SqliteCommand command, HashSet<string> ids)
  {
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }
  }

  private AssessedRow Assess(
      string minnexItemId,
      string? shownRevisionId,
      StoredImageEmbedding? embedding,
      StoredImageReading? reading,
      StoredSensitivityDetectorReading? detectorReading,
      string? storedOverride,
      AssessedRow? previous,
      AiItemSignal signal,
      bool installed,
      SensitivitySettings settings)
  {
    // Every reading must be of the revision the minnex item shows now.
    var shownReading = reading is not null && shownRevisionId is not null && reading.SourceRevisionId == shownRevisionId ? reading : null;
    var fastPathFailed = shownReading is null && embedding is { IsRead: false } && embedding.SourceRevisionId == shownRevisionId;
    var detector = detectorReading is not null && detectorReading.SourceRevisionId == shownRevisionId
        ? detectorReading.IsRead ? DetectorState.Read : DetectorState.Failed
        : !settings.Checking || !installed
            ? DetectorState.NotInstalled
            // A detector installed after an item was assessed without it does not take the item back
            // to not assessed; its state is derived again when the reading arrives.
            : previous is { Assessed: true, Detector: "not_installed" } ? DetectorState.NotInstalled : DetectorState.Pending;
    var overrideValue = storedOverride is null ? (SensitiveOverride?)null : SensitiveOverrides.ParseStored(storedOverride);
    var inputs = new SensitivityInputs(
        shownReading?.Reading,
        fastPathFailed,
        detector,
        detector == DetectorState.Read ? detectorReading!.Score : null,
        signal.Faces,
        VlmContainsSensitive: false,
        overrideValue);
    var outcomes = assessor.AssessAllLevels(inputs, settings.Checking);
    var active = outcomes[settings.Level];
    var levels = outcomes.ToDictionary(
        pair => pair.Key,
        pair => pair.Value.Assessment is { } levelAssessment
            ? new ItemSensitivityLevel(SensitivityNames.State(levelAssessment.ClassifierState), levelAssessment.FlaggedCategories, levelAssessment.TopCategory, levelAssessment.P)
            : null);
    var state = active.Assessment is { } assessment ? SensitivityNames.State(assessment.State) : null;
    return new AssessedRow(
        minnexItemId,
        active.Assessed,
        active.Reason is { } reason ? SensitivityNames.Reason(reason) : null,
        vocabularies.Policy.Id,
        SensitivityNames.Faces(signal.Faces),
        SensitivityNames.Detector(detector),
        active.Assessment?.PersonPresent,
        active.Assessment?.ContextPresent,
        levels,
        storedOverride,
        state,
        settings.Checking && state is not null && SensitivityVeil.SensitiveVeil(active.Assessment!.State, settings.Flagged),
        shownReading?.SourceRevisionId,
        shownReading?.Reading.StatisticsId,
        detector == DetectorState.Read ? detectorReading!.ModelId : null);
  }

  private static void Upsert(SqliteCommand command, AssessedRow row, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, person_present, context_present,
                standard_state, standard_categories, standard_top, standard_p, standard_confidence,
                strict_state, strict_categories, strict_top, strict_p, strict_confidence,
                strictest_state, strictest_categories, strictest_top, strictest_p, strictest_confidence,
                override_state, state, out_of_sight, reading_revision_id, statistics_id, detector_model_id, assessed_at)
        SELECT $minnexItemId, $assessed, $reason, $policyId, $faces, $detector, $person, $context,
                $standardState, $standardCategories, $standardTop, $standardP, $standardConfidence,
                $strictState, $strictCategories, $strictTop, $strictP, $strictConfidence,
                $strictestState, $strictestCategories, $strictestTop, $strictestP, $strictestConfidence,
                $override, $state, $outOfSight, $readingRevisionId, $statisticsId, $detectorModelId, $now
        WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $minnexItemId)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            assessed = excluded.assessed, not_assessed_reason = excluded.not_assessed_reason, policy_id = excluded.policy_id,
            faces = excluded.faces, detector = excluded.detector, person_present = excluded.person_present, context_present = excluded.context_present,
            standard_state = excluded.standard_state, standard_categories = excluded.standard_categories, standard_top = excluded.standard_top,
            standard_p = excluded.standard_p, standard_confidence = excluded.standard_confidence,
            strict_state = excluded.strict_state, strict_categories = excluded.strict_categories, strict_top = excluded.strict_top,
            strict_p = excluded.strict_p, strict_confidence = excluded.strict_confidence,
            strictest_state = excluded.strictest_state, strictest_categories = excluded.strictest_categories, strictest_top = excluded.strictest_top,
            strictest_p = excluded.strictest_p, strictest_confidence = excluded.strictest_confidence,
            override_state = excluded.override_state, state = excluded.state, out_of_sight = excluded.out_of_sight,
            reading_revision_id = excluded.reading_revision_id, statistics_id = excluded.statistics_id,
            detector_model_id = excluded.detector_model_id, assessed_at = excluded.assessed_at;
        """;
    command.Parameters.AddWithValue("$minnexItemId", row.MinnexItemId);
    command.Parameters.AddWithValue("$assessed", row.Assessed ? 1 : 0);
    command.Parameters.AddWithValue("$reason", (object?)row.Reason ?? DBNull.Value);
    command.Parameters.AddWithValue("$policyId", row.PolicyId);
    command.Parameters.AddWithValue("$faces", row.Faces);
    command.Parameters.AddWithValue("$detector", row.Detector);
    command.Parameters.AddWithValue("$person", row.PersonPresent is { } person ? person ? 1 : 0 : DBNull.Value);
    command.Parameters.AddWithValue("$context", row.ContextPresent is { } context ? context ? 1 : 0 : DBNull.Value);
    foreach (var level in Enum.GetValues<SensitivityLevel>())
    {
      var prefix = "$" + SensitivityLevels.ToId(level);
      var assessment = row.Levels.GetValueOrDefault(level);
      command.Parameters.AddWithValue(prefix + "State", (object?)assessment?.ClassifierState ?? DBNull.Value);
      command.Parameters.AddWithValue(prefix + "Categories", assessment is null ? DBNull.Value : JsonSerializer.Serialize(assessment.Categories));
      command.Parameters.AddWithValue(prefix + "Top", (object?)assessment?.Top ?? DBNull.Value);
      command.Parameters.AddWithValue(prefix + "P", assessment is null ? DBNull.Value : assessment.P);
      command.Parameters.AddWithValue(prefix + "Confidence", (object?)assessment?.Confidence ?? DBNull.Value);
    }

    command.Parameters.AddWithValue("$override", (object?)row.Override ?? DBNull.Value);
    command.Parameters.AddWithValue("$state", (object?)row.State ?? DBNull.Value);
    command.Parameters.AddWithValue("$outOfSight", row.OutOfSight ? 1 : 0);
    command.Parameters.AddWithValue("$readingRevisionId", (object?)row.ReadingRevisionId ?? DBNull.Value);
    command.Parameters.AddWithValue("$statisticsId", (object?)row.StatisticsId ?? DBNull.Value);
    command.Parameters.AddWithValue("$detectorModelId", (object?)row.DetectorModelId ?? DBNull.Value);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>The revision each minnex item shows, for the minnex items that exist and are not deleted.</summary>
  private static Dictionary<string, string?> ReadItems(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> ids)
  {
    var items = new Dictionary<string, string?>(StringComparer.Ordinal);
    ImageReadingStore.ReadByIds(connection, transaction, "SELECT id, shown_revision_id FROM minnex_items WHERE id IN (SELECT value FROM json_each($ids)) AND state = 'active';", ids, reader =>
        items[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1));
    return items;
  }

  private static Dictionary<string, AssessedRow> ReadRows(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> ids)
  {
    var rows = new Dictionary<string, AssessedRow>(StringComparer.Ordinal);
    ImageReadingStore.ReadByIds(connection, transaction, $"{ItemSensitivityRow.Select} WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", ids, reader =>
    {
      var row = ItemSensitivityRow.Read(reader);
      rows[row.MinnexItemId] = AssessedRow.From(row);
    });
    return rows;
  }

  /// <summary>One item_sensitivity row as the derivation writes it.</summary>
  private sealed record AssessedRow(
      string MinnexItemId,
      bool Assessed,
      string? Reason,
      string PolicyId,
      string Faces,
      string Detector,
      bool? PersonPresent,
      bool? ContextPresent,
      IReadOnlyDictionary<SensitivityLevel, ItemSensitivityLevel?> Levels,
      string? Override,
      string? State,
      bool OutOfSight,
      string? ReadingRevisionId,
      string? StatisticsId,
      string? DetectorModelId)
  {
    /// <summary>The values the filters, the photo view and the picks read; a change in any of them is published.</summary>
    public string Fingerprint => string.Join('|', new object?[]
    {
      Assessed, Reason, Faces, Detector, PersonPresent, ContextPresent, Override, State, OutOfSight, DetectorModelId,
      Level(SensitivityLevel.Standard), Level(SensitivityLevel.Strict), Level(SensitivityLevel.Strictest),
    });

    public static AssessedRow From(ItemSensitivityRow row) => new(
        row.MinnexItemId,
        row.Assessed,
        row.NotAssessedReason,
        row.PolicyId,
        row.Faces,
        row.Detector,
        row.PersonPresent,
        row.ContextPresent,
        row.Levels,
        row.OverrideState,
        row.State,
        row.OutOfSight,
        row.ReadingRevisionId,
        row.StatisticsId,
        row.DetectorModelId);

    private string Level(SensitivityLevel level) => Levels.GetValueOrDefault(level) is { } assessment
        ? $"{assessment.ClassifierState}:{string.Join(',', assessment.Categories)}:{assessment.Top}:{assessment.P.ToString("R", CultureInfo.InvariantCulture)}"
        : "-";
  }
}

/// <summary>A stored item_sensitivity row, as the filters, the photo view and the intent service read it.</summary>
internal sealed record ItemSensitivityRow(
    string MinnexItemId,
    bool Assessed,
    string? NotAssessedReason,
    string PolicyId,
    string Faces,
    string Detector,
    bool? PersonPresent,
    bool? ContextPresent,
    IReadOnlyDictionary<SensitivityLevel, ItemSensitivityLevel?> Levels,
    string? OverrideState,
    string? State,
    bool OutOfSight,
    string? ReadingRevisionId,
    string? StatisticsId,
    string? DetectorModelId,
    string AssessedAt)
{
  public const string Select = """
      SELECT minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, person_present, context_present,
             standard_state, standard_categories, standard_top, standard_p,
             strict_state, strict_categories, strict_top, strict_p,
             strictest_state, strictest_categories, strictest_top, strictest_p,
             override_state, state, out_of_sight, reading_revision_id, statistics_id, detector_model_id, assessed_at
      FROM item_sensitivity
      """;

  public static ItemSensitivityRow Read(SqliteDataReader reader)
  {
    var levels = new Dictionary<SensitivityLevel, ItemSensitivityLevel?>();
    var column = 8;
    foreach (var level in new[] { SensitivityLevel.Standard, SensitivityLevel.Strict, SensitivityLevel.Strictest })
    {
      levels[level] = reader.IsDBNull(column)
          ? null
          : new ItemSensitivityLevel(
              reader.GetString(column),
              JsonSerializer.Deserialize<string[]>(reader.GetString(column + 1)) ?? Array.Empty<string>(),
              reader.IsDBNull(column + 2) ? null : reader.GetString(column + 2),
              reader.GetDouble(column + 3));
      column += 4;
    }

    return new ItemSensitivityRow(
        reader.GetString(0),
        reader.GetInt64(1) == 1,
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetInt64(6) == 1,
        reader.IsDBNull(7) ? null : reader.GetInt64(7) == 1,
        levels,
        reader.IsDBNull(20) ? null : reader.GetString(20),
        reader.IsDBNull(21) ? null : reader.GetString(21),
        reader.GetInt64(22) == 1,
        reader.IsDBNull(23) ? null : reader.GetString(23),
        reader.IsDBNull(24) ? null : reader.GetString(24),
        reader.IsDBNull(25) ? null : reader.GetString(25),
        reader.GetString(26));
  }

  /// <summary>
  /// The effective state of a minnex item under <paramref name="settings"/>: the user's override, else the classifier
  /// at the settings' level, else, for an item without an assessment (<paramref name="row"/> is null or not assessed),
  /// the state such an item is treated as (<see cref="SensitivityVeil.Unchecked"/>). The override is the one stored as
  /// user intent now (<paramref name="storedOverride"/>), which the row copies at its next assessment.
  /// </summary>
  public static string StateOf(ItemSensitivityRow? row, SensitivitySettings settings, string? storedOverride) =>
      !settings.Checking ? SensitivityNames.State(SensitiveState.NotSensitive)
      : storedOverride is { } chosen ? SensitivityNames.OverrideState(chosen)
      : row is { Assessed: true } && row.Levels.GetValueOrDefault(settings.Level)?.ClassifierState is { } classified ? classified
      : SensitivityNames.State(SensitivityVeil.Unchecked);

  /// <summary>The users' overrides of minnex items, as stored user intent.</summary>
  public static IReadOnlyDictionary<string, string> Overrides(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
    ImageReadingStore.ReadByIds(connection, transaction, "SELECT minnex_item_id, override_state FROM sensitive_content_overrides WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", minnexItemIds, reader =>
        overrides[reader.GetString(0)] = reader.GetString(1));
    return overrides;
  }

  public ItemSensitivityLevel? At(SensitivityLevel level) => Levels.GetValueOrDefault(level);

  public static IReadOnlyDictionary<string, ItemSensitivityRow> Find(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    var rows = new Dictionary<string, ItemSensitivityRow>(StringComparer.Ordinal);
    ImageReadingStore.ReadByIds(connection, transaction, $"{Select} WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", minnexItemIds, reader =>
    {
      var row = Read(reader);
      rows[row.MinnexItemId] = row;
    });
    return rows;
  }
}

/// <summary>The classifier's assessment at one level: its state, the flagged categories highest first, the top category and the deciding reading.</summary>
internal sealed record ItemSensitivityLevel(string ClassifierState, IReadOnlyList<string> Categories, string? Top, double P)
{
  public string Confidence => SensitivityNames.Confidence(SensitivityAssessor.ConfidenceOf(P));
}
