// The facet index of a library: its dimensions with, per node, the minnex items that hold the node
// as a leaf; the set of minnex items in the index; and the per-item columns the library query orders
// and folds by (the capture sort key with an order among equal keys, the stack and the cover
// score). Everything is keyed by the dense ordinal of a minnex item. Providers change the index in
// batches under an exclusive lock; queries read it under a shared lock, so a query sees a batch
// whole or not at all. The capture order of all items is one sorted array, rebuilt when a query
// first needs it after a change: by a merge when few items moved, by a full sort otherwise.

namespace Minnex.Photos.Sidecar;

/// <summary>The dimensions, value sets and ordering columns of the minnex items of one library.</summary>
internal sealed class FacetIndex
{
  /// <summary>Ordinals stay below this limit, so every per-item column fits in one array.</summary>
  public const int OrdinalLimit = 1 << 30;

  /// <summary>Below this many changed items, sets lose items one ordinal at a time instead of in one pass.</summary>
  private const int PointRemovalLimit = 16;

  private readonly ReaderWriterLockSlim gate = new(LockRecursionPolicy.NoRecursion);
  private readonly List<FacetDimension> dimensions = new();
  private readonly Dictionary<string, FacetDimension> dimensionsByKey = new(StringComparer.Ordinal);
  private readonly Dictionary<string, long> treeStamps = new(StringComparer.Ordinal);
  private readonly OrdinalBitmap items = new();
  private readonly object orderGate = new();
  private readonly HashSet<int> orderChanged = new();
  private readonly FileSortColumn?[] fileSorts = new FileSortColumn?[FileSorts.Count];
  private int loadedFileSortCount;
  private long version;
  private int ordinalSpan;
  private long[] sortKeys = Array.Empty<long>();
  private ulong[] idOrders = Array.Empty<ulong>();
  private int[] stackIds = Array.Empty<int>();
  private float[] coverScores = Array.Empty<float>();
  private int[][] levelStacks = NewLevelColumns<int>(0);
  private float[][] levelCovers = NewLevelColumns<float>(0);
  private readonly int[] maxLevelStack = new int[StackLevelCells.Count];
  private long[] chunkStamps = Array.Empty<long>();
  private int[] ascending = Array.Empty<int>();
  private long[] ascendingKeys = Array.Empty<long>();
  private int[] ascendingStacks = Array.Empty<int>();
  private int[] ranks = Array.Empty<int>();
  private int maxStackId;
  private int datedCount;
  private volatile bool orderStale = true;
  private bool orderRebuildAll = true;
  private long orderChangeCount;

  public FacetIndex()
      : this(Guid.NewGuid().ToString("N"))
  {
  }

  internal FacetIndex(string lineage)
  {
    Lineage = lineage;
  }

  /// <summary>Identifies this index and every saved snapshot of it, so a snapshot is only ever extended by the index it came from.</summary>
  public string Lineage { get; }

  /// <summary>Raised by every applied batch. A result computed at one version is stale at the next.</summary>
  public long Version => Interlocked.Read(ref version);

  /// <summary>The index version the store last saved, or 0.</summary>
  public long SavedVersion { get; internal set; }

  /// <summary>A mark the host keeps with the index, for example the position of the change log the index is current with.</summary>
  public string? SourceMark { get; set; }

  public int ItemCount
  {
    get
    {
      using var read = EnterRead();
      return items.Cardinality;
    }
  }

  public IReadOnlyList<FacetDimensionDefinition> Dimensions
  {
    get
    {
      using var read = EnterRead();
      return dimensions.Select(dimension => dimension.Definition).ToArray();
    }
  }

  /// <summary>The number of dense words a query's working sets need.</summary>
  internal int WordCount => DenseOrdinalSet.WordCountFor(ordinalSpan);

  internal IReadOnlyList<FacetDimension> DimensionList => dimensions;

  internal OrdinalBitmap Items => items;

  internal long[] SortKeys => sortKeys;

  internal ulong[] IdOrders => idOrders;

  internal int[] StackIds => stackIds;

  internal float[] CoverScores => coverScores;

  internal long[] ChunkStamps => chunkStamps;

  internal int OrdinalSpan => ordinalSpan;

  /// <summary>The largest stack id any minnex item has had, so a query can map stacks to tiles in an array.</summary>
  internal int MaxStackId => maxStackId;

  /// <summary>The level columns above bursts, index 0 the moment level (see <see cref="StackLevelCells"/>).</summary>
  internal int[][] LevelStacks => levelStacks;

  internal float[][] LevelCovers => levelCovers;

  /// <summary>The stack of each minnex item at a level: the burst stacks, or a level above them.</summary>
  internal int[] StackIdsAt(StackLevel level) => level == StackLevel.Bursts ? stackIds : levelStacks[StackLevelCells.IndexOf(level)];

  /// <summary>The cover score of each minnex item at a level.</summary>
  internal float[] CoverScoresAt(StackLevel level) => level == StackLevel.Bursts ? coverScores : levelCovers[StackLevelCells.IndexOf(level)];

  /// <summary>The largest stack id any minnex item has had at a level.</summary>
  internal int MaxStackIdAt(StackLevel level) => level == StackLevel.Bursts ? maxStackId : maxLevelStack[StackLevelCells.IndexOf(level)];

  /// <summary>Whether the capture order is current, so the next grid query needs no sort.</summary>
  internal bool CaptureOrderIsCurrent => !orderStale;

  public FacetDimensionDefinition? FindDimension(string key)
  {
    using var read = EnterRead();
    return dimensionsByKey.TryGetValue(key, out var dimension) ? dimension.Definition : null;
  }

  public FacetNodeInfo? FindNode(string dimension, string nodeId)
  {
    using var read = EnterRead();
    if (!dimensionsByKey.TryGetValue(dimension, out var found) || !found.TryGetHandle(nodeId, out var handle) || handle == 0)
    {
      return null;
    }

    return found.Describe(found.Nodes[handle]);
  }

  /// <summary>The children of a node in the tree's natural order; the top level when <paramref name="parentId"/> is null.</summary>
  public IReadOnlyList<FacetNodeInfo> Children(string dimension, string? parentId = null)
  {
    using var read = EnterRead();
    if (!dimensionsByKey.TryGetValue(dimension, out var found))
    {
      return Array.Empty<FacetNodeInfo>();
    }

    var handle = 0;
    if (parentId is not null && !found.TryGetHandle(parentId, out handle))
    {
      return Array.Empty<FacetNodeInfo>();
    }

    return found.Nodes[handle].Children.Select(child => found.Describe(found.Nodes[child])).ToArray();
  }

  /// <summary>The nodes from the top level down to <paramref name="nodeId"/>, for chips and drill paths.</summary>
  public IReadOnlyList<FacetNodeInfo> PathTo(string dimension, string nodeId)
  {
    using var read = EnterRead();
    if (!dimensionsByKey.TryGetValue(dimension, out var found) || !found.TryGetHandle(nodeId, out var handle) || handle == 0)
    {
      return Array.Empty<FacetNodeInfo>();
    }

    var path = new List<FacetNodeInfo>();
    for (var current = handle; current > 0; current = found.Nodes[current].Parent)
    {
      path.Add(found.Describe(found.Nodes[current]));
    }

    path.Reverse();
    return path;
  }

