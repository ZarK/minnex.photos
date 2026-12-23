using System.Globalization;

namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// A minnex item for the co-appearance graph: its shared moment (its stack, or the item itself when it is in no stack),
/// capture time, place name, the named persons in it and the unknown groups with a face in it. A veiled item and a
/// collage are left out: the people of a collage were not together.
/// </summary>
public readonly record struct CircleItem(
        long Moment,
        DateTime? CaptureTime,
        string? Place,
        IReadOnlyList<int> Persons,
        IReadOnlyList<int> Groups,
        bool Veiled = false,
        bool Collage = false);

/// <summary>A node of the graph: a named person or an unknown group, with the moments they are in and the count per year.</summary>
public sealed record CircleNode(string Key, int Person, int Group, int Moments, IReadOnlyDictionary<int, int> Years)
{
  public bool IsPerson => Person >= 0;
}

public readonly record struct CircleEdge(string A, string B, int Weight);

/// <summary>One shared moment: its year, place and day (from its earliest minnex item) and the node keys in it.</summary>
public sealed record SharedMoment(int? Year, string? Place, IReadOnlyList<string> Keys, DateOnly? Day = null);

public sealed record CoAppearanceGraph(
        IReadOnlyList<CircleNode> Nodes,
        IReadOnlyList<CircleEdge> Edges,
        string? Me,
        IReadOnlyList<SharedMoment> Moments,
        int TotalUnknownRecurringGroups = 0);

public enum CircleNameRule : byte
{
  /// <summary>At least half its named members are family of the user.</summary>
  Family,

  /// <summary>At least 40% of its named members worked at one workplace.</summary>
  Workplace,

  /// <summary>At least 2 and half its named members share a surname.</summary>
  Surname,

  /// <summary>At least 60% of its moments are at one place.</summary>
  Place,

  /// <summary>Named after the two named members with the most moments inside it.</summary>
  Members,

  /// <summary>No named members.</summary>
  Unnamed,
}

/// <summary>
/// What a found circle is, by the first rule that holds, with the counts the reason line needs. Value holds the
/// workplace id (Workplace), the surname (Surname) or the place (Place, and "mostly in" for Members).
/// </summary>
public sealed record CircleDescription(
        IReadOnlyList<string> Keys,
        CircleNameRule Rule,
        int Count,
        int NamedMembers,
        string? Value,
        double PlaceShare,
        IReadOnlyList<int> LeadPersons,
        bool AndOthers,
        int Moments,
        IReadOnlyDictionary<int, int> Years,
        int? FirstYear,
        int? LastYear,
        int Unnamed);

/// <summary>
/// Circles found from who is in photos together. A shared moment is one stack, or one minnex item in no stack: copies
/// and burst frames count once. Nodes are named persons in 2 or more moments and the 24 most seen unknown groups in 3
/// or more; links join nodes that share 2 or more moments; a node without links is left out, except the user.
/// Circles are Louvain communities of the graph without the user, visited in node-key order so that the same graph
/// always gives the same circles.
/// </summary>
public static class SocialCircles
{
  public const int MinimumPersonMoments = 2;
  public const int MinimumGroupMoments = 3;
  public const int MaximumGroups = 24;
  public const int MinimumTogether = 2;
  public const int MaximumLevels = 8;
  public const int MaximumRounds = 20;

  public static string PersonKey(int person) => string.Create(CultureInfo.InvariantCulture, $"p{person}");

  public static string GroupKey(int group) => string.Create(CultureInfo.InvariantCulture, $"g{group}");

