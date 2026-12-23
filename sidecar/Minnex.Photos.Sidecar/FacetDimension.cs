// The dimensions of the facet index. A dimension is a tree of values (nodes) with stable semantic
// ids such as "date:2024-05-17" or "camera:lens:tele". Each minnex item holds zero or more values of
// a dimension (its leaves); an item "is in" a node when one of its leaves is the node or lies
// below it. Every node keeps the set of items that hold it as a leaf; the set of items in a node's
// whole subtree is the union of those sets, computed when first needed and kept current by the
// index's batches afterwards.

namespace Minnex.Photos.Sidecar;

/// <summary>How the values of a dimension combine in a selection.</summary>
internal enum FacetDimensionKind
{
  /// <summary>One level of values.</summary>
  Flat,

  /// <summary>A tree of values; choosing a value chooses everything under it.</summary>
  Hierarchy,

  /// <summary>A tree whose top-level values are groups: choices within one group widen, choices in different groups narrow.</summary>
  Grouped,
}

/// <summary>What the filter panel does with a dimension, and the veil rules it carries.</summary>
[Flags]
internal enum FacetDimensionOptions
{
  None = 0,

  /// <summary>Rows keep the tree order instead of the order of their counts.</summary>
  NaturalOrder = 1,

  /// <summary>A minnex item can hold several values of the dimension.</summary>
  MultiValued = 2,

  /// <summary>The panel shows the section collapsed until the user opens it.</summary>
  CollapsedByDefault = 4,

  /// <summary>The dimension has no section; its values are reached through suggestions and facets only.</summary>
  Hidden = 8,

  /// <summary>A minnex item that holds a hidden value (a hidden person) is veiled unless that value is asked for.</summary>
  HiddenValuesVeilItems = 16,
}

/// <summary>How the filter panel draws the values of a dimension.</summary>
internal enum FacetPresentation
{
  Rows,
  Calendar,
  Faces,
  Swatches,
  Thumbnails,
  Glyphs,
}

/// <summary>What a node is, beyond its place in the tree.</summary>
[Flags]
internal enum FacetNodeFlags
{
  None = 0,

  /// <summary>The value holds the minnex items with no other value in the dimension ("No date", "Nobody named").</summary>
  Missing = 1,

  /// <summary>A hidden person: minnex items holding the value are veiled unless it is asked for.</summary>
  Hidden = 2,

  /// <summary>The values under it are steps of one range (sizes, lengths, zooms): they read in their own order, not by count.</summary>
  OrderedChildren = 4,
}

/// <summary>A dimension of the facet index, as the filter panel and the chips need it.</summary>
/// <param name="Key">The stable dimension id, for example "date" or "person". It is also the id of the dimension's root.</param>
/// <param name="Label">The section label, for example "Dates".</param>
/// <param name="ChipTag">The singular tag of a chip, for example "Date".</param>
internal sealed record FacetDimensionDefinition(
    string Key,
    string Label,
    string ChipTag,
    FacetDimensionKind Kind,
    FacetDimensionOptions Options = FacetDimensionOptions.None,
    FacetPresentation Presentation = FacetPresentation.Rows)
{
  public bool Grouped => Kind == FacetDimensionKind.Grouped;

  public bool Has(FacetDimensionOptions option) => (Options & option) == option;
}

/// <summary>A node to add or change: its id, label, parent and place among its siblings.</summary>
/// <param name="ParentId">The parent node id, or null for a top-level node.</param>
/// <param name="Order">The place among siblings in the tree's natural order; ties keep the order the nodes were added in.</param>
/// <param name="Note">A short text after the label, for example the camera model of a pixel size.</param>
/// <param name="Swatch">A colour as "#rrggbb" for colour values.</param>
internal sealed record FacetNodeSpec(
    string Id,
    string Label,
    string? ParentId = null,
    long Order = 0,
    string? Note = null,
    string? Swatch = null,
    FacetNodeFlags Flags = FacetNodeFlags.None);

