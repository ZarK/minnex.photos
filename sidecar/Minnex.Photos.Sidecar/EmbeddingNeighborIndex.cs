using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Minnex.Photos.Sidecar;

/// <summary>A neighbour of a row: its row number and its cosine with the row.</summary>
public readonly record struct EmbeddingNeighbor(int Row, float Cosine);

/// <summary>
/// The exact k nearest neighbours by cosine of every row of an <see cref="Int8EmbeddingSet"/>: similar
/// items of images (k = 12) and neighbours of faces (k = 32). The search is brute force and exact to the
/// int8 values. Rows are indexed in steps of 8,192: each step computes every new row against every row
/// before it, once per pair offered to both lists, and the new rows against each other, with SIMD dot
/// products on tiles of four new rows.
/// Workers take blocks of stored rows, which stay in cache while the new rows stream past; a stored row
/// takes a new row into its list when it is nearer than its current last neighbour. A build is the same
/// steps from the first row, so inserting rows gives the lists a build gives.
/// Lists are ordered by cosine, highest first; equal cosines order by the lower row, so the result never
/// depends on how the work was split.
/// </summary>
public sealed class EmbeddingNeighborIndex
{
  public const int ImageNeighbors = 12;
  public const int FaceNeighbors = 32;
  private const int QueryBlockRows = 128;
  private const int RowBlockRows = 64;
  private const int InsertRowBlockRows = 256;
  private const int BuildStepRows = 8192;
  private readonly Int8EmbeddingSet set;
  private readonly ParallelOptions parallelOptions;
  private EmbeddingNeighbor[] lists = Array.Empty<EmbeddingNeighbor>();
  private int[] counts = Array.Empty<int>();
  private bool[] removed = Array.Empty<bool>();

