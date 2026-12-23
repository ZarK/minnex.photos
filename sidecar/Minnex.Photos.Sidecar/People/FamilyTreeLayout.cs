namespace Minnex.Photos.Sidecar.People;

/// <summary>A person in the family tree: their generation relative to the user, their row (oldest first) and column.</summary>
public readonly record struct FamilyTreeNode(int Person, int Generation, int Row, double Column);

/// <summary>A line in the tree; Suggestion is the family suggestion's key when the line is only suggested.</summary>
public readonly record struct FamilyTreeEdge(int From, int To, string? Suggestion);

public sealed record FamilyTree(
        int Me,
        IReadOnlyList<FamilyTreeNode> Nodes,
        IReadOnlyList<FamilyTreeEdge> ParentOf,
        IReadOnlyList<FamilyTreeEdge> Partners,
        IReadOnlyList<FamilyTreeEdge> Siblings,
        int Widest,
        int Rows);

/// <summary>
/// The family tree around the user: everyone connected to them by family links and by open family suggestions (the
/// latter drawn dashed), one row per generation, partners side by side and children under their parents.
/// </summary>
public static class FamilyTreeLayout
{
  public const int MaximumPasses = 40;
  public const int OrderingRounds = 6;

  /// <summary>
  /// Generations spread out from the user over the links (at most 40 passes; a person keeps the first generation
  /// found). No tree without the user or with fewer than 2 people. Six rounds, alternating top-down and bottom-up,
  /// sort each row by the average position of each person's parents and children (the user wins ties) and move
  /// confirmed partners next to each other; each row is then centred on the widest.
  /// </summary>
  public static FamilyTree? Build(int me, IEnumerable<PersonLink> links, IEnumerable<FamilySuggestion> suggestions, Func<int, bool>? isLive = null)
  {
    if (me < 0)
    {
      return null;
    }

    bool Live(int person) => isLive?.Invoke(person) ?? true;
    var edges = links
            .Where(link => RelationshipKinds.IsFamily(link.Kind) && Live(link.A) && Live(link.B))
            .Select(link => (link.A, link.B, link.Kind, Suggestion: (string?)null))
            .Concat(suggestions
                    .Where(s => RelationshipKinds.IsFamily(s.Kind) && Live(s.A) && Live(s.B))
                    .Select(s => (s.A, s.B, s.Kind, Suggestion: (string?)s.Key)))
            .ToArray();
    var generation = new Dictionary<int, int> { [me] = 0 };
    var order = new List<int> { me };
    for (var pass = 0; pass < MaximumPasses; pass++)
    {
      var changed = false;
      foreach (var (a, b, kind, _) in edges)
      {
        if (generation.TryGetValue(b, out var gb) && !generation.ContainsKey(a))
        {
          generation[a] = gb + RelationshipKinds.GenerationOffset(kind);
          order.Add(a);
          changed = true;
        }
        else if (generation.TryGetValue(a, out var ga) && !generation.ContainsKey(b))
        {
          generation[b] = ga - RelationshipKinds.GenerationOffset(kind);
          order.Add(b);
          changed = true;
        }
      }

      if (!changed)
      {
        break;
      }
    }

    if (generation.Count < 2)
    {
      return null;
    }

    var parentOf = new List<FamilyTreeEdge>();
    var partners = new List<FamilyTreeEdge>();
    var siblings = new List<FamilyTreeEdge>();
    foreach (var (a, b, kind, suggestion) in edges)
    {
      if (!generation.ContainsKey(a) || !generation.ContainsKey(b))
      {
        continue;
      }

      switch (kind)
      {
        case RelationshipKind.Parent:
          parentOf.Add(new FamilyTreeEdge(a, b, suggestion));
          break;
        case RelationshipKind.Child:
          parentOf.Add(new FamilyTreeEdge(b, a, suggestion));
          break;
        case RelationshipKind.Partner:
          partners.Add(new FamilyTreeEdge(a, b, suggestion));
          break;
        case RelationshipKind.Sibling:
          siblings.Add(new FamilyTreeEdge(a, b, suggestion));
          break;
      }
    }

    var rows = new Dictionary<int, List<int>>();
    foreach (var person in order)
    {
      var g = generation[person];
      if (!rows.TryGetValue(g, out var row))
      {
        row = [];
        rows[g] = row;
      }

      row.Add(person);
    }

    var generations = rows.Keys.OrderByDescending(g => g).ToArray();
    var position = new Dictionary<int, double>();
    foreach (var g in generations)
    {
      for (var k = 0; k < rows[g].Count; k++)
      {
        position[rows[g][k]] = k;
      }
    }

    List<int> ConfirmedPartners(int person) => [.. partners
            .Where(edge => edge.Suggestion is null && (edge.From == person || edge.To == person))
            .Select(edge => edge.From == person ? edge.To : edge.From)];

    for (var round = 0; round < OrderingRounds; round++)
    {
      foreach (var g in round % 2 == 1 ? generations.Reverse() : generations)
      {
        var row = rows[g];
        double Barycentre(int person)
        {
          var near = parentOf.Where(edge => edge.To == person).Select(edge => position[edge.From])
                  .Concat(parentOf.Where(edge => edge.From == person).Select(edge => position[edge.To]))
                  .ToArray();
          return near.Length > 0 ? near.Average() : position[person];
        }

        var keys = row.ToDictionary(person => person, Barycentre);
        // A stable sort: ties keep their order, except that the user comes first.
        var sorted = row
                .Select((person, index) => (person, index))
                .OrderBy(entry => keys[entry.person])
                .ThenBy(entry => entry.person == me ? 0 : 1)
                .ThenBy(entry => entry.index)
                .Select(entry => entry.person)
                .ToList();
        foreach (var person in sorted.ToArray())
        {
          foreach (var partner in ConfirmedPartners(person))
          {
            var j = sorted.IndexOf(partner);
            if (j < 0 || Math.Abs(j - sorted.IndexOf(person)) == 1)
            {
              continue;
            }

            sorted.RemoveAt(j);
            sorted.Insert(sorted.IndexOf(person) + 1, partner);
          }
        }

        rows[g] = sorted;
        for (var k = 0; k < sorted.Count; k++)
        {
          position[sorted[k]] = k;
        }
      }
    }

    var widest = generations.Max(g => rows[g].Count);
    var nodes = new List<FamilyTreeNode>();
    for (var r = 0; r < generations.Length; r++)
    {
      var row = rows[generations[r]];
      var offset = (widest - row.Count) / 2.0;
      for (var k = 0; k < row.Count; k++)
      {
        nodes.Add(new FamilyTreeNode(row[k], generations[r], r, k + offset));
      }
    }

    return new FamilyTree(me, nodes, parentOf, partners, siblings, widest, generations.Length);
  }
}
