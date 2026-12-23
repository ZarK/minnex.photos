using System.Security.Cryptography;
using System.Text;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where the open-vocabulary label files are read from. <c>MINNEX_TAG_LABELS_DIR</c> names the
/// directory; without it the labels are read from the <c>image-tag-labels</c> pack in the pack store of
/// Minnex Node. The directory holds the Open Images V7 class descriptions and
/// trainable class list (CC BY 4.0) and the Recognize Anything tag list (Apache-2.0).
/// </summary>
public sealed record TagVocabularyOptions(string LabelsDirectory)
{
  public const string LabelsDirectoryVariable = "MINNEX_TAG_LABELS_DIR";

  /// <summary>The pack and its version; <see cref="TagVocabulary.PinnedSources"/> pin its files.</summary>
  public const string Pack = "image-tag-labels";
  public const string PackVersion = "2026-10-31";

  public static TagVocabularyOptions FromEnvironment(Func<string, string?> getEnvironmentVariable)
  {
    ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
    var configured = getEnvironmentVariable(LabelsDirectoryVariable);
    return new TagVocabularyOptions(string.IsNullOrWhiteSpace(configured)
            ? PackFolder(Path.Combine(Minnex.Node.Runtime.PackStoreRoot.Resolve(getEnvironmentVariable), Pack))
            : configured.Trim());
  }

  /// <summary>The folder of the version, named by the store after the version and its files; the pack's own folder without it.</summary>
  private static string PackFolder(string pack)
    => Directory.Exists(pack) ? Directory.EnumerateDirectories(pack, $"{PackVersion}-*").Order(StringComparer.Ordinal).FirstOrDefault() ?? pack : pack;
}

/// <summary>One label source file with the SHA-256 it must have and the licence it is used under.</summary>
public sealed record TagLabelSource(string FileName, string Sha256, string Dataset, string Licence);

/// <summary>
/// The open vocabulary of tags: the Open Images V7 trainable classes and the Recognize Anything tag
/// list, merged with letter case ignored (the Open Images spelling wins, a Recognize Anything label
/// gets a capital first letter), with "X (Y)" dropped when "X" is a label and shown as "X"
/// otherwise, sorted alphabetically with case ignored. Tags are stored as indexes into
/// <see cref="Labels"/>, so the vocabulary id is a hash of the whole list.
/// </summary>
public sealed class TagVocabulary
{
  public const string OpenImagesDescriptionsFile = "oidv7-class-descriptions.csv";
  public const string OpenImagesTrainableFile = "oidv7-classes-trainable.txt";
  public const string RecognizeAnythingFile = "ram_tag_list.txt";

  /// <summary>The label files the product reads, pinned by SHA-256.</summary>
  public static readonly IReadOnlyList<TagLabelSource> PinnedSources =
  [
    new(OpenImagesDescriptionsFile, "84a4373a0efb7fd6d93fe19b0e7ceb6c1b855c233d13b9b78a9a33655c9fdce3", "Open Images V7 class descriptions", "CC BY 4.0"),
    new(OpenImagesTrainableFile, "52ed63c72607cbc779e02a8eed8aaded72df1a5a80e4d79a16a834f6584c25a0", "Open Images V7 trainable classes", "CC BY 4.0"),
    new(RecognizeAnythingFile, "5d96d2f7225527480ad773aaac76b6e5c08a18adf6eae9ca7d2ab923d5e7bd8b", "Recognize Anything tag list", "Apache-2.0"),
  ];

  private TagVocabulary(IReadOnlyList<string> labels)
  {
    Labels = labels;
    Id = $"tags-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', labels))))[..16]}";
  }

  public string Id { get; }

  public IReadOnlyList<string> Labels { get; }

  /// <summary>Reads the pinned label files from the configured directory and merges them.</summary>
  public static TagVocabulary Load(TagVocabularyOptions options)
  {
    ArgumentNullException.ThrowIfNull(options);
    foreach (var source in PinnedSources)
    {
      var path = Path.Combine(options.LabelsDirectory, source.FileName);
      if (!File.Exists(path))
      {
        throw new FileNotFoundException($"The tag label file '{source.FileName}' is missing from '{options.LabelsDirectory}'.", path);
      }
    }

    foreach (var source in PinnedSources)
    {
      var path = Path.Combine(options.LabelsDirectory, source.FileName);
      using var stream = File.OpenRead(path);
      var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
      if (!string.Equals(actual, source.Sha256, StringComparison.Ordinal))
      {
        throw new InvalidDataException($"The tag label file '{source.FileName}' does not match its pinned SHA-256 {source.Sha256}; got {actual}.");
      }
    }

    return Merge(
            File.ReadAllText(Path.Combine(options.LabelsDirectory, OpenImagesDescriptionsFile), Encoding.UTF8),
            File.ReadAllText(Path.Combine(options.LabelsDirectory, OpenImagesTrainableFile), Encoding.UTF8),
            File.ReadAllText(Path.Combine(options.LabelsDirectory, RecognizeAnythingFile), Encoding.UTF8));
  }

