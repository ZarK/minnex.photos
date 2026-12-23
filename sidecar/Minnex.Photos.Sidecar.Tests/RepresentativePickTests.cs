using Minnex.Photos.Sidecar;

internal static class RepresentativePickTests
{
  public static void Run()
  {
    PicksSpreadThroughTheList();
    LeavesOutVeiledAndAvoidsNearDuplicates();
    ShortListsComeWhole();
  }

  private static void PicksSpreadThroughTheList()
  {
    var random = new Random(9);
    var items = Enumerable.Range(0, 1000).Select(index => new RepresentativeCandidate($"m{index:0000}", random.Next(0, 100), null, false)).ToArray();
    var picks = RepresentativePicks.Pick(items, 4);
    Require(picks.Count == 4, "Four picks for n = 4.");
    for (var quarter = 0; quarter < 4; quarter++)
    {
      var stretch = items.Skip(quarter * 250).Take(250).ToArray();
      var expected = stretch.First(item => item.PickScore == stretch.Max(candidate => candidate.PickScore)).MinnexItemId;
      Require(picks[quarter] == expected, $"Pick {quarter} is the best of its quarter, the earlier on a tie.");
    }
  }

  private static void LeavesOutVeiledAndAvoidsNearDuplicates()
  {
    var items = new[]
    {
      new RepresentativeCandidate("hidden", 99, null, Veiled: true),
      new RepresentativeCandidate("a1", 80, 7, false),
      new RepresentativeCandidate("x", 40, null, false),
      new RepresentativeCandidate("a2", 79, 7, false),
      new RepresentativeCandidate("y", 50, null, false),
      new RepresentativeCandidate("a3", 90, 7, false),
      new RepresentativeCandidate("z", 59, null, false),
      new RepresentativeCandidate("blurred", -960, null, false),
      new RepresentativeCandidate("blurred too", -950, null, false),
    };
    var picks = RepresentativePicks.Pick(items, 4);
    Require(!picks.Contains("hidden"), "A veiled item is never picked.");
    // Stretches of the 8 visible items: [a1 x] [a2 y] [a3 z] [blurred, blurred too].
    Require(picks.SequenceEqual(new[] { "a1", "y", "a3", "blurred too" }), $"Picks: {string.Join(',', picks)}.");
  }

  private static void ShortListsComeWhole()
  {
    var items = new[] { new RepresentativeCandidate("b", 1, null, false), new RepresentativeCandidate("veiled", 50, null, true), new RepresentativeCandidate("a", 2, null, false) };
    Require(RepresentativePicks.Pick(items, 3).SequenceEqual(new[] { "b", "a" }), "A list no longer than n comes whole, in its order, without veiled items.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
