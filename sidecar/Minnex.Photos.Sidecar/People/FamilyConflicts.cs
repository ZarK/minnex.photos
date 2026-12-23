namespace Minnex.Photos.Sidecar.People;

/// <summary>Why family links contradict each other.</summary>
public enum FamilyConflictKind
{
  /// <summary>A person has more than two parents.</summary>
  MoreThanTwoParents,

  /// <summary>The links put people in generations that do not fit: a cycle of parents, or a sibling who is also a parent.</summary>
  Generations,

  /// <summary>A stored in-law kind differs from the in-law the family gives for the same two people.</summary>
  InLaw,
}

/// <summary>Family links that contradict each other; the first link is the one most likely set by mistake.</summary>
public sealed record FamilyConflict(FamilyConflictKind Kind, IReadOnlyList<PersonLink> Links)
{
  /// <summary>The conflict's pairs, whatever their order, so the same contradiction is found once.</summary>
  public string Key => string.Join(";", Links.Select(link => $"{Math.Min(link.A, link.B)}-{Math.Max(link.A, link.B)}").Order(StringComparer.Ordinal));
}

/// <summary>
/// The contradictions among stored family links: more than two parents, generations that do not fit (a cycle of parents,
/// or a sibling, partner or cousin in another generation), and a stored in-law kind the family gives as another. The
/// unspecific in-law and the links that are not family say nothing about generations. Suggestions are not links and
/// are never part of a conflict.
/// </summary>
public static class FamilyConflicts
{
  /// <param name="links">The stored links.</param>
  /// <param name="setAt">When each link was set, a number that grows with time; a newer link is the likelier mistake.</param>
  public static IReadOnlyList<FamilyConflict> Find(IEnumerable<PersonLink> links, Func<PersonLink, long>? setAt = null)
  {
    var family = links.Where(link => link.A != link.B && RelationshipKinds.IsFamily(link.Kind)).Distinct().ToList();
    var found = new List<FamilyConflict>();

    foreach (var group in family
                 .Where(link => link.Kind is RelationshipKind.Parent or RelationshipKind.Child)
                 .GroupBy(link => link.Kind == RelationshipKind.Parent ? link.B : link.A)
                 .Where(group => group.Count() > 2))
    {
      found.Add(new FamilyConflict(FamilyConflictKind.MoreThanTwoParents, group.ToList()));
    }

    // Generations spread over a spanning forest; a link that does not fit closes a cycle with the path between its two.
    var placed = family.Where(link => link.Kind != RelationshipKind.InLaw).ToList();
    var adjacent = new Dictionary<int, List<(int Other, int Step, PersonLink Link)>>();
    foreach (var link in placed)
    {
      // A is B's kind: gen(A) = gen(B) + offset.
      var offset = RelationshipKinds.GenerationOffset(link.Kind);
      Add(adjacent, link.B, (link.A, offset, link));
      Add(adjacent, link.A, (link.B, -offset, link));
    }

    var generation = new Dictionary<int, int>();
    var via = new Dictionary<int, (int From, PersonLink Link)>();
    var tree = new HashSet<PersonLink>();
    foreach (var start in adjacent.Keys.Order())
    {
      if (!generation.TryAdd(start, 0))
      {
        continue;
      }

      var queue = new Queue<int>([start]);
      while (queue.Count > 0)
      {
        var person = queue.Dequeue();
        foreach (var (other, step, link) in adjacent[person])
        {
          if (generation.TryAdd(other, generation[person] + step))
          {
            via[other] = (person, link);
            tree.Add(link);
            queue.Enqueue(other);
          }
        }
      }
    }

    foreach (var link in placed.Where(link => !tree.Contains(link)))
    {
      if (generation[link.A] - generation[link.B] != RelationshipKinds.GenerationOffset(link.Kind))
      {
        found.Add(new FamilyConflict(FamilyConflictKind.Generations, [link, .. PathBetween(link.A, link.B, via)]));
      }
    }

    var graph = new RelationshipGraph(family);
    foreach (var link in family.Where(link => link.Kind is RelationshipKind.ParentInLaw or RelationshipKind.ChildInLaw or RelationshipKind.SiblingInLaw))
    {
      if (graph.InLawOf(link.A, link.B) is { } derived && derived != link.Kind)
      {
        found.Add(new FamilyConflict(FamilyConflictKind.InLaw, [link]));
      }
    }

    // Each conflict's links, the likeliest mistake first: the link in the most conflicts, then the newest.
    var count = found.SelectMany(conflict => conflict.Links.Distinct()).GroupBy(link => link).ToDictionary(group => group.Key, group => group.Count());
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var result = new List<FamilyConflict>();
    foreach (var conflict in found)
    {
      var ordered = conflict with
      {
        Links = conflict.Links.Distinct().OrderByDescending(link => count[link]).ThenByDescending(link => setAt?.Invoke(link) ?? 0).ToList(),
      };
      if (seen.Add(ordered.Key))
      {
        result.Add(ordered);
      }
    }

    return result;
  }

  /// <summary>The forest links between two people of one tree.</summary>
  private static List<PersonLink> PathBetween(int a, int b, Dictionary<int, (int From, PersonLink Link)> via)
  {
    List<(int Person, PersonLink? Link)> Up(int person)
    {
      var path = new List<(int, PersonLink?)> { (person, null) };
      while (via.TryGetValue(person, out var step))
      {
        path[^1] = (path[^1].Item1, step.Link);
        path.Add((step.From, null));
        person = step.From;
      }

      return path;
    }

    var fromA = Up(a);
    var fromB = Up(b);
    var onB = fromB.Select(entry => entry.Person).ToHashSet();
    var meet = fromA.First(entry => onB.Contains(entry.Person)).Person;
    var result = new List<PersonLink>();
    foreach (var path in new[] { fromA, fromB })
    {
      foreach (var (person, link) in path)
      {
        if (person == meet)
        {
          break;
        }

        result.Add(link!.Value);
      }
    }

    return result;
  }

  private static void Add<T>(Dictionary<int, List<T>> map, int key, T value)
  {
    if (!map.TryGetValue(key, out var list))
    {
      list = [];
      map[key] = list;
    }

    list.Add(value);
  }
}
