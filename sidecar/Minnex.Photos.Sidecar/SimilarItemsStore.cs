using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A similar item of a minnex item: its id, its dense ordinal and the cosine of their embeddings.</summary>
internal readonly record struct SimilarItem(string MinnexItemId, long Ordinal, float Cosine);

/// <summary>The stored look-alikes of one minnex item and the model and revision they were found for.</summary>
internal sealed record StoredSimilarItems(string MinnexItemId, string ModelId, string RevisionId, IReadOnlyList<SimilarItem> Neighbors, long? NearDuplicateGroup);

/// <summary>
/// Reads and writes <c>similar_items</c>. A list is a BLOB of up to 12 entries of 8 bytes, the
/// neighbour's minnex item ordinal (int32) and the cosine (float32), little-endian, nearest first.
/// Ordinals of minnex items merged away since the list was found are left out when read.
/// </summary>
internal static class SimilarItemsStore
{
  public const int EntryBytes = 8;

  public static byte[] Encode(IReadOnlyList<(long Ordinal, float Cosine)> neighbors)
  {
    ArgumentNullException.ThrowIfNull(neighbors);
    var bytes = new byte[neighbors.Count * EntryBytes];
    for (var index = 0; index < neighbors.Count; index++)
    {
      var span = bytes.AsSpan(index * EntryBytes, EntryBytes);
      BinaryPrimitives.WriteInt32LittleEndian(span, checked((int)neighbors[index].Ordinal));
      BinaryPrimitives.WriteSingleLittleEndian(span[4..], neighbors[index].Cosine);
    }

    return bytes;
  }

  public static IReadOnlyList<(long Ordinal, float Cosine)> Decode(ReadOnlySpan<byte> bytes)
  {
    var entries = new (long, float)[bytes.Length / EntryBytes];
    for (var index = 0; index < entries.Length; index++)
    {
      var span = bytes.Slice(index * EntryBytes, EntryBytes);
      entries[index] = (BinaryPrimitives.ReadInt32LittleEndian(span), BinaryPrimitives.ReadSingleLittleEndian(span[4..]));
    }

    return entries;
  }

