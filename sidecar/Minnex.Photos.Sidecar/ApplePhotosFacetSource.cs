using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Feeds two filter dimensions:
/// <list type="bullet">
/// <item><c>keywords</c>: the keywords the person set, in the photo's files (an osxphotos export's own keywords, else the
/// XMP or IPTC keywords, as the metadata fusion merged them) or in this app. Apple's own labels are never among them; they
/// are labels, in the AI keywords (<see cref="AiFacetSource"/>).</item>
/// <item><c>apple</c>, grouped: what Apple Photos says of the photo's files: the kinds of media, the app it came from, a
/// favourite, and its rating. A photo with several files holds the values of each.</item>
/// </list>
/// Both read compact rows written when the files were read (<see cref="ApplePhotosDetails"/>), never the records.
/// </summary>
internal sealed class ApplePhotosFacetSource : IFacetSource
{
  public const string KeywordsKey = "keywords";
  public const string AppleKey = "apple";

  private const int ChunkSize = 4096;

  private static readonly (string Id, string Label)[] Groups =
  {
    ("apple:kind", "Kind"), ("apple:app", "Came from"), ("apple:favorite", "Favourites"), ("apple:rating", "Rating"),
  };

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(KeywordsKey, "Keywords", "Keyword", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued),
    new FacetDimensionDefinition(AppleKey, "Apple Photos", "Apple Photos", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued | FacetDimensionOptions.CollapsedByDefault),
  };

  public static string KeywordNode(string keyword) => $"keyword:{ImageReadingVocabularies.LabelKey(keyword)}";

  public static string KindNode(string kind) => $"apple:kind:{kind}";

  public static string AppNode(string bundleId) => $"apple:app:{bundleId}";

  public const string FavoriteNode = "apple:favorite:yes";

  public static string RatingNode(int stars) => $"apple:rating:{stars}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    for (var index = 0; index < Groups.Length; index++)
    {
      batch.UpsertNode(AppleKey, new FacetNodeSpec(Groups[index].Id, Groups[index].Label, Order: index, Flags: Groups[index].Id == "apple:rating" ? FacetNodeFlags.OrderedChildren : FacetNodeFlags.None));
    }

    batch.UpsertNode(AppleKey, new FacetNodeSpec(FavoriteNode, "Favourites in Apple Photos", "apple:favorite"));
    for (var stars = 5; stars >= 1; stars--)
    {
      batch.UpsertNode(AppleKey, new FacetNodeSpec(RatingNode(stars), stars == 1 ? "1 star" : $"{stars} stars", "apple:rating", 5 - stars));
    }

    var upserted = new HashSet<string>(StringComparer.Ordinal);
    var keywordLeaves = new List<string>();
    var appleLeaves = new List<string>();
    for (var start = 0; start < items.Count; start += ChunkSize)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var chunk = items.Skip(start).Take(ChunkSize).ToArray();
      var ids = JsonSerializer.Serialize(chunk.Select(item => item.MinnexItemId));
      var keywords = ReadKeywords(connection, ids);
      var apple = ReadApple(connection, ids);
      foreach (var item in chunk)
      {
        keywordLeaves.Clear();
        foreach (var keyword in keywords.GetValueOrDefault(item.MinnexItemId) ?? Enumerable.Empty<string>())
        {
          var id = KeywordNode(keyword);
          if (upserted.Add(id))
          {
            batch.UpsertNode(KeywordsKey, new FacetNodeSpec(id, keyword));
          }

          keywordLeaves.Add(id);
        }

        batch.SetLeaves(item.Ordinal, KeywordsKey, keywordLeaves.Distinct(StringComparer.Ordinal).ToArray());
        appleLeaves.Clear();
        foreach (var row in apple.GetValueOrDefault(item.MinnexItemId) ?? Enumerable.Empty<AppleRow>())
        {
          AddAppleLeaves(batch, upserted, row, appleLeaves);
        }

        batch.SetLeaves(item.Ordinal, AppleKey, appleLeaves.Distinct(StringComparer.Ordinal).ToArray());
      }
    }
  }

  private static void AddAppleLeaves(FacetIndexBatch batch, HashSet<string> upserted, AppleRow row, List<string> leaves)
  {
    foreach (var kind in row.Kinds.Split(' ', StringSplitOptions.RemoveEmptyEntries))
    {
      var index = Array.FindIndex(ApplePhotosRecords.Kinds, entry => entry.Key == kind);
      if (index < 0)
      {
        continue;
      }

      var id = KindNode(kind);
      if (upserted.Add(id))
      {
        batch.UpsertNode(AppleKey, new FacetNodeSpec(id, ApplePhotosRecords.Kinds[index].Label, "apple:kind", index));
      }

      leaves.Add(id);
    }

    if (row.SourceApp is { } app)
    {
      var id = AppNode(app);
      if (upserted.Add(id))
      {
        batch.UpsertNode(AppleKey, new FacetNodeSpec(id, ApplePhotosDetails.AppLabel(app, row.SourceAppName), "apple:app", Note: row.SourceAppName is null ? null : app));
      }

      leaves.Add(id);
    }

    if (row.Favorite)
    {
      leaves.Add(FavoriteNode);
    }

    if (row.Rating is { } stars)
    {
      leaves.Add(RatingNode(stars));
    }
  }

  private sealed record AppleRow(bool Favorite, string Kinds, string? SourceApp, string? SourceAppName, int? Rating);

  /// <summary>The keywords the person set, by minnex item, as written (each once by its lower-case key).</summary>
  private static Dictionary<string, List<string>> ReadKeywords(SqliteConnection connection, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT m.id, k.value FROM minnex_items AS m, json_each(m.keywords) AS k
        WHERE m.id IN (SELECT value FROM json_each($ids)) AND m.keywords IS NOT NULL AND k.type = 'text'
        UNION ALL
        SELECT minnex_item_id, keyword FROM media_keywords
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND source = 'user' AND removed_by_user = 0;
        """;
    command.Parameters.AddWithValue("$ids", ids);
    var keywords = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var word = reader.GetString(1).Trim();
      if (word.Length == 0)
      {
        continue;
      }

      var id = reader.GetString(0);
      if (!keywords.TryGetValue(id, out var list))
      {
        keywords[id] = list = new List<string>();
      }

      list.Add(word);
    }

    return keywords;
  }

  private static Dictionary<string, List<AppleRow>> ReadApple(SqliteConnection connection, string ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT a.minnex_item_id, a.favorite, COALESCE(f.kinds, ''), f.source_app, f.source_app_name, f.rating
        FROM item_apple_records AS a
        LEFT JOIN apple_photos_facts AS f ON f.revision_id = a.revision_id
        WHERE a.minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", ids);
    var rows = new Dictionary<string, List<AppleRow>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!rows.TryGetValue(id, out var list))
      {
        rows[id] = list = new List<AppleRow>();
      }

      list.Add(new AppleRow(
          reader.GetInt64(1) == 1,
          reader.GetString(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetString(4),
          reader.IsDBNull(5) ? null : reader.GetInt32(5)));
    }

    return rows;
  }
}
