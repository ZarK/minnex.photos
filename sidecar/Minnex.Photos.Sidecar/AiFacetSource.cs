using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The filter dimensions of the image readings (engine contract 3.5):
/// <list type="bullet">
/// <item><c>ai</c>, grouped: scenes, things and people, activities and occasions (the curated keywords),
/// and "Things, scenes and more" (the tags the curated vocabulary does not name). A tag or an own
/// keyword whose label is a curated keyword's label counts under that keyword; an own keyword
/// otherwise has its row among the tags. Apple's own labels of the item's files (an osxphotos export) are labels in the same
/// way: one row per label, whatever gave it. A taken-away label leaves the item's rows.</item>
/// <item><c>content</c>: one row per content type.</item>
/// <item><c>quality</c>, grouped: sharpness and appeal bands from the percentiles of the current
/// reference snapshot, exposure from the colour lightness, look-alikes from the near-duplicate groups,
/// and the analysis done.</item>
/// <item><c>sensitive</c>, grouped: state, category, confidence, decided by and model. Every state and
/// category is always a row, and the rows the flagged display keeps out are the default exclusions.</item>
/// </list>
/// The state and the rows follow the library's current settings and the overrides stored as user
/// intent. An item without an assessment holds the state row of a flagged item (or of the user's choice for it) and
/// no other Sensitive row; an item the fast path has not read holds none of the other rows.
/// </summary>
internal sealed class AiFacetSource : IFacetSource
{
  public const string TagGroupId = "ai:tag";

  private static string FlaggedStateLabel(FlaggedDisplay display) => display switch
  {
    FlaggedDisplay.Blur => "Blurred",
    FlaggedDisplay.Hide => "Hidden",
    _ => "Flagged",
  };

  private static readonly (string Group, string Label, (string Id, string Label)[] Rows)[] QualityGroups =
  {
    ("sharpness", "Sharpness", new[] { ("sharp", "Sharp"), ("soft", "A little soft"), ("blurry", "Blurry") }),
    ("appeal", "Appeal", new[] { ("excellent", "Excellent"), ("good", "Good"), ("acceptable", "Acceptable"), ("poor", "Poor") }),
    ("exposure", "Exposure", new[] { ("under", "Too dark"), ("ok", "Well exposed"), ("over", "Too bright") }),
    ("lookalikes", "Look-alikes", new[] { ("same", "Looks the same as another"), ("unique", "One of a kind") }),
    ("analysis", "Analysis", new[] { ("keywords", "Keywords and embedding") }),
  };

  private readonly ImageReadingVocabularies vocabularies;
  private readonly ReferenceStatisticsStore statistics;
  private readonly IAiItemSignals signals;
  private readonly Func<string, string?> modelName;

