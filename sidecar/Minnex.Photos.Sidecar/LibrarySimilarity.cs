using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The stored image embedding of a minnex item's shown revision: int8 values, one per dimension.</summary>
internal sealed record SimilarityEmbedding(string MinnexItemId, string RevisionId, sbyte[] Vector);

/// <summary>
/// The image embeddings of the library, as the image model stage stores them: one per minnex item for
/// the revision it shows, per model. The similarity sweep reads the embeddings of the current model.
/// </summary>
internal interface ISimilarityEmbeddings
{
  /// <summary>The model whose embeddings the library uses now; null while it has none.</summary>
  string? CurrentModel(SqliteConnection connection);

  /// <summary>The revision of each minnex item's embedding of the model, keyed by minnex item id.</summary>
  IReadOnlyDictionary<string, string> Revisions(SqliteConnection connection, string modelId);

  /// <summary>The embeddings of the model of the given minnex items.</summary>
  IReadOnlyList<SimilarityEmbedding> Read(SqliteConnection connection, string modelId, IReadOnlyCollection<string> minnexItemIds);
}

/// <summary>The look-alikes of one minnex item as a similarity pass writes them.</summary>
internal sealed record SimilarRow(string MinnexItemId, string RevisionId, IReadOnlyList<(long Ordinal, float Cosine)> Neighbors, long? Group, ulong Hash);

/// <summary>What one similarity pass found: the lists that changed and the items that have none any more.</summary>
internal sealed record SimilarityPass(long Version, string? ModelId, IReadOnlyList<SimilarRow> Upserts, IReadOnlyList<string> Deletes, IReadOnlySet<string> Indexed);

/// <summary>
/// The similar items of the whole library: an exact nearest-neighbour index over the image embeddings
/// of the current model, kept in memory for the process and brought up to date by each pass, with the
/// 12 nearest minnex items of each and the near-duplicate groups (cosine 0.95 or more). On the first pass
/// the stored lists of unchanged embeddings are taken back instead of computed again; later passes add
/// new and changed embeddings and take out those that went. Only lists that changed are written.
/// </summary>
internal sealed class LibrarySimilarity
{
  private static readonly ConcurrentDictionary<string, LibrarySimilarity> Libraries = new(StringComparer.OrdinalIgnoreCase);

  private readonly object gate = new();
  private readonly List<(string MinnexItemId, string RevisionId, long Ordinal, bool Live)> rows = new();
  private readonly Dictionary<string, int> rowOf = new(StringComparer.Ordinal);
  private readonly Dictionary<string, ulong> written = new(StringComparer.Ordinal);
  private readonly Dictionary<string, long> groups = new(StringComparer.Ordinal);
  private string? model;
  private Int8EmbeddingSet? set;
  private EmbeddingNeighborIndex? index;
  private long version;

  /// <summary>The similarity index of one library database, shared by the passes of every job.</summary>
  public static LibrarySimilarity For(string databasePath) => Libraries.GetOrAdd(Path.GetFullPath(databasePath), _ => new LibrarySimilarity());

  /// <summary>The version of the newest pass; a pass whose version is older writes nothing, the newer one does.</summary>
  public long LatestVersion
  {
    get
    {
      lock (gate)
      {
        return version;
      }
    }
  }

  /// <summary>
  /// Brings the index up to date with the stored embeddings of the current model and returns the
  /// lists and groups that changed since they were written.
  /// </summary>
  public SimilarityPass Refresh(SqliteConnection connection, ISimilarityEmbeddings source, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(source);
    lock (gate)
    {
      var modelId = source.CurrentModel(connection);
      if (modelId is null)
      {
        return new SimilarityPass(++version, null, Array.Empty<SimilarRow>(), Array.Empty<string>(), new HashSet<string>(StringComparer.Ordinal));
      }

      if (modelId != model)
      {
        Reset(modelId);
      }

      var current = ActiveOrdinals(connection, source.Revisions(connection, modelId));
      if (set is null)
      {
        Load(connection, source, modelId, current, cancellationToken);
      }
      else
      {
        Update(connection, source, modelId, current);
      }

      cancellationToken.ThrowIfCancellationRequested();
      return Changes(modelId);
    }
  }

