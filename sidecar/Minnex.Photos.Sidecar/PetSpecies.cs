using System.Globalization;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The species of pets. A short list is offered and kept as lower-case keys; any other word the user types is kept as
/// typed (its letters lower case), so a pet can be a hamster. The species the tags of a reading name (the labels of
/// the tag vocabulary) are the keys of the short list other than "other": they say which photos look like a dog.
/// </summary>
internal static class PetSpecies
{
  public const string Other = "other";

  public const int MaxLength = 40;

  /// <summary>The short list, in the order it is offered.</summary>
  public static readonly string[] Listed = { "dog", "cat", "horse", "rabbit", "bird", "fish", Other };

  /// <summary>The tag labels (letter case ignored) that name each species of the short list.</summary>
  private static readonly Dictionary<string, string> LabelSpecies = new(StringComparer.Ordinal)
  {
    ["dog"] = "dog", ["puppy"] = "dog",
    ["cat"] = "cat", ["kitten"] = "cat", ["tabby"] = "cat",
    ["horse"] = "horse", ["pony"] = "horse",
    ["rabbit"] = "rabbit", ["bunny"] = "rabbit",
    ["bird"] = "bird", ["parrot"] = "bird", ["budgie"] = "bird", ["canary"] = "bird",
    ["fish"] = "fish", ["goldfish"] = "fish",
  };

  /// <summary>The species a typed word stands for: the short list's key when it names one (also in plural), else the word.</summary>
  public static string? Normalise(string? text)
  {
    var word = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLower(CultureInfo.InvariantCulture);
    if (word.Length == 0)
    {
      return null;
    }

    foreach (var key in Listed)
    {
      if (word == key || word == key + "s" || word == key + "es")
      {
        return key;
      }
    }

    return LabelSpecies.TryGetValue(word, out var species) ? species : word;
  }

  /// <summary>The species a tag label names, or none.</summary>
  public static string? OfLabel(string label) => LabelSpecies.GetValueOrDefault(label.Trim().ToLowerInvariant());

  /// <summary>The species the tags of a reading name, each once.</summary>
  public static IReadOnlyList<string> OfLabels(IEnumerable<string?> labels) =>
      labels.Where(label => label is not null).Select(label => OfLabel(label!)).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

  /// <summary>
  /// The species the tags of a reading name, read with the installed tag vocabulary: none for tags of another
  /// vocabulary, which the reading of them reads again (<see cref="ImageReadingVocabularies.TagLabel"/>).
  /// </summary>
  public static IReadOnlyList<string> OfTags(string? tagVocabularyId, IReadOnlyList<int>? tags, ImageReadingVocabularies vocabularies)
  {
    ArgumentNullException.ThrowIfNull(vocabularies);
    return tags is null ? Array.Empty<string>() : OfLabels(tags.Select(index => vocabularies.TagLabel(tagVocabularyId, index)));
  }

  /// <summary>The word a species is shown as: "Dog".</summary>
  public static string Label(string? species) =>
      string.IsNullOrEmpty(species) ? "Pet" : char.ToUpper(species[0], CultureInfo.InvariantCulture) + species[1..];

  /// <summary>Whether photos can be offered for a species: the tags name it.</summary>
  public static bool HasTags(string? species) => species is not null && LabelSpecies.ContainsValue(species);
}