  /// <summary>
  /// The co-appearance graph. Hidden persons, veiled minnex items and collages are left out. A moment's year and place are those
  /// of its earliest minnex item.
  /// </summary>
  public static CoAppearanceGraph Graph(IEnumerable<CircleItem> items, int me = -1, IReadOnlySet<int>? hiddenPersons = null)
  {
    var moments = new Dictionary<long, (DateTime? Time, string? Place, SortedSet<string> Keys)>();
    foreach (var item in items)
    {
      if (item.Veiled || item.Collage || (hiddenPersons is not null && item.Persons.Any(hiddenPersons.Contains)))
      {
        continue;
      }

      if (item.Persons.Count == 0 && item.Groups.Count == 0)
      {
        continue;
      }

      if (!moments.TryGetValue(item.Moment, out var moment))
      {
        moment = (item.CaptureTime, item.Place, new SortedSet<string>(StringComparer.Ordinal));
      }
      else if (item.CaptureTime is { } time && (moment.Time is not { } earliest || time < earliest))
      {
        moment = (item.CaptureTime, item.Place, moment.Keys);
      }

      foreach (var person in item.Persons)
      {
        moment.Keys.Add(PersonKey(person));
      }

      foreach (var group in item.Groups)
      {
        moment.Keys.Add(GroupKey(group));
      }

      moments[item.Moment] = moment;
    }

    var shared = moments.OrderBy(entry => entry.Key)
            .Select(entry => new SharedMoment(entry.Value.Time?.Year, entry.Value.Place, [.. entry.Value.Keys], entry.Value.Time is { } time ? DateOnly.FromDateTime(time) : null))
            .ToArray();
    var counts = new Dictionary<string, (int Moments, Dictionary<int, int> Years)>(StringComparer.Ordinal);

    // Pairs are counted by the numbers of their keys, the first in key order in the high half.
    var codes = new Dictionary<string, int>(StringComparer.Ordinal);
    var keys = new List<string>();
    var pairs = new Dictionary<long, int>();
    var inMoment = new List<int>();
    foreach (var moment in shared)
    {
      inMoment.Clear();
      foreach (var key in moment.Keys)
      {
        if (!counts.TryGetValue(key, out var entry))
        {
          entry = (0, []);
          codes[key] = keys.Count;
          keys.Add(key);
        }

        if (moment.Year is { } year)
        {
          entry.Years[year] = entry.Years.GetValueOrDefault(year) + 1;
        }

        counts[key] = (entry.Moments + 1, entry.Years);
        inMoment.Add(codes[key]);
      }

      for (var a = 0; a < inMoment.Count; a++)
      {
        for (var b = a + 1; b < inMoment.Count; b++)
        {
          var pair = ((long)inMoment[a] << 32) | (uint)inMoment[b];
          pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
        }
      }
    }

    var meKey = me >= 0 ? PersonKey(me) : null;
    var unknownCandidates = counts
            .Where(entry => entry.Key[0] == 'g' && entry.Value.Moments >= MinimumGroupMoments)
            .OrderByDescending(entry => entry.Value.Moments)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .ToArray();
    var totalUnknownRecurringGroups = unknownCandidates.Length;
    var unknown = unknownCandidates
            .Take(MaximumGroups)
            .Select(entry => entry.Key);
    var keep = counts
            .Where(entry => entry.Key[0] == 'p' && entry.Value.Moments >= MinimumPersonMoments)
            .Select(entry => entry.Key)
            .Concat(unknown)
            .ToHashSet(StringComparer.Ordinal);
    var edges = pairs
            .Where(pair => pair.Value >= MinimumTogether)
            .Select(pair => new CircleEdge(keys[(int)(pair.Key >> 32)], keys[(int)(uint)pair.Key], pair.Value))
            .Where(edge => keep.Contains(edge.A) && keep.Contains(edge.B))
            .OrderBy(edge => edge.A, StringComparer.Ordinal)
            .ThenBy(edge => edge.B, StringComparer.Ordinal)
            .ToArray();
    var linked = edges.SelectMany(edge => new[] { edge.A, edge.B }).ToHashSet(StringComparer.Ordinal);
    var nodes = keep
            .Where(key => linked.Contains(key) || key == meKey)
            .Order(StringComparer.Ordinal)
            .Select(key => new CircleNode(
                    key,
                    key[0] == 'p' ? int.Parse(key.AsSpan(1), CultureInfo.InvariantCulture) : -1,
                    key[0] == 'g' ? int.Parse(key.AsSpan(1), CultureInfo.InvariantCulture) : -1,
                    counts[key].Moments,
                    counts[key].Years))
            .ToArray();
    return new CoAppearanceGraph(nodes, edges, meKey is not null && keep.Contains(meKey) ? meKey : null, shared, totalUnknownRecurringGroups);
  }