/// <summary>A node as read from the index.</summary>
/// <param name="GroupId">The top-level node the node belongs to in a grouped dimension, or null.</param>
internal sealed record FacetNodeInfo(
    string Dimension,
    string Id,
    string Label,
    string? ParentId,
    long Order,
    string? Note,
    string? Swatch,
    FacetNodeFlags Flags,
    bool HasChildren,
    string? GroupId);

/// <summary>One value of a dimension and the minnex items that hold it as a leaf.</summary>
internal sealed class FacetNode
{
  public FacetNode(int handle, string id, long sequence)
  {
    Handle = handle;
    Id = id;
    Sequence = sequence;
  }

  public int Handle { get; }

  public string Id { get; }

  /// <summary>The order in which the node was added; it breaks ties of <see cref="Order"/>.</summary>
  public long Sequence { get; }

  public int Parent { get; set; } = -1;

  public List<int> Children { get; } = new();

  public string Label { get; set; } = string.Empty;

  /// <summary>The label in lower case, for suggestions.</summary>
  public string LabelKey { get; set; } = string.Empty;

  public long Order { get; set; }

  public string? Note { get; set; }

  public string? Swatch { get; set; }

  public FacetNodeFlags Flags { get; set; }

  /// <summary>The top-level node above this node (itself when it is top-level), or -1 for the root.</summary>
  public int Group { get; set; } = -1;

  public bool Removed { get; set; }

  /// <summary>The minnex items that hold this node as one of their leaves.</summary>
  public OrdinalBitmap Members { get; set; } = new();

  /// <summary>The union of the members of the whole subtree, while it is known.</summary>
  public OrdinalBitmap? SubtreeMembers;

  /// <summary>The index version of the last change to the node or its members.</summary>
  public long Stamp { get; set; }
}

/// <summary>A dimension of the facet index: its definition and its tree of nodes.</summary>
internal sealed class FacetDimension
{
  private readonly Dictionary<string, int> handles = new(StringComparer.Ordinal);
  private long nextSequence;
  private int hiddenNodes;
  private int[]? nameRanks;

  public FacetDimension(FacetDimensionDefinition definition)
  {
    Definition = definition;
    var root = new FacetNode(0, definition.Key, nextSequence++) { Label = definition.Label, LabelKey = definition.Label.ToLowerInvariant() };
    Nodes.Add(root);
    handles[definition.Key] = 0;
  }

  public FacetDimensionDefinition Definition { get; set; }

  public string Key => Definition.Key;

  /// <summary>Every node by handle; handle 0 is the root. Removed nodes stay as tombstones so handles never move.</summary>
  public List<FacetNode> Nodes { get; } = new();

  public FacetNode Root => Nodes[0];

  /// <summary>The nodes whose minnex items the dimension keeps out while nothing in it is chosen.</summary>
  public int[] DefaultExclusions { get; set; } = Array.Empty<int>();

  /// <summary>Whether any node is flagged hidden, so the veil of hidden values has work to do.</summary>
  public bool HasHiddenNodes => hiddenNodes > 0;

  /// <summary>The index version of the last change to the definition or the default exclusions.</summary>
  public long Stamp { get; set; }

  /// <summary>The index version that changes made now are stamped with.</summary>
  public long ChangeStamp { get; set; }

  /// <summary>Removed node ids with the index version that removed them.</summary>
  public List<(string Id, long Stamp)> RemovedNodes { get; } = new();

  public bool TryGetHandle(string id, out int handle) => handles.TryGetValue(id, out handle);

  public FacetNode? Find(string id) => handles.TryGetValue(id, out var handle) ? Nodes[handle] : null;

