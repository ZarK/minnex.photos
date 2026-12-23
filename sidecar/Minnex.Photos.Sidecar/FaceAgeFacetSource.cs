using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The Age / Life Stage dimension (<c>age</c>): indexes each active photo by the canonical life stage(s)
/// (<c>baby</c>, <c>toddler</c>, <c>child</c>, <c>teen</c>, <c>young_adult</c>, <c>adult</c>, <c>senior</c>) of the people in it,
/// preferring exact <c>takenDate - person.born</c> when known and falling back cleanly to continuous
/// <c>face_attributes.age_est</c> or coarse <c>face_attributes.age</c>.
/// </summary>
internal sealed class FaceAgeFacetSource : IFacetSource
{
  public const string DimensionKey = "age";

  private const int QueryBatchSize = 2_000;

  private static readonly FacetDimensionDefinition Definition = new(
      DimensionKey,
      "Age",
      "Life stage",
      FacetDimensionKind.Flat,
      FacetDimensionOptions.MultiValued | FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.CollapsedByDefault,
      FacetPresentation.Rows);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string NodeId(string stageKey) => "age:" + stageKey;

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);

    var order = 0L;
    foreach (var stage in FaceLifeStages.Ordered)
    {
      batch.UpsertNode(DimensionKey, new FacetNodeSpec(NodeId(stage.Key), stage.Label, Order: order++));
    }

    if (items.Count == 0)
    {
      return;
    }

    var stagesByItem = ReadItemStages(connection, items, cancellationToken);
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (stagesByItem.TryGetValue(item.MinnexItemId, out var set) && set.Count > 0)
      {
        batch.SetLeaves(item.Ordinal, DimensionKey, set.Select(NodeId).ToArray());
      }
      else
      {
        batch.SetLeaves(item.Ordinal, DimensionKey, Array.Empty<string>());
      }
    }
  }

  internal static string ReadFacesForItemsSql(bool hasTimeIntent, bool hasAttr) => $"""
      SELECT f.minnex_item_id,
             m.captured_at, m.captured_at_precision,
             {(hasTimeIntent ? "t.kind, t.local_datetime, t.date, t.precision, t.year, t.month" : "NULL, NULL, NULL, NULL, NULL, NULL")},
             p.born,
             COALESCE(p.hidden, 0),
             COALESCE(p.kind, 'person'),
             {(hasAttr ? "a.age_est, a.age" : "NULL, NULL")}
      FROM json_each($items) AS wanted
      CROSS JOIN faces AS f INDEXED BY idx_faces_item ON f.minnex_item_id = wanted.value AND f.state = 'current' AND f.kind = 'person'
      CROSS JOIN minnex_items AS m ON m.id = f.minnex_item_id AND m.state = 'active'
      {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)}
      LEFT JOIN face_people AS fp ON fp.face_id = f.id
      LEFT JOIN persons AS p ON p.id = fp.owner_person_id AND p.state = 'active' AND p.merged_into_person_id IS NULL
      {(hasAttr ? "LEFT JOIN face_attributes AS a ON a.face_id = f.id" : string.Empty)};
      """;

  internal static string ReadTaggedPeopleForItemsSql(bool hasTimeIntent) => $"""
      SELECT ip.minnex_item_id,
             m.captured_at, m.captured_at_precision,
             {(hasTimeIntent ? "t.kind, t.local_datetime, t.date, t.precision, t.year, t.month" : "NULL, NULL, NULL, NULL, NULL, NULL")},
             p.born
      FROM json_each($items) AS wanted
      CROSS JOIN item_people AS ip ON ip.minnex_item_id = wanted.value AND ip.faced = 0
      CROSS JOIN persons AS p ON p.id = ip.person_id AND p.state = 'active' AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0 AND COALESCE(p.kind, 'person') <> 'pet' AND p.born IS NOT NULL
      CROSS JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
      {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)};
      """;

  private static Dictionary<string, HashSet<string>> ReadItemStages(
      SqliteConnection connection,
      IReadOnlyList<FacetItem> items,
      CancellationToken cancellationToken)
  {
    var stages = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    var hasTimeIntent = TableExists(connection, "item_capture_time_intent");
    var hasAttr = TableExists(connection, "face_attributes");
    var hasFaces = TableExists(connection, "faces");
    var hasTagged = TableExists(connection, "item_people") && TableExists(connection, "persons");

    void Add(string itemId, string? stage)
    {
      if (stage is null)
      {
        return;
      }

      if (!stages.TryGetValue(itemId, out var set))
      {
        set = new HashSet<string>(StringComparer.Ordinal);
        stages[itemId] = set;
      }

      set.Add(stage);
    }

    var facesSql = hasFaces ? ReadFacesForItemsSql(hasTimeIntent, hasAttr) : null;
    var taggedSql = hasTagged ? ReadTaggedPeopleForItemsSql(hasTimeIntent) : null;

    for (var offset = 0; offset < items.Count; offset += QueryBatchSize)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var take = Math.Min(QueryBatchSize, items.Count - offset);
      var slice = new string[take];
      for (var i = 0; i < take; i++)
      {
        slice[i] = items[offset + i].MinnexItemId;
      }

      var itemsJson = JsonSerializer.Serialize(slice);

      if (facesSql is not null)
      {
        using var command = connection.CreateCommand();
        command.CommandText = facesSql;
        command.Parameters.AddWithValue("$items", itemsJson);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          if (reader.GetInt64(10) != 0 || string.Equals(reader.GetString(11), "pet", StringComparison.OrdinalIgnoreCase))
          {
            continue;
          }

          var taken = EmpiricalAgeCalibration.ResolveDatedYear(
              reader.IsDBNull(1) ? null : reader.GetString(1),
              reader.IsDBNull(2) ? null : reader.GetString(2),
              reader.IsDBNull(3) ? null : reader.GetString(3),
              reader.IsDBNull(4) ? null : reader.GetString(4),
              reader.IsDBNull(5) ? null : reader.GetString(5),
              reader.IsDBNull(6) ? null : reader.GetString(6),
              reader.IsDBNull(7) ? null : reader.GetInt32(7),
              reader.IsDBNull(8) ? null : reader.GetInt32(8));
          var born = reader.IsDBNull(9) ? null : LifeDate.Parse(reader.GetString(9));
          double? ageEst = reader.IsDBNull(12) ? null : reader.GetDouble(12);
          var coarse = reader.IsDBNull(13) ? null : reader.GetString(13);
          Add(reader.GetString(0), FaceLifeStages.ResolveStage(taken, born, ageEst, coarse));
        }
      }

      if (taggedSql is not null)
      {
        using var command = connection.CreateCommand();
        command.CommandText = taggedSql;
        command.Parameters.AddWithValue("$items", itemsJson);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          var taken = EmpiricalAgeCalibration.ResolveDatedYear(
              reader.IsDBNull(1) ? null : reader.GetString(1),
              reader.IsDBNull(2) ? null : reader.GetString(2),
              reader.IsDBNull(3) ? null : reader.GetString(3),
              reader.IsDBNull(4) ? null : reader.GetString(4),
              reader.IsDBNull(5) ? null : reader.GetString(5),
              reader.IsDBNull(6) ? null : reader.GetString(6),
              reader.IsDBNull(7) ? null : reader.GetInt32(7),
              reader.IsDBNull(8) ? null : reader.GetInt32(8));
          var born = reader.IsDBNull(9) ? null : LifeDate.Parse(reader.GetString(9));
          Add(reader.GetString(0), FaceLifeStages.ResolveStage(taken, born, null, null));
        }
      }
    }

    return stages;
  }

  private static bool TableExists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }

  public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"facet source {DimensionKey}");
}