  public IReadOnlyList<string> DefaultExclusions(string dimension)
  {
    using var read = EnterRead();
    return dimensionsByKey.TryGetValue(dimension, out var found)
        ? found.DefaultExclusions.Select(handle => found.Nodes[handle].Id).ToArray()
        : Array.Empty<string>();
  }

  public bool ContainsItem(int ordinal)
  {
    using var read = EnterRead();
    return items.Contains(ordinal);
  }

  /// <summary>The value ids a minnex item holds in a dimension, in tree order.</summary>
  public IReadOnlyList<string> LeavesOf(int ordinal, string dimension)
  {
    using var read = EnterRead();
    if (!dimensionsByKey.TryGetValue(dimension, out var found))
    {
      return Array.Empty<string>();
    }

    var leaves = new List<string>();
    foreach (var handle in found.SubtreeHandles(0))
    {
      if (handle != 0 && found.Nodes[handle].Members.Contains(ordinal))
      {
        leaves.Add(found.Nodes[handle].Id);
      }
    }

    return leaves;
  }

  /// <summary>
  /// Splits <paramref name="ordinals"/> by a node: how many of them each child of the node holds (with the nodes below it;
  /// a child that holds none is left out), and the ordinals in neither the node nor below it, in their order. One pass over
  /// the ordinals and one count per child; nothing outside the ordinals is read.
  /// </summary>
  public (IReadOnlyList<(FacetNodeInfo Node, int Count)> Children, IReadOnlyList<int> Outside) SplitBy(string dimension, string nodeId, IReadOnlyList<int> ordinals)
  {
    ArgumentNullException.ThrowIfNull(ordinals);
    using var read = EnterRead();
    if (!dimensionsByKey.TryGetValue(dimension, out var found) || !found.TryGetHandle(nodeId, out var handle) || handle == 0)
    {
      return ([], ordinals);
    }

    var under = found.Subtree(handle);
    if (under.IsEmpty)
    {
      return ([], ordinals);
    }

    var outside = new List<int>(ordinals.Count);
    var inside = new List<int>();
    foreach (var ordinal in ordinals)
    {
      (under.Contains(ordinal) ? inside : outside).Add(ordinal);
    }

    if (inside.Count == 0)
    {
      return ([], ordinals);
    }

    var held = OrdinalBitmap.FromUnsorted(inside);
    var children = new List<(FacetNodeInfo Node, int Count)>();
    foreach (var child in found.Nodes[handle].Children)
    {
      var count = OrdinalBitmap.AndCardinality(found.Subtree(child), held);
      if (count > 0)
      {
        children.Add((found.Describe(found.Nodes[child]), count));
      }
    }

    return (children, outside);
  }

  /// <summary>The members of <paramref name="set"/> that are neither in a node nor below it.</summary>
  public OrdinalBitmap Without(string dimension, string nodeId, OrdinalBitmap set)
  {
    ArgumentNullException.ThrowIfNull(set);
    using var read = EnterRead();
    return dimensionsByKey.TryGetValue(dimension, out var found) && found.TryGetHandle(nodeId, out var handle) && handle != 0
        ? OrdinalBitmap.AndNot(set, found.Subtree(handle))
        : set;
  }

  public FacetValueState StateOf(string dimension, string nodeId, FacetSelection selection)
  {
    using var read = EnterRead();
    return dimensionsByKey.TryGetValue(dimension, out var found) ? selection.StateOf(found, nodeId) : FacetValueState.None;
  }

  /// <summary>The selection after a click on a value (see <see cref="FacetSelection.Toggle"/>).</summary>
  public FacetSelection Toggle(string dimension, string nodeId, FacetSelection selection)
  {
    using var read = EnterRead();
    return dimensionsByKey.TryGetValue(dimension, out var found) ? selection.Toggle(found, nodeId) : selection;
  }

  /// <summary>The selection after leaving a value out, or taking it back in (see <see cref="FacetSelection.Exclude"/>).</summary>
  public FacetSelection Exclude(string dimension, string nodeId, FacetSelection selection)
  {
    using var read = EnterRead();
    return dimensionsByKey.TryGetValue(dimension, out var found) ? selection.Exclude(found, nodeId) : selection;
  }

  /// <summary>How much memory the index holds, by part.</summary>
  public FacetIndexMemory MeasureMemory()
  {
    using var read = EnterRead();
    long members = 0;
    long subtrees = 0;
    var nodes = 0;
    foreach (var dimension in dimensions)
    {
      foreach (var node in dimension.Nodes)
      {
        if (node.Removed)
        {
          continue;
        }

        nodes++;
        members += node.Members.ContainerBytes;
        subtrees += node.SubtreeMembers?.ContainerBytes ?? 0;
      }
    }

    var columns = (long)sortKeys.Length * 8 + idOrders.Length * 8L + stackIds.Length * 4L + coverScores.Length * 4L
        + levelStacks.Sum(column => column.Length * 4L) + levelCovers.Sum(column => column.Length * 4L) + items.ContainerBytes;
    var order = ascending.Length * 4L + ascendingKeys.Length * 8L + ascendingStacks.Length * 4L + ranks.Length * 4L;
    foreach (var column in fileSorts)
    {
      if (column is not null)
      {
        order += column.MeasureBytes();
      }
    }

    return new FacetIndexMemory(nodes, members, subtrees, columns, order);
  }

  /// <summary>
  /// Applies a batch: validates all of it first, then changes the index and raises its version
  /// once. Returns what changed, for the change notices of the library; with <paramref name="reportItems"/>,
  /// also which minnex items changed.
  /// </summary>
  public FacetIndexChanges Apply(FacetIndexBatch batch, bool reportItems = false)
  {
    ArgumentNullException.ThrowIfNull(batch);
    if (batch.IsEmpty)
    {
      return new FacetIndexChanges(Version, Array.Empty<string>(), 0, 0, false);
    }

    gate.EnterWriteLock();
    try
    {
      ResolveRemovalsIfPresent(batch);
      var plan = Validate(batch);
      var stamp = version + 1;
      var orderChangesBefore = orderChangeCount;

      // Sources set every value of the items they refresh, most of them as they were: only what differs is a change.
      var changed = new HashSet<string>(StringComparer.Ordinal);
      var changedItems = reportItems ? new HashSet<int>() : null;
      ApplyDefinitions(batch, stamp, changed);
      var created = ApplyNodeUpserts(batch, stamp, changed);
      ApplyNodeRemovals(batch, stamp, changed);
      var added = ApplyAddedItems(batch, stamp);
      changedItems?.UnionWith(added);
      foreach (var (key, leafPlan) in plan.Leaves)
      {
        if (ApplyLeaves(dimensionsByKey[key], leafPlan, created.GetValueOrDefault(key), added, stamp, changedItems))
        {
          changed.Add(key);
        }
      }

      foreach (var (key, nodeIds) in batch.DefaultExclusions)
      {
        var dimension = dimensionsByKey[key];
        var exclusions = nodeIds.Select(id => dimension.Find(id)!.Handle).ToArray();
        if (!exclusions.AsSpan().SequenceEqual(dimension.DefaultExclusions))
        {
          dimension.DefaultExclusions = exclusions;
          dimension.Stamp = stamp;
          changed.Add(key);
        }
      }

      var removed = ApplyRemovedItems(batch, stamp, changed, changedItems);
      ApplyColumns(batch, stamp, changedItems);
      Interlocked.Exchange(ref version, stamp);
      return new FacetIndexChanges(
          stamp,
          dimensions.Select(dimension => dimension.Key).Where(changed.Contains).ToArray(),
          added.Count,
          removed,
          orderChangeCount != orderChangesBefore)
      {
        ChangedItems = changedItems ?? (IReadOnlyCollection<int>)Array.Empty<int>(),
      };
    }
    finally
    {
      gate.ExitWriteLock();
    }
  }