  /// <summary>
  /// Louvain communities of the graph without the user: each level moves nodes, in key order, to the neighbouring
  /// community that gains the most modularity (up to 20 rounds), then folds communities into nodes (up to 8
  /// levels). Circles of fewer than 2 members are dropped; largest first, equal sizes in the order of their first
  /// member.
  /// </summary>
  public static IReadOnlyList<IReadOnlyList<string>> FindCircles(CoAppearanceGraph graph)
  {
    var keys = graph.Nodes.Select(node => node.Key).Where(key => key != graph.Me).Order(StringComparer.Ordinal).ToArray();
    var index = keys.Select((key, i) => (key, i)).ToDictionary(entry => entry.key, entry => entry.i, StringComparer.Ordinal);
    var adjacency = keys.Select(_ => new SortedDictionary<int, double>()).ToArray();
    foreach (var edge in graph.Edges)
    {
      if (!index.TryGetValue(edge.A, out var a) || !index.TryGetValue(edge.B, out var b))
      {
        continue;
      }

      adjacency[a][b] = adjacency[a].GetValueOrDefault(b) + edge.Weight;
      adjacency[b][a] = adjacency[b].GetValueOrDefault(a) + edge.Weight;
    }

    var members = keys.Select((_, i) => new List<int> { i }).ToList();
    for (var level = 0; level < MaximumLevels; level++)
    {
      var n = adjacency.Length;
      var degree = adjacency.Select(links => links.Values.Sum()).ToArray();
      var total = degree.Sum();
      if (total == 0)
      {
        total = 1;
      }

      var community = Enumerable.Range(0, n).ToArray();
      var sums = degree.ToArray();
      var moved = true;
      for (var round = 0; moved && round < MaximumRounds; round++)
      {
        moved = false;
        for (var i = 0; i < n; i++)
        {
          var current = community[i];
          var links = new SortedDictionary<int, double>();
          foreach (var (j, weight) in adjacency[i])
          {
            if (j != i)
            {
              links[community[j]] = links.GetValueOrDefault(community[j]) + weight;
            }
          }

          sums[current] -= degree[i];
          var best = current;
          var gain = links.GetValueOrDefault(current) - (sums[current] * degree[i] / total);
          foreach (var (c, weight) in links)
          {
            var g = weight - (sums[c] * degree[i] / total);
            if (g > gain + 1e-9)
            {
              gain = g;
              best = c;
            }
          }

          sums[best] += degree[i];
          if (best != current)
          {
            community[i] = best;
            moved = true;
          }
        }
      }

      var ids = community.Distinct().ToArray();
      if (ids.Length == n)
      {
        break;
      }

      var renumber = ids.Select((c, k) => (c, k)).ToDictionary(entry => entry.c, entry => entry.k);
      var next = ids.Select(_ => new SortedDictionary<int, double>()).ToArray();
      for (var i = 0; i < n; i++)
      {
        foreach (var (j, weight) in adjacency[i])
        {
          var a = renumber[community[i]];
          var b = renumber[community[j]];
          next[a][b] = next[a].GetValueOrDefault(b) + weight;
        }
      }

      var folded = ids.Select(_ => new List<int>()).ToList();
      for (var i = 0; i < n; i++)
      {
        folded[renumber[community[i]]].AddRange(members[i]);
      }

      adjacency = next;
      members = folded;
    }

    return [.. members
            .Select(list => (IReadOnlyList<string>)[.. list.Select(i => keys[i])])
            .Where(circle => circle.Count >= 2)
            .Select((circle, order) => (circle, order))
            .OrderByDescending(entry => entry.circle.Count)
            .ThenBy(entry => entry.order)
            .Select(entry => entry.circle)];
  }

