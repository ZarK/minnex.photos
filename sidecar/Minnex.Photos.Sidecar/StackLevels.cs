using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// How far the library folds photos that belong together, from every photo on its own to whole scenes. Each level
/// folds whole stacks of the level below, so moving between levels never splits a stack it showed before.
/// </summary>
public enum StackLevel
{
  /// <summary>Every photo on its own.</summary>
  Photos = 0,

  /// <summary>What the camera or phone marked as one burst.</summary>
  Bursts = 1,

  /// <summary>Taken seconds apart and alike: the same moment shot again.</summary>
  Moments = 2,

  /// <summary>Taken minutes apart and alike.</summary>
  LookAlikes = 3,

  /// <summary>A run of photos that stays close to how it began, with no long pause.</summary>
  Scenes = 4,
}

/// <summary>
/// The rule of one level above bursts: a stack joins a group when it comes at most <see cref="Gap"/> after the
/// group's latest photo, the group then lasts at most <see cref="Span"/>, and the stack's first photo looks at least
/// <see cref="Anchor"/> alike to the group's first photo and <see cref="Chain"/> alike to its latest photo (cosines of
/// the image embeddings). Times are in milliseconds.
/// </summary>
internal sealed record StackLevelRule(StackLevel Level, long Gap, long Span, float Anchor, float Chain);

/// <summary>
/// A minnex item as the stack levels read it: its capture time in milliseconds, the burst it is a frame of (0 for none)
/// and its image embedding with the model that made it. An item without a time joins only its burst.
/// </summary>
internal sealed record StackLevelFrame(string MinnexItemId, long Ordinal, long? Time, long Burst, sbyte[]? Embedding, string? ModelId);

/// <summary>The group of one minnex item at each level above bursts: the ordinal of the group's first member, 0 for none.</summary>
internal readonly record struct StackLevelGroups(long Moment, long LookAlike, long Scene)
{
  public long At(StackLevel level) => level switch
  {
    StackLevel.Moments => Moment,
    StackLevel.LookAlikes => LookAlike,
    StackLevel.Scenes => Scene,
    _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Only the levels above bursts are grouped here."),
  };
}

/// <summary>
/// The levels above bursts. Each level walks the stacks of the level below in time order and keeps a few groups
/// open: a stack joins the open group it fits best by the level's rule, or opens a group of its own. Anchoring each
/// group to its first photo keeps a slow change (a time-lapse drifting from sea to harbour) from chaining into one
/// group, and the pause and length limits keep one group from swallowing a day. A level never compares more than a
/// few open groups per stack, so the work grows with the number of photos, not their square.
/// </summary>
internal static class StackLevels
{
  /// <summary>The levels above bursts, coarser each.</summary>
  public static readonly IReadOnlyList<StackLevelRule> Rules = new[]
  {
    new StackLevelRule(StackLevel.Moments, Gap: 10_000, Span: 60_000, Anchor: 0.88f, Chain: 0.90f),
    new StackLevelRule(StackLevel.LookAlikes, Gap: 5 * 60_000, Span: 30 * 60_000, Anchor: 0.85f, Chain: 0.88f),
    new StackLevelRule(StackLevel.Scenes, Gap: 15 * 60_000, Span: 4 * 3_600_000, Anchor: 0.78f, Chain: 0.85f),
  };

  /// <summary>The longest pause any level bridges: photos further apart than this never share a group.</summary>
  public static long LongestGap { get; } = Rules.Max(rule => rule.Gap);

  /// <summary>The open groups a stack is compared with: the most recent ones.</summary>
  public const int OpenGroups = 8;

  /// <summary>The names of the levels in requests and settings, from every photo to scenes.</summary>
  public static IReadOnlyList<string> Names { get; } = new[] { "photos", "bursts", "moments", "lookAlikes", "scenes" };

  public static string Name(StackLevel level) => Names[(int)level];