  /// <summary>Whether any minnex item holds a value of the dimension: a dimension is listed once its producer has written one.</summary>
  public bool HasValues(string dimension)
  {
    using var read = EnterRead();
    return dimensionsByKey.TryGetValue(dimension, out var found) && found.Nodes.Any(node => !node.Removed && !node.Members.IsEmpty);
  }

  internal ReadScope EnterRead()
  {
    gate.EnterReadLock();
    return new ReadScope(gate);
  }

  /// <summary>
  /// Builds the member set of every inner node's subtree now, in parallel, so the first counts after
  /// opening a library do not wait for them. Hosts call it in the background after loading.
  /// </summary>
  public void PrepareSubtrees(CancellationToken cancellationToken = default)
  {
    using var read = EnterRead();
    var inner = new List<(FacetDimension Dimension, int Handle)>();
    foreach (var dimension in dimensions)
    {
      foreach (var node in dimension.Nodes)
      {
        if (!node.Removed && node.Children.Count > 0 && node.SubtreeMembers is null)
        {
          inner.Add((dimension, node.Handle));
        }
      }
    }

    BuildSubtrees(inner, cancellationToken);
  }

  /// <summary>Builds the subtree sets of the given nodes, deepest first, each depth in parallel, so no set is built twice. Call it while holding the read lock.</summary>
  internal static void BuildSubtrees(IReadOnlyCollection<(FacetDimension Dimension, int Handle)> nodes, CancellationToken cancellationToken)
  {
    var options = new ParallelOptions { CancellationToken = cancellationToken };
    foreach (var depth in nodes.GroupBy(node => node.Dimension.DepthOf(node.Handle)).OrderByDescending(group => group.Key))
    {
      Parallel.ForEach(depth, options, node => node.Dimension.Subtree(node.Handle));
    }
  }

  /// <summary>Records that everything up to <paramref name="savedVersion"/> is in the store, and forgets removals the store has applied.</summary>
  internal void MarkSaved(long savedVersion)
  {
    gate.EnterWriteLock();
    try
    {
      SavedVersion = Math.Max(SavedVersion, savedVersion);
      foreach (var dimension in dimensions)
      {
        dimension.RemovedNodes.RemoveAll(removed => removed.Stamp <= SavedVersion);
      }
    }
    finally
    {
      gate.ExitWriteLock();
    }
  }

  /// <summary>
  /// The index versions of the last change to a dimension's tree (a node added, changed, moved or
  /// removed) and to its definition or default exclusions; a tree written at these versions is still
  /// the tree.
  /// </summary>
  internal (long Tree, long Definition) StampsOf(string dimension)
  {
    using var read = EnterRead();
    return (treeStamps.GetValueOrDefault(dimension), dimensionsByKey.TryGetValue(dimension, out var found) ? found.Stamp : 0);
  }

  internal FacetDimension? DimensionOf(string key) => dimensionsByKey.TryGetValue(key, out var dimension) ? dimension : null;

  /// <summary>Whether the column for <paramref name="sort"/> has been loaded into this index.</summary>
  internal bool HasFileSort(FileSort sort) => Volatile.Read(ref fileSorts[(int)sort]) is not null;

  /// <summary>All flat attribute sorts currently loaded in this index.</summary>
  internal IReadOnlyList<FileSort> LoadedFileSorts
  {
    get
    {
      if (Volatile.Read(ref loadedFileSortCount) == 0)
      {
        return Array.Empty<FileSort>();
      }

      var loaded = new List<FileSort>();
      for (var slot = 0; slot < fileSorts.Length; slot++)
      {
        if (Volatile.Read(ref fileSorts[slot]) is not null)
        {
          loaded.Add((FileSort)slot);
        }
      }

      return loaded;
    }
  }

  /// <summary>
  /// Loads one flat attribute sort column into the index under the write lock without raising <see cref="Version"/>.
  /// </summary>
  internal void LoadFileSort(FileSort sort, IReadOnlyList<(int Ordinal, FileSortValues Values)> values)
  {
    ArgumentNullException.ThrowIfNull(values);
    gate.EnterWriteLock();
    try
    {
      var slot = (int)sort;
      var column = fileSorts[slot];
      if (column is null)
      {
        column = new FileSortColumn(sort, sortKeys.Length);
        loadedFileSortCount++;
      }

      column.Load(values, items);
      Volatile.Write(ref fileSorts[slot], column);
    }
    finally
    {
      gate.ExitWriteLock();
    }
  }

  /// <summary>The loaded flat attribute sort column for <paramref name="sort"/>. Call while holding the read lock.</summary>
  internal FileSortColumn GetFileSortColumn(FileSort sort) =>
      Volatile.Read(ref fileSorts[(int)sort])
          ?? throw new InvalidOperationException($"File sort column '{sort}' is not loaded in this index.");

  /// <summary>The display order of every minnex item for a loaded flat attribute sort. Call while holding the read lock.</summary>
  internal FileSortOrder EnsureFileSortOrder(FileSort sort, bool reversed = false) =>
      GetFileSortColumn(sort).EnsureOrder(items, idOrders, WordCount, sortKeys.Length, reversed);

  /// <summary>The capture order of every minnex item in the index. Call it while holding the read lock.</summary>
  internal CaptureOrder EnsureCaptureOrder()
  {
    if (!orderStale)
    {
      return new CaptureOrder(ascending, ascendingKeys, ascendingStacks, ranks, datedCount);
    }

    lock (orderGate)
    {
      if (orderStale)
      {
        if (orderRebuildAll || ascending.Length == 0)
        {
          SortAll();
        }
        else
        {
          MergeChanged();
        }

        orderChanged.Clear();
        orderRebuildAll = false;
        orderStale = false;
      }

      return new CaptureOrder(ascending, ascendingKeys, ascendingStacks, ranks, datedCount);
    }
  }

  /// <summary>Compares two minnex items by capture order: key, then the order of their ids, then ordinal.</summary>
  internal int CompareCaptureOrder(int left, int right)
  {
    var byKey = sortKeys[left].CompareTo(sortKeys[right]);
    if (byKey != 0)
    {
      return byKey;
    }

    var byId = idOrders[left].CompareTo(idOrders[right]);
    return byId != 0 ? byId : left.CompareTo(right);
  }

