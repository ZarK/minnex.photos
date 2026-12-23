using Minnex.Photos.Sidecar;

/// <summary>A small library described item by item, which builds a facet index and answers queries by walking every item.</summary>
/// <remarks>
/// The reference answers follow the filter rules item by item: the included values of a selection
/// are walked from the top of the tree, an item passes a dimension when none of its values or their
/// ancestors is left out and, when something is chosen, one of its values is included (per group
/// in a grouped dimension). It shares no code with the facet index, so the two check each other.
/// </remarks>
internal sealed class FacetTestLibrary
{
  public List<TestDimension> Dimensions { get; } = new();

  public SortedDictionary<int, TestItem> Items { get; } = new();

  public TestDimension Dimension(string key) => Dimensions.Single(dimension => dimension.Definition.Key == key);

  public TestDimension AddDimension(FacetDimensionDefinition definition)
  {
    var dimension = new TestDimension(definition);
    Dimensions.Add(dimension);
    return dimension;
  }

  public TestItem AddItem(int ordinal, long sortKey = CaptureSortKey.Undated, ulong? idOrder = null, int stack = 0, float cover = 0)
  {
    var item = new TestItem(ordinal) { SortKey = sortKey, IdOrder = idOrder ?? (ulong)ordinal, Stack = stack, Cover = cover };
    Items[ordinal] = item;
    return item;
  }

  public FacetIndex BuildIndex()
  {
    var index = new FacetIndex();
    index.Apply(BuildBatch());
    return index;
  }

  public FacetIndexBatch BuildBatch()
  {
    var batch = new FacetIndexBatch();
    foreach (var dimension in Dimensions)
    {
      batch.DefineDimension(dimension.Definition);

      // Parents first: a moved node can sit before its new parent in the list.
      foreach (var node in dimension.Nodes.OrderBy(node => dimension.WithAncestors(node.Id).Count()))
      {
        batch.UpsertNode(dimension.Definition.Key, node);
      }

      if (dimension.DefaultExclusions.Count > 0)
      {
        batch.SetDefaultExclusions(dimension.Definition.Key, dimension.DefaultExclusions);
      }
    }

    foreach (var item in Items.Values)
    {
      batch.AddItem(item.Ordinal);
      batch.SetCaptureOrder(item.Ordinal, item.SortKey, item.IdOrder);
      batch.SetStack(item.Ordinal, item.Stack, item.Cover);
      batch.SetStackLevels(item.Ordinal, new StackLevelCells(item.LevelStacks[0], item.LevelCovers[0], item.LevelStacks[1], item.LevelCovers[1], item.LevelStacks[2], item.LevelCovers[2]));
      foreach (var (key, leaves) in item.Leaves)
      {
        batch.SetLeaves(item.Ordinal, key, leaves);
      }
    }

    return batch;
  }

