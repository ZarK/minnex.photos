// The selection of one dimension: the values chosen and the values left out. A chosen value includes
// its whole subtree except the subtrees of values left out below it; values left out on their own
// mean "everything else". The display state of a value and what a click or a leave-out does to a
// selection follow the filter panel's rules, so the panel and the engine work from one table of
// cases. Both lists keep the order the values were chosen in, which is the order of the chips.

namespace Minnex.Photos.Sidecar;

/// <summary>How a value shows in the filter panel under a selection.</summary>
internal enum FacetValueState
{
  /// <summary>Nothing chosen or left out at or around the value.</summary>
  None,

  /// <summary>Chosen, with nothing left out below it.</summary>
  Selected,

  /// <summary>Chosen with something left out below it, or not chosen with something chosen below it.</summary>
  Partial,

  /// <summary>Not chosen itself, but under a chosen value and not left out.</summary>
  Inherited,

  /// <summary>Left out.</summary>
  Excluded,
}

/// <summary>The chosen and the left-out value ids of one dimension.</summary>
internal sealed record FacetSelection(IReadOnlyList<string> Selected, IReadOnlyList<string> Excluded)
{
  public static FacetSelection Empty { get; } = new(Array.Empty<string>(), Array.Empty<string>());

  public bool IsEmpty => Selected.Count == 0 && Excluded.Count == 0;

  public static FacetSelection Of(IEnumerable<string>? selected = null, IEnumerable<string>? excluded = null) =>
      new((selected ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray(), (excluded ?? Array.Empty<string>()).Distinct(StringComparer.Ordinal).ToArray());

  /// <summary>The display state of a value. A value the tree does not hold has no ancestors or descendants.</summary>
  internal FacetValueState StateOf(FacetDimension dimension, string id)
  {
    var selected = new HashSet<string>(Selected, StringComparer.Ordinal);
    var excluded = new HashSet<string>(Excluded, StringComparer.Ordinal);
    return StateOf(dimension, id, selected, excluded);
  }

  /// <summary>
  /// A click on a value: none or partial becomes chosen, chosen becomes none, inherited becomes
  /// left out under its chosen parent, left out is taken back. Choices and left-outs below the value
  /// are cleared, and a value left out under a chosen value goes when that value is no longer chosen.
  /// </summary>
  internal FacetSelection Toggle(FacetDimension dimension, string id)
  {
    var before = new HashSet<string>(Selected, StringComparer.Ordinal);
    var excludedBefore = new HashSet<string>(Excluded, StringComparer.Ordinal);
    var selected = new List<string>(Selected);
    var excluded = new List<string>(Excluded);
    var state = StateOf(dimension, id, before, excludedBefore);
    switch (state)
    {
      case FacetValueState.Selected:
        selected.Remove(id);
        ClearBelow(dimension, id, selected, excluded);
        break;
      case FacetValueState.Inherited:
        AddOnce(excluded, id);
        ClearBelow(dimension, id, selected, excluded);
        break;
      case FacetValueState.Excluded:
        excluded.Remove(id);
        break;
      default:
        AddOnce(selected, id);
        ClearBelow(dimension, id, selected, excluded);
        break;
    }

    var after = new HashSet<string>(selected, StringComparer.Ordinal);
    excluded.RemoveAll(value => HasSelectedAncestor(dimension, value, before) && !HasSelectedAncestor(dimension, value, after));
    return new FacetSelection(selected.ToArray(), excluded.ToArray());
  }

  /// <summary>
  /// Leaving a value out on its own ("everyone but Anna", "not screenshots"), or taking it back in:
  /// a left-out value is taken back; any other value is left out, stops being chosen, and every
  /// choice and left-out below it is cleared.
  /// </summary>
  internal FacetSelection Exclude(FacetDimension dimension, string id)
  {
    var selected = new List<string>(Selected);
    var excluded = new List<string>(Excluded);
    if (excluded.Remove(id))
    {
      return new FacetSelection(selected.ToArray(), excluded.ToArray());
    }

    AddOnce(excluded, id);
    selected.Remove(id);
    ClearBelow(dimension, id, selected, excluded);
    return new FacetSelection(selected.ToArray(), excluded.ToArray());
  }

  private static FacetValueState StateOf(FacetDimension dimension, string id, HashSet<string> selected, HashSet<string> excluded)
  {
    if (selected.Contains(id))
    {
      return Descendants(dimension, id).Any(excluded.Contains) ? FacetValueState.Partial : FacetValueState.Selected;
    }

    if (excluded.Contains(id))
    {
      return FacetValueState.Excluded;
    }

    if (HasSelectedAncestor(dimension, id, selected) && !BlockedByExclusion(dimension, id, excluded))
    {
      return FacetValueState.Inherited;
    }

    var anyBelow = Descendants(dimension, id).Any(
        below => selected.Contains(below) || (HasSelectedAncestor(dimension, below, selected) && !BlockedByExclusion(dimension, below, excluded)));
    return anyBelow ? FacetValueState.Partial : FacetValueState.None;
  }

  private static void AddOnce(List<string> values, string id)
  {
    if (!values.Contains(id))
    {
      values.Add(id);
    }
  }

  private static void ClearBelow(FacetDimension dimension, string id, List<string> selected, List<string> excluded)
  {
    var below = new HashSet<string>(Descendants(dimension, id), StringComparer.Ordinal);
    if (below.Count == 0)
    {
      return;
    }

    selected.RemoveAll(below.Contains);
    excluded.RemoveAll(below.Contains);
  }

  private static IEnumerable<string> Ancestors(FacetDimension dimension, string id)
  {
    if (!dimension.TryGetHandle(id, out var handle))
    {
      yield break;
    }

    for (var current = dimension.Nodes[handle].Parent; current > 0; current = dimension.Nodes[current].Parent)
    {
      yield return dimension.Nodes[current].Id;
    }
  }

  private static IEnumerable<string> Descendants(FacetDimension dimension, string id)
  {
    if (!dimension.TryGetHandle(id, out var handle))
    {
      yield break;
    }

    foreach (var member in dimension.SubtreeHandles(handle))
    {
      if (member != handle)
      {
        yield return dimension.Nodes[member].Id;
      }
    }
  }

  private static bool HasSelectedAncestor(FacetDimension dimension, string id, HashSet<string> selected) =>
      Ancestors(dimension, id).Any(selected.Contains);

  private static bool BlockedByExclusion(FacetDimension dimension, string id, HashSet<string> excluded) =>
      excluded.Contains(id) || Ancestors(dimension, id).Any(excluded.Contains);
}