  /// <summary>Replaces the whole state with a loaded snapshot. Used by the snapshot store only, on an empty index.</summary>
  internal void Restore(
      IReadOnlyList<(FacetDimensionDefinition Definition, long Stamp, IReadOnlyList<string> DefaultExclusions)> loadedDimensions,
      IReadOnlyDictionary<string, List<LoadedNode>> loadedNodes,
      OrdinalBitmap loadedItems,
      int span,
      long[] loadedSortKeys,
      ulong[] loadedIdOrders,
      int[] loadedStackIds,
      float[] loadedCoverScores,
      int[][] loadedLevelStacks,
      float[][] loadedLevelCovers,
      long[] loadedChunkStamps,
      long loadedVersion,
      string? sourceMark,
      int[]? captureOrder)
  {
    gate.EnterWriteLock();
    try
    {
      if (dimensions.Count > 0 || !items.IsEmpty)
      {
        throw new InvalidOperationException("A snapshot can only be restored into an empty facet index.");
      }

      foreach (var (definition, stamp, exclusions) in loadedDimensions)
      {
        var dimension = new FacetDimension(definition) { Stamp = stamp };
        dimensions.Add(dimension);
        dimensionsByKey[definition.Key] = dimension;
        var nodes = loadedNodes.TryGetValue(definition.Key, out var list) ? list : new List<LoadedNode>();
        RestoreNodes(dimension, nodes);
        dimension.DefaultExclusions = exclusions
            .Select(id => dimension.Find(id) ?? throw new InvalidOperationException($"The snapshot excludes an unknown node '{id}' of dimension '{definition.Key}'."))
            .Select(node => node.Handle)
            .ToArray();
      }

      items.UnionWith(loadedItems);
      ordinalSpan = span;
      sortKeys = loadedSortKeys;
      idOrders = loadedIdOrders;
      stackIds = loadedStackIds;
      coverScores = loadedCoverScores;
      chunkStamps = loadedChunkStamps;
      version = loadedVersion;
      SavedVersion = loadedVersion;
      SourceMark = sourceMark;
      maxStackId = stackIds.Length == 0 ? 0 : stackIds.Max();
      levelStacks = loadedLevelStacks;
      levelCovers = loadedLevelCovers;
      for (var level = 0; level < StackLevelCells.Count; level++)
      {
        maxLevelStack[level] = levelStacks[level].Length == 0 ? 0 : levelStacks[level].Max();
      }
      ranks = new int[sortKeys.Length];
      orderRebuildAll = true;
      orderStale = true;
      if (captureOrder is not null && TryPublishCaptureOrder(captureOrder))
      {
        orderRebuildAll = false;
        orderStale = false;
      }
    }
    finally
    {
      gate.ExitWriteLock();
    }
  }

  /// <summary>Takes a saved capture order when it holds every minnex item once, in order; otherwise the order is sorted again on first use.</summary>
  private bool TryPublishCaptureOrder(int[] order)
  {
    if (order.Length != items.Cardinality)
    {
      return false;
    }

    var present = DenseOrdinalSet.From(items, WordCount);
    var keys = new long[order.Length];
    var dated = 0;
    for (var i = 0; i < order.Length; i++)
    {
      var ordinal = order[i];
      if (!present.Contains(ordinal) || (i > 0 && CompareCaptureOrder(order[i - 1], ordinal) >= 0))
      {
        return false;
      }

      // Taking each ordinal out of the present set catches an ordinal listed twice.
      present.Remove(ordinal);
      keys[i] = sortKeys[ordinal];
      if (keys[i] != CaptureSortKey.Undated)
      {
        dated++;
      }
    }

    Publish(order, keys, dated);
    return true;
  }

  private static void RestoreNodes(FacetDimension dimension, List<LoadedNode> nodes)
  {
    // Parents come before their children when the nodes are added in depth order; each node keeps
    // its recorded sequence, so siblings with equal order values keep their original order, also
    // against nodes added after the load.
    var depth = new Dictionary<string, int>(StringComparer.Ordinal);
    var byId = nodes.ToDictionary(node => node.Spec.Id, StringComparer.Ordinal);
    int DepthOf(LoadedNode node)
    {
      if (depth.TryGetValue(node.Spec.Id, out var known))
      {
        return known;
      }

      var value = node.Spec.ParentId is null ? 0 : 1 + DepthOf(byId[node.Spec.ParentId]);
      depth[node.Spec.Id] = value;
      return value;
    }

    foreach (var node in nodes.OrderBy(DepthOf).ThenBy(node => node.Sequence))
    {
      dimension.ChangeStamp = node.Stamp;
      var restored = dimension.Upsert(node.Spec, node.Sequence);
      restored.Members = node.Members;
      restored.Stamp = node.Stamp;
    }

    dimension.ChangeStamp = 0;
  }

  /// <summary>
  /// Turns the removals a source asked for if present (<see cref="FacetIndexBatch.RemoveNodeIfPresent"/>) into removals
  /// of the nodes the index holds that the batch does not upsert, and under which nothing would stay: every child goes
  /// too or moves under another node in this batch, and no upsert of the batch puts a node under it.
  /// </summary>
  private void ResolveRemovalsIfPresent(FacetIndexBatch batch)
  {
    foreach (var (key, ids) in batch.NodeRemovalsIfPresent)
    {
      if (!dimensionsByKey.TryGetValue(key, out var dimension))
      {
        continue;
      }

      var upserts = batch.NodeUpserts.TryGetValue(key, out var specs)
          ? specs.ToDictionary(spec => spec.Id, spec => spec.ParentId, StringComparer.Ordinal)
          : new Dictionary<string, string?>(StringComparer.Ordinal);
      var going = ids.Where(id => !upserts.ContainsKey(id) && dimension.TryGetHandle(id, out var handle) && handle != 0).ToHashSet(StringComparer.Ordinal);
      for (var changedSet = true; changedSet;)
      {
        changedSet = false;
        foreach (var id in going.ToArray())
        {
          dimension.TryGetHandle(id, out var handle);
          var keeps = dimension.Nodes[handle].Children.Select(child => dimension.Nodes[child].Id)
              .Any(child => !going.Contains(child) && !(upserts.TryGetValue(child, out var parent) && parent != id))
              || upserts.Values.Any(parent => string.Equals(parent, id, StringComparison.Ordinal));
          if (keeps)
          {
            going.Remove(id);
            changedSet = true;
          }
        }
      }

      foreach (var id in going)
      {
        batch.RemoveNode(key, id);
      }
    }
  }

