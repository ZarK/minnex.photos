namespace Minnex.Photos.Sidecar;

/// <summary>
/// One minnex item as a frame of a camera burst: a burst id one of its file copies carries, and its capture time when it
/// has one. An item whose copies carry several burst ids has a frame for each.
/// </summary>
public sealed record BurstFrame(string BurstId, string MinnexItemId, DateTime? CapturedAt);

/// <summary>A burst of two or more minnex items, in capture order; its id is its first member's id.</summary>
public sealed record BurstStack(string StackId, IReadOnlyList<string> Members);

/// <summary>
/// Camera bursts: one level of stacks, made only of what the camera or phone marked as a burst. Items whose file copies
/// carry the same burst id are one stack; an item whose copies carry different burst ids joins those bursts. A time gap
/// or a look-alike never makes a burst and never breaks one.
/// </summary>
public static class BurstStacks
{
  /// <param name="frames">The burst frames of the minnex items, in any order.</param>
  /// <returns>The stacks of two or more items, each in capture order (an item without a time last, then by id).</returns>
  public static IReadOnlyList<BurstStack> Find(IEnumerable<BurstFrame> frames)
  {
    ArgumentNullException.ThrowIfNull(frames);
    var items = frames
        .GroupBy(frame => frame.MinnexItemId, StringComparer.Ordinal)
        .Select(group => (Id: group.Key, Time: group.Min(frame => frame.CapturedAt), Bursts: group.Select(frame => frame.BurstId).Distinct(StringComparer.Ordinal).ToArray()))
        .ToArray();

    // The bursts of one item are one burst: each burst id points to a root, and an item joins its ids under the first.
    var parent = new Dictionary<string, string>(StringComparer.Ordinal);
    string RootOf(string burstId)
    {
      parent.TryAdd(burstId, burstId);
      while (parent[burstId] != burstId)
      {
        parent[burstId] = parent[parent[burstId]];
        burstId = parent[burstId];
      }

      return burstId;
    }

    foreach (var item in items)
    {
      foreach (var burstId in item.Bursts.Skip(1))
      {
        parent[RootOf(burstId)] = RootOf(item.Bursts[0]);
      }
    }

    var stacks = new List<BurstStack>();
    foreach (var burst in items.GroupBy(item => RootOf(item.Bursts[0]), StringComparer.Ordinal))
    {
      var members = burst
          .OrderBy(item => item.Time is null)
          .ThenBy(item => item.Time)
          .ThenBy(item => item.Id, StringComparer.Ordinal)
          .Select(item => item.Id)
          .ToArray();
      if (members.Length > 1)
      {
        stacks.Add(new BurstStack(members[0], members));
      }
    }

    return stacks.OrderBy(stack => stack.StackId, StringComparer.Ordinal).ToArray();
  }
}
