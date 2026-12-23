using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Feeds the Details filter dimension and the stacks of the grid at every level: Bursts (the minnex item is a frame
/// of a camera burst), Scans and prints (its shown file came from a scanner), Exact copies (two or
/// more of its file copies hold the same bytes), Has GPS (its files recorded a position), and Named from a region
/// with no detected face (an Apple Photos or XMP person or pet name region matched no detected face). Each
/// value is a group of its own, so choosing two narrows. A minnex item whose file copies were not
/// merged yet has GPS from the values it holds and no other detail.
/// </summary>
internal sealed class DetailsFacetSource : IFacetSource
{
  public const string Detail = "detail";
  public const string Burst = "detail:burst";
  public const string Scan = "detail:scan";
  public const string Copies = "detail:copies";
  public const string Gps = "detail:gps";
  public const string NameRegionWithoutFace = "detail:name_region_without_face";

  private const int ChunkSize = 4096;

  private static readonly FacetNodeSpec[] Nodes =
  {
    new(Burst, "Bursts", Order: 1),
    new(Scan, "Scans and prints", Order: 2),
    new(Copies, "Exact copies", Order: 3),
    new(Gps, "Has GPS", Order: 4),
    new(NameRegionWithoutFace, "Named from a region with no detected face", Order: 5),
  };

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(Detail, "Details", "Detail", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued),
  };

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    foreach (var node in Nodes)
    {
      batch.UpsertNode(Detail, node);
    }

    var leaves = new List<string>(Nodes.Length);
    for (var start = 0; start < items.Count; start += ChunkSize)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var chunk = items.Skip(start).Take(ChunkSize).ToArray();
      var rows = ReadRows(connection, chunk.Select(item => item.MinnexItemId));
      foreach (var item in chunk)
      {
        leaves.Clear();
        if (rows.TryGetValue(item.MinnexItemId, out var row))
        {
          if (row.StackId is not null)
          {
            leaves.Add(Burst);
          }

          if (row.Scan)
          {
            leaves.Add(Scan);
          }

          if (row.ByteIdenticalCopies)
          {
            leaves.Add(Copies);
          }

          if (row.HasGps)
          {
            leaves.Add(Gps);
          }

          if (row.UnmatchedNameRegion)
          {
            leaves.Add(NameRegionWithoutFace);
          }
        }

        batch.SetLeaves(item.Ordinal, Detail, leaves);

        // The grid gathers a burst's frames under the member with the highest cover score it shows.
        var burst = row?.StackId is { } stackId ? checked((int)stackId) : 0;
        var burstCover = (float)(row?.CoverScore ?? 0);
        batch.SetStack(item.Ordinal, burst, burstCover);

        // Above bursts, an item outside every level stack (a burst without a time of day) keeps its burst.
        batch.SetStackLevels(item.Ordinal, row?.Levels is { } levels
            ? new StackLevelCells(
                Level(levels.Moment, burst), levels.Moment != 0 ? levels.MomentCover : burstCover,
                Level(levels.LookAlike, burst), levels.LookAlike != 0 ? levels.LookAlikeCover : burstCover,
                Level(levels.Scene, burst), levels.Scene != 0 ? levels.SceneCover : burstCover)
            : new StackLevelCells(burst, burstCover, burst, burstCover, burst, burstCover));
      }
    }
  }

  private static int Level(long stack, int burst) => stack != 0 ? checked((int)stack) : burst;

  private sealed record DetailRow(long? StackId, double? CoverScore, bool Scan, bool ByteIdenticalCopies, bool HasGps, bool UnmatchedNameRegion, StackLevelRow? Levels);

  private static Dictionary<string, DetailRow> ReadRows(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    var hasItemPeople = TileParts.Has(connection, "item_people");
    var unmatchedSelect = hasItemPeople
        ? "EXISTS (SELECT 1 FROM item_people AS p WHERE p.minnex_item_id = m.id AND p.unmatched_region = 1)"
        : "0";
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.id, s.stack_id, s.cover_score,
               CASE
                   WHEN si.minnex_item_id IS NOT NULL THEN 1
                   WHEN sr.minnex_item_id IS NOT NULL THEN 0
                   WHEN e.minnex_item_id IS NOT NULL THEN e.is_scan
                   WHEN p.origin_kind = 'scan' OR p.source_kind = 'scan' THEN 1
                   ELSE 0
               END,
               COALESCE(e.byte_identical_copies, 0),
               COALESCE(e.has_gps, m.latitude IS NOT NULL AND m.longitude IS NOT NULL),
               {unmatchedSelect},
               l.moment_stack, l.moment_cover, l.look_alike_stack, l.look_alike_cover, l.scene_stack, l.scene_cover
        FROM minnex_items AS m
        LEFT JOIN stack_members AS s ON s.minnex_item_id = m.id
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id
        LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id
        LEFT JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
        LEFT JOIN stack_levels AS l ON l.minnex_item_id = m.id
        WHERE m.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var rows = new Dictionary<string, DetailRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[reader.GetString(0)] = new DetailRow(
          reader.IsDBNull(1) ? null : reader.GetInt64(1),
          reader.IsDBNull(2) ? null : reader.GetDouble(2),
          reader.GetInt64(3) == 1,
          reader.GetInt64(4) == 1,
          reader.GetInt64(5) == 1,
          reader.GetInt64(6) == 1,
          reader.IsDBNull(7) ? null : new StackLevelRow(
              reader.GetInt64(7),
              (float)reader.GetDouble(8),
              reader.GetInt64(9),
              (float)reader.GetDouble(10),
              reader.GetInt64(11),
              (float)reader.GetDouble(12)));
    }

    return rows;
  }
}
