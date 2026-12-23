using System.Buffers.Binary;
using System.Globalization;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A detected face as learning holds it, by its row in the <see cref="FaceLibrary"/>.</summary>
internal sealed class FaceEntry
{
  public FaceEntry(string id, long ordinal, string minnexItemId)
  {
    Id = id;
    Ordinal = ordinal;
    MinnexItemId = minnexItemId;
  }

  public string Id { get; }

  /// <summary>The face's stable number (<c>faces.ordinal</c>), which stored nearest-face lists name.</summary>
  public long Ordinal { get; }

  public string MinnexItemId { get; set; }

  /// <summary>The learning set the face is in (<see cref="FaceLibrary.Sets"/>).</summary>
  public int Set { get; init; }

  /// <summary>The face's row in its set's embeddings and nearest-face index.</summary>
  public int SetRow { get; init; }

  /// <summary>The shorter side of the box at the 1,280 px reference size: px over the detection's pixel scale.</summary>
  public int Px { get; set; }

  public float Score { get; set; }

  public float Sharpness { get; set; }

  public float Yaw { get; set; }

  /// <summary>Centre x, centre y, width and height as fractions of the detection picture.</summary>
  public float[] Box { get; set; } = new float[4];

  /// <summary>A face that went, or whose embedding changed; its row stays empty in the index.</summary>
  public bool Removed { get; set; }
}

/// <summary>
/// One learning set of the library: the faces of one kind (and species) with the embeddings of one model, whose
/// nearest faces are found among each other only.
/// </summary>
internal sealed class FaceLibrarySet
{
  public FaceLibrarySet(FaceSetKind kind, string model, int dimensions)
  {
    Kind = kind;
    Model = model;
    Embeddings = new Int8EmbeddingSet(dimensions);
    Index = new EmbeddingNeighborIndex(Embeddings, FaceLibrary.K);
  }

  public FaceSetKind Kind { get; }

  public string Model { get; }

  public Int8EmbeddingSet Embeddings { get; }

  public EmbeddingNeighborIndex Index { get; }

  /// <summary>The library row of each row of the set.</summary>
  public List<int> LibraryRows { get; } = new();
}

/// <summary>What a pass over some minnex items changed in the library.</summary>
/// <param name="Changed">Rows whose nearest-face lists changed and must be stored.</param>
internal sealed record FaceLibraryChanges(int Added, int Removed, IReadOnlyCollection<int> Changed);

/// <summary>
/// Every current detected face of the library in memory, by row: its int8 embedding, its 32 nearest
/// faces (<see cref="EmbeddingNeighborIndex"/>) and what learning reads of it. The faces are in learning
/// sets (<see cref="FaceSetKind"/>): people's faces, cats' and dogs' faces, each with the embeddings of
/// its model and nearest faces found in the set only, so a face is never near a face of another set. Rows
/// are numbered across the sets and appended as faces arrive; a face that goes, or whose embedding
/// changes, leaves its row empty and comes back as a new row. The library opens with the nearest-face
/// lists it stored and searches only what changed since; <see cref="ListsToStore"/> gives the lists that
/// are not stored yet.
/// </summary>
internal sealed class FaceLibrary
{
  public const int K = EmbeddingNeighborIndex.FaceNeighbors;

  /// <summary>Bytes of one stored neighbour: an int32 face ordinal and an int8 similarity times 127.</summary>
  public const int NeighborBytes = 5;

  private readonly Dictionary<string, int> rowOfId = new(StringComparer.Ordinal);
  private readonly Dictionary<long, int> rowOfOrdinal = new();
  private readonly Dictionary<string, HashSet<int>> rowsOfItem = new(StringComparer.Ordinal);

  // Rows whose lists changed since they were last stored, with the change's number, so a store of an
  // older list never clears a newer change.
  private readonly Dictionary<int, long> dirty = new();
  private long changeNumber;

  private FaceLibrary(string embeddingModel)
  {
    EmbeddingModel = embeddingModel;
    Sets = new[]
    {
      new FaceLibrarySet(FaceSetKind.Person, embeddingModel, FaceRecords.EmbeddingBytes),
      new FaceLibrarySet(FaceSetKind.Cat, DetectPetsStageExecutor.EmbeddingModelId, PetSchema.EmbeddingValues),
      new FaceLibrarySet(FaceSetKind.Dog, DetectPetsStageExecutor.EmbeddingModelId, PetSchema.EmbeddingValues),
    };
  }