  public EmbeddingNeighborIndex(Int8EmbeddingSet set, int neighbors, int maxDegreeOfParallelism = -1)
  {
    ArgumentNullException.ThrowIfNull(set);
    ArgumentOutOfRangeException.ThrowIfLessThan(neighbors, 1);
    this.set = set;
    K = neighbors;
    parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism };
  }

  public int K { get; }

  /// <summary>Rows <c>0 ..</c> <see cref="IndexedCount"/> - 1 have lists; later rows of the set wait for <see cref="Insert"/>.</summary>
  public int IndexedCount { get; private set; }

  public bool IsRemoved(int row) => row < removed.Length && removed[row];

  /// <summary>The neighbours of <paramref name="row"/>, nearest first; fewer than K when the set is small.</summary>
  public ReadOnlySpan<EmbeddingNeighbor> NeighborsOf(int row)
  {
    if ((uint)row >= (uint)IndexedCount)
    {
      throw new ArgumentOutOfRangeException(nameof(row));
    }

    return lists.AsSpan(row * K, counts[row]);
  }

  /// <summary>
  /// Computes the list of every row the set holds, from scratch. Rows are added in steps as by
  /// <see cref="Insert"/>, so a pair of rows from different steps is computed once and offered to both lists.
  /// </summary>
  public void Build()
  {
    EnsureCapacity(set.Count);
    Array.Clear(counts, 0, set.Count);
    IndexedCount = 0;
    Insert();
  }

  /// <summary>
  /// Adds the rows appended to the set since the last <see cref="Build"/> or <see cref="Insert"/>. The cost
  /// is one dot product per new row and stored row.
  /// </summary>
  public void Insert()
  {
    if (IndexedCount == set.Count)
    {
      return;
    }

    var queries = new QueryBlock(Math.Min(BuildStepRows, set.Count - IndexedCount), set.Stride);
    var workspaces = new ConcurrentBag<InsertWorkspace>();
    for (var start = IndexedCount; start < set.Count; start += BuildStepRows)
    {
      InsertRange(start, Math.Min(set.Count, start + BuildStepRows), queries, workspaces);
    }
  }

  /// <summary>
  /// Indexes rows <paramref name="first"/> .. <paramref name="end"/> - 1 against every row before them and each
  /// other. Workers take blocks of stored rows; a stored row's list belongs to the one worker holding its block,
  /// and each worker keeps its own lists for the new rows until they merge.
  /// </summary>
  private void InsertRange(int first, int end, QueryBlock queries, ConcurrentBag<InsertWorkspace> workspaces)
  {
    EnsureCapacity(end);
    Array.Clear(counts, first, end - first);
    IndexedCount = end;
    var newRows = LiveRows(first, end);
    if (newRows.Length == 0)
    {
      return;
    }

    queries.Load(set, newRows);
    var blocks = (end + InsertRowBlockRows - 1) / InsertRowBlockRows;
    var merge = new object();
    Parallel.For(
            0,
            blocks,
            parallelOptions,
            () => workspaces.TryTake(out var reused) ? reused : new InsertWorkspace(queries.Capacity, K),
            (block, _, workspace) =>
            {
              InsertBlock(queries, first, block * InsertRowBlockRows, Math.Min(end, (block + 1) * InsertRowBlockRows), workspace);
              return workspace;
            },
            workspace =>
            {
              lock (merge)
              {
                for (var query = 0; query < newRows.Length; query++)
                {
                  var row = newRows[query];
                  foreach (var neighbor in workspace.Lists.AsSpan(query * K, workspace.Counts[query]))
                  {
                    Offer(row, neighbor.Row, neighbor.Cosine);
                  }
                }
              }

              Array.Clear(workspace.Counts);
              workspaces.Add(workspace);
            });
  }

  /// <summary>
  /// Opens the index with lists it kept: the first <paramref name="rows"/> rows of the set get the given lists
  /// (at most K each, ordered as the index orders them), and later rows wait for <see cref="Insert"/>. Lists that
  /// name a row whose embedding changed or went since they were kept are searched again with
  /// <see cref="SearchAgain"/>. <paramref name="listOf"/> is called for rows side by side, once per row.
  /// </summary>
  public void Restore(int rows, Func<int, IReadOnlyList<EmbeddingNeighbor>> listOf)
  {
    ArgumentNullException.ThrowIfNull(listOf);
    if (rows < 0 || rows > set.Count)
    {
      throw new ArgumentOutOfRangeException(nameof(rows), "Only rows of the set can be restored.");
    }

    EnsureCapacity(rows);
    Parallel.For(0, rows, parallelOptions, row =>
    {
      var list = listOf(row);
      var count = Math.Min(K, list.Count);
      for (var index = 0; index < count; index++)
      {
        lists[(row * K) + index] = list[index];
      }

      counts[row] = count;
      removed[row] = false;
    });

    IndexedCount = rows;
  }

  /// <summary>Searches the lists of indexed rows again from every indexed row.</summary>
  public void SearchAgain(IReadOnlyCollection<int> rows)
  {
    ArgumentNullException.ThrowIfNull(rows);
    foreach (var row in rows)
    {
      if ((uint)row >= (uint)IndexedCount || removed[row])
      {
        throw new ArgumentOutOfRangeException(nameof(rows), $"Row {row} is not an indexed row.");
      }
    }

    SearchRows(rows.ToArray());
  }

  /// <summary>
  /// Takes rows out of the index (a deleted item, or an item whose embedding changed and was added again as a
  /// new row). Every row that listed one of them is searched again.
  /// </summary>
  public void Remove(IReadOnlyCollection<int> rows)
  {
    ArgumentNullException.ThrowIfNull(rows);
    foreach (var row in rows)
    {
      if ((uint)row >= (uint)IndexedCount)
      {
        throw new ArgumentOutOfRangeException(nameof(rows), $"Row {row} is not indexed.");
      }

      removed[row] = true;
      counts[row] = 0;
    }

    var affected = new List<int>();
    for (var row = 0; row < IndexedCount; row++)
    {
      if (removed[row])
      {
        continue;
      }

      foreach (var neighbor in lists.AsSpan(row * K, counts[row]))
      {
        if (removed[neighbor.Row])
        {
          affected.Add(row);
          break;
        }
      }
    }

    SearchRows(affected.ToArray());
  }

  /// <summary>
  /// The <paramref name="neighbors"/> rows nearest to <paramref name="query"/> among the indexed rows, leaving
  /// out <paramref name="excludeRow"/> (the query's own row, for "more like this").
  /// </summary>
  public EmbeddingNeighbor[] Search(ReadOnlySpan<sbyte> query, int neighbors, int excludeRow = -1)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(neighbors, 1);
    if (query.Length != set.Dimensions)
    {
      throw new ArgumentException($"A query must have {set.Dimensions} values.", nameof(query));
    }

    long squares = 0;
    foreach (var value in query)
    {
      if (value == sbyte.MinValue)
      {
        throw new ArgumentException("Int8 embedding values must lie in -127..127.", nameof(query));
      }

      squares += value * value;
    }

    if (squares == 0)
    {
      throw new ArgumentException("An all-zero embedding has no direction.", nameof(query));
    }

    var queryRow = new sbyte[set.Stride];
    query.CopyTo(queryRow);
    var absolute = new byte[set.Stride];
    Int8Dot.Absolute(queryRow, absolute);
    var queryInverseNorm = (float)(1d / Math.Sqrt(squares));
    var end = IndexedCount;
    var blocks = (end + InsertRowBlockRows - 1) / InsertRowBlockRows;
    var best = new TopList(neighbors);
    var merge = new object();
    Parallel.For(
            0,
            blocks,
            parallelOptions,
            () => new TopList(neighbors),
            (block, _, local) =>
            {
              Span<int> dots = stackalloc int[4];
              var start = block * InsertRowBlockRows;
              var stop = Math.Min(end, start + InsertRowBlockRows);
              var row = start;
              for (; row + 4 <= stop; row += 4)
              {
                Int8Dot.Dot1x4(
                        ref queryRow[0],
                        ref absolute[0],
                        set.Stride,
                        ref set.RowReference(row),
                        ref set.RowReference(row + 1),
                        ref set.RowReference(row + 2),
                        ref set.RowReference(row + 3),
                        dots);
                for (var index = 0; index < 4; index++)
                {
                  OfferSearch(local, row + index, dots[index], queryInverseNorm, excludeRow);
                }
              }

              for (; row < stop; row++)
              {
                OfferSearch(local, row, Int8Dot.Dot(ref queryRow[0], ref set.RowReference(row), set.Stride), queryInverseNorm, excludeRow);
              }

              return local;
            },
            local =>
            {
              lock (merge)
              {
                foreach (var neighbor in local.Items())
                {
                  best.Offer(neighbor.Row, neighbor.Cosine);
                }
              }
            });
    return best.Items().ToArray();
  }

  private void OfferSearch(TopList list, int row, int dot, float queryInverseNorm, int excludeRow)
  {
    if (row != excludeRow && !removed[row])
    {
      list.Offer(row, dot * (queryInverseNorm * set.InverseNorm(row)));
    }
  }

  private int[] LiveRows(int start, int end)
  {
    var rows = new List<int>(end - start);
    for (var row = start; row < end; row++)
    {
      if (!removed[row])
      {
        rows.Add(row);
      }
    }

    return rows.ToArray();
  }

  private void EnsureCapacity(int rows)
  {
    if (counts.Length >= rows)
    {
      return;
    }

    var capacity = Math.Max(rows, counts.Length * 2);
    Array.Resize(ref counts, capacity);
    Array.Resize(ref removed, capacity);
    Array.Resize(ref lists, checked(capacity * K));
  }

  /// <summary>Searches each of <paramref name="queryRows"/> against every indexed row and replaces its list.</summary>
  private void SearchRows(int[] queryRows)
  {
    foreach (var row in queryRows)
    {
      counts[row] = 0;
    }

    var blocks = (queryRows.Length + QueryBlockRows - 1) / QueryBlockRows;
    Parallel.For(
            0,
            blocks,
            parallelOptions,
            () => new QueryBlock(QueryBlockRows, set.Stride),
            (block, _, queries) =>
            {
              var start = block * QueryBlockRows;
              queries.Load(set, queryRows.AsSpan(start, Math.Min(QueryBlockRows, queryRows.Length - start)).ToArray());
              SearchBlock(queries);
              return queries;
            },
            _ => { });
  }

  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  private void SearchBlock(QueryBlock queries)
  {
    var dots = queries.Dots;
    var end = IndexedCount;
    var stride = set.Stride;
    Span<int> tileRows = stackalloc int[4];
    Span<float> tileInverseNorms = stackalloc float[4];
    Span<float> limits = stackalloc float[4];
    for (var rowStart = 0; rowStart < end; rowStart += RowBlockRows)
    {
      var rowEnd = Math.Min(end, rowStart + RowBlockRows);
      for (var tile = 0; tile < queries.Tiles; tile++)
      {
        var active = Math.Min(4, queries.Rows.Length - (tile * 4));
        for (var slot = 0; slot < active; slot++)
        {
          tileRows[slot] = queries.Rows[(tile * 4) + slot];
          tileInverseNorms[slot] = set.InverseNorm(tileRows[slot]);
          limits[slot] = Limit(lists, counts, tileRows[slot]);
        }

        ref var signed = ref queries.Signed[tile * 4 * stride];
        ref var absolutes = ref queries.Absolute[tile * 4 * stride];
        var row = rowStart;
        for (; row + 2 <= rowEnd; row += 2)
        {
          Int8Dot.Dot4x2(ref signed, ref absolutes, stride, ref set.RowReference(row), ref set.RowReference(row + 1), dots);
          var inverse0 = set.InverseNorm(row);
          var inverse1 = set.InverseNorm(row + 1);
          for (var slot = 0; slot < active; slot++)
          {
            // A pair below the query's current last neighbour is refused by one multiply and one compare.
            var cosine0 = dots[2 * slot] * (tileInverseNorms[slot] * inverse0);
            if (cosine0 >= limits[slot])
            {
              limits[slot] = OfferSearch(tileRows[slot], row, cosine0, limits[slot]);
            }

            var cosine1 = dots[(2 * slot) + 1] * (tileInverseNorms[slot] * inverse1);
            if (cosine1 >= limits[slot])
            {
              limits[slot] = OfferSearch(tileRows[slot], row + 1, cosine1, limits[slot]);
            }
          }
        }

        if (row < rowEnd)
        {
          Int8Dot.Dot4x1(ref signed, ref absolutes, stride, ref set.RowReference(row), dots);
          var inverse = set.InverseNorm(row);
          for (var slot = 0; slot < active; slot++)
          {
            var cosine = dots[slot] * (tileInverseNorms[slot] * inverse);
            if (cosine >= limits[slot])
            {
              limits[slot] = OfferSearch(tileRows[slot], row, cosine, limits[slot]);
            }
          }
        }
      }
    }
  }

  /// <summary>Offers a pair that reached the query's limit and returns the query's new limit.</summary>
  private float OfferSearch(int queryRow, int row, float cosine, float limit)
  {
    if (row == queryRow || removed[row])
    {
      return limit;
    }

    Offer(queryRow, row, cosine);
    return Limit(lists, counts, queryRow);
  }

  [MethodImpl(MethodImplOptions.AggressiveOptimization)]
  private void InsertBlock(QueryBlock queries, int first, int rowStart, int rowEnd, InsertWorkspace workspace)
  {
    var stride = set.Stride;
    var dots = workspace.Dots;
    Span<float> tileInverseNorms = stackalloc float[4];
    Span<float> limits = stackalloc float[4];
    for (var tile = 0; tile < queries.Tiles; tile++)
    {
      var active = Math.Min(4, queries.Rows.Length - (tile * 4));
      for (var slot = 0; slot < active; slot++)
      {
        tileInverseNorms[slot] = set.InverseNorm(queries.Rows[(tile * 4) + slot]);
        limits[slot] = Limit(workspace.Lists, workspace.Counts, (tile * 4) + slot);
      }

      ref var signed = ref queries.Signed[tile * 4 * stride];
      ref var absolutes = ref queries.Absolute[tile * 4 * stride];
      var row = rowStart;
      for (; row + 2 <= rowEnd; row += 2)
      {
        Int8Dot.Dot4x2(ref signed, ref absolutes, stride, ref set.RowReference(row), ref set.RowReference(row + 1), dots);
        var inverse0 = set.InverseNorm(row);
        var inverse1 = set.InverseNorm(row + 1);
        var stored0 = row < first ? Limit(lists, counts, row) : float.PositiveInfinity;
        var stored1 = row + 1 < first ? Limit(lists, counts, row + 1) : float.PositiveInfinity;
        for (var slot = 0; slot < active; slot++)
        {
          var query = (tile * 4) + slot;
          var cosine0 = dots[2 * slot] * (tileInverseNorms[slot] * inverse0);
          if (cosine0 >= limits[slot] || cosine0 >= stored0)
          {
            OfferInsert(queries.Rows[query], query, row, first, cosine0, workspace);
            limits[slot] = Limit(workspace.Lists, workspace.Counts, query);
            stored0 = row < first ? Limit(lists, counts, row) : float.PositiveInfinity;
          }

          var cosine1 = dots[(2 * slot) + 1] * (tileInverseNorms[slot] * inverse1);
          if (cosine1 >= limits[slot] || cosine1 >= stored1)
          {
            OfferInsert(queries.Rows[query], query, row + 1, first, cosine1, workspace);
            limits[slot] = Limit(workspace.Lists, workspace.Counts, query);
            stored1 = row + 1 < first ? Limit(lists, counts, row + 1) : float.PositiveInfinity;
          }
        }
      }

      if (row < rowEnd)
      {
        Int8Dot.Dot4x1(ref signed, ref absolutes, stride, ref set.RowReference(row), dots);
        var inverse = set.InverseNorm(row);
        for (var slot = 0; slot < active; slot++)
        {
          var query = (tile * 4) + slot;
          OfferInsert(queries.Rows[query], query, row, first, dots[slot] * (tileInverseNorms[slot] * inverse), workspace);
          limits[slot] = Limit(workspace.Lists, workspace.Counts, query);
        }
      }
    }
  }

  /// <summary>
  /// One new row against one row: the new row's list lives in the worker until the merge; an older row's list
  /// belongs to the one worker that holds its block.
  /// </summary>
  private void OfferInsert(int queryRow, int query, int row, int first, float cosine, InsertWorkspace workspace)
  {
    if (row == queryRow || removed[row])
    {
      return;
    }

    workspace.Offer(query, row, cosine);
    if (row < first)
    {
      Offer(row, queryRow, cosine);
    }
  }

  /// <summary>The cosine a candidate must reach to enter a full list; -∞ while the list has room.</summary>
  private float Limit(EmbeddingNeighbor[] source, int[] sourceCounts, int list) =>
          sourceCounts[list] == K ? source[(list * K) + K - 1].Cosine : float.NegativeInfinity;

  private void Offer(int row, int candidate, float cosine) =>
          TopList.Offer(lists.AsSpan(row * K, K), ref counts[row], candidate, cosine);

  /// <summary>
  /// Query rows copied next to each other, with their absolute values, padded to whole tiles of four. A worker
  /// loads one block after another into the same buffers; the dots of padding slots are never read.
  /// </summary>
  private sealed class QueryBlock
  {
    private readonly int stride;

    public QueryBlock(int capacity, int stride)
    {
      this.stride = stride;
      Capacity = capacity;
      var padded = (capacity + 3) / 4 * 4;
      Signed = new sbyte[padded * stride];
      Absolute = new byte[padded * stride];
    }

    public int Capacity { get; }

    public int[] Rows { get; private set; } = Array.Empty<int>();

    public sbyte[] Signed { get; }

    public byte[] Absolute { get; }

    public int[] Dots { get; } = new int[8];

    public int Tiles => (Rows.Length + 3) / 4;

    public void Load(Int8EmbeddingSet set, int[] rows)
    {
      if (rows.Length * stride > Signed.Length)
      {
        throw new ArgumentException("The block holds fewer rows.", nameof(rows));
      }

      Rows = rows;
      for (var index = 0; index < rows.Length; index++)
      {
        var target = Signed.AsSpan(index * stride, stride);
        set.RowWithPadding(rows[index]).CopyTo(target);
        Int8Dot.Absolute(target, Absolute.AsSpan(index * stride, stride));
      }
    }
  }

  private sealed class InsertWorkspace
  {
    private readonly int neighbors;

    public InsertWorkspace(int queries, int neighbors)
    {
      this.neighbors = neighbors;
      Lists = new EmbeddingNeighbor[queries * neighbors];
      Counts = new int[queries];
    }

    public EmbeddingNeighbor[] Lists { get; }

    public int[] Counts { get; }

    public int[] Dots { get; } = new int[8];

    public void Offer(int query, int candidate, float cosine) =>
            TopList.Offer(Lists.AsSpan(query * neighbors, neighbors), ref Counts[query], candidate, cosine);
  }
}