  /// <summary>The members of the query's result in display order, folded into tiles like the engine folds them.</summary>
  public ReferenceResult Evaluate(LibraryQuery query)
  {
    var plan = new QueryPlan(this, query);
    var passing = Items.Values.Where(item => plan.InScope(item) && Dimensions.All(dimension => plan.Passes(item, dimension))).ToList();
    var searchScores = query.Search is null ? null : Enumerable.Range(0, query.Search.Ordinals.Count).ToDictionary(i => query.Search.Ordinals[i], i => query.Search.Scores[i]);
    List<TestItem> ordered;
    List<int> foldScopes;
    if (query.GroupBy == LibraryGrouping.Match && searchScores is not null)
    {
      var best = passing.Count == 0 ? 0f : passing.Max(item => searchScores[item.Ordinal]);
      var captureRank = CaptureAscending(Items.Values).Select((item, i) => (item.Ordinal, i)).ToDictionary(pair => pair.Ordinal, pair => pair.i);
      ordered = passing
          .OrderBy(item => query.Search!.Tiers.TierOf(searchScores[item.Ordinal], best))
          .ThenByDescending(item => searchScores[item.Ordinal])
          .ThenBy(item => captureRank[item.Ordinal])
          .ToList();
      foldScopes = ordered.Select(item => query.Search!.Tiers.TierOf(searchScores[item.Ordinal], best)).ToList();
    }
    else if (query.GroupBy == LibraryGrouping.Dimension)
    {
      ordered = new List<TestItem>();
      foldScopes = new List<int>();
      var groups = GroupsOf(passing, query.GroupDimension, query.Sort);
      for (var g = 0; g < groups.Count; g++)
      {
        var members = InDisplayOrder(groups[g].Items, query.Sort);
        ordered.AddRange(members);
        foldScopes.AddRange(members.Select(_ => g));
      }
    }
    else
    {
      ordered = InDisplayOrder(passing, query.Sort);
      foldScopes = ordered.Select(item => item.SortKey == CaptureSortKey.Undated ? int.MinValue : CaptureSortKey.DayNumberOf(item.SortKey)).ToList();
    }

    int StackOf(TestItem item) => query.Stacks switch
    {
      StackLevel.Photos => 0,
      StackLevel.Bursts => item.Stack,
      _ => item.LevelStacks[StackLevelCells.IndexOf(query.Stacks)],
    };

    float CoverOf(TestItem item) => query.Stacks is StackLevel.Photos or StackLevel.Bursts ? item.Cover : item.LevelCovers[StackLevelCells.IndexOf(query.Stacks)];

    var tiles = new List<List<TestItem>>();
    var open = new Dictionary<int, List<TestItem>>();
    for (var i = 0; i < ordered.Count; i++)
    {
      if (i == 0 || foldScopes[i] != foldScopes[i - 1])
      {
        open.Clear();
      }

      var item = ordered[i];
      var stack = StackOf(item);
      if (stack != 0 && open.TryGetValue(stack, out var tile))
      {
        tile.Add(item);
        continue;
      }

      tile = new List<TestItem> { item };
      tiles.Add(tile);
      if (stack != 0)
      {
        open[stack] = tile;
      }
    }

    var covers = tiles.Select(tile =>
    {
      var best = 0;
      for (var j = 1; j < tile.Count; j++)
      {
        if (CoverOf(tile[j]) > CoverOf(tile[best]))
        {
          best = j;
        }
      }

      return best;
    }).ToArray();
    return new ReferenceResult(tiles.Select(tile => tile.Select(item => item.Ordinal).ToArray()).ToArray(), covers);
  }

  /// <summary>Cascading counts of every node of a dimension, and the count of items that pass every other dimension.</summary>
  public (int Total, Dictionary<string, int> Nodes) Counts(LibraryQuery query, string dimensionKey)
  {
    var plan = new QueryPlan(this, query);
    var dimension = Dimension(dimensionKey);
    var others = Dimensions.Where(candidate => candidate != dimension).ToList();
    var passingOthers = Items.Values.Where(item => others.All(other => plan.Passes(item, other))).ToList();
    var total = passingOthers.Count(item => plan.InScope(item));
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var node in dimension.Nodes)
    {
      // A hidden value whose veil applies is in no count.
      if (!plan.Veiling.Contains((dimensionKey, node.Id)))
      {
        counts[node.Id] = passingOthers.Count(item => dimension.IsIn(item, node.Id) && plan.InScope(item));
      }
    }