  /// <summary>The embedding model of people's faces.</summary>
  public string EmbeddingModel { get; }

  /// <summary>The learning sets, by <see cref="FaceSetKind"/>.</summary>
  public IReadOnlyList<FaceLibrarySet> Sets { get; }

  public List<FaceEntry> Rows { get; } = new();

  /// <summary>How many rows have nearest-face lists that are not stored yet.</summary>
  public int DirtyRows => dirty.Count;

  public int RemovedRows { get; private set; }

  public int LiveRows => Rows.Count - RemovedRows;

  public bool TryGetRow(string faceId, out int row) => rowOfId.TryGetValue(faceId, out row);

  public IReadOnlyCollection<int> RowsOf(string minnexItemId) =>
      rowsOfItem.TryGetValue(minnexItemId, out var rows) ? rows : Array.Empty<int>();

  /// <summary>The nearest faces of a row, nearest first, as library rows of the same set.</summary>
  public IEnumerable<(int Row, float Cosine)> NeighborsOf(int row)
  {
    var entry = Rows[row];
    var set = Sets[entry.Set];
    if (entry.SetRow >= set.Index.IndexedCount)
    {
      yield break;
    }

    var list = set.Index.NeighborsOf(entry.SetRow).ToArray();
    foreach (var neighbor in list)
    {
      yield return (set.LibraryRows[neighbor.Row], neighbor.Cosine);
    }
  }

  /// <summary>
  /// Loads every current detected face of an active minnex item with an embedding of its set's model, and
  /// opens the nearest-face lists: stored lists whose faces are all loaded in the set with lists of their
  /// own are taken as they are; the other faces are indexed, and stored lists that name a face that went
  /// or changed are searched again.
  /// </summary>
  public static FaceLibrary Load(SqliteConnection connection, string embeddingModel)
  {
    var library = new FaceLibrary(embeddingModel);
    var changed = new List<int>();
    var snapshots = new (int Count, int Last)[library.Sets.Count][];
    for (var index = 0; index < library.Sets.Count; index++)
    {
      var set = library.Sets[index];
      var loaded = ReadFaces(connection, set, minnexItemIds: null);
      var withLists = new HashSet<long>(loaded.Where(face => face.Neighbors is not null).Select(face => face.Ordinal));
      var restorable = loaded.Where(face => face.Neighbors is not null).ToList();
      var inserted = loaded.Where(face => face.Neighbors is null).ToList();
      var first = library.Rows.Count;
      foreach (var face in restorable.Concat(inserted))
      {
        library.Append(index, face);
      }

      var stale = new System.Collections.Concurrent.ConcurrentBag<int>();
      set.Index.Restore(restorable.Count, row =>
      {
        var stored = restorable[row].Neighbors!;
        var list = new List<EmbeddingNeighbor>(stored.Length / NeighborBytes);
        for (var offset = 0; offset + NeighborBytes <= stored.Length; offset += NeighborBytes)
        {
          var ordinal = BinaryPrimitives.ReadInt32LittleEndian(stored.AsSpan(offset, 4));
          if (!withLists.Contains(ordinal) || !library.rowOfOrdinal.TryGetValue(ordinal, out var neighbor) || library.Rows[neighbor].Set != index)
          {
            stale.Add(row);
            return Array.Empty<EmbeddingNeighbor>();
          }

          // The index orders by exact cosines of the stored rows, as a fresh build does.
          var setRow = library.Rows[neighbor].SetRow;
          list.Add(new EmbeddingNeighbor(setRow, set.Embeddings.Cosine(row, setRow)));
        }

        return list
            .OrderByDescending(neighbor => neighbor.Cosine)
            .ThenBy(neighbor => neighbor.Row)
            .ToArray();
      });
      snapshots[index] = library.Snapshot(set);
      set.Index.Insert();
      var staleRows = stale.Order().ToArray();
      if (staleRows.Length > 0)
      {
        set.Index.SearchAgain(staleRows);
      }

      changed.AddRange(Enumerable.Range(first + restorable.Count, inserted.Count));
      changed.AddRange(staleRows.Select(row => set.LibraryRows[row]));
    }

    library.MarkChanged(snapshots, changed);
    return library;
  }