  /// <summary>
  /// Adds a node under a parent, or changes an existing node. Returns the node. A node restored from
  /// a snapshot passes its saved <paramref name="sequence"/>, so nodes added later still sort after it.
  /// </summary>
  public FacetNode Upsert(FacetNodeSpec spec, long? sequence = null)
  {
    if (string.Equals(spec.Id, Key, StringComparison.Ordinal))
    {
      throw new InvalidOperationException($"The node id '{spec.Id}' is the id of the root of dimension '{Key}'.");
    }

    var parentHandle = 0;
    if (spec.ParentId is not null && !handles.TryGetValue(spec.ParentId, out parentHandle))
    {
      throw new InvalidOperationException($"Dimension '{Key}' has no node '{spec.ParentId}' to hold '{spec.Id}'.");
    }

    if (!handles.TryGetValue(spec.Id, out var handle))
    {
      handle = Nodes.Count;
      var created = new FacetNode(handle, spec.Id, sequence ?? nextSequence);
      nextSequence = Math.Max(nextSequence, created.Sequence + 1);
      Apply(created, spec);
      created.Stamp = ChangeStamp;
      Nodes.Add(created);
      handles[spec.Id] = handle;
      Attach(handle, parentHandle);
      nameRanks = null;
      return created;
    }

    var node = Nodes[handle];
    var reordered = node.Order != spec.Order;
    if (!Apply(node, spec) && node.Parent == parentHandle)
    {
      return node;
    }

    if (node.Parent != parentHandle)
    {
      if (IsInSubtree(parentHandle, handle))
      {
        throw new InvalidOperationException($"Node '{spec.Id}' of dimension '{Key}' cannot move under its own subtree.");
      }

      InvalidateSubtreeChain(node.Parent);
      Nodes[node.Parent].Children.Remove(handle);
      Attach(handle, parentHandle);
    }
    else if (reordered)
    {
      var siblings = Nodes[node.Parent].Children;
      siblings.Remove(handle);
      siblings.Insert(InsertionIndex(siblings, node), handle);
    }

    node.Stamp = ChangeStamp;
    nameRanks = null;
    return node;
  }

  /// <summary>Removes a node without children. Its minnex items lose it as a leaf.</summary>
  public void Remove(string id)
  {
    if (!handles.TryGetValue(id, out var handle) || handle == 0)
    {
      throw new InvalidOperationException($"Dimension '{Key}' has no node '{id}' to remove.");
    }

    var node = Nodes[handle];
    if (node.Children.Count > 0)
    {
      throw new InvalidOperationException($"Node '{id}' of dimension '{Key}' still has values under it.");
    }

    InvalidateSubtreeChain(node.Parent);
    Nodes[node.Parent].Children.Remove(handle);
    handles.Remove(id);
    node.Removed = true;
    node.Members = new OrdinalBitmap();
    node.SubtreeMembers = null;
    if (DefaultExclusions.Contains(handle))
    {
      DefaultExclusions = DefaultExclusions.Where(candidate => candidate != handle).ToArray();
      Stamp = ChangeStamp;
    }

    RemovedNodes.Add((id, ChangeStamp));
    nameRanks = null;
    if ((node.Flags & FacetNodeFlags.Hidden) != 0)
    {
      hiddenNodes--;
    }
  }

  /// <summary>
  /// The place of a node when the nodes are ordered by label (A to Z, the invariant culture's
  /// order), ties by id. Worked out once until a node is added, changed or removed.
  /// </summary>
  public int NameRank(int handle)
  {
    var ranks = Volatile.Read(ref nameRanks);
    if (ranks is null)
    {
      var comparer = StringComparer.InvariantCulture;
      var ordered = Enumerable.Range(0, Nodes.Count).ToArray();
      Array.Sort(ordered, (a, b) =>
      {
        var byLabel = comparer.Compare(Nodes[a].Label, Nodes[b].Label);
        return byLabel != 0 ? byLabel : string.CompareOrdinal(Nodes[a].Id, Nodes[b].Id);
      });
      ranks = new int[Nodes.Count];
      for (var i = 0; i < ordered.Length; i++)
      {
        ranks[ordered[i]] = i;
      }

      ranks = Interlocked.CompareExchange(ref nameRanks, ranks, null) ?? ranks;
    }

    return ranks[handle];
  }

  /// <summary>
  /// The minnex items in a node: holding it or a node below it as a leaf. Readers may build the same
  /// set at the same time; the first one published is kept.
  /// </summary>
  public OrdinalBitmap Subtree(int handle)
  {
    var node = Nodes[handle];
    if (node.Children.Count == 0)
    {
      return node.Members;
    }

    var known = Volatile.Read(ref node.SubtreeMembers);
    if (known is not null)
    {
      return known;
    }

    var parts = new List<OrdinalBitmap>(node.Children.Count + 1) { node.Members };
    foreach (var child in node.Children)
    {
      parts.Add(Subtree(child));
    }

    var union = OrdinalBitmap.Union(parts);
    return Interlocked.CompareExchange(ref node.SubtreeMembers, union, null) ?? union;
  }