/// <summary>A list of the best neighbours: cosine highest first, the lower row first on equal cosines.</summary>
internal sealed class TopList
{
  private readonly EmbeddingNeighbor[] items;
  private int count;

  public TopList(int capacity)
  {
    items = new EmbeddingNeighbor[capacity];
  }

  public ReadOnlySpan<EmbeddingNeighbor> Items() => items.AsSpan(0, count);

  public void Offer(int candidate, float cosine) => Offer(items, ref count, candidate, cosine);

  public static void Offer(Span<EmbeddingNeighbor> list, ref int count, int candidate, float cosine)
  {
    int position;
    if (count == list.Length)
    {
      var last = list[^1];
      if (cosine < last.Cosine || (cosine == last.Cosine && candidate > last.Row))
      {
        return;
      }

      position = list.Length - 1;
    }
    else
    {
      position = count;
      count++;
    }

    while (position > 0)
    {
      var previous = list[position - 1];
      if (previous.Cosine > cosine || (previous.Cosine == cosine && previous.Row < candidate))
      {
        break;
      }

      list[position] = previous;
      position--;
    }

    list[position] = new EmbeddingNeighbor(candidate, cosine);
  }
}

/// <summary>
/// Near-duplicate groups: connected components of rows linked through each row's neighbour list at a cosine of
/// 0.95 or more. They keep representatives from showing two near-identical photos.
/// </summary>
public static class NearDuplicateGroups
{
  public const float MinimumCosine = 0.95f;

