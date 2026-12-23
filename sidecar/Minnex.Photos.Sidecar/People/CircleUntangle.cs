namespace Minnex.Photos.Sidecar.People;

/// <summary>
/// How sure a found circle is: its members' photos with others are mostly with each other, on many days. Few days
/// are little to go on, however closed the group looks.
/// </summary>
public enum CircleStrength : byte
{
  /// <summary>At least 85% of the members' links are inside the circle, in photos of 5 days or more.</summary>
  Clear,

  /// <summary>At least 60% of them are, in photos of 3 days or more.</summary>
  Likely,

  /// <summary>Less: the members are as often with people outside it, or together on only a day or two.</summary>
  Unsure,
}

/// <summary>A member of a found circle: the moments of the circle they are in and the years of those moments.</summary>
public sealed record CircleMemberSpan(string Key, int Moments, int? FirstYear, int? LastYear);

/// <summary>One period of a circle that is in photos together in two periods with a gap: its years, moments and members.</summary>
public sealed record CirclePeriod(int FirstYear, int LastYear, int Moments, IReadOnlyList<string> Keys);

/// <summary>A circle a person is often with besides their own: its index, the moments they share and the years.</summary>
public sealed record CircleLink(int Circle, int Moments, int? FirstYear, int? LastYear);

/// <summary>A named person often in photos with the members of 2 or more circles.</summary>
public sealed record CircleBridge(string Key, int? Own, IReadOnlyList<CircleLink> Links);

/// <summary>
/// What helps the user untangle the circles found in photos, where the first groups are rough: how clear each circle
/// is, the years of each member in it, a circle that is two periods with a gap, a circle that is one event, and the
/// people who link circles (a person can be in several circles, each with its own years). Pure; reads only the graph.
/// </summary>
public static class CircleUntangle
{
  public const double ClearShare = 0.85;
  public const int ClearDays = 5;
  public const double LikelyShare = 0.6;
  public const int LikelyDays = 3;
  public const int MinimumGapYears = 3;
  public const double MinimumPeriodShare = 0.15;
  public const int MinimumPeriodMoments = 4;
  public const int MinimumPeriodMemberMoments = 2;
  public const double OneDayShare = 0.6;
  public const int MinimumOneDayMembers = 6;
  public const int MostOneDayDays = 3;
  public const int MinimumLinkMoments = 3;
  public const double MinimumLinkShare = 0.2;

  /// <summary>The moments of the graph with at least 2 members of the circle in them.</summary>
  public static IReadOnlyList<SharedMoment> MomentsOf(CoAppearanceGraph graph, IReadOnlyCollection<string> circle)
  {
    var inside = circle as IReadOnlySet<string> ?? circle.ToHashSet(StringComparer.Ordinal);
    return [.. graph.Moments.Where(moment => moment.Keys.Count(inside.Contains) >= 2)];
  }

  /// <summary>
  /// How clear a circle is: the weight of the links between its members over the weight of all links of its members,
  /// the user's links left out, and the days of its moments. Clear from 85% on 5 days, likely from 60% on 3 days,
  /// else unsure.
  /// </summary>
  public static (CircleStrength Strength, double Share) Strength(CoAppearanceGraph graph, IReadOnlyCollection<string> circle)
  {
    var inside = circle.ToHashSet(StringComparer.Ordinal);
    double within = 0, all = 0;
    foreach (var edge in graph.Edges)
    {
      if (edge.A == graph.Me || edge.B == graph.Me)
      {
        continue;
      }

      var a = inside.Contains(edge.A);
      var b = inside.Contains(edge.B);
      if (a && b)
      {
        within += 2 * edge.Weight;
        all += 2 * edge.Weight;
      }
      else if (a || b)
      {
        all += edge.Weight;
      }
    }

    var share = all == 0 ? 0 : within / all;
    var days = MomentsOf(graph, inside).Select(moment => moment.Day).Where(day => day.HasValue).Distinct().Count();
    var strength = share >= ClearShare && days >= ClearDays ? CircleStrength.Clear
            : share >= LikelyShare && days >= LikelyDays ? CircleStrength.Likely
            : CircleStrength.Unsure;
    return (strength, Math.Round(share, 3));
  }

  /// <summary>Each member's moments in the circle and their years, most moments first, then in key order.</summary>
  public static IReadOnlyList<CircleMemberSpan> Members(CoAppearanceGraph graph, IReadOnlyCollection<string> circle)
  {
    var spans = circle.ToDictionary(key => key, _ => (Moments: 0, First: (int?)null, Last: (int?)null), StringComparer.Ordinal);
    foreach (var moment in MomentsOf(graph, circle))
    {
      foreach (var key in moment.Keys)
      {
        if (!spans.TryGetValue(key, out var span))
        {
          continue;
        }

        var year = moment.Year;
        spans[key] = (span.Moments + 1, Min(span.First, year), Max(span.Last, year));
      }
    }

    return [.. spans.Select(entry => new CircleMemberSpan(entry.Key, entry.Value.Moments, entry.Value.First, entry.Value.Last))
            .OrderByDescending(span => span.Moments).ThenBy(span => span.Key, StringComparer.Ordinal)];
  }