  /// <summary>
  /// Brings the faces of some minnex items up to date with the database: faces that arrived are
  /// indexed in their set, faces that went are taken out (and every list that named them is searched
  /// again), and a face whose embedding changed is taken out and indexed again. Every row whose list
  /// changed is to be stored again.
  /// </summary>
  public FaceLibraryChanges Reconcile(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var removed = new List<int>();
    var added = new List<(int Set, LoadedFace Face)>();
    for (var index = 0; index < Sets.Count; index++)
    {
      var set = Sets[index];
      foreach (var face in ReadFaces(connection, set, minnexItemIds))
      {
        seen.Add(face.Id);
        if (!rowOfId.TryGetValue(face.Id, out var row))
        {
          added.Add((index, face));
          continue;
        }

        var entry = Rows[row];
        if (entry.Set != index || !set.Embeddings.Row(entry.SetRow).SequenceEqual(face.Embedding))
        {
          removed.Add(row);
          added.Add((index, face));
          continue;
        }

        // A face detected again with the same embedding keeps its row; its values follow the database.
        MoveToItem(row, face.MinnexItemId);
        entry.Px = face.Px;
        entry.Score = face.Score;
        entry.Sharpness = face.Sharpness;
        entry.Yaw = face.Yaw;
        entry.Box = face.Box;
      }
    }

    // A photo merged into one of these may still hold faces here under its own id: a face that moved was seen above
    // and follows its photo; the others went with the merge.
    foreach (var minnexItemId in minnexItemIds.Concat(MergedInto(connection, minnexItemIds)))
    {
      foreach (var row in RowsOf(minnexItemId).ToArray())
      {
        if (!seen.Contains(Rows[row].Id))
        {
          removed.Add(row);
        }
      }
    }

    var snapshots = Sets.Select(Snapshot).ToArray();
    removed = removed.Distinct().ToList();
    foreach (var row in removed)
    {
      Forget(row);
    }

    for (var index = 0; index < Sets.Count; index++)
    {
      var rows = removed.Where(row => Rows[row].Set == index).Select(row => Rows[row].SetRow).ToArray();
      if (rows.Length > 0)
      {
        Sets[index].Index.Remove(rows);
      }
    }

    var first = Rows.Count;
    foreach (var (set, face) in added)
    {
      Append(set, face);
    }

    foreach (var set in Sets)
    {
      set.Index.Insert();
    }

    var changed = MarkChanged(snapshots, Enumerable.Range(first, added.Count));
    return new FaceLibraryChanges(added.Count, removed.Count, changed);
  }

  /// <summary>
  /// The lists to store: every row whose list changed since it was last stored, with its stored form and the
  /// embedding model of its set.
  /// </summary>
  public IReadOnlyList<(int Row, long Change, long Ordinal, byte[] List, string Model)> ListsToStore() =>
      dirty.Select(entry => (entry.Key, entry.Value, Rows[entry.Key].Ordinal, StoredList(entry.Key), Sets[Rows[entry.Key].Set].Model)).ToList();

  /// <summary>Marks lists as stored, unless they changed again after <see cref="ListsToStore"/> read them.</summary>
  public void Stored(IEnumerable<(int Row, long Change)> lists)
  {
    foreach (var (row, change) in lists)
    {
      if (dirty.TryGetValue(row, out var current) && current == change)
      {
        dirty.Remove(row);
      }
    }
  }

  /// <summary>The stored form of a row's list: the neighbours' ordinals and their similarities as int8 × 127.</summary>
  public byte[] StoredList(int row)
  {
    var list = NeighborsOf(row).ToArray();
    var blob = new byte[list.Length * NeighborBytes];
    for (var index = 0; index < list.Length; index++)
    {
      BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(index * NeighborBytes, 4), checked((int)Rows[list[index].Row].Ordinal));
      blob[(index * NeighborBytes) + 4] = unchecked((byte)Quantize(list[index].Cosine));
    }