  /// <summary>A vocabulary of labels already merged, in their stored order.</summary>
  public static TagVocabulary FromLabels(IEnumerable<string> labels)
  {
    var list = labels.ToArray();
    if (list.Length == 0 || list.Any(string.IsNullOrWhiteSpace))
    {
      throw new ArgumentException("A tag vocabulary needs non-empty labels.", nameof(labels));
    }

    if (list.Select(label => label.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() != list.Length)
    {
      throw new ArgumentException("Tag labels must differ with letter case ignored.", nameof(labels));
    }

    return new TagVocabulary(list);
  }

  /// <summary>Merges the three label files' text into the vocabulary.</summary>
  public static TagVocabulary Merge(string openImagesDescriptionsCsv, string openImagesTrainable, string recognizeAnythingTags)
  {
    var nameOfClass = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var row in ParseCsv(openImagesDescriptionsCsv))
    {
      if (row.Count >= 2 && row[0].StartsWith('/'))
      {
        nameOfClass[row[0]] = row[1].Trim();
      }
    }

    var names = new OrderedLabels();
    foreach (var classId in openImagesTrainable.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
    {
      if (nameOfClass.TryGetValue(classId, out var name) && name.Length > 0)
      {
        names.AddIfNew(name.ToLowerInvariant(), name);
      }
    }

    foreach (var line in recognizeAnythingTags.Split('\n'))
    {
      var name = line.Trim();
      if (name.Length > 0)
      {
        names.AddIfNew(name.ToLowerInvariant(), char.ToUpperInvariant(name[0]) + name[1..]);
      }
    }

    var merged = new OrderedLabels();
    foreach (var name in names.Values)
    {
      var bracket = name.IndexOf(" (", StringComparison.Ordinal);
      var baseName = (bracket >= 0 ? name[..bracket] : name).Trim();
      if (!string.Equals(baseName, name, StringComparison.Ordinal) && names.Contains(baseName.ToLowerInvariant()))
      {
        continue;
      }

      merged.AddIfNew(baseName.ToLowerInvariant(), baseName);
    }

    var sorted = merged.Values.ToArray();
    Array.Sort(sorted, (left, right) => string.CompareOrdinal(left.ToLowerInvariant(), right.ToLowerInvariant()));
    return new TagVocabulary(sorted);
  }

  /// <summary>
  /// The labels that name a curated concept (letter case ignored), by label index. Such a tag counts
  /// as that curated keyword and gets no row of its own.
  /// </summary>
  public IReadOnlyDictionary<int, CuratedConcept> CuratedMatches(ImageVocabulary vocabulary)
  {
    ArgumentNullException.ThrowIfNull(vocabulary);
    var byLabel = new Dictionary<string, CuratedConcept>(StringComparer.Ordinal);
    foreach (var concept in vocabulary.Concepts)
    {
      byLabel.TryAdd(concept.Label.ToLowerInvariant(), concept);
    }

    var matches = new Dictionary<int, CuratedConcept>();
    for (var index = 0; index < Labels.Count; index++)
    {
      if (byLabel.TryGetValue(Labels[index].ToLowerInvariant(), out var concept))
      {
        matches[index] = concept;
      }
    }

    return matches;
  }

  /// <summary>The prompts of one label: each template around the lower-cased label.</summary>
  public static IReadOnlyList<string> PromptsOf(string label, IReadOnlyList<string> templates) =>
          ImageVocabulary.Templated(templates, [label]);

  private static IEnumerable<IReadOnlyList<string>> ParseCsv(string text)
  {
    var fields = new List<string>();
    var field = new StringBuilder();
    var quoted = false;
    for (var index = 0; index < text.Length; index++)
    {
      var character = text[index];
      if (quoted)
      {
        if (character == '"')
        {
          if (index + 1 < text.Length && text[index + 1] == '"')
          {
            field.Append('"');
            index++;
          }
          else
          {
            quoted = false;
          }
        }
        else
        {
          field.Append(character);
        }

        continue;
      }

      switch (character)
      {
        case '"':
          quoted = true;
          break;
        case ',':
          fields.Add(field.ToString());
          field.Clear();
          break;
        case '\r':
          break;
        case '\n':
          fields.Add(field.ToString());
          field.Clear();
          yield return fields.ToArray();
          fields.Clear();
          break;
        default:
          field.Append(character);
          break;
      }
    }

    if (field.Length > 0 || fields.Count > 0)
    {
      fields.Add(field.ToString());
      yield return fields.ToArray();
    }
  }

  /// <summary>Labels keyed by their lower-cased form, first spelling kept, in insertion order.</summary>
  private sealed class OrderedLabels
  {
    private readonly Dictionary<string, string> byKey = new(StringComparer.Ordinal);
    private readonly List<string> values = [];

    public IReadOnlyList<string> Values => values;

    public bool Contains(string key) => byKey.ContainsKey(key);

    public void AddIfNew(string key, string value)
    {
      if (byKey.TryAdd(key, value))
      {
        values.Add(value);
      }
    }
  }
}
