using System.Reflection;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The sensitive-content policy: the zero-shot prompts of the seven FR-36 categories, the hard
/// negatives they must beat, the phrases with their clothed counterparts, the person and
/// empty-scene prompts of the person check, the person and context keyword lists, and the bars of
/// each level. It is versioned data (<c>Vocabularies/sensitive-policy.json</c>): every reading and
/// assessment records the policy id, and a new policy re-scores the stored embeddings in a sweep.
/// </summary>
public sealed record SensitivePolicy(
        string Id,
        IReadOnlyList<string> Templates,
        IReadOnlyList<SensitiveCategoryDefinition> Categories,
        IReadOnlyList<string> Negatives,
        PersonPrompts Person,
        IReadOnlyList<string> PersonKeywords,
        IReadOnlyList<string> ContextKeywords,
        SensitiveCategoryLabel Detector,
        SensitiveCategoryLabel Unknown,
        IReadOnlyList<SensitivityLevelBars> Levels)
{
  private const string ResourceName = "Minnex.Photos.Sidecar.Vocabularies.sensitive-policy.json";

  public static SensitivePolicy LoadDefault()
  {
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded sensitive policy '{ResourceName}' is missing.");
    return Parse(stream);
  }

  public static SensitivePolicy Parse(Stream json)
  {
    var policy = JsonSerializer.Deserialize<SensitivePolicy>(json, VocabularyJson.Options)
            ?? throw new InvalidDataException("The sensitive policy file is empty.");
    return policy.Validate();
  }

  public bool HasPairs(string categoryId) => Categories.Any(category => category.Id == categoryId && category.Pairs is { Count: > 0 });

  public SensitivityLevelBars BarsFor(SensitivityLevel level)
  {
    var id = SensitivityLevels.ToId(level);
    return Levels.FirstOrDefault(bars => bars.Id == id)
            ?? throw new InvalidOperationException($"Sensitive policy '{Id}' has no bars for level '{id}'.");
  }

  /// <summary>The display label of a category id, the detector and Unknown sensitive included.</summary>
  public string LabelOf(string categoryId) =>
          categoryId == Detector.Id ? Detector.Label
          : categoryId == Unknown.Id ? Unknown.Label
          : Categories.FirstOrDefault(category => category.Id == categoryId)?.Label
            ?? throw new ArgumentException($"Unknown sensitive category '{categoryId}'.", nameof(categoryId));

  public SensitivePolicy Validate()
  {
    VocabularyJson.RequireId(Id, "sensitive policy");
    VocabularyJson.RequireTemplates(Templates);
    if (Categories is not { Count: > 0 } || Person is null || Detector is null || Unknown is null || Levels is null)
    {
      throw new InvalidDataException("A sensitive policy needs categories, person prompts, the detector and unknown categories, and levels.");
    }

    var ids = new HashSet<string>(StringComparer.Ordinal);
    foreach (var category in Categories)
    {
      VocabularyJson.RequireId(category.Id, "sensitive category");
      VocabularyJson.RequireText(category.Label, $"label of category '{category.Id}'");
      VocabularyJson.RequirePrompts(category.Prompts, $"category '{category.Id}'");
      if (!ids.Add(category.Id))
      {
        throw new InvalidDataException($"Sensitive category '{category.Id}' appears twice.");
      }

      foreach (var pair in category.Pairs ?? [])
      {
        VocabularyJson.RequireText(pair.Phrase, $"phrase of a pair of '{category.Id}'");
        VocabularyJson.RequireText(pair.Clothed, $"clothed counterpart of a pair of '{category.Id}'");
      }
    }

    VocabularyJson.RequireId(Detector.Id, "detector category");
    VocabularyJson.RequireId(Unknown.Id, "unknown category");
    if (!ids.Add(Detector.Id) || !ids.Add(Unknown.Id))
    {
      throw new InvalidDataException("The detector and unknown category ids must differ from the zero-shot categories.");
    }

    VocabularyJson.RequirePrompts(Negatives, "hard negatives");
    VocabularyJson.RequirePrompts(Person.Present, "person prompts");
    VocabularyJson.RequirePrompts(Person.Empty, "empty-scene prompts");
    VocabularyJson.RequirePrompts(PersonKeywords, "person keywords");
    VocabularyJson.RequirePrompts(ContextKeywords, "context keywords");
    foreach (var level in Enum.GetValues<SensitivityLevel>())
    {
      var bars = Levels.SingleOrDefault(candidate => candidate.Id == SensitivityLevels.ToId(level))
              ?? throw new InvalidDataException($"The sensitive policy needs exactly one bar set for level '{SensitivityLevels.ToId(level)}'.");
      bars.Validate();
    }

    return this;
  }
}

public sealed record SensitiveCategoryDefinition(string Id, string Label, IReadOnlyList<string> Prompts, IReadOnlyList<PhrasePair>? Pairs);

/// <summary>A phrase and its clothed counterpart; the phrase counts in full only where it fits better.</summary>
public sealed record PhrasePair(string Phrase, string Clothed);

/// <summary>Prompts for someone in the photo, against prompts for an empty scene.</summary>
public sealed record PersonPrompts(IReadOnlyList<string> Present, IReadOnlyList<string> Empty);

public sealed record SensitiveCategoryLabel(string Id, string Label);

/// <summary>
/// The bars of one level. A reading at or over its bar flags its category; a flagged item whose
/// deciding reading reaches <see cref="Blur"/> is blurred, else it needs review.
/// </summary>
public sealed record SensitivityLevelBars(
        string Id,
        string Label,
        double Blur,
        double PairedWithPerson,
        double PairedInContext,
        double PairedNobody,
        double Other,
        double Detector)
{
  public void Validate()
  {
    if (new[] { Blur, PairedWithPerson, PairedInContext, PairedNobody, Other, Detector }.Any(bar => !(bar is > 0 and <= 1)))
    {
      throw new InvalidDataException($"Every bar of level '{Id}' must be above 0 and at most 1.");
    }
  }
}

public enum SensitivityLevel
{
  Standard,
  Strict,
  Strictest,
}

public static class SensitivityLevels
{
  public static string ToId(SensitivityLevel level) => level switch
  {
    SensitivityLevel.Standard => "standard",
    SensitivityLevel.Strict => "strict",
    SensitivityLevel.Strictest => "strictest",
    _ => throw new ArgumentOutOfRangeException(nameof(level)),
  };

  public static SensitivityLevel Parse(string id) => id switch
  {
    "standard" => SensitivityLevel.Standard,
    "strict" => SensitivityLevel.Strict,
    "strictest" => SensitivityLevel.Strictest,
    _ => throw new ArgumentException($"Unknown sensitivity level '{id}'.", nameof(id)),
  };
}
