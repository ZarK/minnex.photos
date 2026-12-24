using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>ai</c> part of a minnex item's detail read: what the fast path read (content type, curated
/// keywords with p and z, tags, raw appeal and sharpness with their percentiles and bands against
/// the current reference snapshot, the surface), the sensitive readings and the assessment with the
/// state under the library's settings, the detector's reading, the text in the photo, and the pick
/// score, each with where it came from. A product that is missing says why: not run yet, no input,
/// failed or not enabled.
/// </summary>
internal sealed class AiDetailPart : IMinnexItemDetailPart
{
  private readonly ImageReadingVocabularies vocabularies;
  private readonly ReferenceStatisticsStore statistics;
  private readonly string imageModelId;
  private readonly Func<bool> imageModelInstalled;
  private readonly Func<string, string?> modelName;
  private readonly Func<StageAvailabilityStatus> textReader;

  public AiDetailPart(
      ImageReadingVocabularies vocabularies,
      ReferenceStatisticsStore statistics,
      string imageModelId,
      Func<bool> imageModelInstalled,
      Func<string, string?> modelName,
      Func<StageAvailabilityStatus> textReaderAvailability)
  {
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
    this.imageModelId = imageModelId ?? throw new ArgumentNullException(nameof(imageModelId));
    this.imageModelInstalled = imageModelInstalled ?? throw new ArgumentNullException(nameof(imageModelInstalled));
    this.modelName = modelName ?? throw new ArgumentNullException(nameof(modelName));
    textReader = textReaderAvailability ?? throw new ArgumentNullException(nameof(textReaderAvailability));
  }

  public string Include => AiDimensions.Ai;

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    ArgumentNullException.ThrowIfNull(connection);
    var id = MinnexItems.ResolveId(connection, minnexItemId) ?? minnexItemId;
    var shown = ShownTiers.Find(connection, id, ThumbnailTiers.Medium);
    var embedding = ImageReadingStore.FindEmbedding(connection, id);
    var reading = ImageReadingStore.FindReading(connection, id, vocabularies);
    var ownKeywords = ReadOwnKeywords(connection, id);
    var currentReading = reading is not null && shown?.RevisionId is not null && reading.SourceRevisionId == shown.RevisionId ? reading : null;
    var snapshot = currentReading is null ? null : statistics.Current(connection, currentReading.Reading.ModelId)?.Snapshot;
    var settings = SensitivitySettingsStore.Read(connection);
    var sensitivity = ItemSensitivityRow.Find(connection, new[] { id }).GetValueOrDefault(id);
    var detector = ImageReadingStore.FindSensitivityDetector(connection, id);
    var overrideRow = ReadOverride(connection, id);
    var pickScore = ReadPickScore(connection, id);
    var text = TextInPhotoStore.Find(connection, id);

    writer.WriteStartObject();
    writer.WriteString("state", FastPathState(shown, embedding, currentReading));
    if (embedding is { IsRead: false } && embedding.SourceRevisionId == shown?.RevisionId)
    {
      writer.WriteString("problem", embedding.Problem);
    }

    writer.WriteString("revisionId", shown?.RevisionId);
    WriteModel(writer, embedding);
    if (currentReading is { } stored)
    {
      WriteReading(writer, stored, snapshot, ownKeywords);
    }
    else
    {
      WriteOwnKeywords(writer, ownKeywords);
    }

    if (pickScore is { } score)
    {
      writer.WriteNumber("pickScore", score);
    }

    if (settings.Checking)
    {
      WriteSensitive(writer, sensitivity, currentReading, detector, overrideRow, settings);
    }