  /// <summary>The stored look-alikes of minnex items, keyed by minnex item id; items without a list are left out.</summary>
  public static Dictionary<string, StoredSimilarItems> Read(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var rows = new List<(string Id, string Model, string Revision, byte[] Neighbors, long? Group)>();
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          SELECT minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group
          FROM similar_items
          WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), (byte[])reader.GetValue(3), reader.IsDBNull(4) ? null : reader.GetInt64(4)));
      }
    }

    var decoded = rows.Select(row => (row, Neighbors: Decode(row.Neighbors))).ToArray();
    var idsByOrdinal = IdsOfOrdinals(connection, decoded.SelectMany(entry => entry.Neighbors.Select(neighbor => neighbor.Ordinal)), transaction);
    var lists = new Dictionary<string, StoredSimilarItems>(StringComparer.Ordinal);
    foreach (var (row, neighbors) in decoded)
    {
      var items = neighbors
          .Where(neighbor => idsByOrdinal.ContainsKey(neighbor.Ordinal))
          .Select(neighbor => new SimilarItem(idsByOrdinal[neighbor.Ordinal], neighbor.Ordinal, neighbor.Cosine))
          .ToArray();
      lists[row.Id] = new StoredSimilarItems(row.Id, row.Model, row.Revision, items, row.Group);
    }

    return lists;
  }

  /// <summary>Every stored list of a model, keyed by minnex item id, with its neighbours as ordinals.</summary>
  public static Dictionary<string, (string RevisionId, IReadOnlyList<(long Ordinal, float Cosine)> Neighbors, long? Group)> ReadAll(SqliteConnection connection, string modelId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, revision_id, neighbors, near_duplicate_group FROM similar_items WHERE model_id = $model;";
    command.Parameters.AddWithValue("$model", modelId);
    var rows = new Dictionary<string, (string, IReadOnlyList<(long, float)>, long?)>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[reader.GetString(0)] = (reader.GetString(1), Decode((byte[])reader.GetValue(2)), reader.IsDBNull(3) ? null : reader.GetInt64(3));
    }

    return rows;
  }

  /// <summary>Writes the lists of a similarity pass on the caller's command and deletes the lists of items that have none now.</summary>
  public static void Write(SqliteCommand command, SimilarityPass pass, string now)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(pass);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, near_duplicate_group, found_at)
        VALUES ($id, $model, $revision, $neighbors, $group, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET
            model_id = excluded.model_id, revision_id = excluded.revision_id, neighbors = excluded.neighbors,
            near_duplicate_group = excluded.near_duplicate_group, found_at = excluded.found_at;
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    command.Parameters.AddWithValue("$model", pass.ModelId ?? string.Empty);
    var revision = command.Parameters.Add("$revision", SqliteType.Text);
    var neighbors = command.Parameters.Add("$neighbors", SqliteType.Blob);
    var group = command.Parameters.Add("$group", SqliteType.Integer);
    command.Parameters.AddWithValue("$now", now);
    foreach (var row in pass.Upserts)
    {
      id.Value = row.MinnexItemId;
      revision.Value = row.RevisionId;
      neighbors.Value = Encode(row.Neighbors);
      group.Value = row.Group is { } value ? value : DBNull.Value;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    command.CommandText = "DELETE FROM similar_items WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(pass.Deletes));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// The near-duplicate group of each of the given minnex items, in their order, or null for none:
  /// what the representatives query reads so two near-identical photos never stand for one list.
  /// A list longer than <paramref name="scanAbove"/> reads every grouped minnex item once instead of
  /// looking each up.
  /// </summary>
  public static long?[] NearDuplicateGroups(SqliteConnection connection, IReadOnlyList<string> minnexItemIds, int scanAbove = 20_000)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var groups = new long?[minnexItemIds.Count];
    if (minnexItemIds.Count == 0)
    {
      return groups;
    }

    using var command = connection.CreateCommand();
    if (minnexItemIds.Count > scanAbove)
    {
      command.CommandText = "SELECT minnex_item_id, near_duplicate_group FROM similar_items WHERE near_duplicate_group IS NOT NULL;";
    }
    else
    {
      command.CommandText = """
          SELECT minnex_item_id, near_duplicate_group FROM similar_items
          WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND near_duplicate_group IS NOT NULL;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }

    var byId = new Dictionary<string, long>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        byId[reader.GetString(0)] = reader.GetInt64(1);
      }
    }

    for (var index = 0; index < minnexItemIds.Count; index++)
    {
      groups[index] = byId.TryGetValue(minnexItemIds[index], out var group) ? group : null;
    }

    return groups;
  }

  /// <summary>The minnex items of a near-duplicate group.</summary>
  public static IReadOnlyList<string> GroupMembers(SqliteConnection connection, long group, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT minnex_item_id FROM similar_items WHERE near_duplicate_group = $group;";
    command.Parameters.AddWithValue("$group", group);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The ids of the minnex items that hold the given ordinals now; ordinals of retired items are left out.</summary>
  public static Dictionary<long, string> IdsOfOrdinals(SqliteConnection connection, IEnumerable<long> ordinals, SqliteTransaction? transaction = null)
  {
    var list = ordinals.Distinct().ToArray();
    var ids = new Dictionary<long, string>(list.Length);
    if (list.Length == 0)
    {
      return ids;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT ordinal, id FROM minnex_items WHERE ordinal IN (SELECT value FROM json_each($ordinals));";
    command.Parameters.AddWithValue("$ordinals", JsonSerializer.Serialize(list));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids[reader.GetInt64(0)] = reader.GetString(1);
    }

    return ids;
  }
}