  /// <summary>The near-duplicate group of each given minnex item that is in one, as the newest pass found them.</summary>
  public IReadOnlyDictionary<string, long> GroupsOf(IEnumerable<string> minnexItemIds)
  {
    lock (gate)
    {
      return minnexItemIds.Where(groups.ContainsKey).Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => groups[id], StringComparer.Ordinal);
    }
  }

  /// <summary>Records what a committed pass wrote, so the next pass writes only what changed since.</summary>
  public void MarkWritten(SimilarityPass pass)
  {
    ArgumentNullException.ThrowIfNull(pass);
    lock (gate)
    {
      if (pass.ModelId != model)
      {
        return;
      }

      foreach (var row in pass.Upserts)
      {
        written[row.MinnexItemId] = row.Hash;
      }

      foreach (var deleted in pass.Deletes)
      {
        written.Remove(deleted);
      }
    }
  }

  private void Reset(string modelId)
  {
    model = modelId;
    set = null;
    index = null;
    rows.Clear();
    rowOf.Clear();
    written.Clear();
    groups.Clear();
  }

  /// <summary>The embedded minnex items that exist and are not deleted, with their revision and ordinal.</summary>
  private static Dictionary<string, (string RevisionId, long Ordinal)> ActiveOrdinals(SqliteConnection connection, IReadOnlyDictionary<string, string> revisions)
  {
    var ordinals = new Dictionary<string, (string, long)>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, ordinal FROM minnex_items WHERE state = 'active' AND id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(revisions.Keys));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      ordinals[id] = (revisions[id], reader.GetInt64(1));
    }

    return ordinals;
  }

  /// <summary>
  /// The first pass of the process: every embedding is read; the rows whose stored lists were found
  /// for the same embeddings, among items that all still have them, take those lists back, and the
  /// others are indexed. The result equals a build over all of them.
  /// </summary>
  private void Load(SqliteConnection connection, ISimilarityEmbeddings source, string modelId, Dictionary<string, (string RevisionId, long Ordinal)> current, CancellationToken cancellationToken)
  {
    var stored = SimilarItemsStore.ReadAll(connection, modelId);
    foreach (var (id, row) in stored)
    {
      // Every stored list counts as written; one that is no longer current is written or deleted by this pass.
      written[id] = row.RevisionId == current.GetValueOrDefault(id).RevisionId ? Hash(row.Neighbors, row.Group) : 0;
    }

    var restorable = current.Keys.Where(id => stored.TryGetValue(id, out var row) && row.RevisionId == current[id].RevisionId).OrderBy(id => current[id].Ordinal).ToArray();
    var restorableSet = restorable.ToHashSet(StringComparer.Ordinal);
    var fresh = current.Keys.Where(id => !restorableSet.Contains(id)).OrderBy(id => current[id].Ordinal).ToArray();
    var vectors = source.Read(connection, modelId, current.Keys.ToArray()).ToDictionary(embedding => embedding.MinnexItemId, StringComparer.Ordinal);
    var dimension = vectors.Values.FirstOrDefault()?.Vector.Length ?? 0;
    set = new Int8EmbeddingSet(Math.Max(1, dimension));
    index = new EmbeddingNeighborIndex(set, EmbeddingNeighborIndex.ImageNeighbors);
    foreach (var id in restorable.Concat(fresh))
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (vectors.TryGetValue(id, out var embedding) && Addable(embedding.Vector, dimension))
      {
        rowOf[id] = set.Add(embedding.Vector);
        rows.Add((id, current[id].RevisionId, current[id].Ordinal, true));
      }
    }

    var restoredRows = restorable.Count(rowOf.ContainsKey);
    var rowOfOrdinal = rows.Take(restoredRows).Select((row, position) => (row.Ordinal, position)).ToDictionary(entry => entry.Ordinal, entry => entry.position);
    var complete = Math.Min(EmbeddingNeighborIndex.ImageNeighbors, Math.Max(0, restoredRows - 1));
    var research = new List<int>();
    var lists = new IReadOnlyList<EmbeddingNeighbor>[restoredRows];
    for (var row = 0; row < restoredRows; row++)
    {
      var neighbors = stored[rows[row].MinnexItemId].Neighbors;
      var mapped = neighbors.Where(neighbor => rowOfOrdinal.ContainsKey(neighbor.Ordinal)).Select(neighbor => new EmbeddingNeighbor(rowOfOrdinal[neighbor.Ordinal], neighbor.Cosine)).ToArray();
      lists[row] = mapped;
      if (mapped.Length != neighbors.Count || mapped.Length != complete)
      {
        research.Add(row);
      }
    }

    index.Restore(restoredRows, row => lists[row]);
    if (research.Count > 0)
    {
      index.SearchAgain(research);
    }

    index.Insert();
  }

  /// <summary>A later pass: embeddings that went or changed leave the index, new and changed ones join it.</summary>
  private void Update(SqliteConnection connection, ISimilarityEmbeddings source, string modelId, Dictionary<string, (string RevisionId, long Ordinal)> current)
  {
    var removed = new List<int>();
    foreach (var (id, row) in rowOf.ToArray())
    {
      if (!current.TryGetValue(id, out var now) || now.RevisionId != rows[row].RevisionId)
      {
        removed.Add(row);
        rows[row] = rows[row] with { Live = false };
        rowOf.Remove(id);
      }
    }

    if (removed.Count > 0)
    {
      index!.Remove(removed);
    }

    var added = current.Keys.Where(id => !rowOf.ContainsKey(id)).OrderBy(id => current[id].Ordinal).ToArray();
    if (added.Length == 0)
    {
      return;
    }

    foreach (var embedding in source.Read(connection, modelId, added).OrderBy(embedding => current[embedding.MinnexItemId].Ordinal))
    {
      if (Addable(embedding.Vector, set!.Dimensions))
      {
        rowOf[embedding.MinnexItemId] = set.Add(embedding.Vector);
        rows.Add((embedding.MinnexItemId, current[embedding.MinnexItemId].RevisionId, current[embedding.MinnexItemId].Ordinal, true));
      }
    }

    index!.Insert();
  }

  /// <summary>An embedding the index can hold: the model's dimension, values in -127..127, not all zero.</summary>
  private static bool Addable(sbyte[] vector, int dimension) =>
      vector.Length == dimension && vector.Length > 0 && !vector.Contains(sbyte.MinValue) && vector.Any(value => value != 0);

  /// <summary>
  /// The lists and near-duplicate groups of the live rows that differ from what was written, and the
  /// items with a written list that have no row any more. A group is named by its lowest ordinal.
  /// </summary>
  private SimilarityPass Changes(string modelId)
  {
    var labels = NearDuplicateGroups.Find(index!);
    var groupOrdinal = new Dictionary<int, long>();
    for (var row = 0; row < labels.Length; row++)
    {
      if (labels[row] >= 0 && rows[row].Live)
      {
        groupOrdinal[labels[row]] = groupOrdinal.TryGetValue(labels[row], out var lowest) ? Math.Min(lowest, rows[row].Ordinal) : rows[row].Ordinal;
      }
    }

    var upserts = new List<SimilarRow>();
    groups.Clear();
    foreach (var (id, row) in rowOf)
    {
      var neighbors = index!.NeighborsOf(row).ToArray().Select(neighbor => (rows[neighbor.Row].Ordinal, neighbor.Cosine)).ToArray();
      long? group = labels[row] >= 0 ? groupOrdinal[labels[row]] : null;
      if (group is { } found)
      {
        groups[id] = found;
      }

      var hash = Hash(neighbors, group);
      if (!written.TryGetValue(id, out var known) || known != hash)
      {
        upserts.Add(new SimilarRow(id, rows[row].RevisionId, neighbors, group, hash));
      }
    }

    var deletes = written.Keys.Where(id => !rowOf.ContainsKey(id)).ToArray();
    return new SimilarityPass(++version, modelId, upserts, deletes, rowOf.Keys.ToHashSet(StringComparer.Ordinal));
  }

  /// <summary>A hash of a list and its group, to tell a changed one; 0 is kept for a stale stored list.</summary>
  private static ulong Hash(IReadOnlyList<(long Ordinal, float Cosine)> neighbors, long? group)
  {
    var hash = 14695981039346656037UL;
    void Mix(ulong value)
    {
      hash ^= value;
      hash *= 1099511628211UL;
    }

    foreach (var (ordinal, cosine) in neighbors)
    {
      Mix((ulong)ordinal);
      Mix(BitConverter.SingleToUInt32Bits(cosine));
    }

    Mix(group is { } value ? (ulong)value : ulong.MaxValue);
    return hash == 0 ? 1 : hash;
  }
}