  private BatchPlan Validate(FacetIndexBatch batch)
  {
    var defined = new HashSet<string>(dimensionsByKey.Keys, StringComparer.Ordinal);
    foreach (var definition in batch.Definitions)
    {
      defined.Add(definition.Key);
    }

    // The tree after the batch's upserts and removals, for the ids the batch touches.
    var simulated = new Dictionary<string, SimulatedTree>(StringComparer.Ordinal);
    SimulatedTree TreeOf(string key)
    {
      if (!defined.Contains(key))
      {
        throw new InvalidOperationException($"The facet index has no dimension '{key}'.");
      }

      if (!simulated.TryGetValue(key, out var tree))
      {
        tree = new SimulatedTree(dimensionsByKey.GetValueOrDefault(key), key);
        simulated[key] = tree;
      }

      return tree;
    }

    foreach (var (key, specs) in batch.NodeUpserts)
    {
      var tree = TreeOf(key);
      for (var position = 0; position < specs.Count; position++)
      {
        tree.Upsert(specs[position], position);
      }
    }

    foreach (var (key, ids) in batch.NodeRemovals)
    {
      var tree = TreeOf(key);
      foreach (var id in ids)
      {
        tree.Remove(id);
      }
    }

    foreach (var tree in simulated.Values)
    {
      tree.RequireRemovalsWithoutChildren();
    }

    foreach (var (key, ids) in batch.DefaultExclusions)
    {
      var tree = TreeOf(key);
      foreach (var id in ids)
      {
        tree.Resolve(id);
      }
    }

    foreach (var ordinal in batch.AddedItems)
    {
      if (ordinal >= OrdinalLimit)
      {
        throw new InvalidOperationException($"Ordinal {ordinal} is beyond the facet index limit of {OrdinalLimit}.");
      }
    }

    var addedItems = batch.AddedItems.Count == 0 ? null : new HashSet<int>(batch.AddedItems);
    bool IsItem(int ordinal) => items.Contains(ordinal) || (addedItems?.Contains(ordinal) ?? false);

    var plan = new BatchPlan();
    foreach (var (key, changes) in batch.Leaves)
    {
      var tree = TreeOf(key);
      var tokens = new int[changes.Ids.Count];
      for (var i = 0; i < tokens.Length; i++)
      {
        tokens[i] = tree.Resolve(changes.Ids[i]);
      }

      foreach (var ordinal in changes.Ordinals)
      {
        if (!IsItem(ordinal))
        {
          throw new InvalidOperationException($"Minnex item ordinal {ordinal} is not in the facet index; add it before giving it values.");
        }
      }

      plan.Leaves[key] = new LeafPlan(changes, tokens);
    }

    foreach (var ordinal in batch.CaptureOrders.Keys.Concat(batch.Stacks.Keys).Concat(batch.LevelStacks.Keys))
    {
      if (!IsItem(ordinal))
      {
        throw new InvalidOperationException($"Minnex item ordinal {ordinal} is not in the facet index; add it before ordering it.");
      }
    }

    return plan;
  }

  /// <summary>Defines new dimensions and changes the definitions that differ; adds those dimensions to <paramref name="changed"/>.</summary>
  private void ApplyDefinitions(FacetIndexBatch batch, long stamp, HashSet<string> changed)
  {
    foreach (var definition in batch.Definitions)
    {
      if (dimensionsByKey.TryGetValue(definition.Key, out var existing))
      {
        if (existing.Definition != definition)
        {
          existing.Definition = definition;
          existing.Root.Label = definition.Label;
          existing.Root.LabelKey = definition.Label.ToLowerInvariant();
          existing.Stamp = stamp;
          changed.Add(definition.Key);
        }

        continue;
      }

      var dimension = new FacetDimension(definition) { Stamp = stamp };
      dimensions.Add(dimension);
      dimensionsByKey[definition.Key] = dimension;
      changed.Add(definition.Key);
    }
  }

  /// <summary>
  /// Applies the node upserts and returns, per dimension, the handle of each upsert by its position in the batch; adds
  /// the dimensions where an upsert added or changed a node to <paramref name="changed"/>.
  /// </summary>
  private Dictionary<string, int[]> ApplyNodeUpserts(FacetIndexBatch batch, long stamp, HashSet<string> changed)
  {
    var created = new Dictionary<string, int[]>(StringComparer.Ordinal);
    foreach (var (key, specs) in batch.NodeUpserts)
    {
      var dimension = dimensionsByKey[key];
      dimension.ChangeStamp = stamp;
      var handles = new int[specs.Count];
      var treeChanged = false;
      for (var i = 0; i < specs.Count; i++)
      {
        var node = dimension.Upsert(specs[i]);
        handles[i] = node.Handle;
        // An upsert that adds or changes a node stamps it; one that changes nothing leaves it.
        treeChanged |= node.Stamp == stamp;
      }

      if (treeChanged)
      {
        treeStamps[key] = stamp;
        changed.Add(key);
      }

      created[key] = handles;
    }

    return created;
  }

  private void ApplyNodeRemovals(FacetIndexBatch batch, long stamp, HashSet<string> changed)
  {
    foreach (var (key, ids) in batch.NodeRemovals)
    {
      var dimension = dimensionsByKey[key];
      dimension.ChangeStamp = stamp;
      if (ids.Count > 0)
      {
        treeStamps[key] = stamp;
        changed.Add(key);
      }

      // Children go before their parents, so every removal meets a node without children.
      var ordered = ids.OrderByDescending(id => dimension.DepthOf(dimension.Find(id)!.Handle)).ToArray();
      foreach (var id in ordered)
      {
        dimension.Remove(id);
      }
    }
  }

  /// <summary>Adds the batch's new items and returns the ordinals that were not items before.</summary>
  private HashSet<int> ApplyAddedItems(FacetIndexBatch batch, long stamp)
  {
    var added = new HashSet<int>();
    foreach (var ordinal in batch.AddedItems)
    {
      if (!items.Contains(ordinal) && added.Add(ordinal))
      {
        EnsureColumns(ordinal + 1);
        items.Add(ordinal);
        sortKeys[ordinal] = CaptureSortKey.Undated;
        idOrders[ordinal] = (ulong)ordinal;
        stackIds[ordinal] = 0;
        coverScores[ordinal] = 0;
        ClearLevels(ordinal);
        ClearFileSortSlots(ordinal);
        chunkStamps[ordinal >> 16] = stamp;
        NoteOrderChange(ordinal);
      }
    }

    return added;
  }

