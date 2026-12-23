// Evaluates library queries over the facet index.
//
// The scope comes first: the minnex items of the index, narrowed by scope nodes (a person's page),
// scope sets (a fixed album, a colour match) and a search, minus the veil of hidden values (the
// photos of hidden people, unless their page or their People row asks for them). Every dimension
// with a selection, or with a default exclusion while nothing in it is chosen (the Sensitive
// dimension keeping veiled items out), becomes a pass set:
//
// - a chosen node includes its whole subtree; the chosen nodes of a dimension widen (any of);
// - in a grouped dimension the chosen nodes of one top-level group widen and groups narrow;
// - a left-out node fails every item in its subtree ("not Anna" also drops Anna with Ben);
// - with only left-out nodes, every other item passes, including items with no value there.
//
// The result is the scope intersected with every pass set. The cascading counts of a dimension
// count, per node, the items in the node that pass every other dimension. Prefix and suffix
// intersections of the pass sets give each dimension its "every other dimension" set with one
// intersection, and a node's count is one intersection cardinality. The result is then ordered by
// capture time or by search match, folded into stack tiles and cut into sections.

namespace Minnex.Photos.Sidecar;

using System.Buffers;
using System.Globalization;

/// <summary>A query's result counted without its order: the index version, the item count and the cascading counts.</summary>
internal sealed record LibraryQueryCount(long Version, int ItemCount, IReadOnlyDictionary<string, FacetDimensionCounts> Counts);

/// <summary>Answers library queries, counts and value suggestions from a facet index.</summary>
internal sealed class LibraryQueryEngine
{
  /// <summary>At or below this many nodes to count, counting runs on the calling thread.</summary>
  private const int ParallelCountThreshold = 256;

  /// <summary>Results smaller than the item count divided by this are sorted directly instead of read off the capture order.</summary>
  private const int SmallResultDivisor = 16;

  /// <summary>Up to this stack id, folding maps stacks to tiles through arrays indexed by stack id.</summary>
  private const int ArrayStackLimit = 1 << 21;

  private static readonly string[] TierKeys = { "best", "good", "possible" };

  private static readonly IReadOnlyDictionary<string, FacetDimensionCounts> EmptyCounts = new Dictionary<string, FacetDimensionCounts>(StringComparer.Ordinal);

  private readonly FacetIndex index;

  public LibraryQueryEngine(FacetIndex index)
  {
    this.index = index;
  }

  /// <summary>The result of a query in display order, with the cascading counts asked for.</summary>
  public LibraryQueryResult Query(LibraryQuery query, IReadOnlyList<FacetCountRequest>? counts = null, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(query);
    using var read = index.EnterRead();
    var evaluation = new Evaluation(index, query, cancellationToken);
    var dimensionCounts = counts is { Count: > 0 } ? CountDimensions(evaluation, counts) : EmptyCounts;
    return Order(evaluation, dimensionCounts);
  }

  /// <summary>The item count of a query's result and the cascading counts asked for, without ordering the result.</summary>
  public LibraryQueryCount Evaluate(LibraryQuery query, IReadOnlyList<FacetCountRequest>? counts = null, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(query);
    using var read = index.EnterRead();
    var evaluation = new Evaluation(index, query, cancellationToken);
    var dimensionCounts = counts is { Count: > 0 } ? CountDimensions(evaluation, counts) : EmptyCounts;
    return new LibraryQueryCount(index.Version, evaluation.Result.Count(), dimensionCounts);
  }

  /// <summary>The minnex items of a query's result, unordered, for a scope made of another query (a smart album) or a count.</summary>
  public OrdinalBitmap ResultSet(LibraryQuery query, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(query);
    using var read = index.EnterRead();
    return new Evaluation(index, query, cancellationToken).Result.ToBitmap();
  }

  /// <summary>Cascading counts only, for a panel that refreshes its numbers after the grid.</summary>
  public IReadOnlyDictionary<string, FacetDimensionCounts> Count(LibraryQuery query, IReadOnlyList<FacetCountRequest> counts, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(query);
    ArgumentNullException.ThrowIfNull(counts);
    using var read = index.EnterRead();
    return CountDimensions(new Evaluation(index, query, cancellationToken), counts);
  }

  /// <summary>
  /// Values of every dimension, hidden dimensions included, whose label contains the text (ignoring
  /// case), with a cascading count above zero under the query: labels that start with the text
  /// first, then by count, largest first. A hidden value is never suggested.
  /// </summary>
  public IReadOnlyList<FacetSuggestion> Suggest(string text, LibraryQuery query, int limit = 12, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(text);
    ArgumentNullException.ThrowIfNull(query);
    var needle = text.ToLowerInvariant();
    if (needle.Length == 0 || limit <= 0)
    {
      return Array.Empty<FacetSuggestion>();
    }

    using var read = index.EnterRead();
    var evaluation = new Evaluation(index, query, cancellationToken);
    var tasks = new List<CountTask>();
    var candidates = new List<(int Position, FacetDimension Dimension, FacetNode Node, bool Prefix)>();
    var dimensions = index.DimensionList;
    for (var position = 0; position < dimensions.Count; position++)
    {
      var dimension = dimensions[position];
      DenseOrdinalSet? others = null;
      foreach (var node in dimension.Nodes)
      {
        // A hidden value (a person the user hid) is never offered: choosing it would lift its veil.
        if (node.Handle == 0 || node.Removed || (node.Flags & FacetNodeFlags.Hidden) != 0)
        {
          continue;
        }

        var at = node.LabelKey.IndexOf(needle, StringComparison.Ordinal);
        if (at < 0)
        {
          continue;
        }

        others ??= evaluation.OthersFor(dimension);
        tasks.Add(new CountTask(dimension, node.Handle, others));
        candidates.Add((position, dimension, node, at == 0));
      }
    }

    var values = RunCountTasks(tasks, cancellationToken);
    return Enumerable.Range(0, candidates.Count)
        .Where(i => values[i] > 0)
        .OrderByDescending(i => candidates[i].Prefix)
        .ThenByDescending(i => values[i])
        .ThenBy(i => candidates[i].Position)
        .ThenBy(i => candidates[i].Node.Sequence)
        .Take(limit)
        .Select(i => new FacetSuggestion(candidates[i].Dimension.Key, candidates[i].Node.Id, candidates[i].Node.Label, values[i], candidates[i].Prefix))
        .ToArray();
  }

