using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A minnex item's stored image embedding: the int8 vector of the tier it read, or why the read failed.</summary>
internal sealed record StoredImageEmbedding(
    string MinnexItemId,
    string State,
    string ModelId,
    int Dimension,
    sbyte[]? Embedding,
    double? SharpnessRaw,
    string? Problem,
    string SourceRevisionId,
    string SourceTier,
    string? SourceTierSha256,
    int StageVersion,
    string ReadAt)
{
  public bool IsRead => State == ImageReadingStore.ReadState;
}

/// <summary>A minnex item's stored reading, with the revision of the embedding it read.</summary>
internal sealed record StoredImageReading(
    long RowId,
    string MinnexItemId,
    string SourceRevisionId,
    ImageReading Reading,
    int StageVersion,
    string ReadAt);

/// <summary>A minnex item's stored detector reading: the probability for the tier it read, or why the read failed.</summary>
internal sealed record StoredSensitivityDetectorReading(
    string MinnexItemId,
    string State,
    double? Score,
    string? Problem,
    string ModelId,
    string? ModelRevision,
    string SourceRevisionId,
    string SourceTier,
    string? SourceTierSha256,
    int StageVersion,
    string ReadAt)
{
  public bool IsRead => State == ImageReadingStore.ReadState;
}

/// <summary>
/// Reads and writes the fast path's rows: embeddings, readings and the detector's readings. Writes
/// run inside the engine write transaction on the given command, are idempotent and skip a minnex
/// item that no longer exists, for example one a merge retired while its tier was read.
/// </summary>
internal static class ImageReadingStore
{
  public const string ReadState = "read";
  public const string FailedState = "failed";

  /// <summary>Ids per statement when rows of many minnex items are read at once.</summary>
  private const int IdsPerQuery = 2_000;

  private const string EmbeddingColumns = "minnex_item_id, state, model_id, dimension, embedding, sharpness_raw, problem, source_revision_id, source_tier, source_tier_sha256, stage_version, read_at";
  private const string ReadingColumns = "id, minnex_item_id, model_id, vocabulary_id, policy_id, statistics_id, tag_vocabulary_id, keywords, tags, content_type, content_share, appeal_raw, sharpness_raw, surface_kind, surface_p, sensitive_scores, source_revision_id, stage_version, read_at";
  private const string SensitivityDetectorColumns = "minnex_item_id, state, score, problem, model_id, model_revision, source_revision_id, source_tier, source_tier_sha256, stage_version, read_at";