  public static StackLevel? Parse(string? name)
  {
    for (var i = 0; i < Names.Count; i++)
    {
      if (string.Equals(Names[i], name, StringComparison.Ordinal))
      {
        return (StackLevel)i;
      }
    }

    return null;
  }

  /// <summary>The text form of a stack of a level that routes and commands use: <c>stack_N</c> for a burst, <c>moment_N</c>, <c>alike_N</c> or <c>scene_N</c> above it.</summary>
  public static string Text(StackLevel level, long id) => level switch
  {
    StackLevel.Bursts => StackIds.Text(id),
    StackLevel.Moments => string.Create(CultureInfo.InvariantCulture, $"moment_{id}"),
    StackLevel.LookAlikes => string.Create(CultureInfo.InvariantCulture, $"alike_{id}"),
    StackLevel.Scenes => string.Create(CultureInfo.InvariantCulture, $"scene_{id}"),
    _ => throw new ArgumentOutOfRangeException(nameof(level), level, "Every photo on its own has no stack."),
  };

  /// <summary>The level and id of a stack's text form, or null.</summary>
  public static (StackLevel Level, long Id)? ParseText(string? text)
  {
    if (text is null)
    {
      return null;
    }

    foreach (var (prefix, level) in new[] { (StackIds.Prefix, StackLevel.Bursts), ("moment_", StackLevel.Moments), ("alike_", StackLevel.LookAlikes), ("scene_", StackLevel.Scenes) })
    {
      if (text.StartsWith(prefix, StringComparison.Ordinal)
          && long.TryParse(text.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
      {
        return (level, id);
      }
    }

    return null;
  }

  /// <summary>
  /// The groups of the frames at each level above bursts, by minnex item. A burst is one stack wherever its frames
  /// fall; a frame without a time, or without an embedding the others share, stays with its burst alone. Only items
  /// in a group of two or more at some level are listed.
  /// </summary>
  public static IReadOnlyDictionary<string, StackLevelGroups> Group(IReadOnlyList<StackLevelFrame> frames, IReadOnlyList<StackLevelRule>? rules = null)
  {
    ArgumentNullException.ThrowIfNull(frames);
    rules ??= Rules;
    var units = Bursts(frames);
    var groupsOf = new Dictionary<string, long[]>(StringComparer.Ordinal);
    for (var level = 0; level < rules.Count; level++)
    {
      units = Fold(units, rules[level]);
      foreach (var unit in units)
      {
        if (unit.Members.Count < 2)
        {
          continue;
        }

        var id = unit.Members.MinBy(member => (member.Time ?? long.MaxValue, member.Ordinal))!.Ordinal;
        foreach (var member in unit.Members)
        {
          if (!groupsOf.TryGetValue(member.MinnexItemId, out var ids))
          {
            ids = new long[rules.Count];
            groupsOf[member.MinnexItemId] = ids;
          }

          ids[level] = id;
        }
      }
    }

    return groupsOf.ToDictionary(
        entry => entry.Key,
        entry => new StackLevelGroups(At(entry.Value, 0), At(entry.Value, 1), At(entry.Value, 2)),
        StringComparer.Ordinal);
  }

  private static long At(long[] ids, int level) => level < ids.Length ? ids[level] : 0;

  /// <summary>One stack per burst and one per photo outside a burst, in time order (undated stacks last).</summary>
  private static List<Unit> Bursts(IReadOnlyList<StackLevelFrame> frames)
  {
    var units = new List<Unit>();
    var byBurst = new Dictionary<long, Unit>();
    foreach (var frame in frames)
    {
      if (frame.Burst != 0 && byBurst.TryGetValue(frame.Burst, out var burst))
      {
        burst.Members.Add(frame);
        continue;
      }

      var unit = new Unit(new List<StackLevelFrame> { frame });
      units.Add(unit);
      if (frame.Burst != 0)
      {
        byBurst[frame.Burst] = unit;
      }
    }

    foreach (var unit in units)
    {
      unit.Seal();
    }

    units.Sort(Unit.ByTime);
    return units;
  }

  /// <summary>The groups one level makes of the stacks of the level below, in time order.</summary>
  private static List<Unit> Fold(List<Unit> units, StackLevelRule rule)
  {
    var groups = new List<Unit>(units.Count);
    var open = new List<Unit>(OpenGroups);
    foreach (var unit in units)
    {
      if (unit.First is not { } first || unit.Head is null)
      {
        groups.Add(unit);
        continue;
      }

      open.RemoveAll(group => first - group.Last!.Value > rule.Gap);
      Unit? best = null;
      var bestChain = float.NegativeInfinity;
      foreach (var group in open)
      {
        if (unit.Last!.Value - group.First!.Value > rule.Span)
        {
          continue;
        }

        var anchor = Cosine(group.Head!, unit.Head);
        var chain = Cosine(group.Tail!, unit.Head);
        if (anchor >= rule.Anchor && chain >= rule.Chain && chain > bestChain)
        {
          best = group;
          bestChain = chain;
        }
      }

      if (best is not null)
      {
        best.Join(unit);
        continue;
      }

      var opened = new Unit(new List<StackLevelFrame>(unit.Members));
      opened.Seal();
      groups.Add(opened);
      open.Add(opened);
      if (open.Count > OpenGroups)
      {
        open.RemoveAt(0);
      }
    }

    return groups;
  }

  /// <summary>The cosine of two embeddings of one model, or −1 when they cannot be compared.</summary>
  private static float Cosine(StackLevelFrame left, StackLevelFrame right)
  {
    if (left.Embedding is not { } a || right.Embedding is not { } b || a.Length != b.Length || !string.Equals(left.ModelId, right.ModelId, StringComparison.Ordinal))
    {
      return -1f;
    }

    long dot = 0;
    long normA = 0;
    long normB = 0;
    for (var i = 0; i < a.Length; i++)
    {
      dot += a[i] * b[i];
      normA += a[i] * a[i];
      normB += b[i] * b[i];
    }

    return normA == 0 || normB == 0 ? -1f : (float)(dot / Math.Sqrt((double)normA * normB));
  }

  /// <summary>
  /// A stack of the level below or a group of this level: its members, its first and last time, and the photos it is
  /// compared by, its first (the head) and latest (the tail) photo with an embedding.
  /// </summary>
  private sealed class Unit
  {
    public Unit(List<StackLevelFrame> members)
    {
      Members = members;
    }

    public static Comparison<Unit> ByTime { get; } = (left, right) =>
    {
      var byTime = (left.First ?? long.MaxValue).CompareTo(right.First ?? long.MaxValue);
      return byTime != 0 ? byTime : left.Members[0].Ordinal.CompareTo(right.Members[0].Ordinal);
    };

    public List<StackLevelFrame> Members { get; }

    public long? First { get; private set; }

    public long? Last { get; private set; }

    public StackLevelFrame? Head { get; private set; }

    public StackLevelFrame? Tail { get; private set; }

    /// <summary>Reads the times and the head and tail off the members.</summary>
    public void Seal()
    {
      Members.Sort((left, right) =>
      {
        var byTime = (left.Time ?? long.MaxValue).CompareTo(right.Time ?? long.MaxValue);
        return byTime != 0 ? byTime : left.Ordinal.CompareTo(right.Ordinal);
      });
      var timed = Members.Where(member => member.Time is not null).ToArray();
      First = timed.Length > 0 ? timed[0].Time : null;
      Last = timed.Length > 0 ? timed[^1].Time : null;
      var seen = timed.Where(member => member.Embedding is not null).ToArray();
      Head = seen.Length > 0 ? seen[0] : null;
      Tail = seen.Length > 0 ? seen[^1] : null;
    }

    /// <summary>Takes a later stack in: the head stays, the tail and last time move on.</summary>
    public void Join(Unit later)
    {
      Members.AddRange(later.Members);
      if (later.Last is { } last && (Last is null || last > Last))
      {
        Last = last;
      }

      if (later.Tail is not null)
      {
        Tail = later.Tail;
      }
    }
  }
}
