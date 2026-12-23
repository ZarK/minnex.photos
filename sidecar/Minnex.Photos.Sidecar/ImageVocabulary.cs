using System.Reflection;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The curated vocabulary of the image readings: 140 concepts in three groups (scenes, things and
/// people, activities and occasions), the 15 content types with their three label forms, the prompt
/// templates, the appeal prompts and the surface prompts. It is versioned data
/// (<c>Vocabularies/image-vocabulary.json</c>), not code; a new file with a new id makes new concept
/// vectors and a new reference statistics snapshot.
/// </summary>
public sealed record ImageVocabulary(
        string Id,
        IReadOnlyList<string> Templates,
        IReadOnlyList<ConceptGroup> Groups,
        IReadOnlyList<ContentTypeDefinition> ContentTypes,
        AppealPrompts Appeal,
        SurfacePrompts Surfaces)
{
  public const string PhotoContentType = "photo";
  private const string ResourceName = "Minnex.Photos.Sidecar.Vocabularies.image-vocabulary.json";

  /// <summary>Every curated concept in group order, as the readings index them.</summary>
  public IReadOnlyList<CuratedConcept> Concepts { get; } = (Groups ?? [])
          .SelectMany(group => (group.Concepts ?? []).Select(concept => new CuratedConcept(group.Id, concept.Id, concept.Label, concept.Prompts)))
          .ToArray();

  public static ImageVocabulary LoadDefault()
  {
    using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded vocabulary '{ResourceName}' is missing.");
    return Parse(stream);
  }

  public static ImageVocabulary Parse(Stream json)
  {
    var vocabulary = JsonSerializer.Deserialize<ImageVocabulary>(json, VocabularyJson.Options)
            ?? throw new InvalidDataException("The image vocabulary file is empty.");
    return vocabulary.Validate();
  }

  /// <summary>The prompt texts of one phrase in every template, lower-cased as the model reads them.</summary>
  public static IReadOnlyList<string> Templated(IReadOnlyList<string> templates, IEnumerable<string> phrases) =>
          phrases.SelectMany(phrase => templates.Select(template => template.Replace("{}", phrase, StringComparison.Ordinal).ToLowerInvariant())).ToArray();

  public ImageVocabulary Validate()
  {
    VocabularyJson.RequireId(Id, "vocabulary");
    VocabularyJson.RequireTemplates(Templates);
    if (Groups is not { Count: > 0 } || ContentTypes is not { Count: > 0 } || Appeal is null || Surfaces is null)
    {
      throw new InvalidDataException("An image vocabulary needs concept groups, content types, appeal prompts and surface prompts.");
    }

    var conceptIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var group in Groups)
    {
      VocabularyJson.RequireId(group.Id, "concept group");
      VocabularyJson.RequireText(group.Label, $"label of group '{group.Id}'");
      if (group.Concepts is not { Count: > 0 })
      {
        throw new InvalidDataException($"Concept group '{group.Id}' has no concepts.");
      }

      foreach (var concept in group.Concepts)
      {
        VocabularyJson.RequireId(concept.Id, "concept");
        VocabularyJson.RequireText(concept.Label, $"label of concept '{concept.Id}'");
        VocabularyJson.RequirePrompts(concept.Prompts, $"concept '{concept.Id}'");
        if (!conceptIds.Add(concept.Id))
        {
          throw new InvalidDataException($"Concept id '{concept.Id}' appears twice.");
        }
      }
    }

    var contentIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var contentType in ContentTypes)
    {
      VocabularyJson.RequireId(contentType.Id, "content type");
      VocabularyJson.RequireText(contentType.Label, $"label of content type '{contentType.Id}'");
      VocabularyJson.RequireText(contentType.Singular, $"singular label of content type '{contentType.Id}'");
      VocabularyJson.RequirePrompts(contentType.Prompts, $"content type '{contentType.Id}'");
      if (!contentIds.Add(contentType.Id))
      {
        throw new InvalidDataException($"Content type '{contentType.Id}' appears twice.");
      }
    }

    if (!contentIds.Contains(PhotoContentType))
    {
      throw new InvalidDataException("The content types must include 'photo', the type an item keeps unless another clearly wins.");
    }

    VocabularyJson.RequirePrompts(Appeal.Good, "appeal (good)");
    VocabularyJson.RequirePrompts(Appeal.Bad, "appeal (bad)");
    if (Surfaces.Kinds is not { Count: > 0 } || !(Surfaces.Minimum is > 0 and < 1))
    {
      throw new InvalidDataException("Surfaces need at least one kind and a minimum probability between 0 and 1.");
    }

    foreach (var kind in Surfaces.Kinds)
    {
      VocabularyJson.RequireId(kind.Id, "surface kind");
      VocabularyJson.RequirePrompts(kind.Prompts, $"surface kind '{kind.Id}'");
    }

    return this;
  }
}

public sealed record ConceptGroup(string Id, string Label, IReadOnlyList<ConceptDefinition> Concepts);

public sealed record ConceptDefinition(string Id, string Label, IReadOnlyList<string> Prompts);

/// <summary>A curated concept with the id of its group (<c>scene</c>, <c>subject</c>, <c>activity</c>).</summary>
public sealed record CuratedConcept(string Group, string Id, string Label, IReadOnlyList<string> Prompts);

/// <summary>
/// A content type with its filter label (plural), its Kind row label (singular) and the word of the
/// Incoming note (none for <c>photo</c>, which the note never lists).
/// </summary>
public sealed record ContentTypeDefinition(string Id, string Label, string Singular, string? IncomingWord, IReadOnlyList<string> Prompts);

/// <summary>The two sides of the appeal direction; these prompts are read without templates.</summary>
public sealed record AppealPrompts(IReadOnlyList<string> Good, IReadOnlyList<string> Bad);

/// <summary>Photos of a screen or of a print: prompts without templates, and the probability a kind needs.</summary>
public sealed record SurfacePrompts(double Minimum, IReadOnlyList<SurfaceKindDefinition> Kinds);

public sealed record SurfaceKindDefinition(string Id, IReadOnlyList<string> Prompts);

internal static class VocabularyJson
{
  public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
  {
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = false,
  };

  public static void RequireId(string? id, string what)
  {
    if (string.IsNullOrWhiteSpace(id) || id.Any(character => char.IsWhiteSpace(character) || char.IsUpper(character)))
    {
      throw new InvalidDataException($"A {what} needs a lower-case id without spaces; got '{id}'.");
    }
  }

  public static void RequireText(string? text, string what)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      throw new InvalidDataException($"The {what} is empty.");
    }
  }

  public static void RequireTemplates(IReadOnlyList<string>? templates)
  {
    if (templates is not { Count: > 0 } || templates.Any(template => template.Split("{}").Length != 2))
    {
      throw new InvalidDataException("Prompt templates must each hold exactly one '{}'.");
    }
  }

  public static void RequirePrompts(IReadOnlyList<string>? prompts, string what)
  {
    if (prompts is not { Count: > 0 } || prompts.Any(string.IsNullOrWhiteSpace))
    {
      throw new InvalidDataException($"The {what} needs at least one non-empty prompt.");
    }
  }
}