  public static void UpsertEmbedding(SqliteCommand command, StoredImageEmbedding row)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(row);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO image_embeddings (minnex_item_id, state, model_id, dimension, embedding, sharpness_raw, problem, source_revision_id, source_tier, source_tier_sha256, stage_version, read_at)
        SELECT $minnexItemId, $state, $modelId, $dimension, $embedding, $sharpness, $problem, $sourceRevisionId, $sourceTier, $sourceTierSha256, $stageVersion, $readAt
        WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $minnexItemId)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            state = excluded.state, model_id = excluded.model_id, dimension = excluded.dimension, embedding = excluded.embedding,
            sharpness_raw = excluded.sharpness_raw, problem = excluded.problem, source_revision_id = excluded.source_revision_id,
            source_tier = excluded.source_tier, source_tier_sha256 = excluded.source_tier_sha256, stage_version = excluded.stage_version,
            read_at = excluded.read_at;
        """;
    command.Parameters.AddWithValue("$minnexItemId", row.MinnexItemId);
    command.Parameters.AddWithValue("$state", row.State);
    command.Parameters.AddWithValue("$modelId", row.ModelId);
    command.Parameters.AddWithValue("$dimension", row.Dimension);
    command.Parameters.Add("$embedding", SqliteType.Blob).Value = row.Embedding is null ? DBNull.Value : ToBytes(row.Embedding);
    command.Parameters.AddWithValue("$sharpness", Nullable(row.SharpnessRaw));
    command.Parameters.AddWithValue("$problem", (object?)row.Problem ?? DBNull.Value);
    command.Parameters.AddWithValue("$sourceRevisionId", row.SourceRevisionId);
    command.Parameters.AddWithValue("$sourceTier", row.SourceTier);
    command.Parameters.AddWithValue("$sourceTierSha256", (object?)row.SourceTierSha256 ?? DBNull.Value);
    command.Parameters.AddWithValue("$stageVersion", row.StageVersion);
    command.Parameters.AddWithValue("$readAt", row.ReadAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static StoredImageEmbedding? FindEmbedding(SqliteConnection connection, string minnexItemId, SqliteTransaction? transaction = null) =>
      FindEmbeddings(connection, new[] { minnexItemId }, transaction).GetValueOrDefault(minnexItemId);

  public static IReadOnlyDictionary<string, StoredImageEmbedding> FindEmbeddings(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    var rows = new Dictionary<string, StoredImageEmbedding>(StringComparer.Ordinal);
    ReadByIds(connection, transaction, $"SELECT {EmbeddingColumns} FROM image_embeddings WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", minnexItemIds, reader =>
    {
      var row = ReadEmbedding(reader, 0);
      rows[row.MinnexItemId] = row;
    });
    return rows;
  }

  public static StoredImageEmbedding ReadEmbedding(SqliteDataReader reader, int first) => new(
      reader.GetString(first),
      reader.GetString(first + 1),
      reader.GetString(first + 2),
      reader.GetInt32(first + 3),
      reader.IsDBNull(first + 4) ? null : ToSignedBytes((byte[])reader.GetValue(first + 4)),
      reader.IsDBNull(first + 5) ? null : reader.GetDouble(first + 5),
      reader.IsDBNull(first + 6) ? null : reader.GetString(first + 6),
      reader.GetString(first + 7),
      reader.GetString(first + 8),
      reader.IsDBNull(first + 9) ? null : reader.GetString(first + 9),
      reader.GetInt32(first + 10),
      reader.GetString(first + 11));

  /// <summary>Replaces the reading of a minnex item. It keeps the row id, so a sweep's position in the readings stays valid.</summary>
  public static void UpsertReading(SqliteCommand command, string minnexItemId, string sourceRevisionId, ImageReading reading, ImageReadingVocabularies vocabularies, int stageVersion, string readAt)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(reading);
    ArgumentNullException.ThrowIfNull(vocabularies);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, statistics_id, tag_vocabulary_id, keywords, tags,
                content_type, content_share, appeal_raw, sharpness_raw, surface_kind, surface_p, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT $minnexItemId, $modelId, $vocabularyId, $policyId, $statisticsId, $tagVocabularyId, $keywords, $tags,
                $contentType, $contentShare, $appeal, $sharpness, $surfaceKind, $surfaceP, $scores, $sourceRevisionId, $stageVersion, $readAt
        WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $minnexItemId)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            model_id = excluded.model_id, vocabulary_id = excluded.vocabulary_id, policy_id = excluded.policy_id,
            statistics_id = excluded.statistics_id, tag_vocabulary_id = excluded.tag_vocabulary_id, keywords = excluded.keywords,
            tags = excluded.tags, content_type = excluded.content_type, content_share = excluded.content_share,
            appeal_raw = excluded.appeal_raw, sharpness_raw = excluded.sharpness_raw, surface_kind = excluded.surface_kind,
            surface_p = excluded.surface_p, sensitive_scores = excluded.sensitive_scores, source_revision_id = excluded.source_revision_id,
            stage_version = excluded.stage_version, read_at = excluded.read_at;
        """;
    var keywords = reading.Keywords is null ? null : ImageReadingCodec.EncodeKeywords(reading.Keywords, vocabularies);
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.Parameters.AddWithValue("$modelId", reading.ModelId);
    command.Parameters.AddWithValue("$vocabularyId", reading.VocabularyId);
    command.Parameters.AddWithValue("$policyId", reading.PolicyId);
    command.Parameters.AddWithValue("$statisticsId", keywords is null ? DBNull.Value : (object?)reading.StatisticsId ?? DBNull.Value);
    command.Parameters.AddWithValue("$tagVocabularyId", (object?)reading.TagVocabularyId ?? DBNull.Value);
    command.Parameters.Add("$keywords", SqliteType.Blob).Value = (object?)keywords ?? DBNull.Value;
    command.Parameters.Add("$tags", SqliteType.Blob).Value = reading.Tags is null ? DBNull.Value : ImageReadingCodec.EncodeTags(reading.Tags);
    command.Parameters.AddWithValue("$contentType", reading.ContentType.Id);
    command.Parameters.AddWithValue("$contentShare", reading.ContentType.Share);
    command.Parameters.AddWithValue("$appeal", reading.AppealRaw);
    command.Parameters.AddWithValue("$sharpness", Nullable(reading.SharpnessRaw));
    command.Parameters.AddWithValue("$surfaceKind", (object?)reading.Surface?.Kind ?? DBNull.Value);
    command.Parameters.AddWithValue("$surfaceP", reading.Surface is { } surface ? surface.P : DBNull.Value);
    command.Parameters.AddWithValue("$scores", ImageReadingCodec.EncodeScores(reading.SensitiveScores));
    command.Parameters.AddWithValue("$sourceRevisionId", sourceRevisionId);
    command.Parameters.AddWithValue("$stageVersion", stageVersion);
    command.Parameters.AddWithValue("$readAt", readAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    ReplaceSpecies(command, minnexItemId, PetSpecies.OfTags(reading.TagVocabularyId, reading.Tags, vocabularies));
  }

  /// <summary>
  /// Replaces the species the tags of a minnex item's reading name: a minnex item that was read again has the species
  /// of its latest tags. The reading writes them in its transaction; <see cref="ItemSpeciesFill"/> writes them for
  /// readings made before them.
  /// </summary>
  public static void ReplaceSpecies(SqliteCommand command, string minnexItemId, IReadOnlyList<string> species)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(species);
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM item_species WHERE minnex_item_id = $minnexItemId;";
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.ExecuteNonQuery();
    foreach (var key in species)
    {
      command.CommandText = "INSERT INTO item_species (minnex_item_id, species) SELECT $minnexItemId, $species WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $minnexItemId);";
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
      command.Parameters.AddWithValue("$species", key);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    if (species.Any(key => key is "cat" or "dog"))
    {
      // Asked for once writing has been quiet for a while, so after the transaction ended.
      PetDetectionRules.Changed(command);
    }
  }

  /// <summary>
  /// Keyset cursor for bounded O(N) paging over <c>idx_image_readings_model_tag_vocab</c> across its three disjoint
  /// non-matching ranges: phase 0 (<c>tag_vocabulary_id IS NULL</c>), phase 1 (<c>tag_vocabulary_id &lt; $v</c>),
  /// and phase 2 (<c>tag_vocabulary_id &gt; $v</c>).
  /// </summary>
  internal readonly record struct TagReadCursor(int Phase, string? TagVocabularyId, string? MinnexItemId)
  {
    public static readonly TagReadCursor Start = new(0, null, null);
  }

  /// <summary>
  /// Builds the covering-index SQL for a single phase of <see cref="ReadWithoutTagsPage"/>. Every phase walks
  /// <c>idx_image_readings_model_tag_vocab</c> strictly in index order with <c>LIMIT $limit</c> and zero temp sort.
  /// </summary>
  internal static string ReadWithoutTagsPhaseSql(int phase, bool hasAfter) => phase switch
  {
    0 => $"""
        SELECT minnex_item_id
        FROM image_readings
        WHERE model_id = $modelId AND tag_vocabulary_id IS NULL AND statistics_id IS NOT NULL{(hasAfter ? " AND minnex_item_id > $afterItem" : string.Empty)}
        ORDER BY minnex_item_id
        LIMIT $limit;
        """,
    1 => $"""
        SELECT tag_vocabulary_id, minnex_item_id
        FROM image_readings
        WHERE model_id = $modelId AND tag_vocabulary_id < $tagVocabularyId AND statistics_id IS NOT NULL{(hasAfter ? " AND (tag_vocabulary_id, minnex_item_id) > ($afterVocab, $afterItem)" : string.Empty)}
        ORDER BY tag_vocabulary_id, minnex_item_id
        LIMIT $limit;
        """,
    2 => $"""
        SELECT tag_vocabulary_id, minnex_item_id
        FROM image_readings
        WHERE model_id = $modelId AND tag_vocabulary_id > $tagVocabularyId AND statistics_id IS NOT NULL{(hasAfter ? " AND (tag_vocabulary_id, minnex_item_id) > ($afterVocab, $afterItem)" : string.Empty)}
        ORDER BY tag_vocabulary_id, minnex_item_id
        LIMIT $limit;
        """,
    _ => throw new ArgumentOutOfRangeException(nameof(phase)),
  };

  /// <summary>
  /// Reads at most <paramref name="limit"/> minnex item IDs whose reading by <paramref name="modelId"/> lacks
  /// <paramref name="tagVocabularyId"/> using O(limit) covering-index keyset seeks per page (never re-scanning
  /// earlier pages or rows matching <paramref name="tagVocabularyId"/>).
  /// </summary>
  internal static (IReadOnlyList<string> Items, TagReadCursor? Next) ReadWithoutTagsPage(
      SqliteConnection connection,
      string modelId,
      string? tagVocabularyId,
      TagReadCursor cursor,
      int limit)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

    var maxPhase = tagVocabularyId is null ? 0 : 2;
    var items = new List<string>(Math.Min(limit, 256));
    var phase = cursor.Phase;
    var afterVocab = cursor.TagVocabularyId;
    var afterItem = cursor.MinnexItemId;

    while (phase <= maxPhase && items.Count < limit)
    {
      var remaining = limit - items.Count;
      var hasAfter = phase == 0 ? afterItem is not null : afterVocab is not null && afterItem is not null;
      using var command = connection.CreateCommand();
      command.CommandText = ReadWithoutTagsPhaseSql(phase, hasAfter);
      command.Parameters.AddWithValue("$modelId", modelId);
      if (phase > 0)
      {
        command.Parameters.AddWithValue("$tagVocabularyId", tagVocabularyId!);
      }

      if (hasAfter)
      {
        if (phase > 0)
        {
          command.Parameters.AddWithValue("$afterVocab", afterVocab!);
        }

        command.Parameters.AddWithValue("$afterItem", afterItem!);
      }

      command.Parameters.AddWithValue("$limit", remaining);
      var readCount = 0;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        readCount++;
        if (phase == 0)
        {
          afterItem = reader.GetString(0);
          items.Add(afterItem);
        }
        else
        {
          afterVocab = reader.GetString(0);
          afterItem = reader.GetString(1);
          items.Add(afterItem);
        }
      }

      if (readCount == remaining)
      {
        return (items, new TagReadCursor(phase, afterVocab, afterItem));
      }

      phase++;
      afterVocab = null;
      afterItem = null;
    }

    return (items, null);
  }

  /// <summary>
  /// The minnex items whose reading by <paramref name="modelId"/> was made with keyword statistics but without
  /// the installed tag vocabulary (either no tag vocabulary, or a different one when <paramref name="tagVocabularyId"/> is given).
  /// </summary>
  public static IReadOnlyList<string> ReadWithoutTags(
      SqliteConnection connection,
      string modelId,
      string? tagVocabularyId = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var items = new List<string>();
    TagReadCursor? cursor = TagReadCursor.Start;
    while (cursor is { } current)
    {
      var (page, next) = ReadWithoutTagsPage(connection, modelId, tagVocabularyId, current, 5_000);
      items.AddRange(page);
      cursor = next;
    }

    if (tagVocabularyId is not null && items.Count > 1)
    {
      items.Sort(StringComparer.Ordinal);
    }

    return items;
  }

  /// <summary>
  /// One active minnex item with a current stored embedding of <paramref name="modelId"/>, to seed an
  /// <see cref="EngineDerivationRequests.ImageTags"/> statistics sweep without blocking <c>read_image</c>.
  /// </summary>
  public static string? FindSeedForStatisticsSweep(SqliteConnection connection, string modelId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT e.minnex_item_id
        FROM image_embeddings AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.model_id = $modelId AND e.state = 'read' AND e.source_revision_id = m.shown_revision_id
        ORDER BY e.minnex_item_id
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$modelId", modelId);
    return command.ExecuteScalar() as string;
  }

  public static StoredImageReading? FindReading(SqliteConnection connection, string minnexItemId, ImageReadingVocabularies vocabularies, SqliteTransaction? transaction = null) =>
      FindReadings(connection, new[] { minnexItemId }, vocabularies, transaction).GetValueOrDefault(minnexItemId);

  public static IReadOnlyDictionary<string, StoredImageReading> FindReadings(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, ImageReadingVocabularies vocabularies, SqliteTransaction? transaction = null)
  {
    var rows = new Dictionary<string, StoredImageReading>(StringComparer.Ordinal);
    ReadByIds(connection, transaction, $"SELECT {ReadingColumns} FROM image_readings WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", minnexItemIds, reader =>
    {
      var row = ReadReading(reader, 0, vocabularies);
      rows[row.MinnexItemId] = row;
    });
    return rows;
  }

  /// <summary>
  /// A reading row as the columns of <see cref="ReadingColumns"/>, from <paramref name="first"/> on.
  /// Keywords stored under another curated vocabulary than the loaded one cannot be read and count
  /// as missing, so the item is read again under the loaded vocabulary.
  /// </summary>
  public static StoredImageReading ReadReading(SqliteDataReader reader, int first, ImageReadingVocabularies vocabularies)
  {
    var vocabularyId = reader.GetString(first + 3);
    var statisticsId = reader.IsDBNull(first + 5) ? null : reader.GetString(first + 5);
    var keywords = reader.IsDBNull(first + 7) || vocabularyId != vocabularies.Vocabulary.Id
        ? null
        : ImageReadingCodec.DecodeKeywords((byte[])reader.GetValue(first + 7), vocabularies);
    var reading = new ImageReading(
        reader.GetString(first + 2),
        vocabularyId,
        reader.GetString(first + 4),
        keywords is null ? null : statisticsId,
        reader.IsDBNull(first + 6) ? null : reader.GetString(first + 6),
        keywords,
        new ContentTypeReading(reader.GetString(first + 9), reader.GetDouble(first + 10)),
        reader.IsDBNull(first + 8) ? null : ImageReadingCodec.DecodeTags((byte[])reader.GetValue(first + 8)),
        reader.GetDouble(first + 11),
        reader.IsDBNull(first + 12) ? null : reader.GetDouble(first + 12),
        reader.IsDBNull(first + 13) ? null : new SurfaceReading(reader.GetString(first + 13), reader.GetDouble(first + 14)),
        ImageReadingCodec.DecodeScores(reader.GetString(first + 15)));
    return new StoredImageReading(
        reader.GetInt64(first),
        reader.GetString(first + 1),
        reader.GetString(first + 16),
        reading,
        reader.GetInt32(first + 17),
        reader.GetString(first + 18));
  }

  public static string ReadingSelect => $"SELECT {ReadingColumns} FROM image_readings";

  public static void UpsertSensitivityDetector(SqliteCommand command, StoredSensitivityDetectorReading row)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(row);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO sensitivity_detector_readings (minnex_item_id, state, score, problem, model_id, model_revision, source_revision_id, source_tier, source_tier_sha256, stage_version, read_at)
        SELECT $minnexItemId, $state, $score, $problem, $modelId, $modelRevision, $sourceRevisionId, $sourceTier, $sourceTierSha256, $stageVersion, $readAt
        WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $minnexItemId)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            state = excluded.state, score = excluded.score, problem = excluded.problem, model_id = excluded.model_id,
            model_revision = excluded.model_revision, source_revision_id = excluded.source_revision_id, source_tier = excluded.source_tier,
            source_tier_sha256 = excluded.source_tier_sha256, stage_version = excluded.stage_version, read_at = excluded.read_at;
        """;
    command.Parameters.AddWithValue("$minnexItemId", row.MinnexItemId);
    command.Parameters.AddWithValue("$state", row.State);
    command.Parameters.AddWithValue("$score", Nullable(row.Score));
    command.Parameters.AddWithValue("$problem", (object?)row.Problem ?? DBNull.Value);
    command.Parameters.AddWithValue("$modelId", row.ModelId);
    command.Parameters.AddWithValue("$modelRevision", (object?)row.ModelRevision ?? DBNull.Value);
    command.Parameters.AddWithValue("$sourceRevisionId", row.SourceRevisionId);
    command.Parameters.AddWithValue("$sourceTier", row.SourceTier);
    command.Parameters.AddWithValue("$sourceTierSha256", (object?)row.SourceTierSha256 ?? DBNull.Value);
    command.Parameters.AddWithValue("$stageVersion", row.StageVersion);
    command.Parameters.AddWithValue("$readAt", row.ReadAt);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static StoredSensitivityDetectorReading? FindSensitivityDetector(SqliteConnection connection, string minnexItemId, SqliteTransaction? transaction = null) =>
      FindSensitivityDetectorReadings(connection, new[] { minnexItemId }, transaction).GetValueOrDefault(minnexItemId);

  public static IReadOnlyDictionary<string, StoredSensitivityDetectorReading> FindSensitivityDetectorReadings(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    var rows = new Dictionary<string, StoredSensitivityDetectorReading>(StringComparer.Ordinal);
    ReadByIds(connection, transaction, $"SELECT {SensitivityDetectorColumns} FROM sensitivity_detector_readings WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", minnexItemIds, reader =>
    {
      var row = new StoredSensitivityDetectorReading(
          reader.GetString(0),
          reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetDouble(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.GetString(4),
          reader.IsDBNull(5) ? null : reader.GetString(5),
          reader.GetString(6),
          reader.GetString(7),
          reader.IsDBNull(8) ? null : reader.GetString(8),
          reader.GetInt32(9),
          reader.GetString(10));
      rows[row.MinnexItemId] = row;
    });
    return rows;
  }

  /// <summary>Runs <paramref name="sql"/> with <c>$ids</c> bound to chunks of the ids as a JSON array.</summary>
  public static void ReadByIds(SqliteConnection connection, SqliteTransaction? transaction, string sql, IReadOnlyCollection<string> ids, Action<SqliteDataReader> read)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(ids);
    if (ids.Count == 0)
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    var parameter = command.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Chunk(IdsPerQuery))
    {
      parameter.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        read(reader);
      }
    }
  }

  public static byte[] ToBytes(sbyte[] values)
  {
    var bytes = new byte[values.Length];
    Buffer.BlockCopy(values, 0, bytes, 0, values.Length);
    return bytes;
  }

  public static sbyte[] ToSignedBytes(byte[] bytes)
  {
    var values = new sbyte[bytes.Length];
    Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
    return values;
  }

  private static object Nullable(double? value) => value is { } number && double.IsFinite(number) ? number : DBNull.Value;
}

/// <summary>
/// The compact stored forms of a reading's keywords, tags and sensitive readings. Keywords keep p to
/// 3 and z to 1 decimal and tags are label indexes, exactly as the reading rounds them, so a stored
/// reading reads back equal to the reading that was written.
/// </summary>
internal static class ImageReadingCodec
{
  private const int KeywordBytes = 6;

  public static byte[] EncodeKeywords(IReadOnlyList<KeywordReading> keywords, ImageReadingVocabularies vocabularies)
  {
    var bytes = new byte[keywords.Count * KeywordBytes];
    for (var index = 0; index < keywords.Count; index++)
    {
      var keyword = keywords[index];
      var span = bytes.AsSpan(index * KeywordBytes, KeywordBytes);
      BinaryPrimitives.WriteUInt16LittleEndian(span, checked((ushort)vocabularies.ConceptIndex(keyword.ConceptId)));
      BinaryPrimitives.WriteUInt16LittleEndian(span[2..], (ushort)Math.Clamp(Math.Round(keyword.P * 1000), 0, 1000));
      BinaryPrimitives.WriteInt16LittleEndian(span[4..], (short)Math.Clamp(Math.Round(keyword.Z * 10), short.MinValue, short.MaxValue));
    }

    return bytes;
  }

  public static IReadOnlyList<KeywordReading> DecodeKeywords(byte[] bytes, ImageReadingVocabularies vocabularies)
  {
    if (bytes.Length % KeywordBytes != 0)
    {
      throw new InvalidDataException("A stored keyword list must hold whole keywords.");
    }

    var keywords = new KeywordReading[bytes.Length / KeywordBytes];
    for (var index = 0; index < keywords.Length; index++)
    {
      var span = bytes.AsSpan(index * KeywordBytes, KeywordBytes);
      var concept = vocabularies.Concept(BinaryPrimitives.ReadUInt16LittleEndian(span));
      keywords[index] = new KeywordReading(
          concept.Group,
          concept.Id,
          BinaryPrimitives.ReadUInt16LittleEndian(span[2..]) / 1000d,
          BinaryPrimitives.ReadInt16LittleEndian(span[4..]) / 10d);
    }

    return keywords;
  }

  public static byte[] EncodeTags(IReadOnlyList<int> tags)
  {
    var bytes = new byte[tags.Count * 2];
    for (var index = 0; index < tags.Count; index++)
    {
      BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * 2), checked((ushort)tags[index]));
    }

    return bytes;
  }

  public static IReadOnlyList<int> DecodeTags(byte[] bytes)
  {
    if (bytes.Length % 2 != 0)
    {
      throw new InvalidDataException("A stored tag list must hold whole label indexes.");
    }

    var tags = new int[bytes.Length / 2];
    for (var index = 0; index < tags.Length; index++)
    {
      tags[index] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(index * 2));
    }

    return tags;
  }

  /// <summary>The sensitive readings as a JSON object of category id to reading, in the policy's order.</summary>
  public static string EncodeScores(IReadOnlyDictionary<string, double> scores)
  {
    using var buffer = new MemoryStream();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      writer.WriteStartObject();
      foreach (var (category, score) in scores)
      {
        writer.WriteNumber(category, double.IsFinite(score) ? score : 0d);
      }

      writer.WriteEndObject();
    }

    return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
  }

  public static IReadOnlyDictionary<string, double> DecodeScores(string json)
  {
    var scores = new Dictionary<string, double>(StringComparer.Ordinal);
    using var document = JsonDocument.Parse(json);
    foreach (var property in document.RootElement.EnumerateObject())
    {
      scores[property.Name] = property.Value.GetDouble();
    }

    return scores;
  }

  public static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