  /// <summary>
  /// Gives the items of the plan their values in the dimension. Returns whether any item's values differ from what it
  /// held, and adds the items whose values differ to <paramref name="changedItems"/> when given.
  /// </summary>
  private bool ApplyLeaves(FacetDimension dimension, LeafPlan plan, int[]? created, HashSet<int> added, long stamp, HashSet<int>? changedItems)
  {
    var changes = plan.Changes;
    var entries = LastEntryPerOrdinal(changes.Ordinals);

    // Items that held values before lose all of them in this dimension first.
    var previous = new List<int>();
    foreach (var entry in entries)
    {
      var ordinal = changes.Ordinals[entry];
      if (!added.Contains(ordinal))
      {
        previous.Add(ordinal);
      }
    }

    // Group the new pairs by node with a counting sort; entries are in ascending ordinal order, so
    // every node's ordinals come out sorted.
    var nodeCount = dimension.Nodes.Count;
    var counts = new int[nodeCount + 1];
    var lastEntry = new int[nodeCount];
    Array.Fill(lastEntry, -1);
    var handles = new int[changes.Ids.Count];
    foreach (var entry in entries)
    {
      var start = entry == 0 ? 0 : changes.Ends[entry - 1];
      for (var i = start; i < changes.Ends[entry]; i++)
      {
        var token = plan.Tokens[i];
        var handle = token >= 0 ? token : created![~token];
        handles[i] = handle;
        if (lastEntry[handle] != entry)
        {
          lastEntry[handle] = entry;
          counts[handle + 1]++;
        }
      }
    }

    for (var h = 0; h < nodeCount; h++)
    {
      counts[h + 1] += counts[h];
    }

    var pairs = new int[counts[nodeCount]];
    var fill = counts.AsSpan(0, nodeCount).ToArray();
    Array.Fill(lastEntry, -1);
    foreach (var entry in entries)
    {
      var ordinal = changes.Ordinals[entry];
      var start = entry == 0 ? 0 : changes.Ends[entry - 1];
      for (var i = start; i < changes.Ends[entry]; i++)
      {
        var handle = handles[i];
        if (lastEntry[handle] != entry)
        {
          lastEntry[handle] = entry;
          pairs[fill[handle]++] = ordinal;
        }
      }
    }

    // Before the items leave their values: how many of its new items each node held already. An item a node did not
    // hold has a new value.
    var valueChanged = false;
    var additions = new OrdinalBitmap?[nodeCount];
    var held = new int[nodeCount];
    for (var handle = 0; handle < nodeCount; handle++)
    {
      var length = counts[handle + 1] - counts[handle];
      if (length == 0)
      {
        continue;
      }

      var addition = OrdinalBitmap.FromSorted(pairs.AsSpan(counts[handle], length));
      var members = dimension.Nodes[handle].Members;
      additions[handle] = addition;
      held[handle] = members.IsEmpty ? 0 : OrdinalBitmap.AndCardinality(members, addition);
      if (held[handle] < length)
      {
        valueChanged = true;
        changedItems?.UnionWith((members.IsEmpty ? addition : OrdinalBitmap.AndNot(addition, members)).ToArray());
      }
    }

    if (previous.Count > 0)
    {
      // A node that held more of the items than it gets back lost a value of an item.
      var left = new int[nodeCount];
      var leavers = changedItems is null ? null : new List<(int Handle, int Ordinal)>();
      RemoveFromDimension(dimension, previous, stamp, left, leavers);
      for (var handle = 0; handle < nodeCount; handle++)
      {
        valueChanged |= left[handle] > held[handle];
      }

      foreach (var (handle, ordinal) in leavers ?? [])
      {
        if (pairs.AsSpan(counts[handle], counts[handle + 1] - counts[handle]).BinarySearch(ordinal) < 0)
        {
          changedItems!.Add(ordinal);
        }
      }
    }

    var ancestorAdds = new Dictionary<int, List<int>>();
    for (var handle = 0; handle < nodeCount; handle++)
    {
      var span = pairs.AsSpan(counts[handle], counts[handle + 1] - counts[handle]);
      if (span.IsEmpty)
      {
        continue;
      }

      var node = dimension.Nodes[handle];
      var addition = additions[handle]!;
      if (node.Members.IsEmpty)
      {
        node.Members = addition;
      }
      else
      {
        node.Members.UnionWith(addition);
      }

      node.Stamp = stamp;
      for (var ancestor = handle; ancestor >= 0; ancestor = dimension.Nodes[ancestor].Parent)
      {
        if (dimension.Nodes[ancestor].SubtreeMembers is null)
        {
          continue;
        }

        if (!ancestorAdds.TryGetValue(ancestor, out var list))
        {
          list = new List<int>();
          ancestorAdds[ancestor] = list;
        }

        foreach (var ordinal in span)
        {
          list.Add(ordinal);
        }
      }
    }

    foreach (var (ancestor, list) in ancestorAdds)
    {
      dimension.Nodes[ancestor].SubtreeMembers!.UnionWith(OrdinalBitmap.FromUnsorted(list));
    }

    return valueChanged;
  }

  /// <summary>The entries to apply: the last entry of each ordinal, in ascending ordinal order.</summary>
  private static int[] LastEntryPerOrdinal(List<int> ordinals)
  {
    var ascendingInput = true;
    for (var i = 1; i < ordinals.Count; i++)
    {
      if (ordinals[i] <= ordinals[i - 1])
      {
        ascendingInput = false;
        break;
      }
    }

    if (ascendingInput)
    {
      return Enumerable.Range(0, ordinals.Count).ToArray();
    }

    var keys = new long[ordinals.Count];
    for (var i = 0; i < keys.Length; i++)
    {
      keys[i] = ((long)ordinals[i] << 32) | (uint)i;
    }

    Array.Sort(keys);
    var result = new List<int>(keys.Length);
    for (var i = 0; i < keys.Length; i++)
    {
      var last = i == keys.Length - 1 || keys[i + 1] >> 32 != keys[i] >> 32;
      if (last)
      {
        result.Add((int)(keys[i] & 0xFFFFFFFF));
      }
    }

    return result.ToArray();
  }

  /// <summary>
  /// Takes items out of every node of a dimension and out of the subtree sets it knows. Returns whether any node held
  /// one. With <paramref name="left"/>, counts by node handle how many of the items each node held; with
  /// <paramref name="leavers"/>, lists each node handle with each of the items it held.
  /// </summary>
  private bool RemoveFromDimension(FacetDimension dimension, List<int> ordinals, long stamp, int[]? left = null, List<(int Handle, int Ordinal)>? leavers = null)
  {
    var any = false;
    if (ordinals.Count <= PointRemovalLimit)
    {
      foreach (var node in dimension.Nodes)
      {
        if (node.Removed)
        {
          continue;
        }

        var changed = false;
        foreach (var ordinal in ordinals)
        {
          if (node.Members.Remove(ordinal))
          {
            changed = true;
            if (left is not null)
            {
              left[node.Handle]++;
            }

            leavers?.Add((node.Handle, ordinal));
          }

          node.SubtreeMembers?.Remove(ordinal);
        }

        if (changed)
        {
          node.Stamp = stamp;
          any = true;
        }
      }

      return any;
    }

    var dense = new DenseOrdinalSet(WordCount);
    foreach (var ordinal in ordinals)
    {
      dense.Add(ordinal);
    }

    foreach (var node in dimension.Nodes)
    {
      if (node.Removed)
      {
        continue;
      }

      if (leavers is not null && !node.Members.IsEmpty && node.Members.AndCardinality(dense.Words) is var held and > 0)
      {
        var heldOrdinals = new int[held];
        node.Members.CopyIntersectionTo(dense.Words, heldOrdinals);
        foreach (var ordinal in heldOrdinals)
        {
          leavers.Add((node.Handle, ordinal));
        }
      }

      var taken = node.Members.IsEmpty ? 0 : node.Members.RemoveAll(dense.Words);
      if (taken > 0)
      {
        node.Stamp = stamp;
        any = true;
        if (left is not null)
        {
          left[node.Handle] += taken;
        }
      }

      node.SubtreeMembers?.RemoveAll(dense.Words);
    }

    return any;
  }

  /// <summary>
  /// Removes the batch's removed items; adds the dimensions that held them to <paramref name="changed"/> and the items
  /// to <paramref name="changedItems"/>, and returns how many items left.
  /// </summary>
  private int ApplyRemovedItems(FacetIndexBatch batch, long stamp, HashSet<string> changed, HashSet<int>? changedItems)
  {
    var removed = batch.RemovedItems.Where(items.Contains).Distinct().ToList();
    if (removed.Count == 0)
    {
      return 0;
    }

    changedItems?.UnionWith(removed);

    foreach (var dimension in dimensions)
    {
      if (RemoveFromDimension(dimension, removed, stamp))
      {
        changed.Add(dimension.Key);
      }
    }

    foreach (var ordinal in removed)
    {
      items.Remove(ordinal);
      sortKeys[ordinal] = CaptureSortKey.Undated;
      idOrders[ordinal] = (ulong)ordinal;
      stackIds[ordinal] = 0;
      coverScores[ordinal] = 0;
      ClearLevels(ordinal);
      ClearFileSortSlots(ordinal);
      chunkStamps[ordinal >> 16] = stamp;
      NoteOrderChange(ordinal);
    }

    return removed.Count;
  }

