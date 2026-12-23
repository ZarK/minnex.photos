// Saves the facet index in SQLite so a library opens without rebuilding it. Every node keeps its
// member set as a compressed bitmap BLOB; the per-item columns are stored in chunks of 65,536
// ordinals. The facet index is derived data: a missing, old-format or foreign snapshot is simply
// rebuilt by the providers.
//
// A save writes only what changed since the snapshot the database holds, when that snapshot is
// the one this index last saved (same lineage, same version); otherwise it replaces the whole
// snapshot. The store works on the connection it is given and runs one transaction per save. A
// caller that keeps the snapshot in the library database takes the library's write turn first.

namespace Minnex.Photos.Sidecar;

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;

/// <summary>What a save wrote.</summary>
internal sealed record FacetSnapshotSave(bool Full, long Version, int Dimensions, int Nodes, int RemovedNodes, int ItemChunks, long Bytes);

internal static class FacetIndexSnapshotStore
{
  /// <summary>The snapshot layout. A snapshot of another layout is not read; the index is rebuilt instead. 2: the stacks above bursts. 3: Export without reason values. 4: no unchecked dimension. 5: a photo without an assessment holds the Sensitive state row of a flagged photo. 6: seven-stage life-stage age facet (young_adult, adult, 65+).</summary>
  public const int Format = 6;

  private static readonly string[] SchemaStatements =
  {
    """
    CREATE TABLE IF NOT EXISTS facet_index_state (
      id INTEGER PRIMARY KEY CHECK (id = 1),
      format INTEGER NOT NULL,
      lineage TEXT NOT NULL,
      version INTEGER NOT NULL CHECK (version >= 0),
      ordinal_span INTEGER NOT NULL CHECK (ordinal_span >= 0),
      items BLOB NOT NULL,
      capture_order BLOB,
      source_mark TEXT,
      saved_at TEXT NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS facet_dimensions (
      dimension_key TEXT PRIMARY KEY,
      position INTEGER NOT NULL,
      label TEXT NOT NULL,
      chip_tag TEXT NOT NULL,
      kind TEXT NOT NULL CHECK (kind IN ('Flat', 'Hierarchy', 'Grouped')),
      options TEXT NOT NULL,
      presentation TEXT NOT NULL,
      default_exclusions TEXT NOT NULL CHECK (json_valid(default_exclusions)),
      stamp INTEGER NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS facet_nodes (
      dimension_key TEXT NOT NULL,
      node_id TEXT NOT NULL,
      parent_id TEXT,
      label TEXT NOT NULL,
      sort_order INTEGER NOT NULL,
      note TEXT,
      swatch TEXT,
      flags TEXT NOT NULL,
      sequence INTEGER NOT NULL,
      stamp INTEGER NOT NULL,
      members BLOB NOT NULL,
      PRIMARY KEY (dimension_key, node_id)
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS facet_item_chunks (
      chunk INTEGER PRIMARY KEY CHECK (chunk >= 0),
      sort_keys BLOB NOT NULL,
      id_orders BLOB NOT NULL,
      stack_ids BLOB NOT NULL,
      cover_scores BLOB NOT NULL,
      stamp INTEGER NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS facet_level_chunks (
      chunk INTEGER NOT NULL CHECK (chunk >= 0),
      level INTEGER NOT NULL CHECK (level >= 0),
      stack_ids BLOB NOT NULL,
      cover_scores BLOB NOT NULL,
      PRIMARY KEY (chunk, level)
    );
    """,
  };

  public static void EnsureSchema(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    foreach (var statement in SchemaStatements)
    {
      command.CommandText = statement;
      command.ExecuteNonQuery();
    }
  }

  /// <summary>Saves the index: only what changed when the database holds this index's last snapshot, everything otherwise.</summary>
  public static FacetSnapshotSave Save(SqliteConnection connection, FacetIndex index)
  {
    EnsureSchema(connection);
    var stored = ReadState(connection);
    var snapshot = Capture(index, stored);
    using (var transaction = connection.BeginTransaction())
    {
      Write(connection, transaction, snapshot);
      transaction.Commit();
    }

    index.MarkSaved(snapshot.Version);
    return new FacetSnapshotSave(
        snapshot.Full,
        snapshot.Version,
        snapshot.Dimensions.Count,
        snapshot.Nodes.Count,
        snapshot.Removed.Count,
        snapshot.Chunks.Count,
        snapshot.Bytes);
  }

