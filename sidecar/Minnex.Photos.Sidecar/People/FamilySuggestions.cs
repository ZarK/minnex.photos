namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// A link that follows from the links given, offered as a question: "A is B's kind", with the two or three links it
/// follows from. A suggestion and its inverse are one suggestion.
/// </summary>
public sealed record FamilySuggestion(int A, int B, RelationshipKind Kind, IReadOnlyList<PersonLink> Because)
{
  /// <summary>The suggestion key "a|b|kind", as a dismissal stores it.</summary>
  public string Key => $"{A}|{B}|{RelationshipKinds.KeyOf(Kind)}";
}

/// <summary>A dismissed family suggestion. It matches the suggestion and its inverse.</summary>
public readonly record struct LinkRejection(int A, int B, RelationshipKind Kind);

public static class FamilySuggestions
{
  /// <summary>
  /// The links that follow from the links given, between two persons with no link yet:
  /// a partner of a parent may be a parent; children of one parent are siblings; a parent's parent is a
  /// grandparent; a parent's sibling is an aunt or uncle, and their children cousins; two parents of one child are
  /// often partners; siblings share parents; a sibling's sibling is a sibling. A dismissed suggestion (either
  /// direction) is never offered again. Links to persons who are not live (merged or removed) do not count.
  /// </summary>
  public static IReadOnlyList<FamilySuggestion> Compute(
          IEnumerable<PersonLink> links,
          IEnumerable<LinkRejection> rejections,
          Func<int, bool>? isLive = null)
  {
    var graph = new RelationshipGraph(links, isLive);
    var no = rejections.Select(r => (r.A, r.B, r.Kind)).ToHashSet();
    var parentsOf = new Dictionary<int, List<int>>();
    var childrenOf = new Dictionary<int, List<int>>();
    var partnersOf = new Dictionary<int, List<int>>();
    var siblingsOf = new Dictionary<int, List<int>>();
    foreach (var link in graph.Links)
    {
      switch (link.Kind)
      {
        case RelationshipKind.Parent:
          Add(parentsOf, link.B, link.A);
          Add(childrenOf, link.A, link.B);
          break;
        case RelationshipKind.Child:
          Add(parentsOf, link.A, link.B);
          Add(childrenOf, link.B, link.A);
          break;
        case RelationshipKind.Partner:
          Add(partnersOf, link.A, link.B);
          Add(partnersOf, link.B, link.A);
          break;
        case RelationshipKind.Sibling:
          Add(siblingsOf, link.A, link.B);
          Add(siblingsOf, link.B, link.A);
          break;
      }
    }

    var result = new List<FamilySuggestion>();
    var seen = new HashSet<(int, int, RelationshipKind)>();
    void Say(int a, int b, RelationshipKind kind, params PersonLink[] because)
    {
      if (a == b || graph.AreLinked(a, b))
      {
        return;
      }

      var inverse = (b, a, RelationshipKinds.Inverse(kind));
      if (seen.Contains((a, b, kind)) || seen.Contains(inverse) || no.Contains((a, b, kind)) || no.Contains(inverse))
      {
        return;
      }

      seen.Add((a, b, kind));
      result.Add(new FamilySuggestion(a, b, kind, because));
    }

    static List<int> All(Dictionary<int, List<int>> map, int key) => map.GetValueOrDefault(key) ?? [];

    foreach (var (child, parents) in parentsOf)
    {
      foreach (var parent in parents)
      {
        foreach (var partner in All(partnersOf, parent))
        {
          Say(partner, child, RelationshipKind.Parent, new(child, parent, RelationshipKind.Child), new(partner, parent, RelationshipKind.Partner));
        }

        foreach (var other in All(childrenOf, parent))
        {
          if (other != child)
          {
            Say(other, child, RelationshipKind.Sibling, new(child, parent, RelationshipKind.Child), new(other, parent, RelationshipKind.Child));
          }
        }

        foreach (var grandparent in All(parentsOf, parent))
        {
          Say(grandparent, child, RelationshipKind.Grandparent, new(parent, child, RelationshipKind.Parent), new(grandparent, parent, RelationshipKind.Parent));
        }

        foreach (var auntOrUncle in All(siblingsOf, parent))
        {
          Say(auntOrUncle, child, RelationshipKind.AuntOrUncle, new(parent, child, RelationshipKind.Parent), new(auntOrUncle, parent, RelationshipKind.Sibling));
          foreach (var cousin in All(childrenOf, auntOrUncle))
          {
            Say(
                    cousin,
                    child,
                    RelationshipKind.Cousin,
                    new(parent, child, RelationshipKind.Parent),
                    new(auntOrUncle, parent, RelationshipKind.Sibling),
                    new(auntOrUncle, cousin, RelationshipKind.Parent));
          }
        }
      }

      for (var x = 0; x < parents.Count; x++)
      {
        for (var y = x + 1; y < parents.Count; y++)
        {
          Say(parents[x], parents[y], RelationshipKind.Partner, new(parents[x], child, RelationshipKind.Parent), new(parents[y], child, RelationshipKind.Parent));
        }
      }
    }

    foreach (var (a, siblings) in siblingsOf)
    {
      foreach (var b in siblings)
      {
        foreach (var parent in All(parentsOf, a))
        {
          Say(parent, b, RelationshipKind.Parent, new(parent, a, RelationshipKind.Parent), new(b, a, RelationshipKind.Sibling));
        }

        foreach (var c in All(siblingsOf, b))
        {
          if (c != a)
          {
            Say(c, a, RelationshipKind.Sibling, new(b, a, RelationshipKind.Sibling), new(c, b, RelationshipKind.Sibling));
          }
        }
      }
    }

    return result;
  }

  private static void Add(Dictionary<int, List<int>> map, int key, int value)
  {
    if (!map.TryGetValue(key, out var list))
    {
      list = [];
      map[key] = list;
    }

    if (!list.Contains(value))
    {
      list.Add(value);
    }
  }
}