  /// <summary>Writes the batch's capture orders and stacks; adds the items whose order or stack changed to <paramref name="changedItems"/>.</summary>
  private void ApplyColumns(FacetIndexBatch batch, long stamp, HashSet<int>? changedItems)
  {
    foreach (var (ordinal, (sortKey, idOrder)) in batch.CaptureOrders)
    {
      if (!items.Contains(ordinal) || (sortKeys[ordinal] == sortKey && idOrders[ordinal] == idOrder))
      {
        continue;
      }

      var idChanged = idOrders[ordinal] != idOrder;
      changedItems?.Add(ordinal);
      sortKeys[ordinal] = sortKey;
      idOrders[ordinal] = idOrder;
      chunkStamps[ordinal >> 16] = stamp;
      NoteOrderChange(ordinal);
      if (idChanged && loadedFileSortCount > 0)
      {
        NoteFileSortChange(ordinal);
      }
    }

    if (loadedFileSortCount > 0 && batch.FileSortValues.Count > 0)
    {
      foreach (var column in fileSorts)
      {
        if (column is null)
        {
          continue;
        }

        foreach (var (ordinal, values) in batch.FileSortValues)
        {
          if (items.Contains(ordinal) && column.SetValue(ordinal, values))
          {
            changedItems?.Add(ordinal);
          }
        }
      }
    }

    foreach (var (ordinal, (stackId, coverScore)) in batch.Stacks)
    {
      if (!items.Contains(ordinal) || (stackIds[ordinal] == stackId && coverScores[ordinal].Equals(coverScore)))
      {
        continue;
      }

      changedItems?.Add(ordinal);
      stackIds[ordinal] = stackId;
      coverScores[ordinal] = coverScore;
      maxStackId = Math.Max(maxStackId, stackId);
      chunkStamps[ordinal >> 16] = stamp;

      // A current capture order carries the stack of each place; a stale one takes it when it is rebuilt.
      if (!orderStale)
      {
        ascendingStacks[ranks[ordinal]] = stackId;
      }
    }

    foreach (var (ordinal, cells) in batch.LevelStacks)
    {
      if (!items.Contains(ordinal))
      {
        continue;
      }

      var changed = false;
      for (var level = 0; level < StackLevelCells.Count; level++)
      {
        var stack = cells.Stack(level);
        var cover = cells.Cover(level);
        if (levelStacks[level][ordinal] == stack && levelCovers[level][ordinal].Equals(cover))
        {
          continue;
        }

        levelStacks[level][ordinal] = stack;
        levelCovers[level][ordinal] = cover;
        maxLevelStack[level] = Math.Max(maxLevelStack[level], stack);
        changed = true;
      }

      if (changed)
      {
        chunkStamps[ordinal >> 16] = stamp;
        changedItems?.Add(ordinal);
      }
    }
  }

  private void ClearLevels(int ordinal)
  {
    for (var level = 0; level < StackLevelCells.Count; level++)
    {
      levelStacks[level][ordinal] = 0;
      levelCovers[level][ordinal] = 0;
    }
  }

  private void ClearFileSortSlots(int ordinal)
  {
    if (loadedFileSortCount == 0)
    {
      return;
    }

    foreach (var column in fileSorts)
    {
      column?.ClearSlot(ordinal);
    }
  }

  private void NoteFileSortChange(int ordinal)
  {
    foreach (var column in fileSorts)
    {
      column?.NoteChange(ordinal);
    }
  }

  /// <summary>One column per level above bursts, each of the given length.</summary>
  internal static T[][] NewLevelColumns<T>(int length)
  {
    var columns = new T[StackLevelCells.Count][];
    for (var level = 0; level < columns.Length; level++)
    {
      columns[level] = new T[length];
    }

    return columns;
  }

  private void NoteOrderChange(int ordinal)
  {
    orderStale = true;
    orderChangeCount++;
    if (orderRebuildAll)
    {
      return;
    }

    orderChanged.Add(ordinal);
    if (orderChanged.Count > 65536)
    {
      orderRebuildAll = true;
      orderChanged.Clear();
    }
  }

  private void EnsureColumns(int span)
  {
    if (span > ordinalSpan)
    {
      ordinalSpan = span;
    }

    if (span <= sortKeys.Length)
    {
      return;
    }

    var capacity = Math.Max(OrdinalBitmap.ChunkSize, sortKeys.Length);
    while (capacity < span)
    {
      capacity *= 2;
    }

    var start = sortKeys.Length;
    Array.Resize(ref sortKeys, capacity);
    Array.Resize(ref idOrders, capacity);
    Array.Resize(ref stackIds, capacity);
    Array.Resize(ref coverScores, capacity);
    for (var level = 0; level < StackLevelCells.Count; level++)
    {
      Array.Resize(ref levelStacks[level], capacity);
      Array.Resize(ref levelCovers[level], capacity);
    }
    Array.Resize(ref ranks, capacity);
    Array.Fill(sortKeys, CaptureSortKey.Undated, start, capacity - start);
    Array.Resize(ref chunkStamps, (capacity + OrdinalBitmap.ChunkSize - 1) / OrdinalBitmap.ChunkSize);
    if (loadedFileSortCount > 0)
    {
      foreach (var column in fileSorts)
      {
        column?.Resize(capacity);
      }
    }
  }

  private void SortAll()
  {
    var count = items.Cardinality;
    var ordinals = new int[count];
    items.CopyTo(ordinals);
    var keys = new long[count];
    for (var i = 0; i < count; i++)
    {
      keys[i] = sortKeys[ordinals[i]];
    }

    Array.Sort(keys, ordinals);
    var run = 0;
    while (run < count)
    {
      var end = run + 1;
      while (end < count && keys[end] == keys[run])
      {
        end++;
      }

      if (end - run > 1)
      {
        ordinals.AsSpan(run, end - run).Sort(CompareCaptureOrder);
      }

      run = end;
    }

    var dated = Array.BinarySearch(keys, CaptureSortKey.Undated);
    if (dated >= 0)
    {
      while (dated > 0 && keys[dated - 1] == CaptureSortKey.Undated)
      {
        dated--;
      }
    }
    else
    {
      dated = ~dated;
    }

    Publish(ordinals, keys, dated);
  }