  private static IReadOnlyDictionary<string, FacetDimensionCounts> CountDimensions(Evaluation evaluation, IReadOnlyList<FacetCountRequest> requests)
  {
    var tasks = new List<CountTask>();
    var owners = new List<(string Dimension, string NodeId)>();
    var totals = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var request in requests)
    {
      var dimension = evaluation.Index.DimensionOf(request.Dimension);
      if (dimension is null)
      {
        // A dimension without values yet counts nothing in any node.
        totals[request.Dimension] = evaluation.Result.Count();
        foreach (var id in (request.Levels ?? Array.Empty<string>()).Concat(request.Nodes ?? Array.Empty<string>()))
        {
          owners.Add((request.Dimension, id));
          tasks.Add(new CountTask(null, -1, null));
        }

        continue;
      }

      var others = evaluation.OthersFor(dimension);
      totals[request.Dimension] = others.Count();
      var handles = new List<int>();
      var levels = request.Levels is { Count: > 0 } ? request.Levels : new[] { dimension.Key };
      foreach (var level in levels)
      {
        if (!dimension.TryGetHandle(level, out var parent))
        {
          owners.Add((request.Dimension, level));
          tasks.Add(new CountTask(null, -1, null));
          continue;
        }

        handles.Add(parent);
        handles.AddRange(dimension.Nodes[parent].Children);
      }

      foreach (var id in request.Nodes ?? Array.Empty<string>())
      {
        if (dimension.TryGetHandle(id, out var handle))
        {
          handles.Add(handle);
        }
        else
        {
          owners.Add((request.Dimension, id));
          tasks.Add(new CountTask(null, -1, null));
        }
      }

      // A hidden value is counted only on its own page: elsewhere it is in no list and no count.
      foreach (var handle in handles.Distinct().Where(handle => !evaluation.IsVeiling(dimension, handle)))
      {
        owners.Add((request.Dimension, dimension.Nodes[handle].Id));
        tasks.Add(new CountTask(dimension, handle, others));
      }
    }

    var values = RunCountTasks(tasks, evaluation.CancellationToken);
    var byDimension = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
    for (var i = 0; i < tasks.Count; i++)
    {
      var (dimensionKey, nodeId) = owners[i];
      if (!byDimension.TryGetValue(dimensionKey, out var nodes))
      {
        nodes = new Dictionary<string, int>(StringComparer.Ordinal);
        byDimension[dimensionKey] = nodes;
      }

      nodes[nodeId] = values[i];
    }

    var result = new Dictionary<string, FacetDimensionCounts>(StringComparer.Ordinal);
    foreach (var (dimensionKey, total) in totals)
    {
      result[dimensionKey] = new FacetDimensionCounts(
          dimensionKey,
          total,
          byDimension.TryGetValue(dimensionKey, out var nodes) ? nodes : new Dictionary<string, int>(StringComparer.Ordinal));
    }