    WriteText(writer, text, shown?.RevisionId);
    writer.WriteEndObject();
  }

  private string FastPathState(ShownTier? shown, StoredImageEmbedding? embedding, StoredImageReading? reading)
  {
    if (reading is not null)
    {
      return "read";
    }

    if (embedding is { IsRead: false } && embedding.SourceRevisionId == shown?.RevisionId)
    {
      return "failed";
    }

    if (shown?.TierPath is null)
    {
      return "noInput";
    }

    return imageModelInstalled() ? "notRun" : "notEnabled";
  }

  private void WriteModel(Utf8JsonWriter writer, StoredImageEmbedding? embedding)
  {
    writer.WriteStartObject("model");
    var modelId = embedding?.ModelId ?? imageModelId;
    writer.WriteString("id", modelId);
    writer.WriteString("name", modelName(modelId));
    if (embedding is { IsRead: true })
    {
      writer.WriteNumber("dimension", embedding.Dimension);
      writer.WriteString("sourceRevisionId", embedding.SourceRevisionId);
      writer.WriteString("sourceTier", embedding.SourceTier);
      writer.WriteString("sourceTierSha256", embedding.SourceTierSha256);
      writer.WriteString("embeddedAt", embedding.ReadAt);
      writer.WriteNumber("stageVersion", embedding.StageVersion);
    }

    writer.WriteEndObject();
  }

  private void WriteReading(Utf8JsonWriter writer, StoredImageReading stored, ReferenceStatisticsSnapshot? snapshot, IReadOnlyList<(string Key, string Word, bool TakenAway)> ownKeywords)
  {
    var reading = stored.Reading;
    var takenAway = ownKeywords.Where(keyword => keyword.TakenAway).Select(keyword => keyword.Key).ToHashSet(StringComparer.Ordinal);
    var contentType = vocabularies.ContentType(reading.ContentType.Id);
    writer.WriteStartObject("contentType");
    writer.WriteString("id", reading.ContentType.Id);
    writer.WriteString("label", contentType?.Label);
    writer.WriteString("singular", contentType?.Singular);
    writer.WriteNumber("share", reading.ContentType.Share);
    writer.WriteBoolean("unsure", reading.ContentType.Unsure);
    writer.WriteEndObject();

    WriteOwnKeywords(writer, ownKeywords);
    writer.WriteStartArray("keywords");
    foreach (var keyword in reading.Keywords ?? Array.Empty<KeywordReading>())
    {
      var concept = vocabularies.ConceptById(keyword.ConceptId);
      writer.WriteStartObject();
      writer.WriteString("group", keyword.Group);
      writer.WriteString("groupLabel", vocabularies.GroupLabel(keyword.Group));
      writer.WriteString("conceptId", keyword.ConceptId);
      writer.WriteString("label", concept?.Label ?? keyword.ConceptId);
      writer.WriteNumber("p", keyword.P);
      writer.WriteNumber("z", keyword.Z);
      writer.WriteBoolean("takenAway", concept is not null && takenAway.Contains(ImageReadingVocabularies.LabelKey(concept.Label)));
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
    writer.WriteStartArray("tags");
    foreach (var tag in reading.Tags ?? Array.Empty<int>())
    {
      var label = vocabularies.TagLabel(reading.TagVocabularyId, tag);
      if (label is null)
      {
        continue;
      }

      writer.WriteStartObject();
      writer.WriteNumber("index", tag);
      writer.WriteString("label", label);
      if (vocabularies.CuratedMatches.GetValueOrDefault(tag) is { } concept)
      {
        writer.WriteString("conceptId", concept.Id);
      }

      writer.WriteBoolean("takenAway", takenAway.Contains(ImageReadingVocabularies.LabelKey(label)));
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
    writer.WriteString("keywordsState", reading.Keywords is null ? "waitingForReferenceStatistics" : "read");
    writer.WriteString("tagsState", reading.Tags is not null ? "read" : reading.Keywords is null ? "waitingForReferenceStatistics" : "notEnabled");

    var usable = snapshot is not null && snapshot.ModelId == reading.ModelId ? snapshot : null;
    writer.WriteStartObject("appeal");
    writer.WriteNumber("raw", reading.AppealRaw);
    if (usable?.AppealPercentile(reading.AppealRaw) is { } appeal)
    {
      writer.WriteNumber("percentile", appeal);
      writer.WriteString("band", QualityBands.Appeal(appeal));
    }

    writer.WriteEndObject();
    writer.WriteStartObject("sharpness");
    if (reading.SharpnessRaw is { } sharpnessRaw)
    {
      writer.WriteNumber("raw", sharpnessRaw);
    }
    else
    {
      writer.WriteNull("raw");
    }

    if (usable is not null)
    {
      var sharpness = usable.SharpnessPercentile(reading.SharpnessRaw) ?? 0;
      writer.WriteNumber("percentile", sharpness);
      writer.WriteString("band", QualityBands.Sharpness(sharpness));
    }

    writer.WriteEndObject();
    if (reading.Surface is { } surface)
    {
      writer.WriteStartObject("surface");
      writer.WriteString("kind", surface.Kind);
      writer.WriteNumber("p", surface.P);
      writer.WriteEndObject();
    }
    else
    {
      writer.WriteNull("surface");
    }

    writer.WriteStartObject("provenance");
    writer.WriteString("stage", "read_image");
    writer.WriteNumber("stageVersion", stored.StageVersion);
    writer.WriteString("modelId", reading.ModelId);
    writer.WriteString("vocabularyId", reading.VocabularyId);
    writer.WriteString("policyId", reading.PolicyId);
    writer.WriteString("statisticsId", reading.StatisticsId);
    writer.WriteString("tagVocabularyId", reading.TagVocabularyId);
    writer.WriteString("percentilesFrom", usable?.Id);
    writer.WriteString("sourceRevisionId", stored.SourceRevisionId);
    writer.WriteString("readAt", stored.ReadAt);
    writer.WriteEndObject();
  }

  private static void WriteOwnKeywords(Utf8JsonWriter writer, IReadOnlyList<(string Key, string Word, bool TakenAway)> ownKeywords)
  {
    writer.WriteStartArray("ownKeywords");
    foreach (var keyword in ownKeywords.Where(keyword => !keyword.TakenAway))
    {
      writer.WriteStringValue(keyword.Word);
    }

    writer.WriteEndArray();
    writer.WriteStartArray("takenAway");
    foreach (var keyword in ownKeywords.Where(keyword => keyword.TakenAway))
    {
      writer.WriteStringValue(keyword.Word);
    }

    writer.WriteEndArray();
  }

  private void WriteSensitive(
      Utf8JsonWriter writer,
      ItemSensitivityRow? row,
      StoredImageReading? reading,
      StoredSensitivityDetectorReading? detector,
      (string State, string? ClassifierState, string? Level, string UpdatedAt)? overrideRow,
      SensitivitySettings settings)
  {
    var policy = vocabularies.Policy;
    writer.WriteStartObject("sensitive");
    writer.WriteString("level", SensitivityLevels.ToId(settings.Level));
    writer.WriteString("flaggedDisplay", SensitivityNames.Display(settings.Flagged));
    // A photo without an assessment has the state of a flagged photo, or the one the user chose for it. Nothing the
    // readers stored for it is written (no reading, score or detector state), so its details do not tell it from a
    // flagged photo and show nothing of a check that has not ended.
    var assessed = row is { Assessed: true } && row.At(settings.Level) is not null ? row : null;
    var state = ItemSensitivityRow.StateOf(assessed, settings, overrideRow?.State);
    writer.WriteString("state", Camel(state));
    writer.WriteString("decidedBy", overrideRow is null ? "classifier" : "you");
    writer.WriteBoolean("outOfSight", SensitivityVeil.SensitiveVeil(SensitivityNames.ParseState(state), settings.Flagged));
    if (overrideRow is { } chosen)
    {
      writer.WriteStartObject("override");
      writer.WriteString("state", Camel(chosen.State));
      writer.WriteString("classifierStateAtOverride", chosen.ClassifierState);
      writer.WriteString("levelAtOverride", chosen.Level);
      writer.WriteString("at", chosen.UpdatedAt);
      writer.WriteEndObject();
    }

    if (assessed is null)
    {
      writer.WriteBoolean("flagged", true);
      writer.WriteEndObject();
      return;
    }

    var level = assessed.At(settings.Level)!;
    writer.WriteString("classifierState", Camel(level.ClassifierState));
    writer.WriteBoolean("flagged", level.ClassifierState != "not_sensitive");
    writer.WriteStartArray("categories");
    var writtenLabels = new HashSet<string>(StringComparer.Ordinal);
    foreach (var category in level.Categories)
    {
      var label = policy.LabelOf(category);
      if (!writtenLabels.Add(label))
      {
        continue;
      }

      writer.WriteStartObject();
      writer.WriteString("id", category);
      writer.WriteString("label", label);
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
    if (level.Top is { } top)
    {
      writer.WriteStartObject("topCategory");
      writer.WriteString("id", top);
      writer.WriteString("label", policy.LabelOf(top));
      writer.WriteEndObject();
    }

    writer.WriteNumber("p", level.P);
    writer.WriteString("confidence", level.Confidence);
    writer.WriteBoolean("personPresent", assessed.PersonPresent == true);
    writer.WriteBoolean("contextPresent", assessed.ContextPresent == true);
    writer.WriteString("faces", Camel(assessed.Faces));
    writer.WriteString("policyId", assessed.PolicyId);
    writer.WriteString("assessedAt", assessed.AssessedAt);

    var scores = new List<(string Category, double P)>();
    if (reading is not null)
    {
      writer.WriteStartObject("scores");
      foreach (var (category, score) in reading.Reading.SensitiveScores)
      {
        writer.WriteNumber(category, score);
        scores.Add((category, score));
      }

      writer.WriteEndObject();
    }

    var detectorRead = detector is not null && detector.SourceRevisionId == reading?.SourceRevisionId ? detector : null;
    writer.WriteStartObject("detector");
    writer.WriteString("state", detectorRead is null ? Camel(assessed.Detector) : detectorRead.IsRead ? "read" : "failed");
    if (detectorRead is not null)
    {
      writer.WriteString("modelId", detectorRead.ModelId);
      writer.WriteString("modelRevision", detectorRead.ModelRevision);
      if (detectorRead.Score is { } score)
      {
        writer.WriteNumber("score", score);
        scores.Add((policy.Detector.Id, score));
      }

      writer.WriteString("readAt", detectorRead.ReadAt);
    }

    writer.WriteEndObject();

    // The highest of every stored reading, the detector's included, for an item that is not flagged.
    if (scores.Count > 0)
    {
      var (category, p) = scores.OrderByDescending(entry => entry.P).First();
      writer.WriteStartObject("highestReading");
      writer.WriteString("category", category);
      writer.WriteString("label", policy.LabelOf(category));
      writer.WriteNumber("p", p);
      writer.WriteEndObject();
    }

    writer.WriteEndObject();
  }

  private void WriteText(Utf8JsonWriter writer, TextInPhotoReading? text, string? shownRevisionId)
  {
    writer.WriteStartObject("textInPhoto");
    if (text is null || text.SourceRevisionId != shownRevisionId)
    {
      // The models can be installed while the sidecar runs, so their state is read each time.
      var availability = textReader();
      writer.WriteString("state", availability.Available ? "notRun" : "notEnabled");
      if (!availability.Available)
      {
        writer.WriteString("reason", availability.Reason);
      }
    }
    else
    {
      writer.WriteString("state", text.Error == TextInPhotoStore.TooLargeError ? "tooLarge" : text.Error is not null ? "failed" : text.Text is null ? "noText" : "text");
      writer.WriteString("text", text.Text);
      if (text.Angle is { } angle)
      {
        writer.WriteNumber("angle", angle);
      }

      writer.WriteString("engine", text.Engine);
      writer.WriteString("engineVersion", text.EngineVersion);
      writer.WriteString("languages", text.Languages);
      writer.WriteString("sourceTier", text.SourceTier);
      writer.WriteString("readAt", text.ReadAt);
    }

    writer.WriteEndObject();
  }

  private static IReadOnlyList<(string Key, string Word, bool TakenAway)> ReadOwnKeywords(SqliteConnection connection, string minnexItemId)
  {
    var keywords = new List<(string, string, bool)>();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT keyword_key, keyword, removed_by_user FROM media_keywords WHERE minnex_item_id = $id AND source = 'user' AND keyword_key IS NOT NULL ORDER BY keyword_key;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keywords.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2) == 1));
    }

    return keywords;
  }

  private static (string State, string? ClassifierState, string? Level, string UpdatedAt)? ReadOverride(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT override_state, classifier_state_at_override, level_at_override, updated_at FROM sensitive_content_overrides WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3))
        : null;
  }

  private static double? ReadPickScore(SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT pick_score FROM pick_scores WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() is double score ? score : null;
  }

  /// <summary>A stored snake_case name as the camelCase value of the detail response.</summary>
  private static string Camel(string value)
  {
    var parts = value.Split('_');
    return parts[0] + string.Concat(parts.Skip(1).Select(part => part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..]));
  }
}