    return blob;
  }

  /// <summary>A similarity as learning reads it: times 127, rounded half to even, within ±127.</summary>
  public static sbyte Quantize(float cosine) =>
      (sbyte)Math.Clamp(Math.Round(cosine * 127f, MidpointRounding.ToEven), -127, 127);

  private void Append(int setIndex, LoadedFace face)
  {
    var set = Sets[setIndex];
    var row = Rows.Count;
    var setRow = set.Embeddings.Add(face.Embedding);
    set.LibraryRows.Add(row);
    var entry = new FaceEntry(face.Id, face.Ordinal, face.MinnexItemId)
    {
      Set = setIndex,
      SetRow = setRow,
      Px = face.Px,
      Score = face.Score,
      Sharpness = face.Sharpness,
      Yaw = face.Yaw,
      Box = face.Box,
    };
    Rows.Add(entry);
    rowOfId[face.Id] = row;
    rowOfOrdinal[face.Ordinal] = row;
    ItemRows(face.MinnexItemId).Add(row);
  }

  private void Forget(int row)
  {
    var entry = Rows[row];
    entry.Removed = true;
    RemovedRows++;
    rowOfId.Remove(entry.Id);
    rowOfOrdinal.Remove(entry.Ordinal);
    if (rowsOfItem.TryGetValue(entry.MinnexItemId, out var rows))
    {
      rows.Remove(row);
      if (rows.Count == 0)
      {
        rowsOfItem.Remove(entry.MinnexItemId);
      }
    }

    dirty.Remove(row);
  }

  private void MoveToItem(int row, string minnexItemId)
  {
    var entry = Rows[row];
    if (entry.MinnexItemId == minnexItemId)
    {
      return;
    }

    if (rowsOfItem.TryGetValue(entry.MinnexItemId, out var rows))
    {
      rows.Remove(row);
      if (rows.Count == 0)
      {
        rowsOfItem.Remove(entry.MinnexItemId);
      }
    }

    entry.MinnexItemId = minnexItemId;
    ItemRows(minnexItemId).Add(row);
  }

  private HashSet<int> ItemRows(string minnexItemId)
  {
    if (!rowsOfItem.TryGetValue(minnexItemId, out var rows))
    {
      rows = new HashSet<int>();
      rowsOfItem[minnexItemId] = rows;
    }

    return rows;
  }

  /// <summary>Each indexed row's list length and last neighbour in a set: a list that changed has another one.</summary>
  private (int Count, int Last)[] Snapshot(FaceLibrarySet set)
  {
    var snapshot = new (int Count, int Last)[set.Index.IndexedCount];
    for (var row = 0; row < snapshot.Length; row++)
    {
      var list = set.Index.NeighborsOf(row);
      snapshot[row] = (list.Length, list.Length == 0 ? -1 : list[^1].Row);
    }

    return snapshot;
  }

  private IReadOnlyCollection<int> MarkChanged((int Count, int Last)[][] before, IEnumerable<int> alsoChanged)
  {
    var changed = new HashSet<int>(alsoChanged.Where(row => !Rows[row].Removed));
    for (var index = 0; index < Sets.Count; index++)
    {
      var set = Sets[index];
      for (var setRow = 0; setRow < before[index].Length; setRow++)
      {
        var row = set.LibraryRows[setRow];
        if (Rows[row].Removed)
        {
          continue;
        }

        var list = set.Index.NeighborsOf(setRow);
        if (list.Length != before[index][setRow].Count || (list.Length > 0 && list[^1].Row != before[index][setRow].Last))
        {
          changed.Add(row);
        }
      }
    }

    changeNumber++;
    foreach (var row in changed)
    {
      dirty[row] = changeNumber;
    }

    return changed;
  }

  /// <summary>A current detected face with its embedding and, when stored for the model, its nearest-face list.</summary>
  private sealed record LoadedFace(long Ordinal, string Id, string MinnexItemId, int Px, float Score, float Sharpness, float Yaw, float[] Box, sbyte[] Embedding, byte[]? Neighbors);

  /// <summary>The ids of the photos that were merged into any of <paramref name="minnexItemIds"/>.</summary>
  private static List<string> MergedInto(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var merged = new List<string>();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id;";
    var id = command.Parameters.Add("$id", SqliteType.Text);
    foreach (var minnexItemId in minnexItemIds)
    {
      id.Value = minnexItemId;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        merged.Add(reader.GetString(0));
      }
    }

    return merged;
  }

  /// <summary>
  /// The current detected faces of one set of active minnex items (all of them, or those of the given minnex
  /// items and their aliases), with the minnex item each is in now, by face ordinal.
  /// </summary>
  /// <remarks>
  /// The whole library is read in face order, with the minnex item each face is in resolved from the
  /// active minnex items and their aliases held in memory: looking every face's minnex item up in the
  /// database costs a random index read per face. Some minnex items are read from their own faces
  /// and those of their aliases, through the minnex item index of the faces.
  /// </remarks>
  private static List<LoadedFace> ReadFaces(SqliteConnection connection, FaceLibrarySet set, IReadOnlyCollection<string>? minnexItemIds)
  {
    using var command = connection.CreateCommand();
    HashSet<string>? active = null;
    Dictionary<string, string>? aliases = null;
    const string Columns = """
        f.ordinal, f.id, f.px, f.pixel_scale, f.score, COALESCE(f.sharpness, 0), COALESCE(f.yaw, 0), f.box_x, f.box_y, f.box_w, f.box_h,
        e.vector, CASE WHEN n.model = $model THEN n.neighbors END
        """;
    const string OfSet = "f.kind = $kind AND f.species IS $species";
    if (minnexItemIds is null)
    {
      active = new HashSet<string>(StringComparer.Ordinal);
      command.CommandText = "SELECT id FROM minnex_items WHERE state = 'active';";
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          active.Add(reader.GetString(0));
        }
      }

      aliases = new Dictionary<string, string>(StringComparer.Ordinal);
      command.CommandText = "SELECT alias_id, minnex_item_id FROM minnex_item_aliases;";
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          aliases[reader.GetString(0)] = reader.GetString(1);
        }
      }

      command.CommandText = $"""
          SELECT {Columns}, f.minnex_item_id
          FROM faces AS f
          JOIN face_embeddings AS e ON e.face_ordinal = f.ordinal AND e.model = $model
          LEFT JOIN face_neighbors AS n ON n.face_ordinal = f.ordinal
          WHERE f.detection_source = 'auto' AND f.state = 'current' AND {OfSet}
          ORDER BY f.ordinal;
          """;
    }
    else
    {
      // CROSS JOIN keeps the join order: from the wanted minnex items through the indexes, never a scan.
      command.CommandText = $"""
          WITH wanted(id) AS (SELECT DISTINCT value FROM json_each($items)),
               sources(source, item) AS (
                   SELECT w.id, w.id FROM wanted AS w
                   UNION ALL
                   SELECT a.alias_id, a.minnex_item_id FROM wanted AS w CROSS JOIN minnex_item_aliases AS a WHERE a.minnex_item_id = w.id)
          SELECT {Columns}, s.item
          FROM sources AS s
          CROSS JOIN minnex_items AS item
          CROSS JOIN faces AS f
          CROSS JOIN face_embeddings AS e
          LEFT JOIN face_neighbors AS n ON n.face_ordinal = f.ordinal
          WHERE item.id = s.item AND item.state = 'active'
            AND f.minnex_item_id = s.source AND f.detection_source = 'auto' AND f.state = 'current' AND {OfSet}
            AND e.face_ordinal = f.ordinal AND e.model = $model;
          """;
      command.Parameters.AddWithValue("$items", System.Text.Json.JsonSerializer.Serialize(minnexItemIds));
    }

    command.Parameters.AddWithValue("$model", set.Model);
    command.Parameters.AddWithValue("$kind", set.Kind == FaceSetKind.Person ? FaceSchema.KindPerson : FaceSchema.KindAnimal);
    command.Parameters.AddWithValue("$species", (object?)FaceSets.SpeciesOf(set.Kind) ?? DBNull.Value);
    var faces = new List<LoadedFace>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var ordinal = reader.GetInt64(0);
        var item = reader.GetString(13);
        if (active is not null)
        {
          item = aliases!.GetValueOrDefault(item) ?? item;
          if (!active.Contains(item))
          {
            continue;
          }
        }

        var vector = (byte[])reader.GetValue(11);
        if (vector.Length != set.Embeddings.Dimensions)
        {
          continue;
        }

        var embedding = new sbyte[vector.Length];
        Buffer.BlockCopy(vector, 0, embedding, 0, vector.Length);
        var scale = reader.IsDBNull(3) ? 1.0 : reader.GetDouble(3);
        faces.Add(new LoadedFace(
            ordinal,
            reader.GetString(1),
            item,
            (int)Math.Round(reader.GetInt32(2) / scale, MidpointRounding.ToEven),
            (float)reader.GetDouble(4),
            reader.GetInt32(5),
            (float)reader.GetDouble(6),
            new[] { (float)reader.GetDouble(7), (float)reader.GetDouble(8), (float)reader.GetDouble(9), (float)reader.GetDouble(10) },
            embedding,
            reader.IsDBNull(12) ? null : (byte[])reader.GetValue(12)));
      }
    }

    if (minnexItemIds is not null)
    {
      // In face order, each face once.
      faces.Sort((a, b) => a.Ordinal.CompareTo(b.Ordinal));
      faces = faces.Where((face, index) => index == 0 || faces[index - 1].Ordinal != face.Ordinal).ToList();
    }

    return faces;
  }

  public override string ToString() =>
      string.Create(CultureInfo.InvariantCulture, $"{LiveRows} faces, {RemovedRows} removed rows, {dirty.Count} lists to store");
}