  private void MergeChanged()
  {
    var changed = new DenseOrdinalSet(WordCount);
    foreach (var ordinal in orderChanged)
    {
      changed.Add(ordinal);
    }

    var fresh = orderChanged.Where(items.Contains).ToArray();
    Array.Sort(fresh, CompareCaptureOrder);
    var merged = new int[items.Cardinality];
    var n = 0;
    var f = 0;
    foreach (var ordinal in ascending)
    {
      if (changed.Contains(ordinal))
      {
        continue;
      }

      while (f < fresh.Length && CompareCaptureOrder(fresh[f], ordinal) < 0)
      {
        merged[n++] = fresh[f++];
      }

      merged[n++] = ordinal;
    }

    while (f < fresh.Length)
    {
      merged[n++] = fresh[f++];
    }

    var keys = new long[merged.Length];
    var dated = 0;
    for (var i = 0; i < merged.Length; i++)
    {
      keys[i] = sortKeys[merged[i]];
      if (keys[i] != CaptureSortKey.Undated)
      {
        dated++;
      }
    }

    Publish(merged, keys, dated);
  }

  private void Publish(int[] order, long[] keys, int dated)
  {
    if (ranks.Length < sortKeys.Length)
    {
      ranks = new int[sortKeys.Length];
    }

    var stacks = new int[order.Length];
    for (var i = 0; i < order.Length; i++)
    {
      ranks[order[i]] = i;
      stacks[i] = stackIds[order[i]];
    }

    ascending = order;
    ascendingKeys = keys;
    ascendingStacks = stacks;
    datedCount = dated;
  }

  /// <summary>Holds the read lock until disposed.</summary>
  internal readonly struct ReadScope : IDisposable
  {
    private readonly ReaderWriterLockSlim gate;

    public ReadScope(ReaderWriterLockSlim gate) => this.gate = gate;

    public void Dispose() => gate.ExitReadLock();
  }

  /// <summary>A node read from a snapshot.</summary>
  internal sealed record LoadedNode(FacetNodeSpec Spec, OrdinalBitmap Members, long Stamp, long Sequence);

  private sealed class BatchPlan
  {
    public Dictionary<string, LeafPlan> Leaves { get; } = new(StringComparer.Ordinal);
  }

  /// <summary>The leaf changes of one dimension with each id resolved: a handle (0 or more) or the complement of an upsert position in the batch.</summary>
  private sealed record LeafPlan(FacetIndexBatch.LeafChanges Changes, int[] Tokens);

  /// <summary>The ids a dimension holds once a batch's upserts and removals apply, checked before anything changes.</summary>
  private sealed class SimulatedTree
  {
    private readonly FacetDimension? dimension;
    private readonly string key;
    private readonly Dictionary<string, (string? ParentId, int Position)> upserted = new(StringComparer.Ordinal);
    private readonly HashSet<string> removed = new(StringComparer.Ordinal);

    public SimulatedTree(FacetDimension? dimension, string key)
    {
      this.dimension = dimension;
      this.key = key;
    }

    public void Upsert(FacetNodeSpec spec, int position)
    {
      if (string.Equals(spec.Id, key, StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"The node id '{spec.Id}' is the id of the root of dimension '{key}'.");
      }

      if (spec.ParentId is not null && !Exists(spec.ParentId))
      {
        throw new InvalidOperationException($"Dimension '{key}' has no node '{spec.ParentId}' to hold '{spec.Id}'.");
      }

      upserted[spec.Id] = (spec.ParentId, position);
      for (var current = spec.ParentId; current is not null; current = ParentOf(current))
      {
        if (string.Equals(current, spec.Id, StringComparison.Ordinal))
        {
          throw new InvalidOperationException($"Node '{spec.Id}' of dimension '{key}' cannot move under its own subtree.");
        }
      }
    }

    public void Remove(string id)
    {
      if (!Exists(id) || string.Equals(id, key, StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Dimension '{key}' has no node '{id}' to remove.");
      }

      removed.Add(id);
    }

    public void RequireRemovalsWithoutChildren()
    {
      foreach (var id in removed)
      {
        foreach (var child in ChildrenOf(id))
        {
          if (!removed.Contains(child))
          {
            throw new InvalidOperationException($"Node '{id}' of dimension '{key}' still has values under it.");
          }
        }
      }
    }

    /// <summary>The handle of an existing node, or the complement of the node's upsert position in the batch.</summary>
    public int Resolve(string id)
    {
      if (removed.Contains(id) || string.Equals(id, key, StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Dimension '{key}' has no value '{id}'.");
      }

      if (dimension is not null && dimension.TryGetHandle(id, out var handle))
      {
        return handle;
      }

      if (upserted.TryGetValue(id, out var entry))
      {
        return ~entry.Position;
      }

      throw new InvalidOperationException($"Dimension '{key}' has no value '{id}'.");
    }

    private bool Exists(string id) =>
        !removed.Contains(id) && (upserted.ContainsKey(id) || (dimension is not null && dimension.TryGetHandle(id, out var handle) && handle != 0));

    private string? ParentOf(string id)
    {
      if (upserted.TryGetValue(id, out var entry))
      {
        return entry.ParentId;
      }

      if (dimension is not null && dimension.TryGetHandle(id, out var handle) && handle != 0)
      {
        var parent = dimension.Nodes[handle].Parent;
        return parent > 0 ? dimension.Nodes[parent].Id : null;
      }

      return null;
    }

    private IEnumerable<string> ChildrenOf(string id)
    {
      foreach (var (candidate, entry) in upserted)
      {
        if (string.Equals(entry.ParentId, id, StringComparison.Ordinal))
        {
          yield return candidate;
        }
      }

      if (dimension is not null && dimension.TryGetHandle(id, out var handle))
      {
        foreach (var child in dimension.Nodes[handle].Children)
        {
          var childId = dimension.Nodes[child].Id;
          if (!upserted.TryGetValue(childId, out var entry) || string.Equals(entry.ParentId, id, StringComparison.Ordinal))
          {
            yield return childId;
          }
        }
      }
    }
  }
}

/// <summary>The capture order of all minnex items: ordinals by key, ties by id order, undated items last.</summary>
/// <param name="Ascending">Ordinals in ascending capture order; the first <paramref name="DatedCount"/> are dated.</param>
/// <param name="Keys">The capture sort key of each position of <paramref name="Ascending"/>.</param>
/// <param name="Stacks">The stack id of each position of <paramref name="Ascending"/>, 0 for none.</param>
/// <param name="Ranks">The position of each ordinal in <paramref name="Ascending"/>.</param>
internal readonly record struct CaptureOrder(int[] Ascending, long[] Keys, int[] Stacks, int[] Ranks, int DatedCount);

/// <summary>
/// What one batch changed: the new version, the dimensions whose definitions, trees or values of minnex items changed
/// (a value set again as it was is no change), and the minnex items added and removed.
/// </summary>
/// <param name="OrderChanged">Whether minnex items moved in the capture order: new, removed or re-dated items.</param>
internal sealed record FacetIndexChanges(long Version, IReadOnlyList<string> Dimensions, int ItemsAdded, int ItemsRemoved, bool OrderChanged)
{
  /// <summary>
  /// The minnex items the batch changed, when asked for: added, removed, or with other values, capture order or stack
  /// than before.
  /// </summary>
  public IReadOnlyCollection<int> ChangedItems { get; init; } = Array.Empty<int>();
}

/// <summary>The memory of a facet index, in bytes by part, without object headers.</summary>
internal sealed record FacetIndexMemory(int Nodes, long MemberBytes, long SubtreeBytes, long ColumnBytes, long OrderBytes)
{
  public long TotalBytes => MemberBytes + SubtreeBytes + ColumnBytes + OrderBytes;
}
