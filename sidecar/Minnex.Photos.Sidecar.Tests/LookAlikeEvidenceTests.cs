using Minnex.Photos.Sidecar;

internal static class LookAlikeEvidenceTests
{
  public static void Run()
  {
    KeepsLookAlikesAtThreshold();
    FindsSmallerCopies();
    FindsBlurredTwinsOfTheSameDay();
  }

  private static void KeepsLookAlikesAtThreshold()
  {
    var items = Items(("a", 1000, 50), ("b", 1000, 50), ("c", 1000, 50));
    var facts = LookAlikeEvidence.For(items["a"], new[] { new LookAlikeNeighbor("b", 0.85f), new LookAlikeNeighbor("c", 0.849f), new LookAlikeNeighbor("gone", 0.99f) }, items);
    Require(facts.LookAlikes.Select(lookAlike => lookAlike.MinnexItemId).SequenceEqual(new[] { "b" }), "Look-alikes are the similar items at 0.85 or more that still exist.");
  }

  private static void FindsSmallerCopies()
  {
    var items = Items(("small", 1_000_000, 50), ("half-bigger", 1_500_000, 50), ("bigger", 2_000_000, 50));
    var facts = LookAlikeEvidence.For(items["small"], new[] { new LookAlikeNeighbor("half-bigger", 0.99f), new LookAlikeNeighbor("bigger", 0.97f) }, items);
    Require(facts.SmallerCopyOf == "bigger", "A smaller copy needs a 0.97 look-alike with at least twice the pixels.");
    var loose = LookAlikeEvidence.For(items["small"], new[] { new LookAlikeNeighbor("bigger", 0.96f) }, items);
    Require(loose.SmallerCopyOf is null, "Under 0.97 it is not a smaller copy.");
  }

  private static void FindsBlurredTwinsOfTheSameDay()
  {
    var day = new DateOnly(2023, 8, 1);
    var items = new Dictionary<string, LookAlikeItem>
    {
      ["blurred"] = new("blurred", day, 1000, 5),
      ["soft"] = new("soft", day, 1000, 40),
      ["sharp"] = new("sharp", day, 1000, 60),
      ["sharp-next-day"] = new("sharp-next-day", day.AddDays(1), 1000, 90),
    };
    var similar = new[] { new LookAlikeNeighbor("sharp-next-day", 0.95f), new LookAlikeNeighbor("soft", 0.94f), new LookAlikeNeighbor("sharp", 0.91f) };
    Require(LookAlikeEvidence.For(items["blurred"], similar, items).BlurredTwinOf == "sharp", "A blurred item's twin is a 0.90 look-alike at percentile 50 or more taken the same day.");
    Require(LookAlikeEvidence.For(items["soft"], similar, items).BlurredTwinOf is null, "Only items at percentile 8 or less are blurred.");
    var undated = items["blurred"] with { Day = null };
    Require(LookAlikeEvidence.For(undated, similar, items).BlurredTwinOf is null, "An undated item has no same-day twin.");
  }

  private static Dictionary<string, LookAlikeItem> Items(params (string Id, long Area, double Sharpness)[] items) =>
          items.ToDictionary(item => item.Id, item => new LookAlikeItem(item.Id, new DateOnly(2023, 8, 1), item.Area, item.Sharpness));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
