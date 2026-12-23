using Minnex.Photos.Sidecar;

internal static class EmbeddingThemeTests
{
  public static void Run()
  {
    FindsClustersAndNamesThemByLift();
    SameInputGivesSameThemes();
  }

  /// <summary>
  /// Three groups of photos around three directions; concepts near each direction name the themes. "Coast" is a scene
  /// as alike to the beach group as "swimming", but a second name must come from another group.
  /// </summary>
  private static void FindsClustersAndNamesThemByLift()
  {
    var (set, groupOf, concepts) = ThreeScenes();
    var result = EmbeddingThemes.Find(set, concepts, count: 3);
    Require(result.Themes.Count == 3 && result.Themes.Sum(theme => theme.Size) == set.Count, "Every row belongs to one of three themes.");
    foreach (var theme in result.Themes)
    {
      var members = Enumerable.Range(0, set.Count).Where(row => result.ThemeOf[row] == theme.Index).Select(row => groupOf[row]).Distinct().ToArray();
      Require(members.Length == 1, $"Theme {theme.Label} must hold one group, holds {string.Join(',', members)}.");
    }

    var labels = result.Themes.Select(theme => theme.Label).OrderBy(label => label, StringComparer.Ordinal).ToArray();
    Require(labels.SequenceEqual(new[] { "Beach and Swimming", "Dog", "Hiking" }), $"Themes are named by lift, a second name from another group: {string.Join(" | ", labels)}.");
  }

  private static void SameInputGivesSameThemes()
  {
    var (set, _, concepts) = ThreeScenes();
    var first = EmbeddingThemes.Find(set, concepts, count: 3);
    var second = EmbeddingThemes.Find(set, concepts, count: 3);
    Require(first.ThemeOf.SequenceEqual(second.ThemeOf) && first.Themes.Select(theme => theme.Label).SequenceEqual(second.Themes.Select(theme => theme.Label)), "One seed and one library give one set of themes.");
    var removed = EmbeddingThemes.Find(set, concepts, removed: new HashSet<int> { 0, 1 }, count: 3);
    Require(removed.ThemeOf[0] == -1 && removed.ThemeOf[1] == -1 && removed.Themes.Sum(theme => theme.Size) == set.Count - 2, "Removed rows belong to no theme.");
  }

  private static (Int8EmbeddingSet Set, int[] GroupOf, ThemeConcept[] Concepts) ThreeScenes()
  {
    const int Dimensions = 64;
    var random = new Random(12);
    var directions = Enumerable.Range(0, 3).Select(_ => Unit(EmbeddingNeighborTests.RandomVector(random, Dimensions))).ToArray();
    var set = new Int8EmbeddingSet(Dimensions);
    var groups = new List<int>();
    for (var row = 0; row < 180; row++)
    {
      var group = row % 3;
      var noise = Unit(EmbeddingNeighborTests.RandomVector(random, Dimensions));
      set.AddQuantized(directions[group].Select((value, index) => value + (0.35f * noise[index])).ToArray());
      groups.Add(group);
    }

    ThemeConcept Concept(string group, string id, string label, int direction, float share)
    {
      var noise = Unit(EmbeddingNeighborTests.RandomVector(random, Dimensions));
      return new ThemeConcept(group, id, label, Unit(directions[direction].Select((value, index) => (share * value) + ((1 - share) * noise[index])).ToArray()));
    }

    var concepts = new[]
    {
      Concept("scene", "beach", "Beach", 0, 0.9f),
      Concept("scene", "coast", "Coast", 0, 0.8f),
      Concept("activity", "swimming", "Swimming", 0, 0.8f),
      Concept("subject", "dog", "Dog", 1, 0.9f),
      Concept("activity", "hiking", "Hiking", 2, 0.9f),
      Concept("scene", "office", "Office", 2, 0.2f),
    };
    return (set, groups.ToArray(), concepts);
  }

  private static float[] Unit(float[] vector)
  {
    var norm = (float)Math.Sqrt(vector.Sum(value => (double)value * value));
    return vector.Select(value => value / norm).ToArray();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
