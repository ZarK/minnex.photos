using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The AI keyword labels of minnex items, read from stored readings and Apple Photos labels by the rule of
/// <see cref="AiFacetSource.Fill"/>: curated concepts, open tags, and Apple labels, each once by
/// <see cref="ImageReadingVocabularies.LabelKey"/>, without labels the user took away and without user-added keywords.
/// </summary>
internal static class AiKeywordLabels
{
  private const int ChunkSize = 2_000;

  private const string RejectedSql = """
      SELECT minnex_item_id, keyword_key FROM media_keywords
      WHERE minnex_item_id IN (SELECT value FROM json_each($ids))
        AND source = 'user' AND removed_by_user = 1 AND keyword_key IS NOT NULL;
      """;

  private const string AppleLabelsSql = """
      SELECT a.minnex_item_id, l.label
      FROM item_apple_records AS a
      JOIN apple_photos_labels AS l ON l.revision_id = a.revision_id
      WHERE a.minnex_item_id IN (SELECT value FROM json_each($ids))
      ORDER BY a.minnex_item_id, l.revision_id, l.label_group, l.label;
      """;

  /// <summary>The AI keyword labels of each minnex item in <paramref name="minnexItemIds"/> that has any, by id.</summary>
  public static Dictionary<string, IReadOnlyList<string>> Of(
      SqliteConnection connection,
      ImageReadingVocabularies vocabularies,
      IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(vocabularies);
    ArgumentNullException.ThrowIfNull(minnexItemIds);

    var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return result;
    }

    foreach (var chunk in minnexItemIds.Distinct(StringComparer.Ordinal).Chunk(ChunkSize))
    {
      var ids = JsonSerializer.Serialize(chunk);
      var readings = ReadReadings(connection, vocabularies, ids);
      var rejected = ReadRejected(connection, ids);
      var appleLabels = ReadAppleLabels(connection, ids);

      foreach (var itemId in chunk)
      {
        var reading = readings.GetValueOrDefault(itemId);
        var apple = appleLabels.GetValueOrDefault(itemId);
        if (reading is null && apple is null)
        {
          continue;
        }

        var takenAway = rejected.GetValueOrDefault(itemId);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var labels = new List<string>();

        void TryAdd(string raw, bool canonicalizeCurated)
        {
          var trimmed = raw.Trim();
          if (trimmed.Length == 0)
          {
            return;
          }

          var key = ImageReadingVocabularies.LabelKey(trimmed);
          if (takenAway?.Contains(key) == true || !seen.Add(key))
          {
            return;
          }

          labels.Add(canonicalizeCurated && vocabularies.ConceptByLabel(key) is { } curated ? curated.Label : trimmed);
        }

        if (reading is not null)
        {
          foreach (var keyword in reading.Reading.Keywords ?? Array.Empty<KeywordReading>())
          {
            if (vocabularies.ConceptById(keyword.ConceptId) is { } concept)
            {
              TryAdd(concept.Label, canonicalizeCurated: false);
            }
          }

          foreach (var tag in reading.Reading.Tags ?? Array.Empty<int>())
          {
            if (vocabularies.TagLabel(reading.Reading.TagVocabularyId, tag) is { } label)
            {
              TryAdd(label, canonicalizeCurated: true);
            }
          }
        }

        if (apple is not null)
        {
          foreach (var label in apple)
          {
            TryAdd(label, canonicalizeCurated: true);
          }
        }

        if (labels.Count > 0)
        {
          result[itemId] = labels;
        }
      }
    }

    return result;
  }

  private static Dictionary<string, StoredImageReading> ReadReadings(SqliteConnection connection, ImageReadingVocabularies vocabularies, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"{ImageReadingStore.ReadingSelect} WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", ids);
    var readings = new Dictionary<string, StoredImageReading>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var reading = ImageReadingStore.ReadReading(reader, 0, vocabularies);
      readings[reading.MinnexItemId] = reading;
    }

    return readings;
  }

  private static Dictionary<string, HashSet<string>> ReadRejected(SqliteConnection connection, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = RejectedSql;
    command.Parameters.AddWithValue("$ids", ids);
    var rejected = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!rejected.TryGetValue(id, out var set))
      {
        rejected[id] = set = new HashSet<string>(StringComparer.Ordinal);
      }

      set.Add(reader.GetString(1));
    }

    return rejected;
  }

  private static Dictionary<string, List<string>> ReadAppleLabels(SqliteConnection connection, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = AppleLabelsSql;
    command.Parameters.AddWithValue("$ids", ids);
    var labels = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!labels.TryGetValue(id, out var list))
      {
        labels[id] = list = [];
      }

      list.Add(reader.GetString(1));
    }

    return labels;
  }
}