    return result;
  }

  private static int[] RunCountTasks(List<CountTask> tasks, CancellationToken cancellationToken)
  {
    var values = new int[tasks.Count];
    void CountOne(int i)
    {
      var task = tasks[i];
      if (task.Dimension is null)
      {
        return;
      }

      values[i] = task.Handle == 0
          ? task.Others!.Count()
          : task.Dimension.Subtree(task.Handle).AndCardinality(task.Others!.Words);
    }

    // Inner nodes build their subtree sets on first use; build them first, deepest first and in
    // parallel, so no two workers build the same set.
    var inner = tasks
        .Where(task => task.Dimension is not null && task.Handle > 0 && task.Dimension.Nodes[task.Handle].Children.Count > 0 && task.Dimension.Nodes[task.Handle].SubtreeMembers is null)
        .Select(task => (task.Dimension!, task.Handle))
        .Distinct()
        .ToList();
    if (inner.Count > 0)
    {
      FacetIndex.BuildSubtrees(inner, cancellationToken);
    }

    if (tasks.Count <= ParallelCountThreshold)
    {
      for (var i = 0; i < tasks.Count; i++)
      {
        cancellationToken.ThrowIfCancellationRequested();
        CountOne(i);
      }

      return values;
    }

    Parallel.For(
        0,
        (tasks.Count + 63) / 64,
        new ParallelOptions { CancellationToken = cancellationToken },
        block =>
        {
          var end = Math.Min(tasks.Count, (block + 1) * 64);
          for (var i = block * 64; i < end; i++)
          {
            CountOne(i);
          }
        });
    return values;
  }

  private LibraryQueryResult Order(Evaluation evaluation, IReadOnlyDictionary<string, FacetDimensionCounts> counts)
  {
    var query = evaluation.Query;
    var cancellationToken = evaluation.CancellationToken;
    var count = evaluation.Result.Count();
    var grouping = query.GroupBy switch
    {
      LibraryGrouping.None when query.FileSort is not null => LibraryGrouping.None,
      LibraryGrouping.Match when query.Search is not null => LibraryGrouping.Match,
      LibraryGrouping.Dimension => LibraryGrouping.Dimension,
      _ => LibraryGrouping.Date,
    };
    var scoreOf = query.Search is null ? null : ScoresByOrdinal(query.Search, index.OrdinalSpan);
    var placement = default(Placement);
    try
    {
      placement = grouping switch
      {
        LibraryGrouping.None => PlaceByFileSort(evaluation.Result, count, query.FileSort!.Value, query.SortDirection, cancellationToken),
        LibraryGrouping.Match => PlaceByMatch(evaluation.Result, count, scoreOf!, query.Search!.Tiers),
        LibraryGrouping.Dimension => PlaceByGroups(evaluation.Result, index.DimensionOf(query.GroupDimension ?? string.Empty), query.Sort, query.SortDirection, cancellationToken),
        _ => PlaceByCapture(evaluation.Result, count, EffectiveCaptureSort(query.Sort, query.SortDirection), cancellationToken),
      };

      cancellationToken.ThrowIfCancellationRequested();
      var length = placement.Length;
      var tiles = query.Stacks == StackLevel.Photos
          ? Unfolded(placement.Members, placement.Keys, placement.Scopes, length)
          : FoldStacks(WithStacksAt(placement, query.Stacks), index.CoverScoresAt(query.Stacks), index.MaxStackIdAt(query.Stacks));
      try
      {
        var sections = grouping switch
        {
          LibraryGrouping.None => FileSortSections.Build(
              query.FileSort!.Value,
              query.SortDirection,
              index.GetFileSortColumn(query.FileSort!.Value),
              new LibraryTiles(tiles.Members, tiles.Starts, tiles.Count)),
          LibraryGrouping.Match => TierSections(tiles),
          LibraryGrouping.Dimension => GroupSections(tiles, placement.GroupKeys!),
          _ => DateSections(tiles),
        };
        float[]? scores = null;
        if (scoreOf is not null)
        {
          scores = new float[length];
          for (var i = 0; i < length; i++)
          {
            scores[i] = scoreOf[tiles.Members[i]];
          }
        }

        var (first, last) = DatedSpan(placement.Keys, length);
        return new LibraryQueryResult(index.Version, count, tiles.Members, tiles.Starts, tiles.Covers, scores, sections, first, last, counts);
      }
      finally
      {
        tiles.ReturnLeads();
      }
    }
    finally
    {
      placement.Return();
      if (scoreOf is not null)
      {
        ArrayPool<float>.Shared.Return(scoreOf);
      }
    }
  }

  /// <summary>
  /// The placement with the stack of each member at a level. Placing reads the burst stacks (which the capture order
  /// keeps in order); a level above them is read off each member's ordinal.
  /// </summary>
  private Placement WithStacksAt(Placement placement, StackLevel level)
  {
    if (level == StackLevel.Bursts)
    {
      return placement;
    }

    var stackIds = index.StackIdsAt(level);
    var members = placement.Members;
    var stacks = placement.Stacks;
    for (var i = 0; i < placement.Length; i++)
    {
      stacks[i] = stackIds[members[i]];
    }

    return placement;
  }

  /// <summary>The effective capture sort after applying any explicit direction override.</summary>
  private static LibrarySort EffectiveCaptureSort(LibrarySort sort, SortDirection? direction) => direction switch
  {
    SortDirection.Ascending when sort is LibrarySort.Newest or LibrarySort.Oldest => LibrarySort.Oldest,
    SortDirection.Descending when sort is LibrarySort.Newest or LibrarySort.Oldest => LibrarySort.Newest,
    _ => sort,
  };

  /// <summary>The members in capture order; stacks fold inside a day, which folding reads off each stacked member's key.</summary>
  private Placement PlaceByCapture(DenseOrdinalSet result, int count, LibrarySort sort, CancellationToken cancellationToken)
  {
    var placement = Placement.Rent(count, withScopes: false);
    OrderByCapture(result, count, sort, placement.Members, placement.Keys, placement.Stacks, cancellationToken);
    return placement;
  }

  /// <summary>
  /// The members in a flat file/item attribute sort order with no sections; stacks fold across the whole result
  /// at the place of each stack's first member in display order.
  /// </summary>
  private Placement PlaceByFileSort(DenseOrdinalSet result, int count, FileSort sort, SortDirection? direction, CancellationToken cancellationToken)
  {
    var placement = Placement.Rent(count, withScopes: true);
    if (count == 0)
    {
      return placement;
    }

    var reversed = FileSorts.IsReversed(sort, direction);
    var order = index.EnsureFileSortOrder(sort, reversed);
    var members = placement.Members;
    if ((long)count * SmallResultDivisor < order.Order.Length)
    {
      result.CopyTo(members);
      var ranks = ArrayPool<int>.Shared.Rent(count);
      try
      {
        for (var i = 0; i < count; i++)
        {
          ranks[i] = order.Ranks[members[i]];
        }

        Array.Sort(ranks, members, 0, count);
      }
      finally
      {
        ArrayPool<int>.Shared.Return(ranks);
      }
    }
    else
    {
      var words = result.Words;
      var ordered = order.Order;
      var n = 0;
      for (var position = 0; position < ordered.Length; position++)
      {
        var ordinal = ordered[position];
        if ((words[ordinal >> 6] & (1UL << ordinal)) != 0)
        {
          members[n++] = ordinal;
        }

        if ((position & 0xFFFF) == 0)
        {
          cancellationToken.ThrowIfCancellationRequested();
        }
      }
    }

    var sortKeys = index.SortKeys;
    var stackIds = index.StackIds;
    var keys = placement.Keys;
    var stacks = placement.Stacks;
    for (var i = 0; i < count; i++)
    {
      var ordinal = members[i];
      keys[i] = sortKeys[ordinal];
      stacks[i] = stackIds[ordinal];
    }

    Array.Clear(placement.Scopes!, 0, count);
    return placement;
  }

  /// <summary>The members by match tier; stacks fold inside a tier.</summary>
  private Placement PlaceByMatch(DenseOrdinalSet result, int count, float[] scoreOf, MatchTierRule tiers)
  {
    var placement = Placement.Rent(count, withScopes: true);
    OrderByMatch(result, count, scoreOf, tiers, placement.Members, placement.Keys, placement.Scopes!);
    var stackIds = index.StackIds;
    for (var i = 0; i < count; i++)
    {
      placement.Stacks[i] = stackIds[placement.Members[i]];
    }

    return placement;
  }

  /// <summary>
  /// The members by the values they hold in a dimension: one group per held value, and the items
  /// without a value (none held, or only the missing-data value) as the last group. Groups go by
  /// count, name, newest or oldest item; inside a group minnex items go oldest first under
  /// "Oldest", newest first otherwise, undated last. Stacks fold inside a group.
  /// </summary>
  /// <remarks>
  /// One pass over the capture order puts each result item's place in that order at the end of
  /// every group it is in, so every group comes out in capture order without sorting: first the
  /// groups' members are listed per item (which groups each item is in), then the pass fans each
  /// place out, and the members, keys and stacks are read off the capture order group by group.
  /// </remarks>
  private Placement PlaceByGroups(DenseOrdinalSet result, FacetDimension? dimension, LibrarySort sort, SortDirection? direction, CancellationToken cancellationToken)
  {
    var order = index.EnsureCaptureOrder();
    var span = index.OrdinalSpan;
    var words = result.Words;
    var groups = new List<Group>();
    var total = 0;
    if (dimension is not null)
    {
      foreach (var node in dimension.Nodes)
      {
        if (node.Handle == 0 || node.Removed || node.Members.IsEmpty || (node.Flags & FacetNodeFlags.Missing) != 0)
        {
          continue;
        }

        var size = node.Members.AndCardinality(words);
        if (size > 0)
        {
          groups.Add(new Group(node, total, size));
          total += size;
        }
      }
    }

    var groupMembers = ArrayPool<int>.Shared.Rent(Math.Max(total, 1));
    var itemStarts = ArrayPool<int>.Shared.Rent(span + 1);
    var itemCursor = ArrayPool<int>.Shared.Rent(Math.Max(span, 1));
    var memberships = ArrayPool<int>.Shared.Rent(Math.Max(total, 1));
    var positions = ArrayPool<int>.Shared.Rent(Math.Max(total, 1));
    var nonePositions = ArrayPool<int>.Shared.Rent(Math.Max(result.Count(), 1));
    try
    {
      // Which groups each result item is in: counted per item, then listed in runs per item.
      Array.Clear(itemStarts, 0, span + 1);
      for (var g = 0; g < groups.Count; g++)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var group = groups[g];
        group.Node.Members.CopyIntersectionTo(words, groupMembers.AsSpan(group.Start, group.Size));
        for (var i = group.Start; i < group.Start + group.Size; i++)
        {
          itemStarts[groupMembers[i] + 1]++;
        }
      }

      for (var ordinal = 0; ordinal < span; ordinal++)
      {
        itemStarts[ordinal + 1] += itemStarts[ordinal];
      }

      Array.Copy(itemStarts, itemCursor, span);
      for (var g = 0; g < groups.Count; g++)
      {
        var group = groups[g];
        for (var i = group.Start; i < group.Start + group.Size; i++)
        {
          memberships[itemCursor[groupMembers[i]]++] = g;
        }
      }

      // One pass over the capture order: each item's place goes to the end of each of its groups.
      var cursors = groups.Select(group => group.Start).ToArray();
      var ascending = order.Ascending;
      var ascendingKeys = order.Keys;
      var ascendingStacks = order.Stacks;
      var none = 0;
      for (var position = 0; position < ascending.Length; position++)
      {
        var ordinal = ascending[position];
        if ((words[ordinal >> 6] & (1UL << ordinal)) == 0)
        {
          continue;
        }

        var from = itemStarts[ordinal];
        var to = itemStarts[ordinal + 1];
        if (from == to)
        {
          nonePositions[none++] = position;
        }

        for (var m = from; m < to; m++)
        {
          positions[cursors[memberships[m]]++] = position;
        }

        if ((position & 0xFFFF) == 0)
        {
          cancellationToken.ThrowIfCancellationRequested();
        }
      }

      // A group's places ascend, and undated places come after every dated one: its earliest dated
      // member is its first place, its latest the last place before the undated ones.
      foreach (var group in groups)
      {
        var places = positions.AsSpan(group.Start, group.Size);
        var datedEnd = places.BinarySearch(order.DatedCount);
        datedEnd = datedEnd >= 0 ? datedEnd : ~datedEnd;
        if (datedEnd > 0)
        {
          group.Dated(ascendingKeys[places[0]], ascendingKeys[places[datedEnd - 1]]);
        }
      }

      var effectiveSort = EffectiveCaptureSort(sort, direction);
      Comparison<Group> byLabel = (a, b) => dimension!.NameRank(a.Node.Handle).CompareTo(dimension.NameRank(b.Node.Handle));
      Comparison<Group> ordering = effectiveSort switch
      {
        LibrarySort.Count when direction == SortDirection.Ascending => (a, b) => a.Size != b.Size ? a.Size.CompareTo(b.Size) : byLabel(a, b),
        LibrarySort.Count => (a, b) => a.Size != b.Size ? b.Size.CompareTo(a.Size) : byLabel(a, b),
        LibrarySort.Name when direction == SortDirection.Descending => (a, b) => byLabel(b, a),
        LibrarySort.Name => byLabel,
        LibrarySort.Oldest => (a, b) => a.Earliest != b.Earliest ? a.Earliest.CompareTo(b.Earliest) : byLabel(a, b),
        _ => (a, b) => a.Latest != b.Latest ? b.Latest.CompareTo(a.Latest) : byLabel(a, b),
      };
      groups.Sort(ordering);
      var keys = groups.Select(group => group.Node.Id).ToList();
      if (none > 0)
      {
        keys.Add("none");
      }

      var placement = Placement.Rent(total + none, withScopes: true, keys.ToArray());
      var written = 0;
      void Write(int[] places, int start, int size, int scope)
      {
        for (var i = 0; i < size; i++)
        {
          var position = places[start + i];
          placement.Members[written + i] = ascending[position];
          placement.Keys[written + i] = ascendingKeys[position];
          placement.Stacks[written + i] = ascendingStacks[position];
        }

        Array.Fill(placement.Scopes!, scope, written, size);
        if (effectiveSort != LibrarySort.Oldest)
        {
          ReverseToNewest(placement.Members, placement.Keys, placement.Stacks, written, size);
        }

        written += size;
      }

      for (var g = 0; g < groups.Count; g++)
      {
        Write(positions, groups[g].Start, groups[g].Size, g);
      }

      if (none > 0)
      {
        Write(nonePositions, 0, none, groups.Count);
      }

      return placement;
    }
    finally
    {
      ArrayPool<int>.Shared.Return(groupMembers);
      ArrayPool<int>.Shared.Return(itemStarts);
      ArrayPool<int>.Shared.Return(itemCursor);
      ArrayPool<int>.Shared.Return(memberships);
      ArrayPool<int>.Shared.Return(positions);
      ArrayPool<int>.Shared.Return(nonePositions);
    }
  }

  /// <summary>Writes the result's ordinals in capture order, with their sort keys and stacks, into the first <paramref name="count"/> places of the buffers.</summary>
  private void OrderByCapture(DenseOrdinalSet result, int count, LibrarySort sort, int[] members, long[] keys, int[] stacks, CancellationToken cancellationToken)
  {
    if (count == 0)
    {
      return;
    }

    var order = index.EnsureCaptureOrder();
    if ((long)count * SmallResultDivisor < order.Ascending.Length)
    {
      // A small result: sort its ordinals by their place in the capture order.
      result.CopyTo(members);
      var ranks = ArrayPool<int>.Shared.Rent(count);
      try
      {
        for (var i = 0; i < count; i++)
        {
          ranks[i] = order.Ranks[members[i]];
        }

        Array.Sort(ranks, members, 0, count);
        for (var i = 0; i < count; i++)
        {
          keys[i] = order.Keys[ranks[i]];
          stacks[i] = order.Stacks[ranks[i]];
        }
      }
      finally
      {
        ArrayPool<int>.Shared.Return(ranks);
      }
    }
    else
    {
      // A large result: read it off the capture order, one bit test per minnex item.
      var words = result.Words;
      var ascending = order.Ascending;
      var ascendingKeys = order.Keys;
      var ascendingStacks = order.Stacks;
      var n = 0;
      for (var position = 0; position < ascending.Length; position++)
      {
        var ordinal = ascending[position];
        if ((words[ordinal >> 6] & (1UL << ordinal)) != 0)
        {
          members[n] = ordinal;
          keys[n] = ascendingKeys[position];
          stacks[n] = ascendingStacks[position];
          n++;
        }

        if ((position & 0xFFFF) == 0)
        {
          cancellationToken.ThrowIfCancellationRequested();
        }
      }
    }

    if (sort != LibrarySort.Oldest)
    {
      ReverseToNewest(members, keys, stacks, 0, count);
    }
  }

  /// <summary>
  /// Turns a run of members in ascending capture order newest first: dated members run newest first,
  /// members with the same capture time keep the order of their ids, and undated members stay last
  /// in id order.
  /// </summary>
  private static void ReverseToNewest(int[] members, long[] keys, int[] stacks, int start, int length)
  {
    var dated = Array.BinarySearch(keys, start, length, CaptureSortKey.Undated);
    if (dated < 0)
    {
      dated = ~dated;
    }
    else
    {
      while (dated > start && keys[dated - 1] == CaptureSortKey.Undated)
      {
        dated--;
      }
    }

    Array.Reverse(members, start, dated - start);
    Array.Reverse(keys, start, dated - start);
    Array.Reverse(stacks, start, dated - start);
    var run = start;
    while (run < dated)
    {
      var runEnd = run + 1;
      while (runEnd < dated && keys[runEnd] == keys[run])
      {
        runEnd++;
      }

      if (runEnd - run > 1)
      {
        Array.Reverse(members, run, runEnd - run);
        Array.Reverse(stacks, run, runEnd - run);
      }

      run = runEnd;
    }
  }

  /// <summary>Writes the result's ordinals by match tier, best score first inside a tier, then capture order; with their sort keys and tiers.</summary>
  private void OrderByMatch(DenseOrdinalSet result, int count, float[] scoreOf, MatchTierRule tiers, int[] members, long[] keys, int[] tierOf)
  {
    result.CopyTo(members);
    var best = float.NegativeInfinity;
    for (var i = 0; i < count; i++)
    {
      best = Math.Max(best, scoreOf[members[i]]);
    }

    var ranks = index.EnsureCaptureOrder().Ranks;
    var sortable = ArrayPool<ulong>.Shared.Rent(Math.Max(count, 1));
    try
    {
      // Tier first, then the score from high to low, then capture order; all in one sortable key.
      for (var i = 0; i < count; i++)
      {
        var ordinal = members[i];
        var score = scoreOf[ordinal];
        var tier = (ulong)tiers.TierOf(score, best);
        var descending = ~SortableBits(score);
        sortable[i] = (tier << 62) | ((ulong)descending << 30) | (uint)(ranks[ordinal] & ((1 << 30) - 1));
      }

      Array.Sort(sortable, members, 0, count);
      var sortKeys = index.SortKeys;
      for (var i = 0; i < count; i++)
      {
        tierOf[i] = (int)(sortable[i] >> 62);
        keys[i] = sortKeys[members[i]];
      }
    }
    finally
    {
      ArrayPool<ulong>.Shared.Return(sortable);
    }
  }

  /// <summary>The bits of a float as an unsigned value that sorts in the float's order.</summary>
  private static uint SortableBits(float value)
  {
    var bits = BitConverter.SingleToUInt32Bits(value);
    return (bits & 0x80000000) != 0 ? ~bits : bits | 0x80000000;
  }

  /// <summary>The score of every search match by ordinal, in a pooled array; only the matches' places are written.</summary>
  private static float[] ScoresByOrdinal(LibrarySearch search, int span)
  {
    var scores = ArrayPool<float>.Shared.Rent(Math.Max(span, 1));
    for (var i = 0; i < search.Ordinals.Count; i++)
    {
      var ordinal = search.Ordinals[i];
      if (ordinal >= 0 && ordinal < span)
      {
        scores[ordinal] = search.Scores[i];
      }
    }

    return scores;
  }

  /// <summary>
  /// Folds the members of a stack into one tile at the place of its first member. Folding happens
  /// inside each fold scope: a day (read off the member's key when the placement has no scopes), a
  /// match tier or a group; a stack across midnight shows once in each day. A fold scope is one run
  /// of the placement, so a stack's last tile is its tile in the current run exactly when it was
  /// made under the same scope. The cover is the member with the highest cover score; the first
  /// member wins a tie.
  /// </summary>
  private static Tiles FoldStacks(Placement placement, float[] coverScores, int maxStackId)
  {
    var count = placement.Length;
    var members = placement.Members;
    var keys = placement.Keys;
    var stacks = placement.Stacks;
    var scopes = placement.Scopes;
    var tileOf = ArrayPool<int>.Shared.Rent(Math.Max(count, 1));
    var sizes = ArrayPool<int>.Shared.Rent(Math.Max(count, 1));
    var byArray = maxStackId < ArrayStackLimit;
    var tileOfStack = byArray ? ArrayPool<int>.Shared.Rent(maxStackId + 1) : null;
    var scopeOfStack = byArray ? ArrayPool<int>.Shared.Rent(maxStackId + 1) : null;
    var open = byArray ? null : new Dictionary<int, (int Scope, int Tile)>();
    try
    {
      if (byArray)
      {
        Array.Clear(tileOfStack!, 0, maxStackId + 1);
      }

      var tiles = 0;
      var anyStack = false;
      for (var i = 0; i < count; i++)
      {
        var stack = stacks[i];
        if (stack == 0)
        {
          tileOf[i] = tiles;
          sizes[tiles++] = 1;
          continue;
        }

        var scope = scopes?[i] ?? (keys[i] == CaptureSortKey.Undated ? int.MinValue : CaptureSortKey.DayNumberOf(keys[i]));
        int tile;
        if (byArray)
        {
          // Tiles are stored one higher, so a cleared entry means "no tile yet".
          var known = tileOfStack![stack];
          if (known > 0 && scopeOfStack![stack] == scope)
          {
            tile = known - 1;
            tileOf[i] = tile;
            sizes[tile]++;
            anyStack = true;
            continue;
          }

          tile = tiles++;
          tileOfStack[stack] = tile + 1;
          scopeOfStack![stack] = scope;
        }
        else
        {
          if (open!.TryGetValue(stack, out var entry) && entry.Scope == scope)
          {
            tileOf[i] = entry.Tile;
            sizes[entry.Tile]++;
            anyStack = true;
            continue;
          }

          tile = tiles++;
          open[stack] = (scope, tile);
        }

        tileOf[i] = tile;
        sizes[tile] = 1;
      }

      if (!anyStack)
      {
        return Unfolded(members, keys, scopes, count);
      }

      var starts = new int[tiles + 1];
      for (var t = 0; t < tiles; t++)
      {
        starts[t + 1] = starts[t] + sizes[t];
      }

      // The sizes buffer becomes the fill cursor of each tile.
      var cursor = sizes;
      Array.Copy(starts, cursor, tiles);
      var ordered = new int[count];
      var leadKeys = ArrayPool<long>.Shared.Rent(Math.Max(tiles, 1));
      var leadScopes = scopes is null ? null : ArrayPool<int>.Shared.Rent(Math.Max(tiles, 1));
      for (var i = 0; i < count; i++)
      {
        var tile = tileOf[i];
        var at = cursor[tile]++;
        ordered[at] = members[i];
        if (at == starts[tile])
        {
          leadKeys[tile] = keys[i];
          if (leadScopes is not null)
          {
            leadScopes[tile] = scopes![i];
          }
        }
      }

      var covers = new int[tiles];
      for (var t = 0; t < tiles; t++)
      {
        var best = starts[t];
        for (var j = starts[t] + 1; j < starts[t + 1]; j++)
        {
          if (coverScores[ordered[j]] > coverScores[ordered[best]])
          {
            best = j;
          }
        }

        covers[t] = best - starts[t];
      }

      return new Tiles(ordered, starts, covers, leadKeys, leadScopes, tiles, ownsLeads: true);
    }
    finally
    {
      ArrayPool<int>.Shared.Return(tileOf);
      ArrayPool<int>.Shared.Return(sizes);
      if (tileOfStack is not null)
      {
        ArrayPool<int>.Shared.Return(tileOfStack);
        ArrayPool<int>.Shared.Return(scopeOfStack!);
      }
    }
  }

  /// <summary>Every member its own tile; the leads are the members' own keys and scopes.</summary>
  private static Tiles Unfolded(int[] members, long[] keys, int[]? scopes, int count)
  {
    var starts = new int[count + 1];
    for (var i = 0; i <= count; i++)
    {
      starts[i] = i;
    }

    return new Tiles(members.AsSpan(0, count).ToArray(), starts, new int[count], keys, scopes, count, ownsLeads: false);
  }

  /// <summary>Year, month and day sections by the capture date of each tile's first member; undated tiles end in "none".</summary>
  private static IReadOnlyList<LibrarySection> DateSections(Tiles tiles)
  {
    var levels = new[] { new List<LibrarySection>(), new List<LibrarySection>(), new List<LibrarySection>() };
    if (tiles.Count == 0)
    {
      return Array.Empty<LibrarySection>();
    }

    // The open section of each level: its key, its date (none for undated), its first tile and its item count.
    var openKey = new int[3];
    var openDate = new DateOnly?[3];
    var openFirst = new int[3];
    var openItems = new int[3];
    var lastDay = int.MinValue;
    var date = default(DateOnly);

    void Close(int level, int endTile)
    {
      var label = openDate[level] is not { } day
          ? "none"
          : level == 0 ? day.Year.ToString("D4", CultureInfo.InvariantCulture)
          : level == 1 ? day.ToString("yyyy-MM", CultureInfo.InvariantCulture)
          : day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
      levels[level].Add(new LibrarySection((LibrarySectionLevel)level, label, openFirst[level], endTile - openFirst[level], openItems[level]));
    }

    for (var t = 0; t < tiles.Count; t++)
    {
      var key = tiles.LeadKeys[t];
      var size = tiles.Starts[t + 1] - tiles.Starts[t];
      var dayKey = key == CaptureSortKey.Undated ? int.MinValue : CaptureSortKey.DayNumberOf(key);
      if (t > 0 && dayKey == openKey[2])
      {
        // The same day as the tile before: every open section just grows.
        openItems[0] += size;
        openItems[1] += size;
        openItems[2] += size;
        continue;
      }

      int yearKey, monthKey;
      DateOnly? dated = null;
      if (key == CaptureSortKey.Undated)
      {
        yearKey = monthKey = int.MinValue;
      }
      else
      {
        if (dayKey != lastDay)
        {
          date = DateOnly.FromDayNumber(dayKey);
          lastDay = dayKey;
        }

        yearKey = date.Year;
        monthKey = date.Year * 12 + date.Month;
        dated = date;
      }

      var changedFrom = t == 0 ? 0 : openKey[0] != yearKey ? 0 : openKey[1] != monthKey ? 1 : openKey[2] != dayKey ? 2 : 3;
      for (var level = changedFrom; level < 3; level++)
      {
        if (t > 0)
        {
          Close(level, t);
        }

        openKey[level] = level == 0 ? yearKey : level == 1 ? monthKey : dayKey;
        openDate[level] = dated;
        openFirst[level] = t;
        openItems[level] = 0;
      }

      openItems[0] += size;
      openItems[1] += size;
      openItems[2] += size;
    }

    for (var level = 0; level < 3; level++)
    {
      Close(level, tiles.Count);
    }

    return levels.SelectMany(level => level).ToArray();
  }

  /// <summary>Best matches, Good matches and Also possible, by the tier of each tile's first member.</summary>
  private static IReadOnlyList<LibrarySection> TierSections(Tiles tiles)
  {
    var sections = new List<LibrarySection>();
    var currentTier = -1;
    var firstTile = 0;
    var itemCount = 0;
    for (var t = 0; t < tiles.Count; t++)
    {
      var tier = tiles.LeadScopes![t];
      if (tier != currentTier)
      {
        if (currentTier >= 0)
        {
          sections.Add(new LibrarySection(LibrarySectionLevel.Tier, TierKeys[currentTier], firstTile, t - firstTile, itemCount));
        }

        currentTier = tier;
        firstTile = t;
        itemCount = 0;
      }

      itemCount += tiles.Starts[t + 1] - tiles.Starts[t];
    }

    if (currentTier >= 0)
    {
      sections.Add(new LibrarySection(LibrarySectionLevel.Tier, TierKeys[currentTier], firstTile, tiles.Count - firstTile, itemCount));
    }

    return sections;
  }

  /// <summary>One section per group, by the group of each tile's first member.</summary>
  private static IReadOnlyList<LibrarySection> GroupSections(Tiles tiles, string[] groupKeys)
  {
    var sections = new List<LibrarySection>();
    var current = -1;
    var firstTile = 0;
    var itemCount = 0;
    for (var t = 0; t < tiles.Count; t++)
    {
      var group = tiles.LeadScopes![t];
      if (group != current)
      {
        if (current >= 0)
        {
          sections.Add(new LibrarySection(LibrarySectionLevel.Group, groupKeys[current], firstTile, t - firstTile, itemCount));
        }

        current = group;
        firstTile = t;
        itemCount = 0;
      }

      itemCount += tiles.Starts[t + 1] - tiles.Starts[t];
    }

    if (current >= 0)
    {
      sections.Add(new LibrarySection(LibrarySectionLevel.Group, groupKeys[current], firstTile, tiles.Count - firstTile, itemCount));
    }

    return sections;
  }

  private static (DateOnly? First, DateOnly? Last) DatedSpan(long[] keys, int count)
  {
    var min = long.MaxValue;
    var max = long.MinValue;
    for (var i = 0; i < count; i++)
    {
      var key = keys[i];
      if (key == CaptureSortKey.Undated)
      {
        continue;
      }

      min = Math.Min(min, key);
      max = Math.Max(max, key);
    }

    return min == long.MaxValue ? (null, null) : (CaptureSortKey.DayOf(min), CaptureSortKey.DayOf(max));
  }

  /// <summary>A group of a dimension grouping: its value, where its members sit in the scratch buffers, and its dated span.</summary>
  private sealed class Group
  {
    public Group(FacetNode node, int start, int size)
    {
      Node = node;
      Start = start;
      Size = size;
    }

    public FacetNode Node { get; }

    public int Start { get; }

    public int Size { get; }

    /// <summary>The key of the oldest dated member, or the largest key when none is dated, so such groups go last.</summary>
    public long Earliest { get; private set; } = long.MaxValue;

    /// <summary>The key of the newest dated member, or the smallest key when none is dated, so such groups go last.</summary>
    public long Latest { get; private set; } = long.MinValue;

    public void Dated(long earliest, long latest)
    {
      Earliest = earliest;
      Latest = latest;
    }
  }

  /// <summary>
  /// The members of a result in display order before stacks fold, with their sort keys, stacks and,
  /// for match tiers and groups, fold scopes; in pooled buffers.
  /// </summary>
  private readonly struct Placement
  {
    private Placement(int length, bool withScopes, string[]? groupKeys)
    {
      Length = length;
      Members = ArrayPool<int>.Shared.Rent(Math.Max(length, 1));
      Keys = ArrayPool<long>.Shared.Rent(Math.Max(length, 1));
      Stacks = ArrayPool<int>.Shared.Rent(Math.Max(length, 1));
      Scopes = withScopes ? ArrayPool<int>.Shared.Rent(Math.Max(length, 1)) : null;
      GroupKeys = groupKeys;
    }

    public int Length { get; }

    public int[] Members { get; }

    public long[] Keys { get; }

    public int[] Stacks { get; }

    /// <summary>The tier or group of each member; none under the date grouping, which folds inside days.</summary>
    public int[]? Scopes { get; }

    /// <summary>The section key of each group, when the scopes are groups.</summary>
    public string[]? GroupKeys { get; }

    public static Placement Rent(int length, bool withScopes, string[]? groupKeys = null) => new(length, withScopes, groupKeys);

    public void Return()
    {
      if (Members is null)
      {
        return;
      }

      ArrayPool<int>.Shared.Return(Members);
      ArrayPool<long>.Shared.Return(Keys);
      ArrayPool<int>.Shared.Return(Stacks);
      if (Scopes is not null)
      {
        ArrayPool<int>.Shared.Return(Scopes);
      }
    }
  }

  /// <summary>
  /// The tiles of a result: members grouped by tile, where each tile starts, its cover, and the sort
  /// key and fold scope of each tile's first member. Pooled lead arrays go back with <see cref="ReturnLeads"/>.
  /// </summary>
  private readonly struct Tiles
  {
    private readonly bool ownsLeads;

    public Tiles(int[] members, int[] starts, int[] covers, long[] leadKeys, int[]? leadScopes, int count, bool ownsLeads)
    {
      Members = members;
      Starts = starts;
      Covers = covers;
      LeadKeys = leadKeys;
      LeadScopes = leadScopes;
      Count = count;
      this.ownsLeads = ownsLeads;
    }

    public int[] Members { get; }

    public int[] Starts { get; }

    public int[] Covers { get; }

    public long[] LeadKeys { get; }

    /// <summary>The fold scope of each tile's first member: its tier or group; none under the date grouping.</summary>
    public int[]? LeadScopes { get; }

    public int Count { get; }

    public void ReturnLeads()
    {
      if (ownsLeads)
      {
        ArrayPool<long>.Shared.Return(LeadKeys);
        if (LeadScopes is not null)
        {
          ArrayPool<int>.Shared.Return(LeadScopes);
        }
      }
    }
  }

  /// <summary>One node to count against the set of items that pass every other dimension.</summary>
  private sealed record CountTask(FacetDimension? Dimension, int Handle, DenseOrdinalSet? Others);

  /// <summary>The scope, pass sets and result of one query, with the "every other dimension" sets built on demand.</summary>
  private sealed class Evaluation
  {
    private readonly List<(FacetDimension Dimension, DenseOrdinalSet Set)> passes = new();
    private readonly Dictionary<FacetDimension, int> passIndex = new();
    private readonly List<(FacetDimension Dimension, int Handle)> veiling = new();
    private readonly Dictionary<FacetDimension, DenseOrdinalSet> othersCache = new();
    private readonly int wordCount;
    private DenseOrdinalSet[]? prefix;
    private DenseOrdinalSet[]? suffix;

    public Evaluation(FacetIndex index, LibraryQuery query, CancellationToken cancellationToken)
    {
      Index = index;
      Query = query;
      CancellationToken = cancellationToken;
      wordCount = index.WordCount;
      ScopeBase = DenseOrdinalSet.From(index.Items, wordCount);
      BuildScope();
      Scope = BuildVeiledScope();
      BuildPasses();
      Result = Scope.Clone();
      foreach (var (_, set) in passes)
      {
        Result.IntersectWith(set);
      }
    }

    public FacetIndex Index { get; }

    public LibraryQuery Query { get; }

    public CancellationToken CancellationToken { get; }

    /// <summary>The minnex items in scope before the veil of hidden values.</summary>
    public DenseOrdinalSet ScopeBase { get; }

    /// <summary>The minnex items in scope.</summary>
    public DenseOrdinalSet Scope { get; }

    /// <summary>The minnex items that pass every dimension: what every count, value and suggestion is made from.</summary>
    public DenseOrdinalSet Result { get; }

    /// <summary>The minnex items in scope that pass every dimension other than <paramref name="dimension"/>.</summary>
    public DenseOrdinalSet OthersFor(FacetDimension dimension)
    {
      if (!passIndex.TryGetValue(dimension, out var position))
      {
        return Result;
      }

      if (othersCache.TryGetValue(dimension, out var known))
      {
        return known;
      }

      BuildPrefixAndSuffix();
      var others = position == 0 ? Scope.Clone() : prefix![position - 1].Clone();
      if (position + 1 < passes.Count)
      {
        others.IntersectWith(suffix![position + 1]);
      }

      othersCache[dimension] = others;
      return others;
    }

    /// <summary>Whether a value is hidden and this is not its own page: its minnex items are veiled, and it is in no count.</summary>
    public bool IsVeiling(FacetDimension dimension, int handle) => handle != 0 && veiling.Contains((dimension, handle));

    private void BuildScope()
    {
      foreach (var reference in Query.Scope.Nodes)
      {
        var dimension = Index.DimensionOf(reference.Dimension);
        if (dimension is null || !dimension.TryGetHandle(reference.NodeId, out var handle) || handle == 0)
        {
          ScopeBase.Clear();
          return;
        }

        ScopeBase.IntersectWith(dimension.Subtree(handle));
      }

      foreach (var set in Query.Scope.Sets)
      {
        ScopeBase.IntersectWith(set);
      }

      if (Query.Search is { } search)
      {
        var found = new DenseOrdinalSet(wordCount);
        foreach (var ordinal in search.Ordinals)
        {
          if (ordinal >= 0 && ordinal >> 6 < wordCount)
          {
            found.Add(ordinal);
          }
        }

        ScopeBase.IntersectWith(found);
      }

      // A chosen value of a dimension the index does not have matches no minnex item.
      foreach (var (key, selection) in Query.Selections)
      {
        if (selection.Selected.Count > 0 && Index.DimensionOf(key) is null)
        {
          ScopeBase.Clear();
          return;
        }
      }
    }

    private DenseOrdinalSet BuildVeiledScope()
    {
      if (Query.IncludeVeiled)
      {
        return ScopeBase;
      }

      foreach (var dimension in Index.DimensionList)
      {
        if (!dimension.Definition.Has(FacetDimensionOptions.HiddenValuesVeilItems) || !dimension.HasHiddenNodes)
        {
          continue;
        }

        // A hidden value's veil lifts only on its own page (a scope node): chosen, it matches nothing, so a saved
        // selection never brings a hidden person back.
        var lifted = new HashSet<int>();
        foreach (var reference in Query.Scope.Nodes)
        {
          if (string.Equals(reference.Dimension, dimension.Key, StringComparison.Ordinal) && dimension.TryGetHandle(reference.NodeId, out var handle))
          {
            lifted.Add(handle);
          }
        }

        foreach (var node in dimension.Nodes)
        {
          if (!node.Removed && (node.Flags & FacetNodeFlags.Hidden) != 0 && !lifted.Contains(node.Handle))
          {
            veiling.Add((dimension, node.Handle));
          }
        }
      }

      if (veiling.Count == 0)
      {
        return ScopeBase;
      }

      var scope = ScopeBase.Clone();
      foreach (var (dimension, handle) in veiling)
      {
        scope.ExceptWith(dimension.Subtree(handle));
      }

      return scope;
    }

    private void BuildPasses()
    {
      foreach (var dimension in Index.DimensionList)
      {
        CancellationToken.ThrowIfCancellationRequested();
        DenseOrdinalSet? pass = null;
        if (Query.Selections.TryGetValue(dimension.Key, out var selection) && !selection.IsEmpty)
        {
          pass = SelectionPass(dimension, selection);
        }
        else if (!Query.IncludeVeiled && dimension.DefaultExclusions.Length > 0 && !Query.LiftedDefaults.Contains(dimension.Key))
        {
          pass = new DenseOrdinalSet(wordCount);
          pass.Fill();
          foreach (var handle in dimension.DefaultExclusions)
          {
            pass.ExceptWith(dimension.Subtree(handle));
          }
        }

        if (pass is not null)
        {
          passIndex[dimension] = passes.Count;
          passes.Add((dimension, pass));
        }
      }
    }

    private DenseOrdinalSet SelectionPass(FacetDimension dimension, FacetSelection selection)
    {
      var excludedIds = new HashSet<string>(selection.Excluded, StringComparer.Ordinal);
      var chosen = new List<int>();
      var unknownChosen = false;
      foreach (var id in selection.Selected)
      {
        if (excludedIds.Contains(id))
        {
          continue;
        }

        if (dimension.TryGetHandle(id, out var handle) && handle != 0)
        {
          chosen.Add(handle);
        }
        else
        {
          unknownChosen = true;
        }
      }

      var pass = new DenseOrdinalSet(wordCount);
      if (chosen.Count == 0)
      {
        // With only values left out, everything else passes, items without a value included; a
        // chosen value that no longer exists matches nothing.
        if (!unknownChosen)
        {
          pass.Fill();
        }
      }
      else if (!dimension.Definition.Grouped)
      {
        foreach (var handle in chosen)
        {
          pass.UnionWith(dimension.Subtree(handle));
        }
      }
      else
      {
        var first = true;
        foreach (var group in chosen.GroupBy(handle => dimension.Nodes[handle].Group))
        {
          var within = first ? pass : new DenseOrdinalSet(wordCount);
          foreach (var handle in group)
          {
            within.UnionWith(dimension.Subtree(handle));
          }

          if (!first)
          {
            pass.IntersectWith(within);
          }

          first = false;
        }
      }

      foreach (var id in selection.Excluded)
      {
        if (dimension.TryGetHandle(id, out var handle) && handle != 0)
        {
          pass.ExceptWith(dimension.Subtree(handle));
        }
      }

      return pass;
    }

    private void BuildPrefixAndSuffix()
    {
      if (prefix is not null)
      {
        return;
      }

      var count = passes.Count;
      prefix = new DenseOrdinalSet[count];
      suffix = new DenseOrdinalSet[count];
      for (var i = 0; i < count; i++)
      {
        var set = i == 0 ? Scope.Clone() : prefix[i - 1].Clone();
        set.IntersectWith(passes[i].Set);
        prefix[i] = set;
      }

      for (var i = count - 1; i >= 0; i--)
      {
        var set = passes[i].Set.Clone();
        if (i + 1 < count)
        {
          set.IntersectWith(suffix[i + 1]);
        }

        suffix[i] = set;
      }
    }
  }
}