  /// <summary>The saved index, or null when the database holds no snapshot of the current format. It creates nothing, so it works on a read-only connection.</summary>
  public static FacetIndex? Load(SqliteConnection connection)
  {
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name IN ('facet_index_state', 'facet_dimensions', 'facet_nodes', 'facet_item_chunks', 'facet_level_chunks');";
      if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 5)
      {
        return null;
      }
    }

    var state = ReadState(connection);
    if (state is null || state.Format != Format)
    {
      return null;
    }

    var dimensions = new List<(FacetDimensionDefinition Definition, long Stamp, IReadOnlyList<string> DefaultExclusions)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT dimension_key, label, chip_tag, kind, options, presentation, default_exclusions, stamp FROM facet_dimensions ORDER BY position;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var definition = new FacetDimensionDefinition(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            Enum.Parse<FacetDimensionKind>(reader.GetString(3)),
            Enum.Parse<FacetDimensionOptions>(reader.GetString(4)),
            Enum.Parse<FacetPresentation>(reader.GetString(5)));
        var exclusions = JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? Array.Empty<string>();
        dimensions.Add((definition, reader.GetInt64(7), exclusions));
      }
    }

    var nodes = new Dictionary<string, List<FacetIndex.LoadedNode>>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT dimension_key, node_id, parent_id, label, sort_order, note, swatch, flags, sequence, stamp, members FROM facet_nodes;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var key = reader.GetString(0);
        if (!nodes.TryGetValue(key, out var list))
        {
          list = new List<FacetIndex.LoadedNode>();
          nodes[key] = list;
        }

        var spec = new FacetNodeSpec(
            reader.GetString(1),
            reader.GetString(3),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            Enum.Parse<FacetNodeFlags>(reader.GetString(7)));
        var members = OrdinalBitmap.Deserialize((byte[])reader.GetValue(10));
        list.Add(new FacetIndex.LoadedNode(spec, members, reader.GetInt64(9), reader.GetInt64(8)));
      }
    }

    var chunks = new List<(int Chunk, byte[] SortKeys, byte[] IdOrders, byte[] StackIds, byte[] CoverScores, long Stamp)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT chunk, sort_keys, id_orders, stack_ids, cover_scores, stamp FROM facet_item_chunks ORDER BY chunk;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        chunks.Add((reader.GetInt32(0), (byte[])reader.GetValue(1), (byte[])reader.GetValue(2), (byte[])reader.GetValue(3), (byte[])reader.GetValue(4), reader.GetInt64(5)));
      }
    }

    var chunkCount = Math.Max(
        (int)(((long)state.OrdinalSpan + OrdinalBitmap.ChunkSize - 1) / OrdinalBitmap.ChunkSize),
        chunks.Count == 0 ? 0 : chunks[^1].Chunk + 1);
    var capacity = chunkCount * OrdinalBitmap.ChunkSize;
    var sortKeys = new long[capacity];
    Array.Fill(sortKeys, CaptureSortKey.Undated);
    var idOrders = new ulong[capacity];
    var stackIds = new int[capacity];
    var coverScores = new float[capacity];
    var chunkStamps = new long[chunkCount];
    foreach (var (chunk, sortKeyBytes, idOrderBytes, stackIdBytes, coverScoreBytes, stamp) in chunks)
    {
      var start = chunk * OrdinalBitmap.ChunkSize;
      Copy(sortKeyBytes, sortKeys.AsSpan(start, OrdinalBitmap.ChunkSize));
      Copy(idOrderBytes, idOrders.AsSpan(start, OrdinalBitmap.ChunkSize));
      Copy(stackIdBytes, stackIds.AsSpan(start, OrdinalBitmap.ChunkSize));
      Copy(coverScoreBytes, coverScores.AsSpan(start, OrdinalBitmap.ChunkSize));
      chunkStamps[chunk] = stamp;
    }

    var levelStacks = FacetIndex.NewLevelColumns<int>(capacity);
    var levelCovers = FacetIndex.NewLevelColumns<float>(capacity);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT chunk, level, stack_ids, cover_scores FROM facet_level_chunks WHERE level < $levels;";
      command.Parameters.AddWithValue("$levels", StackLevelCells.Count);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var chunk = reader.GetInt32(0);
        if (chunk >= chunkCount)
        {
          continue;
        }

        var level = reader.GetInt32(1);
        var start = chunk * OrdinalBitmap.ChunkSize;
        Copy((byte[])reader.GetValue(2), levelStacks[level].AsSpan(start, OrdinalBitmap.ChunkSize));
        Copy((byte[])reader.GetValue(3), levelCovers[level].AsSpan(start, OrdinalBitmap.ChunkSize));
      }
    }

    int[]? captureOrder = null;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT capture_order FROM facet_index_state WHERE id = 1 AND capture_order IS NOT NULL;";
      if (command.ExecuteScalar() is byte[] orderBytes && orderBytes.Length % sizeof(int) == 0)
      {
        captureOrder = new int[orderBytes.Length / sizeof(int)];
        Copy(orderBytes, captureOrder.AsSpan());
      }
    }

    var index = new FacetIndex(state.Lineage);
    index.Restore(dimensions, nodes, state.Items, state.OrdinalSpan, sortKeys, idOrders, stackIds, coverScores, levelStacks, levelCovers, chunkStamps, state.Version, state.SourceMark, captureOrder);
    return index;
  }

  private static Snapshot Capture(FacetIndex index, StoredState? stored)
  {
    using var read = index.EnterRead();
    var full = stored is null
        || stored.Format != Format
        || !string.Equals(stored.Lineage, index.Lineage, StringComparison.Ordinal)
        || stored.Version != index.SavedVersion
        || index.SavedVersion == 0;
    var since = full ? long.MinValue : index.SavedVersion;
    var snapshot = new Snapshot(full, index.Version, index.Lineage, index.OrdinalSpan, index.Items.Serialize(), Bytes<int>(index.EnsureCaptureOrder().Ascending), index.SourceMark);
    var dimensions = index.DimensionList;
    for (var position = 0; position < dimensions.Count; position++)
    {
      var dimension = dimensions[position];
      if (dimension.Stamp > since)
      {
        var exclusions = JsonSerializer.Serialize(dimension.DefaultExclusions.Select(handle => dimension.Nodes[handle].Id).ToArray());
        snapshot.Dimensions.Add(new DimensionRow(position, dimension.Definition, exclusions, dimension.Stamp));
      }

      if (!full)
      {
        foreach (var (id, stamp) in dimension.RemovedNodes)
        {
          if (stamp > since)
          {
            snapshot.Removed.Add((dimension.Key, id));
          }
        }
      }

      foreach (var node in dimension.Nodes)
      {
        if (node.Handle == 0 || node.Removed || node.Stamp <= since)
        {
          continue;
        }

        var members = node.Members.Serialize();
        snapshot.Bytes += members.Length;
        snapshot.Nodes.Add(new NodeRow(
            dimension.Key,
            node.Id,
            node.Parent > 0 ? dimension.Nodes[node.Parent].Id : null,
            node.Label,
            node.Order,
            node.Note,
            node.Swatch,
            node.Flags.ToString(),
            node.Sequence,
            node.Stamp,
            members));
      }
    }

    var chunkStamps = index.ChunkStamps;
    var usedChunks = (int)(((long)index.OrdinalSpan + OrdinalBitmap.ChunkSize - 1) / OrdinalBitmap.ChunkSize);
    for (var chunk = 0; chunk < usedChunks; chunk++)
    {
      if (chunkStamps[chunk] <= since)
      {
        continue;
      }

      var start = chunk * OrdinalBitmap.ChunkSize;
      var row = new ChunkRow(
          chunk,
          Bytes(index.SortKeys.AsSpan(start, OrdinalBitmap.ChunkSize)),
          Bytes(index.IdOrders.AsSpan(start, OrdinalBitmap.ChunkSize)),
          Bytes(index.StackIds.AsSpan(start, OrdinalBitmap.ChunkSize)),
          Bytes(index.CoverScores.AsSpan(start, OrdinalBitmap.ChunkSize)),
          chunkStamps[chunk]);
      snapshot.Bytes += row.SortKeys.Length + row.IdOrders.Length + row.StackIds.Length + row.CoverScores.Length;
      snapshot.Chunks.Add(row);
      for (var level = 0; level < StackLevelCells.Count; level++)
      {
        var levelRow = new LevelChunkRow(
            chunk,
            level,
            Bytes(index.LevelStacks[level].AsSpan(start, OrdinalBitmap.ChunkSize)),
            Bytes(index.LevelCovers[level].AsSpan(start, OrdinalBitmap.ChunkSize)));
        snapshot.Bytes += levelRow.StackIds.Length + levelRow.CoverScores.Length;
        snapshot.LevelChunks.Add(levelRow);
      }
    }

    snapshot.Bytes += snapshot.Items.Length + snapshot.CaptureOrder.Length;
    return snapshot;
  }

  private static void Write(SqliteConnection connection, SqliteTransaction transaction, Snapshot snapshot)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    if (snapshot.Full)
    {
      command.CommandText = "DELETE FROM facet_nodes; DELETE FROM facet_dimensions; DELETE FROM facet_item_chunks; DELETE FROM facet_level_chunks; DELETE FROM facet_index_state;";
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO facet_dimensions (dimension_key, position, label, chip_tag, kind, options, presentation, default_exclusions, stamp)
        VALUES ($key, $position, $label, $chipTag, $kind, $options, $presentation, $exclusions, $stamp)
        ON CONFLICT (dimension_key) DO UPDATE SET position = excluded.position, label = excluded.label, chip_tag = excluded.chip_tag,
          kind = excluded.kind, options = excluded.options, presentation = excluded.presentation,
          default_exclusions = excluded.default_exclusions, stamp = excluded.stamp;
        """;
    command.Parameters.Clear();
    var key = command.Parameters.Add("$key", SqliteType.Text);
    var position = command.Parameters.Add("$position", SqliteType.Integer);
    var label = command.Parameters.Add("$label", SqliteType.Text);
    var chipTag = command.Parameters.Add("$chipTag", SqliteType.Text);
    var kind = command.Parameters.Add("$kind", SqliteType.Text);
    var options = command.Parameters.Add("$options", SqliteType.Text);
    var presentation = command.Parameters.Add("$presentation", SqliteType.Text);
    var exclusions = command.Parameters.Add("$exclusions", SqliteType.Text);
    var stamp = command.Parameters.Add("$stamp", SqliteType.Integer);
    foreach (var row in snapshot.Dimensions)
    {
      key.Value = row.Definition.Key;
      position.Value = row.Position;
      label.Value = row.Definition.Label;
      chipTag.Value = row.Definition.ChipTag;
      kind.Value = row.Definition.Kind.ToString();
      options.Value = row.Definition.Options.ToString();
      presentation.Value = row.Definition.Presentation.ToString();
      exclusions.Value = row.DefaultExclusions;
      stamp.Value = row.Stamp;
      command.ExecuteNonQuery();
    }

    command.CommandText = "DELETE FROM facet_nodes WHERE dimension_key = $key AND node_id = $node;";
    command.Parameters.Clear();
    var removedKey = command.Parameters.Add("$key", SqliteType.Text);
    var removedNode = command.Parameters.Add("$node", SqliteType.Text);
    foreach (var (dimensionKey, removedId) in snapshot.Removed)
    {
      removedKey.Value = dimensionKey;
      removedNode.Value = removedId;
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO facet_nodes (dimension_key, node_id, parent_id, label, sort_order, note, swatch, flags, sequence, stamp, members)
        VALUES ($key, $node, $parent, $label, $order, $note, $swatch, $flags, $sequence, $stamp, $members)
        ON CONFLICT (dimension_key, node_id) DO UPDATE SET parent_id = excluded.parent_id, label = excluded.label,
          sort_order = excluded.sort_order, note = excluded.note, swatch = excluded.swatch, flags = excluded.flags,
          sequence = excluded.sequence, stamp = excluded.stamp, members = excluded.members;
        """;
    command.Parameters.Clear();
    var nodeKey = command.Parameters.Add("$key", SqliteType.Text);
    var nodeId = command.Parameters.Add("$node", SqliteType.Text);
    var parent = command.Parameters.Add("$parent", SqliteType.Text);
    var nodeLabel = command.Parameters.Add("$label", SqliteType.Text);
    var order = command.Parameters.Add("$order", SqliteType.Integer);
    var note = command.Parameters.Add("$note", SqliteType.Text);
    var swatch = command.Parameters.Add("$swatch", SqliteType.Text);
    var flags = command.Parameters.Add("$flags", SqliteType.Text);
    var sequence = command.Parameters.Add("$sequence", SqliteType.Integer);
    var nodeStamp = command.Parameters.Add("$stamp", SqliteType.Integer);
    var members = command.Parameters.Add("$members", SqliteType.Blob);
    foreach (var row in snapshot.Nodes)
    {
      nodeKey.Value = row.Dimension;
      nodeId.Value = row.Id;
      parent.Value = (object?)row.ParentId ?? DBNull.Value;
      nodeLabel.Value = row.Label;
      order.Value = row.Order;
      note.Value = (object?)row.Note ?? DBNull.Value;
      swatch.Value = (object?)row.Swatch ?? DBNull.Value;
      flags.Value = row.Flags;
      sequence.Value = row.Sequence;
      nodeStamp.Value = row.Stamp;
      members.Value = row.Members;
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO facet_item_chunks (chunk, sort_keys, id_orders, stack_ids, cover_scores, stamp)
        VALUES ($chunk, $sortKeys, $idOrders, $stackIds, $coverScores, $stamp)
        ON CONFLICT (chunk) DO UPDATE SET sort_keys = excluded.sort_keys, id_orders = excluded.id_orders,
          stack_ids = excluded.stack_ids, cover_scores = excluded.cover_scores, stamp = excluded.stamp;
        """;
    command.Parameters.Clear();
    var chunk = command.Parameters.Add("$chunk", SqliteType.Integer);
    var sortKeys = command.Parameters.Add("$sortKeys", SqliteType.Blob);
    var idOrders = command.Parameters.Add("$idOrders", SqliteType.Blob);
    var stackIds = command.Parameters.Add("$stackIds", SqliteType.Blob);
    var coverScores = command.Parameters.Add("$coverScores", SqliteType.Blob);
    var chunkStamp = command.Parameters.Add("$stamp", SqliteType.Integer);
    foreach (var row in snapshot.Chunks)
    {
      chunk.Value = row.Chunk;
      sortKeys.Value = row.SortKeys;
      idOrders.Value = row.IdOrders;
      stackIds.Value = row.StackIds;
      coverScores.Value = row.CoverScores;
      chunkStamp.Value = row.Stamp;
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO facet_level_chunks (chunk, level, stack_ids, cover_scores)
        VALUES ($chunk, $level, $stackIds, $coverScores)
        ON CONFLICT (chunk, level) DO UPDATE SET stack_ids = excluded.stack_ids, cover_scores = excluded.cover_scores;
        """;
    command.Parameters.Clear();
    var levelChunk = command.Parameters.Add("$chunk", SqliteType.Integer);
    var level = command.Parameters.Add("$level", SqliteType.Integer);
    var levelStackIds = command.Parameters.Add("$stackIds", SqliteType.Blob);
    var levelCoverScores = command.Parameters.Add("$coverScores", SqliteType.Blob);
    foreach (var row in snapshot.LevelChunks)
    {
      levelChunk.Value = row.Chunk;
      level.Value = row.Level;
      levelStackIds.Value = row.StackIds;
      levelCoverScores.Value = row.CoverScores;
      command.ExecuteNonQuery();
    }

    command.CommandText = """
        INSERT INTO facet_index_state (id, format, lineage, version, ordinal_span, items, capture_order, source_mark, saved_at)
        VALUES (1, $format, $lineage, $version, $span, $items, $order, $mark, $savedAt)
        ON CONFLICT (id) DO UPDATE SET format = excluded.format, lineage = excluded.lineage, version = excluded.version,
          ordinal_span = excluded.ordinal_span, items = excluded.items, capture_order = excluded.capture_order,
          source_mark = excluded.source_mark, saved_at = excluded.saved_at;
        """;
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$format", Format);
    command.Parameters.AddWithValue("$lineage", snapshot.Lineage);
    command.Parameters.AddWithValue("$version", snapshot.Version);
    command.Parameters.AddWithValue("$span", snapshot.OrdinalSpan);
    command.Parameters.Add("$items", SqliteType.Blob).Value = snapshot.Items;
    command.Parameters.Add("$order", SqliteType.Blob).Value = snapshot.CaptureOrder;
    command.Parameters.AddWithValue("$mark", (object?)snapshot.SourceMark ?? DBNull.Value);
    command.Parameters.AddWithValue("$savedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
    command.ExecuteNonQuery();
  }

  private static StoredState? ReadState(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT format, lineage, version, ordinal_span, items, source_mark FROM facet_index_state WHERE id = 1;";
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var format = reader.GetInt32(0);
    return new StoredState(
        format,
        reader.GetString(1),
        reader.GetInt64(2),
        reader.GetInt32(3),
        format == Format ? OrdinalBitmap.Deserialize((byte[])reader.GetValue(4)) : new OrdinalBitmap(),
        reader.IsDBNull(5) ? null : reader.GetString(5));
  }

  private static byte[] Bytes<T>(ReadOnlySpan<T> values)
      where T : unmanaged
  {
    if (!BitConverter.IsLittleEndian)
    {
      throw new PlatformNotSupportedException("The facet snapshot stores item columns in little-endian order.");
    }

    return MemoryMarshal.AsBytes(values).ToArray();
  }

  private static void Copy<T>(byte[] source, Span<T> destination)
      where T : unmanaged
  {
    var target = MemoryMarshal.AsBytes(destination);
    if (source.Length != target.Length)
    {
      throw new FormatException("A facet snapshot item chunk has the wrong size.");
    }

    source.CopyTo(target);
  }

  private sealed record StoredState(int Format, string Lineage, long Version, int OrdinalSpan, OrdinalBitmap Items, string? SourceMark);

  private sealed record DimensionRow(int Position, FacetDimensionDefinition Definition, string DefaultExclusions, long Stamp);

  private sealed record NodeRow(
      string Dimension,
      string Id,
      string? ParentId,
      string Label,
      long Order,
      string? Note,
      string? Swatch,
      string Flags,
      long Sequence,
      long Stamp,
      byte[] Members);

  private sealed record ChunkRow(int Chunk, byte[] SortKeys, byte[] IdOrders, byte[] StackIds, byte[] CoverScores, long Stamp);

  private sealed record LevelChunkRow(int Chunk, int Level, byte[] StackIds, byte[] CoverScores);

  private sealed class Snapshot
  {
    public Snapshot(bool full, long version, string lineage, int ordinalSpan, byte[] items, byte[] captureOrder, string? sourceMark)
    {
      Full = full;
      Version = version;
      Lineage = lineage;
      OrdinalSpan = ordinalSpan;
      Items = items;
      CaptureOrder = captureOrder;
      SourceMark = sourceMark;
    }

    public bool Full { get; }

    public long Version { get; }

    public string Lineage { get; }

    public int OrdinalSpan { get; }

    public byte[] Items { get; }

    /// <summary>The ordinals in capture order, so an opened index need not sort them again.</summary>
    public byte[] CaptureOrder { get; }

    public string? SourceMark { get; }

    public List<DimensionRow> Dimensions { get; } = new();

    public List<NodeRow> Nodes { get; } = new();

    public List<(string Dimension, string Id)> Removed { get; } = new();

    public List<ChunkRow> Chunks { get; } = new();

    public List<LevelChunkRow> LevelChunks { get; } = new();

    public long Bytes { get; set; }
  }
}