  /// <summary>
  /// The group of each indexed row, named by its lowest row; -1 for a row with no near-identical neighbour.
  /// </summary>
  public static int[] Find(EmbeddingNeighborIndex index, float minimumCosine = MinimumCosine)
  {
    ArgumentNullException.ThrowIfNull(index);
    var count = index.IndexedCount;
    var parent = new int[count];
    for (var row = 0; row < count; row++)
    {
      parent[row] = row;
    }

    for (var row = 0; row < count; row++)
    {
      if (index.IsRemoved(row))
      {
        continue;
      }

      foreach (var neighbor in index.NeighborsOf(row))
      {
        if (neighbor.Cosine < minimumCosine)
        {
          break;
        }

        var left = Root(parent, row);
        var right = Root(parent, neighbor.Row);
        if (left != right)
        {
          parent[Math.Max(left, right)] = Math.Min(left, right);
        }
      }
    }

    var groups = new int[count];
    var sizes = new int[count];
    for (var row = 0; row < count; row++)
    {
      groups[row] = Root(parent, row);
      sizes[groups[row]]++;
    }

    for (var row = 0; row < count; row++)
    {
      if (sizes[groups[row]] < 2)
      {
        groups[row] = -1;
      }
    }

    return groups;
  }

  private static int Root(int[] parent, int row)
  {
    while (parent[row] != row)
    {
      parent[row] = parent[parent[row]];
      row = parent[row];
    }

    return row;
  }
}