  /// <summary>
  /// What a circle is. Its moments are those where at least 2 of its members appear; its years and places come from
  /// them. First rule that holds: family (the user set and at least 50% of its named members family of the user,
  /// derived in-laws included); a workplace at least 40% of its named members worked at (each member counted once per
  /// workplace); a surname (the last word of a name of two or more words) shared by at least 2 and 50% of its named
  /// members; a place holding at least 60% of its moments; else the two named members with the most moments inside
  /// it, with "and others" when there are more named members or any unnamed ones, and "mostly in" a place holding
  /// 30% of its moments. Without named members: faces not named yet.
  /// </summary>
  public static CircleDescription Describe(
          CoAppearanceGraph graph,
          IReadOnlyList<string> circle,
          RelationshipGraph relationships,
          int me,
          Func<int, string?> nameOf,
          IReadOnlyDictionary<int, IReadOnlySet<int>>? workplaceMembers = null)
  {
    var inside = circle.ToHashSet(StringComparer.Ordinal);
    var byKey = graph.Nodes.ToDictionary(node => node.Key, StringComparer.Ordinal);
    var named = circle.Where(key => byKey.TryGetValue(key, out var node) && node.IsPerson).Select(key => byKey[key].Person).ToArray();
    var years = new SortedDictionary<int, int>();
    var places = new Dictionary<string, int>(StringComparer.Ordinal);
    var inMoments = new Dictionary<string, int>(StringComparer.Ordinal);
    var moments = 0;
    foreach (var moment in graph.Moments)
    {
      var here = moment.Keys.Where(inside.Contains).ToArray();
      if (here.Length < 2)
      {
        continue;
      }

      moments++;
      if (moment.Year is { } year)
      {
        years[year] = years.GetValueOrDefault(year) + 1;
      }

      if (moment.Place is { } place)
      {
        places[place] = places.GetValueOrDefault(place) + 1;
      }

      foreach (var key in here)
      {
        inMoments[key] = inMoments.GetValueOrDefault(key) + 1;
      }
    }

    double Share(int count) => count / (double)Math.Max(1, named.Length);
    var family = me >= 0 ? named.Count(person => person != me && relationships.RelationTo(person, me) is { } kind && RelationshipKinds.IsFamily(kind)) : 0;
    var (workplace, workers) = (workplaceMembers ?? new Dictionary<int, IReadOnlySet<int>>())
            .Select(entry => (Id: entry.Key, Count: named.Count(entry.Value.Contains)))
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Id)
            .FirstOrDefault();
    var (surname, sharing) = named
            .Select(person => Surname(nameOf(person)))
            .Where(value => value is not null)
            .GroupBy(value => value!, StringComparer.Ordinal)
            .Select(group => (Name: group.Key, Count: group.Count()))
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .FirstOrDefault();
    var (topPlace, atPlace) = places.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => (entry.Key, entry.Value)).FirstOrDefault();
    var placeShare = atPlace > 0 ? atPlace / (double)Math.Max(1, moments) : 0;
    var lead = named.Where(person => PersonKey(person) != graph.Me)
            .OrderByDescending(person => inMoments.GetValueOrDefault(PersonKey(person)))
            .ThenBy(person => person)
            .ToArray();
    var unnamed = circle.Count - named.Length;
    CircleDescription Make(CircleNameRule rule, int count, string? value) => new(
            circle,
            rule,
            count,
            named.Length,
            value,
            placeShare,
            [.. lead.Take(2)],
            lead.Length > 2 || unnamed > 0,
            moments,
            years,
            years.Count == 0 ? null : years.Keys.First(),
            years.Count == 0 ? null : years.Keys.Last(),
            unnamed);

    if (named.Length > 0 && me >= 0 && Share(family) >= 0.5)
    {
      return Make(CircleNameRule.Family, family, null);
    }

    if (workers > 0 && Share(workers) >= 0.4)
    {
      return Make(CircleNameRule.Workplace, workers, workplace.ToString(CultureInfo.InvariantCulture));
    }

    if (surname is not null && sharing >= 2 && Share(sharing) >= 0.5)
    {
      return Make(CircleNameRule.Surname, sharing, surname);
    }

    if (topPlace is not null && placeShare >= 0.6)
    {
      return Make(CircleNameRule.Place, atPlace, topPlace);
    }

    return lead.Length == 0
            ? Make(CircleNameRule.Unnamed, 0, null)
            : Make(CircleNameRule.Members, lead.Length, placeShare >= 0.3 ? topPlace : null);
  }

  /// <summary>The last word of a name of two or more words.</summary>
  public static string? Surname(string? name)
  {
    var words = (name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    return words.Length > 1 ? words[^1] : null;
  }
}