  /// <summary>
  /// The two periods of a circle in photos together before and after a gap of at least 3 years without a moment of it,
  /// when each period holds at least 15% and at least 4 of its moments; the widest such gap. A period's members are
  /// those in at least 2 of its moments. Null when the circle is one period.
  /// </summary>
  public static IReadOnlyList<CirclePeriod>? Periods(CoAppearanceGraph graph, IReadOnlyCollection<string> circle)
  {
    var moments = MomentsOf(graph, circle).Where(moment => moment.Year.HasValue).ToArray();
    if (moments.Length < 2 * MinimumPeriodMoments)
    {
      return null;
    }

    var years = moments.Select(moment => moment.Year!.Value).Distinct().Order().ToArray();
    var (gapAfter, gap) = (-1, 0);
    for (var at = 0; at + 1 < years.Length; at++)
    {
      var empty = years[at + 1] - years[at] - 1;
      if (empty < MinimumGapYears || empty <= gap)
      {
        continue;
      }

      var before = moments.Count(moment => moment.Year <= years[at]);
      var after = moments.Length - before;
      if (Math.Min(before, after) >= MinimumPeriodMoments && Math.Min(before, after) >= moments.Length * MinimumPeriodShare)
      {
        (gapAfter, gap) = (years[at], empty);
      }
    }

    if (gapAfter < 0)
    {
      return null;
    }

    var inside = circle.ToHashSet(StringComparer.Ordinal);
    CirclePeriod Period(IEnumerable<SharedMoment> part)
    {
      var list = part.ToArray();
      var keys = list.SelectMany(moment => moment.Keys.Where(inside.Contains))
              .GroupBy(key => key, StringComparer.Ordinal)
              .Where(group => group.Count() >= MinimumPeriodMemberMoments)
              .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
              .Select(group => group.Key);
      return new CirclePeriod(list.Min(moment => moment.Year!.Value), list.Max(moment => moment.Year!.Value), list.Length, [.. keys]);
    }

    return [Period(moments.Where(moment => moment.Year <= gapAfter)), Period(moments.Where(moment => moment.Year > gapAfter))];
  }

  /// <summary>
  /// Whether a circle is one event rather than a circle: at least 6 members, seen together on 3 days or fewer, and at
  /// least 60% of its moments on one day. Returns that day, or null.
  /// </summary>
  public static DateOnly? OneDay(CoAppearanceGraph graph, IReadOnlyCollection<string> circle)
  {
    if (circle.Count < MinimumOneDayMembers)
    {
      return null;
    }

    var moments = MomentsOf(graph, circle);
    var days = moments.Where(moment => moment.Day.HasValue).GroupBy(moment => moment.Day!.Value)
            .Select(group => (Day: group.Key, Count: group.Count())).OrderByDescending(entry => entry.Count).ThenBy(entry => entry.Day).ToArray();
    return days.Length is > 0 and <= MostOneDayDays && days[0].Count >= moments.Count * OneDayShare ? days[0].Day : null;
  }

  /// <summary>
  /// The named people (not the user) often in photos with the members of 2 or more circles: for each circle, the
  /// moments a person shares with at least one of its other members count when there are at least 3 and at least 20%
  /// of the person's moments. Own is the circle the person was found in. Most linked first, then in key order.
  /// </summary>
  public static IReadOnlyList<CircleBridge> Bridges(CoAppearanceGraph graph, IReadOnlyList<IReadOnlyList<string>> circles)
  {
    var circleOf = new Dictionary<string, int>(StringComparer.Ordinal);
    for (var index = 0; index < circles.Count; index++)
    {
      foreach (var key in circles[index])
      {
        circleOf[key] = index;
      }
    }

    var shared = new Dictionary<(string Key, int Circle), (int Moments, int? First, int? Last)>();
    var momentsOf = graph.Nodes.ToDictionary(node => node.Key, node => node.Moments, StringComparer.Ordinal);
    var inMoment = new HashSet<int>();
    foreach (var moment in graph.Moments)
    {
      foreach (var key in moment.Keys)
      {
        if (key[0] != 'p' || key == graph.Me || !momentsOf.ContainsKey(key))
        {
          continue;
        }

        inMoment.Clear();
        foreach (var other in moment.Keys)
        {
          if (other != key && circleOf.TryGetValue(other, out var circle))
          {
            inMoment.Add(circle);
          }
        }

        foreach (var circle in inMoment)
        {
          var entry = shared.GetValueOrDefault((key, circle));
          shared[(key, circle)] = (entry.Moments + 1, Min(entry.First, moment.Year), Max(entry.Last, moment.Year));
        }
      }
    }

    return [.. shared
            .Where(entry => entry.Value.Moments >= MinimumLinkMoments && entry.Value.Moments >= momentsOf[entry.Key.Key] * MinimumLinkShare)
            .GroupBy(entry => entry.Key.Key, StringComparer.Ordinal)
            .Where(group => group.Count() >= 2)
            .Select(group => new CircleBridge(
                    group.Key,
                    circleOf.TryGetValue(group.Key, out var own) ? own : null,
                    [.. group.OrderByDescending(entry => entry.Value.Moments).ThenBy(entry => entry.Key.Circle)
                            .Select(entry => new CircleLink(entry.Key.Circle, entry.Value.Moments, entry.Value.First, entry.Value.Last))]))
            .OrderByDescending(bridge => bridge.Links.Count).ThenByDescending(bridge => bridge.Links.Sum(link => link.Moments)).ThenBy(bridge => bridge.Key, StringComparer.Ordinal)];
  }

  private static int? Min(int? a, int? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

  private static int? Max(int? a, int? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}