    return (total, counts);
  }

  private static List<TestItem> CaptureAscending(IEnumerable<TestItem> items) =>
      items.OrderBy(item => item.SortKey).ThenBy(item => item.IdOrder).ThenBy(item => item.Ordinal).ToList();

  /// <summary>Oldest first under "Oldest", newest first otherwise; equal times in id order and undated items last either way.</summary>
  private static List<TestItem> InDisplayOrder(IEnumerable<TestItem> items, LibrarySort sort)
  {
    var ascending = CaptureAscending(items);
    var dated = ascending.Where(item => item.SortKey != CaptureSortKey.Undated).ToList();
    var undated = ascending.Where(item => item.SortKey == CaptureSortKey.Undated).ToList();
    if (sort != LibrarySort.Oldest)
    {
      dated = dated.OrderByDescending(item => item.SortKey).ThenBy(item => item.IdOrder).ThenBy(item => item.Ordinal).ToList();
    }

    return dated.Concat(undated).ToList();
  }

  /// <summary>One group per value the passing items hold exactly, ordered by the sort, then the items without a value.</summary>
  private List<(string Key, List<TestItem> Items)> GroupsOf(List<TestItem> passing, string? dimensionKey, LibrarySort sort)
  {
    var dimension = Dimensions.FirstOrDefault(candidate => candidate.Definition.Key == dimensionKey);
    var groups = new List<(string Key, string Label, List<TestItem> Items)>();
    if (dimension is not null)
    {
      foreach (var node in dimension.Nodes.Where(node => (node.Flags & FacetNodeFlags.Missing) == 0))
      {
        var items = passing.Where(item => item.Leaves.TryGetValue(dimension.Definition.Key, out var leaves) && leaves.Contains(node.Id)).ToList();
        if (items.Count > 0)
        {
          groups.Add((node.Id, node.Label, items));
        }
      }
    }

    long Earliest(List<TestItem> items) => items.Where(item => item.SortKey != CaptureSortKey.Undated).Select(item => item.SortKey).DefaultIfEmpty(long.MaxValue).Min();
    long Latest(List<TestItem> items) => items.Where(item => item.SortKey != CaptureSortKey.Undated).Select(item => item.SortKey).DefaultIfEmpty(long.MinValue).Max();
    var ordered = sort switch
    {
      LibrarySort.Count => groups.OrderByDescending(group => group.Items.Count),
      LibrarySort.Name => groups.OrderBy(group => 0),
      LibrarySort.Oldest => groups.OrderBy(group => Earliest(group.Items)),
      _ => groups.OrderByDescending(group => Latest(group.Items)),
    };
    var result = ordered
        .ThenBy(group => group.Label, StringComparer.InvariantCulture)
        .ThenBy(group => group.Key, StringComparer.Ordinal)
        .Select(group => (group.Key, group.Items))
        .ToList();
    var grouped = groups.SelectMany(group => group.Items).ToHashSet();
    var without = passing.Where(item => !grouped.Contains(item)).ToList();
    if (without.Count > 0)
    {
      result.Add(("none", without));
    }

    return result;
  }

  internal sealed record ReferenceResult(int[][] Tiles, int[] Covers)
  {
    public int[] Members => Tiles.SelectMany(tile => tile).ToArray();
  }

  /// <summary>What a query asks of each dimension, worked out once per query.</summary>
  private sealed class QueryPlan
  {
    private readonly FacetTestLibrary library;
    private readonly LibraryQuery query;
    private readonly Dictionary<TestDimension, DimensionFilter> filters = new();

    public QueryPlan(FacetTestLibrary library, LibraryQuery query)
    {
      this.library = library;
      this.query = query;
      foreach (var dimension in library.Dimensions)
      {
        if (query.Selections.TryGetValue(dimension.Definition.Key, out var selection) && !selection.IsEmpty)
        {
          filters[dimension] = new DimensionFilter(dimension, selection);
        }
      }

      UnknownDimensionChosen = query.Selections.Any(pair => pair.Value.Selected.Count > 0 && library.Dimensions.All(dimension => dimension.Definition.Key != pair.Key));
      if (!query.IncludeVeiled)
      {
        foreach (var dimension in library.Dimensions.Where(candidate => candidate.Definition.Has(FacetDimensionOptions.HiddenValuesVeilItems)))
        {
          var key = dimension.Definition.Key;
          var lifted = new HashSet<string>(query.Scope.Nodes.Where(node => node.Dimension == key).Select(node => node.NodeId));
          foreach (var node in dimension.Nodes.Where(node => (node.Flags & FacetNodeFlags.Hidden) != 0 && !lifted.Contains(node.Id)))
          {
            Veiling.Add((key, node.Id));
          }
        }
      }
    }

    /// <summary>Hidden values whose veil applies to this query.</summary>
    public HashSet<(string Dimension, string Node)> Veiling { get; } = new();

    private bool UnknownDimensionChosen { get; }

    public bool InScope(TestItem item)
    {
      if (UnknownDimensionChosen)
      {
        return false;
      }

      foreach (var reference in query.Scope.Nodes)
      {
        var dimension = library.Dimensions.FirstOrDefault(candidate => candidate.Definition.Key == reference.Dimension);
        if (dimension is null || !dimension.Has(reference.NodeId) || !dimension.IsIn(item, reference.NodeId))
        {
          return false;
        }
      }

      if (query.Scope.Sets.Any(set => !set.Contains(item.Ordinal)))
      {
        return false;
      }

      if (query.Search is not null && !query.Search.Ordinals.Contains(item.Ordinal))
      {
        return false;
      }

      foreach (var (dimensionKey, nodeId) in Veiling)
      {
        if (library.Dimension(dimensionKey).IsIn(item, nodeId))
        {
          return false;
        }
      }

      return true;
    }

    public bool Passes(TestItem item, TestDimension dimension)
    {
      if (!filters.TryGetValue(dimension, out var filter))
      {
        // While nothing is chosen, a default exclusion keeps its items out.
        return query.IncludeVeiled || !dimension.DefaultExclusions.Any(excluded => dimension.IsIn(item, excluded));
      }

      return filter.Passes(item);
    }
  }

  /// <summary>One dimension's selection: the left-out values, and the values included by walking the tree from the top.</summary>
  private sealed class DimensionFilter
  {
    private readonly TestDimension dimension;
    private readonly HashSet<string> excluded;
    private readonly HashSet<string> included = new();
    private readonly HashSet<string> groups = new();
    private readonly bool anythingChosen;
    private readonly bool unknownChosen;

    public DimensionFilter(TestDimension dimension, FacetSelection selection)
    {
      this.dimension = dimension;
      excluded = selection.Excluded.Where(dimension.Has).ToHashSet();
      var selected = selection.Selected.Where(id => !selection.Excluded.Contains(id)).ToList();
      var knownSelected = selected.Where(dimension.Has).ToHashSet();
      anythingChosen = knownSelected.Count > 0;
      unknownChosen = selected.Count > knownSelected.Count;

      // A value is on when it is not left out and it is chosen or its parent is on.
      void Walk(string? parent, bool inherited)
      {
        foreach (var child in dimension.ChildrenOf(parent))
        {
          var on = !excluded.Contains(child) && (inherited || knownSelected.Contains(child));
          if (on)
          {
            included.Add(child);
          }

          Walk(child, on);
        }
      }

      Walk(null, false);
      groups = included.Select(dimension.GroupOf).ToHashSet();
    }

    public bool Passes(TestItem item)
    {
      var leaves = item.Leaves.TryGetValue(dimension.Definition.Key, out var list) ? list : new List<string>();

      // None-of: no value of the item, and no ancestor of one, is left out.
      foreach (var leaf in leaves)
      {
        if (dimension.WithAncestors(leaf).Any(excluded.Contains))
        {
          return false;
        }
      }

      if (!anythingChosen)
      {
        return !unknownChosen;
      }

      if (!dimension.Definition.Grouped)
      {
        return leaves.Any(included.Contains);
      }

      return groups.All(group => leaves.Any(leaf => included.Contains(leaf) && dimension.GroupOf(leaf) == group));
    }
  }

  internal sealed class TestDimension
  {
    private readonly Dictionary<string, FacetNodeSpec> byId = new(StringComparer.Ordinal);

    public TestDimension(FacetDimensionDefinition definition)
    {
      Definition = definition;
    }

    public FacetDimensionDefinition Definition { get; }

    public List<FacetNodeSpec> Nodes { get; } = new();

    public List<string> DefaultExclusions { get; } = new();

    public FacetNodeSpec Add(string id, string label, string? parent = null, long order = 0, FacetNodeFlags flags = FacetNodeFlags.None)
    {
      var node = new FacetNodeSpec(id, label, parent, order, Flags: flags);
      Nodes.Add(node);
      byId[id] = node;
      return node;
    }

    /// <summary>Changes a node in place: its label, parent, order or flags.</summary>
    public void Replace(FacetNodeSpec node)
    {
      var at = Nodes.FindIndex(candidate => candidate.Id == node.Id);
      Nodes[at] = node;
      byId[node.Id] = node;
    }

    public void Remove(string id)
    {
      Nodes.RemoveAll(node => node.Id == id);
      byId.Remove(id);
      DefaultExclusions.Remove(id);
    }

    public bool Has(string id) => byId.ContainsKey(id);

    public FacetNodeSpec Node(string id) => byId[id];

    public string? ParentOf(string id) => byId[id].ParentId;

    public IEnumerable<string> ChildrenOf(string? parent) =>
        Nodes.Where(node => node.ParentId == parent).OrderBy(node => node.Order).Select(node => node.Id);

    public IEnumerable<string> WithAncestors(string id)
    {
      for (string? current = id; current is not null; current = ParentOf(current))
      {
        yield return current;
      }
    }

    public string GroupOf(string id) => WithAncestors(id).Last();

    /// <summary>Whether the item holds the node or a node below it.</summary>
    public bool IsIn(TestItem item, string nodeId) =>
        item.Leaves.TryGetValue(Definition.Key, out var leaves) && leaves.Any(leaf => WithAncestors(leaf).Contains(nodeId));
  }

  internal sealed class TestItem
  {
    public TestItem(int ordinal)
    {
      Ordinal = ordinal;
    }

    public int Ordinal { get; }

    public long SortKey { get; set; }

    public ulong IdOrder { get; set; }

    public int Stack { get; set; }

    public float Cover { get; set; }

    /// <summary>The stack at each level above bursts (moments, look-alikes, scenes), 0 for none.</summary>
    public int[] LevelStacks { get; } = new int[StackLevelCells.Count];

    public float[] LevelCovers { get; } = new float[StackLevelCells.Count];

    public Dictionary<string, List<string>> Leaves { get; } = new(StringComparer.Ordinal);

    public TestItem With(string dimension, params string[] leaves)
    {
      Leaves[dimension] = leaves.ToList();
      return this;
    }
  }
}