  /// <param name="modelName">The display name of a model id, for the Model rows; none for an unknown model.</param>
  public AiFacetSource(ImageReadingVocabularies vocabularies, ReferenceStatisticsStore statistics, IAiItemSignals signals, Func<string, string?> modelName)
  {
    this.vocabularies = vocabularies ?? throw new ArgumentNullException(nameof(vocabularies));
    this.statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
    this.signals = signals ?? throw new ArgumentNullException(nameof(signals));
    this.modelName = modelName ?? throw new ArgumentNullException(nameof(modelName));
  }

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(AiDimensions.Ai, "AI keywords", "AI keyword", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued),
    new FacetDimensionDefinition(AiDimensions.Content, "Content type", "Content type", FacetDimensionKind.Flat, FacetDimensionOptions.NaturalOrder),
    new FacetDimensionDefinition(AiDimensions.Quality, "Quality", "Quality", FacetDimensionKind.Grouped, FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued),
    new FacetDimensionDefinition(AiDimensions.Sensitive, "Sensitive", "Sensitive", FacetDimensionKind.Grouped, FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued),
  };

  public static string StateNode(string state) => $"sensitive:state:{state}";

  public static string CategoryNode(string category) => category is "partial_exposure" or "explicit_exposure"
      ? "sensitive:category:adult_intimate_exposure"
      : $"sensitive:category:{category}";

  /// <summary>The Category row of photos flagged on a low reading only.</summary>
  public const string LowReadingNode = "sensitive:category:low_reading";

  public static string ConceptNode(CuratedConcept concept) => $"ai:{concept.Group}:{concept.Id}";

  public static string TagNode(string labelKey) => $"{TagGroupId}:{labelKey}";

  /// <summary>The row of a label: the curated keyword with that label, else its row among the tags.</summary>
  public static string LabelNode(ImageReadingVocabularies vocabularies, string label)
  {
    var key = ImageReadingVocabularies.LabelKey(label);
    return vocabularies.ConceptByLabel(key) is { } concept ? ConceptNode(concept) : TagNode(key);
  }

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    var settings = SensitivitySettingsStore.Read(connection);
    AddFixedNodes(batch, settings);
    if (items.Count == 0)
    {
      return;
    }

    var ids = items.Select(item => item.MinnexItemId).Distinct(StringComparer.Ordinal).ToArray();
    var readings = new Dictionary<string, StoredImageReading>(StringComparer.Ordinal);
    Load(connection, $"{ImageReadingStore.ReadingSelect}", "minnex_item_id", ids, reader =>
    {
      var reading = ImageReadingStore.ReadReading(reader, 0, vocabularies);
      readings[reading.MinnexItemId] = reading;
    });
    cancellationToken.ThrowIfCancellationRequested();
    var sensitivity = new Dictionary<string, ItemSensitivityRow>(StringComparer.Ordinal);
    Load(connection, ItemSensitivityRow.Select, "minnex_item_id", ids, reader =>
    {
      var row = ItemSensitivityRow.Read(reader);
      sensitivity[row.MinnexItemId] = row;
    });
    var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
    Load(connection, "SELECT minnex_item_id, override_state FROM sensitive_content_overrides", "minnex_item_id", ids, reader =>
        overrides[reader.GetString(0)] = reader.GetString(1));
    var keywords = new Dictionary<string, List<(string Key, string Word, bool TakenAway)>>(StringComparer.Ordinal);
    Load(connection, "SELECT minnex_item_id, keyword_key, keyword, removed_by_user FROM media_keywords WHERE source = 'user' AND keyword_key IS NOT NULL", "minnex_item_id", ids, reader =>
    {
      var id = reader.GetString(0);
      if (!keywords.TryGetValue(id, out var list))
      {
        keywords[id] = list = new List<(string, string, bool)>();
      }

      list.Add((reader.GetString(1), reader.GetString(2), reader.GetInt64(3) == 1));
    });
    // Apple's own labels of the item's files (ApplePhotosDetails): labels as the models' are, whatever made them.
    var appleLabels = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    ImageReadingStore.ReadByIds(
        connection,
        null,
        """
        SELECT c.minnex_item_id, l.label
        FROM json_each($ids) AS _wanted
        CROSS JOIN file_copies AS c ON c.minnex_item_id = _wanted.value AND c.state <> 'replaced' AND c.active_revision_id IS NOT NULL
        CROSS JOIN apple_photos_records AS a ON a.revision_id = c.active_revision_id
        CROSS JOIN apple_photos_labels AS l ON l.revision_id = a.revision_id;
        """,
        ids,
        reader =>
        {
          var id = reader.GetString(0);
          if (!appleLabels.TryGetValue(id, out var list))
          {
            appleLabels[id] = list = new List<string>();
          }

          list.Add(reader.GetString(1));
        });
    cancellationToken.ThrowIfCancellationRequested();
    var itemSignals = signals.Read(connection, null, ids);
    var snapshots = new Dictionary<string, ReferenceStatisticsSnapshot?>(StringComparer.Ordinal);
    var upserted = new HashSet<string>(StringComparer.Ordinal);
    var aiLeaves = new List<string>();
    var qualityLeaves = new List<string>();
    var sensitiveLeaves = new List<string>();
    foreach (var item in items)
    {
      aiLeaves.Clear();
      qualityLeaves.Clear();
      sensitiveLeaves.Clear();
      var reading = readings.GetValueOrDefault(item.MinnexItemId);
      var own = keywords.GetValueOrDefault(item.MinnexItemId);
      var rejected = own?.Where(keyword => keyword.TakenAway).Select(keyword => keyword.Key).ToHashSet(StringComparer.Ordinal);
      if (reading is not null)
      {
        AddReadingLeaves(batch, upserted, reading.Reading, rejected, aiLeaves);
      }

      if (own is not null)
      {
        foreach (var (key, word, takenAway) in own)
        {
          if (!takenAway)
          {
            AddLabelLeaf(batch, upserted, key, word, aiLeaves);
          }
        }
      }

      // A label the person took away is gone whoever gave it.
      foreach (var label in appleLabels.GetValueOrDefault(item.MinnexItemId) ?? Enumerable.Empty<string>())
      {
        var key = ImageReadingVocabularies.LabelKey(label);
        if (rejected?.Contains(key) != true)
        {
          AddLabelLeaf(batch, upserted, key, label, aiLeaves);
        }
      }

      batch.SetLeaves(item.Ordinal, AiDimensions.Ai, aiLeaves.Distinct(StringComparer.Ordinal).ToArray());
      batch.SetLeaves(item.Ordinal, AiDimensions.Content, reading is null ? Array.Empty<string>() : new[] { $"content:{reading.Reading.ContentType.Id}" });
      if (reading is not null)
      {
        if (!snapshots.TryGetValue(reading.Reading.ModelId, out var snapshot))
        {
          snapshots[reading.Reading.ModelId] = snapshot = statistics.Current(connection, reading.Reading.ModelId)?.Snapshot;
        }

        AddQualityLeaves(reading.Reading, snapshot, itemSignals.GetValueOrDefault(item.MinnexItemId) ?? AiItemSignal.Unknown, qualityLeaves);
      }

      batch.SetLeaves(item.Ordinal, AiDimensions.Quality, qualityLeaves.ToArray());
      AddSensitiveLeaves(batch, upserted, sensitivity.GetValueOrDefault(item.MinnexItemId), overrides.GetValueOrDefault(item.MinnexItemId), reading?.Reading.ModelId, settings, sensitiveLeaves);

      batch.SetLeaves(item.Ordinal, AiDimensions.Sensitive, sensitiveLeaves.ToArray());
    }
  }

  private void AddFixedNodes(FacetIndexBatch batch, SensitivitySettings settings)
  {
    var groupOrder = 0;
    foreach (var group in vocabularies.Vocabulary.Groups)
    {
      batch.UpsertNode(AiDimensions.Ai, new FacetNodeSpec($"ai:{group.Id}", group.Label, Order: groupOrder++));
    }

    batch.UpsertNode(AiDimensions.Ai, new FacetNodeSpec(TagGroupId, "Things, scenes and more", Order: groupOrder));

    var contentOrder = 0;
    foreach (var contentType in vocabularies.Vocabulary.ContentTypes)
    {
      batch.UpsertNode(AiDimensions.Content, new FacetNodeSpec($"content:{contentType.Id}", contentType.Label, Order: contentOrder++));
    }

    for (var group = 0; group < QualityGroups.Length; group++)
    {
      var (groupId, label, rows) = QualityGroups[group];
      batch.UpsertNode(AiDimensions.Quality, new FacetNodeSpec($"quality:{groupId}", label, Order: group));
      for (var row = 0; row < rows.Length; row++)
      {
        batch.UpsertNode(AiDimensions.Quality, new FacetNodeSpec($"quality:{groupId}:{rows[row].Id}", rows[row].Label, $"quality:{groupId}", row));
      }
    }

    if (!settings.Checking)
    {
      batch.SetDefaultExclusions(AiDimensions.Sensitive, Array.Empty<string>());
      return;
    }

    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:state", "Status", Order: 0));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec(StateNode("not_sensitive"), "Not sensitive", "sensitive:state", 0));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec(StateNode("blurred"), FlaggedStateLabel(settings.Flagged), "sensitive:state", 1));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec(StateNode("needs_review"), "Needs review", "sensitive:state", 2));

    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:category", "Category", Order: 1));
    var policy = vocabularies.Policy;
    var categories = new List<(string NodeId, string Label)>();
    var seenCategories = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (id, label) in policy.Categories.Select(category => (category.Id, category.Label))
        .Append((policy.Detector.Id, policy.Detector.Label))
        .Append((policy.Unknown.Id, policy.Unknown.Label)))
    {
      var nodeId = CategoryNode(id);
      if (seenCategories.Add(nodeId))
      {
        categories.Add((nodeId, label));
      }
    }

    for (var index = 0; index < categories.Count; index++)
    {
      batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec(categories[index].NodeId, categories[index].Label, "sensitive:category", index));
    }

    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec(LowReadingNode, "Possible match", "sensitive:category", categories.Count));

    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:confidence", "Confidence", Order: 2));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:confidence:high", "High", "sensitive:confidence", 0));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:confidence:medium", "Medium", "sensitive:confidence", 1));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:confidence:low", "Low", "sensitive:confidence", 2));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:source", "Decided by", Order: 3));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:source:classifier", "The classifier", "sensitive:source", 0));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:source:you", "You", "sensitive:source", 1));
    batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec("sensitive:model", "Model", Order: 4));

    // Veil rule: flagged items while flagged items are hidden.
    batch.SetDefaultExclusions(AiDimensions.Sensitive, settings.Flagged == FlaggedDisplay.Hide
        ? new[] { StateNode("blurred"), StateNode("needs_review") }
        : Array.Empty<string>());
  }

  private void AddReadingLeaves(FacetIndexBatch batch, HashSet<string> upserted, ImageReading reading, HashSet<string>? rejected, List<string> leaves)
  {
    foreach (var keyword in reading.Keywords ?? Array.Empty<KeywordReading>())
    {
      if (vocabularies.ConceptById(keyword.ConceptId) is { } concept && rejected?.Contains(ImageReadingVocabularies.LabelKey(concept.Label)) != true)
      {
        leaves.Add(Concept(batch, upserted, concept));
      }
    }

    foreach (var tag in reading.Tags ?? Array.Empty<int>())
    {
      if (vocabularies.TagLabel(reading.TagVocabularyId, tag) is not { } label)
      {
        continue;
      }

      var key = ImageReadingVocabularies.LabelKey(label);
      if (rejected?.Contains(key) != true)
      {
        AddLabelLeaf(batch, upserted, key, label, leaves);
      }
    }
  }

  /// <summary>A label's row: the curated keyword with that label, else its row among the tags.</summary>
  private void AddLabelLeaf(FacetIndexBatch batch, HashSet<string> upserted, string key, string label, List<string> leaves)
  {
    if (vocabularies.ConceptByLabel(key) is { } concept)
    {
      leaves.Add(Concept(batch, upserted, concept));
      return;
    }

    var id = TagNode(key);
    if (upserted.Add(id))
    {
      batch.UpsertNode(AiDimensions.Ai, new FacetNodeSpec(id, label, TagGroupId));
    }

    leaves.Add(id);
  }

  private static string Concept(FacetIndexBatch batch, HashSet<string> upserted, CuratedConcept concept)
  {
    var id = ConceptNode(concept);
    if (upserted.Add(id))
    {
      batch.UpsertNode(AiDimensions.Ai, new FacetNodeSpec(id, concept.Label, $"ai:{concept.Group}"));
    }

    return id;
  }

  private static void AddQualityLeaves(ImageReading reading, ReferenceStatisticsSnapshot? snapshot, AiItemSignal signal, List<string> leaves)
  {
    if (snapshot is not null && snapshot.ModelId == reading.ModelId && snapshot.AppealPercentile(reading.AppealRaw) is { } appeal)
    {
      // A sharpness that could not be measured counts as the lowest, as in the pick score.
      leaves.Add($"quality:sharpness:{QualityBands.Sharpness(snapshot.SharpnessPercentile(reading.SharpnessRaw) ?? 0)}");
      leaves.Add($"quality:appeal:{QualityBands.Appeal(appeal)}");
    }

    if (QualityBands.Exposure(signal.Lightness) is { } exposure)
    {
      leaves.Add($"quality:exposure:{exposure}");
    }

    if (signal.InNearDuplicateGroup is { } grouped)
    {
      leaves.Add(grouped ? "quality:lookalikes:same" : "quality:lookalikes:unique");
    }

    leaves.Add("quality:analysis:keywords");
  }

  /// <summary>
  /// The Sensitive rows of one item. Every item holds its state row: an item without an assessment (no row, or one not
  /// assessed) holds a flagged item's unless the user chose one, and "You" when the user chose. The rows of what the
  /// classifier read are held by assessed items only, and the model's row by those with a reading.
  /// </summary>
  private void AddSensitiveLeaves(FacetIndexBatch batch, HashSet<string> upserted, ItemSensitivityRow? stored, string? storedOverride, string? imageModelId, SensitivitySettings settings, List<string> leaves)
  {
    if (!settings.Checking)
    {
      return;
    }

    var row = stored is { Assessed: true } ? stored : null;
    leaves.Add(StateNode(ItemSensitivityRow.StateOf(row, settings, storedOverride)));
    if (storedOverride is not null)
    {
      leaves.Add("sensitive:source:you");
    }

    if (row is null || imageModelId is null)
    {
      return;
    }

    if (storedOverride is null)
    {
      leaves.Add("sensitive:source:classifier");
    }

    leaves.Add(Model(batch, upserted, imageModelId, zeroShot: true));
    if (row.Detector == "read" && row.DetectorModelId is { } detectorModelId)
    {
      leaves.Add(Model(batch, upserted, detectorModelId, zeroShot: false));
    }

    // Category and confidence come from the classifier, also when an override is set. A photo is listed
    // under the category of its deciding reading, and only when that reading is more than a low one: a photo flagged to be safe on a
    // reading of a few per mille is not "explicit exposure", and is listed as flagged on a low reading.
    if (row.At(settings.Level) is { Categories.Count: > 0 } level)
    {
      if (level.Confidence == "low")
      {
        leaves.Add(LowReadingNode);
      }
      else
      {
        // The category with the deciding reading; the others passed only their low bars.
        leaves.Add(CategoryNode(level.Top ?? level.Categories[0]));
      }

      leaves.Add($"sensitive:confidence:{level.Confidence}");
    }
  }

  private string Model(FacetIndexBatch batch, HashSet<string> upserted, string modelId, bool zeroShot)
  {
    var id = $"sensitive:model:{modelId}";
    if (upserted.Add(id))
    {
      var name = modelName(modelId) ?? modelId;
      batch.UpsertNode(AiDimensions.Sensitive, new FacetNodeSpec(id, zeroShot ? $"{name}, zero-shot" : name, "sensitive:model", zeroShot ? 0 : 1));
    }

    return id;
  }

  private static readonly System.Text.RegularExpressions.Regex FromClausePattern =
      new(@"\sFROM\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

  private static readonly System.Text.RegularExpressions.Regex WhereClausePattern =
      new(@"\sWHERE\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

  /// <summary>
  /// Reads rows of only the requested chunk's items in indexed batches driven from <c>json_each($ids)</c>,
  /// guaranteeing index seeks on every table regardless of chunk size or table statistics.
  /// <paramref name="select"/> may already hold a WHERE clause.
  /// </summary>
  private static void Load(SqliteConnection connection, string select, string idColumn, IReadOnlyCollection<string> ids, Action<SqliteDataReader> read)
  {
    var fromMatch = FromClausePattern.Match(select);
    if (!fromMatch.Success)
    {
      throw new ArgumentException("Select statement must include a FROM clause.", nameof(select));
    }

    var driven = string.Concat(
        "WITH _wanted(_id) AS (SELECT value FROM json_each($ids)) ",
        select.AsSpan(0, fromMatch.Index),
        " FROM _wanted CROSS JOIN ",
        select.AsSpan(fromMatch.Index + fromMatch.Length));
    var joiner = WhereClausePattern.IsMatch(driven) ? " AND " : " WHERE ";
    ImageReadingStore.ReadByIds(connection, null, $"{driven}{joiner}{idColumn} = _wanted._id;", ids, read);
  }
}
