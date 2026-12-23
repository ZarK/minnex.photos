namespace Minnex.Photos.Sidecar;

/// <summary>
/// A minnex item of an ordered list that could stand for the list: its pick score, its near-duplicate group, and
/// whether it is veiled (hidden, flagged while flagged items are hidden, or a photo of a hidden person). A stack is
/// listed by its cover.
/// </summary>
public readonly record struct RepresentativeCandidate(string MinnexItemId, double PickScore, int? NearDuplicateGroup, bool Veiled);

/// <summary>
/// The minnex items that stand for a list: its best photos, spread through it, and never two near-identical ones.
/// Veiled items are left out. The list is split, in its own order, into n equal stretches, and each stretch gives its
/// highest pick score, less 30 for an item whose near-duplicate group already gave an earlier pick; on a tie the
/// earlier item wins. A blurred or under-review item carries its -1000 in the pick score, so it stands in only when
/// its whole stretch is like it.
/// </summary>
public static class RepresentativePicks
{
  public const double RepeatedGroupPenalty = 30;

  public static IReadOnlyList<string> Pick(IReadOnlyList<RepresentativeCandidate> ordered, int count)
  {
    ArgumentNullException.ThrowIfNull(ordered);
    ArgumentOutOfRangeException.ThrowIfLessThan(count, 0);
    var visible = ordered.Where(candidate => !candidate.Veiled).ToArray();
    if (visible.Length <= count)
    {
      return visible.Select(candidate => candidate.MinnexItemId).ToArray();
    }

    var picks = new List<string>(count);
    var pickedGroups = new HashSet<int>();
    for (var stretch = 0; stretch < count; stretch++)
    {
      var from = (int)((long)stretch * visible.Length / count);
      var to = (int)((long)(stretch + 1) * visible.Length / count);
      var best = -1;
      var bestScore = double.NegativeInfinity;
      for (var position = from; position < to; position++)
      {
        var candidate = visible[position];
        var score = candidate.PickScore - (candidate.NearDuplicateGroup is { } group && pickedGroups.Contains(group) ? RepeatedGroupPenalty : 0);
        if (score > bestScore)
        {
          best = position;
          bestScore = score;
        }
      }

      if (best < 0)
      {
        continue;
      }

      picks.Add(visible[best].MinnexItemId);
      if (visible[best].NearDuplicateGroup is { } picked)
      {
        pickedGroups.Add(picked);
      }
    }

    return picks;
  }
}