  /// <summary>How many nodes lie between a node and the root.</summary>
  public int DepthOf(int handle)
  {
    var depth = 0;
    for (var current = Nodes[handle].Parent; current >= 0; current = Nodes[current].Parent)
    {
      depth++;
    }

    return depth;
  }

  /// <summary>Whether <paramref name="handle"/> is <paramref name="ancestor"/> or lies below it.</summary>
  public bool IsInSubtree(int handle, int ancestor)
  {
    for (var current = handle; current >= 0; current = Nodes[current].Parent)
    {
      if (current == ancestor)
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>The node and every node below it, parents before children and siblings in tree order.</summary>
  public List<int> SubtreeHandles(int handle)
  {
    var result = new List<int>();
    var stack = new Stack<int>();
    stack.Push(handle);
    while (stack.Count > 0)
    {
      var current = stack.Pop();
      result.Add(current);
      var children = Nodes[current].Children;
      for (var i = children.Count - 1; i >= 0; i--)
      {
        stack.Push(children[i]);
      }
    }

    return result;
  }

  public FacetNodeInfo Describe(FacetNode node) => new(
      Key,
      node.Id,
      node.Label,
      node.Parent > 0 ? Nodes[node.Parent].Id : null,
      node.Order,
      node.Note,
      node.Swatch,
      node.Flags,
      node.Children.Count > 0,
      Definition.Grouped && node.Group > 0 ? Nodes[node.Group].Id : null);

  /// <summary>Forgets the cached subtree sets of a node and every node above it.</summary>
  public void InvalidateSubtreeChain(int handle)
  {
    for (var current = handle; current >= 0; current = Nodes[current].Parent)
    {
      Nodes[current].SubtreeMembers = null;
    }
  }

  /// <summary>Copies the spec onto the node. Returns false when nothing changed.</summary>
  private bool Apply(FacetNode node, FacetNodeSpec spec)
  {
    if (string.Equals(node.Label, spec.Label, StringComparison.Ordinal)
        && node.Order == spec.Order
        && string.Equals(node.Note, spec.Note, StringComparison.Ordinal)
        && string.Equals(node.Swatch, spec.Swatch, StringComparison.Ordinal)
        && node.Flags == spec.Flags)
    {
      return false;
    }

    var wasHidden = (node.Flags & FacetNodeFlags.Hidden) != 0;
    var isHidden = (spec.Flags & FacetNodeFlags.Hidden) != 0;
    hiddenNodes += (isHidden ? 1 : 0) - (wasHidden ? 1 : 0);
    node.Label = spec.Label;
    node.LabelKey = spec.Label.ToLowerInvariant();
    node.Order = spec.Order;
    node.Note = spec.Note;
    node.Swatch = spec.Swatch;
    node.Flags = spec.Flags;
    node.Stamp = ChangeStamp;
    return true;
  }

  private void Attach(int handle, int parentHandle)
  {
    var node = Nodes[handle];
    node.Parent = parentHandle;
    var siblings = Nodes[parentHandle].Children;
    siblings.Insert(InsertionIndex(siblings, node), handle);
    AssignGroups(handle, parentHandle == 0 ? handle : Nodes[parentHandle].Group);
    InvalidateSubtreeChain(parentHandle);
  }

  private void AssignGroups(int handle, int group)
  {
    foreach (var member in SubtreeHandles(handle))
    {
      Nodes[member].Group = group;
    }
  }

  private int InsertionIndex(List<int> siblings, FacetNode node)
  {
    int low = 0, high = siblings.Count;
    while (low < high)
    {
      var middle = (low + high) >>> 1;
      var other = Nodes[siblings[middle]];
      var before = other.Order < node.Order || (other.Order == node.Order && other.Sequence < node.Sequence);
      if (before)
      {
        low = middle + 1;
      }
      else
      {
        high = middle;
      }
    }

    return low;
  }
}
