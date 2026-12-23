// A set of changes to the facet index that is applied at once: dimension definitions, nodes, the
// minnex items in the index, their leaves per dimension and their ordering columns. Providers fill a
// batch and hand it to FacetIndex.Apply, which validates the whole batch before it changes
// anything and raises the index version once.

namespace Minnex.Photos.Sidecar;

/// <summary>Changes to the facet index, applied together by <see cref="FacetIndex.Apply"/>.</summary>
internal sealed class FacetIndexBatch
{
  internal List<FacetDimensionDefinition> Definitions { get; } = new();

  /// <summary>Node upserts per dimension, in the order they were made; a later upsert of the same id replaces an earlier one in place.</summary>
  internal Dictionary<string, List<FacetNodeSpec>> NodeUpserts { get; } = new(StringComparer.Ordinal);

  internal Dictionary<string, HashSet<string>> NodeRemovals { get; } = new(StringComparer.Ordinal);

  /// <summary>Nodes to remove when the index holds them and nothing left would stay under them (<see cref="RemoveNodeIfPresent"/>).</summary>
  internal Dictionary<string, HashSet<string>> NodeRemovalsIfPresent { get; } = new(StringComparer.Ordinal);

  internal Dictionary<string, string[]> DefaultExclusions { get; } = new(StringComparer.Ordinal);

  internal List<int> AddedItems { get; } = new();

  internal List<int> RemovedItems { get; } = new();

  internal Dictionary<string, LeafChanges> Leaves { get; } = new(StringComparer.Ordinal);

  internal Dictionary<int, (long SortKey, ulong IdOrder)> CaptureOrders { get; } = new();

  internal Dictionary<int, FileSortValues> FileSortValues { get; } = new();

  internal Dictionary<int, (int StackId, float CoverScore)> Stacks { get; } = new();

  /// <summary>The stacks of minnex items at the levels above bursts, with their cover scores there.</summary>
  internal Dictionary<int, StackLevelCells> LevelStacks { get; } = new();

  private readonly Dictionary<string, Dictionary<string, int>> upsertPositions = new(StringComparer.Ordinal);

  public bool IsEmpty =>
      Definitions.Count == 0 && NodeUpserts.Count == 0 && NodeRemovals.Count == 0 && NodeRemovalsIfPresent.Count == 0 && DefaultExclusions.Count == 0
      && AddedItems.Count == 0 && RemovedItems.Count == 0 && Leaves.Count == 0 && CaptureOrders.Count == 0 && FileSortValues.Count == 0 && Stacks.Count == 0 && LevelStacks.Count == 0;

  /// <summary>Adds a dimension, or changes the definition of an existing one. New dimensions keep the order they were defined in.</summary>
  public void DefineDimension(FacetDimensionDefinition definition)
  {
    ArgumentNullException.ThrowIfNull(definition);
    ArgumentException.ThrowIfNullOrWhiteSpace(definition.Key);
    Definitions.Add(definition);
  }

  /// <summary>Adds a node or changes it. A parent must exist in the index or be upserted earlier in the batch.</summary>
  public void UpsertNode(string dimension, FacetNodeSpec node)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(dimension);
    ArgumentNullException.ThrowIfNull(node);
    ArgumentException.ThrowIfNullOrWhiteSpace(node.Id);
    if (!NodeUpserts.TryGetValue(dimension, out var list))
    {
      list = new List<FacetNodeSpec>();
      NodeUpserts[dimension] = list;
      upsertPositions[dimension] = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    var positions = upsertPositions[dimension];
    if (positions.TryGetValue(node.Id, out var position))
    {
      list[position] = node;
    }
    else
    {
      positions[node.Id] = list.Count;
      list.Add(node);
    }
  }

  /// <summary>Removes a node without children; its minnex items lose it as a leaf. Removals apply after the batch's upserts.</summary>
  public void RemoveNode(string dimension, string nodeId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(dimension);
    ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
    if (!NodeRemovals.TryGetValue(dimension, out var set))
    {
      set = new HashSet<string>(StringComparer.Ordinal);
      NodeRemovals[dimension] = set;
    }

    set.Add(nodeId);
  }

  /// <summary>
  /// Removes a node the source no longer has, if the index holds it: a source that does not know what an earlier fill
  /// left (a pet made a person, a species no pet is of any more) names every node it may have made. The node goes only
  /// when every node still under it goes too, or moves away in this batch; one that keeps a value under it, or that
  /// this batch upserts, stays.
  /// </summary>
  public void RemoveNodeIfPresent(string dimension, string nodeId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(dimension);
    ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
    if (!NodeRemovalsIfPresent.TryGetValue(dimension, out var set))
    {
      set = new HashSet<string>(StringComparer.Ordinal);
      NodeRemovalsIfPresent[dimension] = set;
    }

    set.Add(nodeId);
  }

  /// <summary>
  /// Sets the nodes whose minnex items the dimension keeps out while nothing in it is chosen, for
  /// example the hidden and flagged rows of the Sensitive dimension while flagged items are hidden.
  /// </summary>
  public void SetDefaultExclusions(string dimension, IEnumerable<string> nodeIds)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(dimension);
    DefaultExclusions[dimension] = nodeIds.Distinct(StringComparer.Ordinal).ToArray();
  }

  /// <summary>Adds a minnex item to the index by its ordinal.</summary>
  public void AddItem(int ordinal)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    AddedItems.Add(ordinal);
  }

  /// <summary>Removes a minnex item and all of its leaves. Removals apply after additions.</summary>
  public void RemoveItem(int ordinal)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    RemovedItems.Add(ordinal);
  }

  /// <summary>Replaces the leaves a minnex item holds in a dimension. An empty list leaves it without a value there.</summary>
  public void SetLeaves(int ordinal, string dimension, IEnumerable<string> nodeIds)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    ArgumentException.ThrowIfNullOrWhiteSpace(dimension);
    if (!Leaves.TryGetValue(dimension, out var changes))
    {
      changes = new LeafChanges();
      Leaves[dimension] = changes;
    }

    changes.Add(ordinal, nodeIds);
  }

  /// <summary>
  /// Sets where a minnex item sorts by capture time: a key from <see cref="CaptureSortKey"/>
  /// (<see cref="CaptureSortKey.Undated"/> for no date) and an order that follows the minnex item
  /// ids, for items with the same capture time.
  /// </summary>
  public void SetCaptureOrder(int ordinal, long sortKey, ulong idOrder)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    CaptureOrders[ordinal] = (sortKey, idOrder);
  }

  /// <summary>Sets the flat attribute sort values of a minnex item; ignored for any sort whose column is not loaded.</summary>
  public void SetFileSortValues(int ordinal, FileSortValues values)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    FileSortValues[ordinal] = values;
  }

  /// <summary>Puts a minnex item in a stack (0 for none) with the score that makes it the stack's cover: the highest score among the members shown wins.</summary>
  public void SetStack(int ordinal, int stackId, float coverScore)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    ArgumentOutOfRangeException.ThrowIfNegative(stackId);
    Stacks[ordinal] = (stackId, coverScore);
  }

  /// <summary>Puts a minnex item in its stack at each level above bursts (0 for none) with the score that makes it that stack's cover.</summary>
  public void SetStackLevels(int ordinal, StackLevelCells cells)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
    LevelStacks[ordinal] = cells;
  }

  /// <summary>The leaf lists of one dimension, kept flat so that a batch of a million items stays small.</summary>
  internal sealed class LeafChanges
  {
    public List<int> Ordinals { get; } = new();

    /// <summary>The end of each entry's ids in <see cref="Ids"/>.</summary>
    public List<int> Ends { get; } = new();

    public List<string> Ids { get; } = new();

    public void Add(int ordinal, IEnumerable<string> nodeIds)
    {
      foreach (var id in nodeIds)
      {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Ids.Add(id);
      }

      Ordinals.Add(ordinal);
      Ends.Add(Ids.Count);
    }
  }
}

/// <summary>
/// The stack of a minnex item at each level above bursts (the moment, look-alike and scene stack, 0 for none) with the
/// score that makes it that stack's cover. Index 0 is the moment level.
/// </summary>
internal readonly record struct StackLevelCells(int Moment, float MomentCover, int LookAlike, float LookAlikeCover, int Scene, float SceneCover)
{
  /// <summary>The levels above bursts the cells hold.</summary>
  public const int Count = 3;

  public int Stack(int index) => index switch
  {
    0 => Moment,
    1 => LookAlike,
    2 => Scene,
    _ => throw new ArgumentOutOfRangeException(nameof(index)),
  };

  public float Cover(int index) => index switch
  {
    0 => MomentCover,
    1 => LookAlikeCover,
    2 => SceneCover,
    _ => throw new ArgumentOutOfRangeException(nameof(index)),
  };

  /// <summary>The index of a level above bursts in the cells.</summary>
  public static int IndexOf(StackLevel level) => level switch
  {
    StackLevel.Moments => 0,
    StackLevel.LookAlikes => 1,
    StackLevel.Scenes => 2,
    _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Only the levels above bursts have cells."),
  };
}
