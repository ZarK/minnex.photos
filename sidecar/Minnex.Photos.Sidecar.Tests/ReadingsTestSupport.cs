using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>Assertions and fixtures shared by the image reading, sensitivity and pick score tests.</summary>
internal static class ReadingsTestSupport
{
  /// <summary>The reference's keywords of an item, as the looser rule it was made with kept them, with their p and z.</summary>
  public static (string Group, string Id, double P, double Z)[] ReferenceKeywords(System.Text.Json.JsonElement item) =>
      item.GetProperty("kw").EnumerateArray()
          .Select(keyword => (Group: keyword[0].GetString()!, Id: keyword[1].GetString()!, P: keyword[2].GetDouble(), Z: keyword[3].GetDouble()))
          .ToArray();

  /// <summary>
  /// Whether keywords read with today's keyword rule agree with the reference's (made with a looser rule, its p to 3
  /// and z to 1 decimal): every one is among the reference's in its order, and every reference keyword that clears
  /// today's rule by more than the rounding is among them.
  /// </summary>
  public static bool KeywordsAgree(IReadOnlyList<string> keywords, System.Text.Json.JsonElement item)
  {
    var reference = ReferenceKeywords(item);
    var at = 0;
    foreach (var id in keywords)
    {
      while (at < reference.Length && reference[at].Id != id)
      {
        at++;
      }

      if (at++ == reference.Length)
      {
        return false;
      }
    }

    var clear = reference.Where(keyword => keyword.P >= Minnex.Photos.Sidecar.ImageReader.KeywordProbability + 0.0005
        || (keyword.Z >= Minnex.Photos.Sidecar.ImageReader.KeywordStandOutZ + 0.05 && keyword.P >= Minnex.Photos.Sidecar.ImageReader.KeywordStandOutProbability + 0.0005))
        .Take(Minnex.Photos.Sidecar.ImageReader.MaximumKeywords);
    return clear.All(keyword => keywords.Contains(keyword.Id));
  }

  /// <summary>
  /// Whether tags read with today's stricter tag rule are among the reference's (made with a looser rule) in the same
  /// strongest-first order, and no more than the rule keeps.
  /// </summary>
  public static bool TagsWithin(IReadOnlyList<int> tags, IReadOnlyList<int> reference)
  {
    var at = 0;
    foreach (var tag in tags)
    {
      while (at < reference.Count && reference[at] != tag)
      {
        at++;
      }

      if (at == reference.Count)
      {
        return false;
      }

      at++;
    }

    return tags.Count <= Minnex.Photos.Sidecar.ImageReader.MaximumTags;
  }

  public static void Check(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static void CheckClose(double actual, double expected, double tolerance, string message)
  {
    if (!(Math.Abs(actual - expected) <= tolerance))
    {
      throw new InvalidOperationException($"{message} Expected {expected}, got {actual} (tolerance {tolerance}).");
    }
  }

  public static TException CheckThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  public static string TempDirectory(string name)
  {
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "readings-tests", $"{name}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(path);
    return path;
  }

  /// <summary>
  /// The reference fixture: prompt and label vectors of the SigLIP 2 base text model and image
  /// embeddings of public corpus images, all quantised to int8, with the readings the reference
  /// formulas computed from exactly these vectors.
  /// </summary>
  public sealed class ReferenceFixture
  {
    private ReferenceFixture(JsonDocument document, ImageTextModel model, IReadOnlyList<string> labels, IReadOnlyList<sbyte[]> embeddings, FixtureTextEncoder encoder)
    {
      Document = document;
      Model = model;
      Labels = labels;
      Embeddings = embeddings;
      Encoder = encoder;
    }

    public JsonDocument Document { get; }

    public ImageTextModel Model { get; }

    public IReadOnlyList<string> Labels { get; }

    public IReadOnlyList<sbyte[]> Embeddings { get; }

    public FixtureTextEncoder Encoder { get; }

    public JsonElement Items => Document.RootElement.GetProperty("items");

    public JsonElement Statistics => Document.RootElement.GetProperty("statistics");

    public static ReferenceFixture Load(string repoRoot)
    {
      var root = Path.Combine(repoRoot, "testdata", "expected", "image-readings");
      var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "reference.json")));
      var modelElement = document.RootElement.GetProperty("model");
      var model = new ImageTextModel(
              modelElement.GetProperty("id").GetString()!,
              modelElement.GetProperty("dimension").GetInt32(),
              modelElement.GetProperty("logitScale").GetDouble(),
              modelElement.GetProperty("logitBias").GetDouble());
      var prompts = document.RootElement.GetProperty("prompts").EnumerateArray().Select(prompt => prompt.GetString()!).ToArray();
      var labels = document.RootElement.GetProperty("labels").EnumerateArray().Select(label => label.GetString()!).ToArray();
      var templates = ImageVocabulary.LoadDefault().Templates;
      var labelPrompts = labels.SelectMany(label => TagVocabulary.PromptsOf(label, templates)).ToArray();
      var vectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
      AddVectors(vectors, prompts, File.ReadAllBytes(Path.Combine(root, "prompt-vectors.i8")), model.Dimension);
      AddVectors(vectors, labelPrompts, File.ReadAllBytes(Path.Combine(root, "label-vectors.i8")), model.Dimension);
      var embeddingBytes = File.ReadAllBytes(Path.Combine(root, "embeddings.i8"));
      var itemCount = document.RootElement.GetProperty("items").GetArrayLength();
      Check(embeddingBytes.Length == itemCount * model.Dimension, "The fixture must hold one embedding per item.");
      var embeddings = Enumerable.Range(0, itemCount)
              .Select(item => embeddingBytes.AsSpan(item * model.Dimension, model.Dimension).ToArray().Select(value => unchecked((sbyte)value)).ToArray())
              .ToArray();
      return new ReferenceFixture(document, model, labels, embeddings, new FixtureTextEncoder(model, vectors));
    }

    private static void AddVectors(Dictionary<string, float[]> vectors, IReadOnlyList<string> texts, byte[] bytes, int dimension)
    {
      Check(bytes.Length == texts.Count * dimension, "The fixture must hold one vector per prompt.");
      for (var index = 0; index < texts.Count; index++)
      {
        var quantized = bytes.AsSpan(index * dimension, dimension).ToArray().Select(value => unchecked((sbyte)value)).ToArray();
        vectors.TryAdd(texts[index], ImageEmbeddingMath.Dequantize(quantized));
      }
    }
  }

  /// <summary>A text encoder that answers from a fixed table and fails on any text it does not hold.</summary>
  public sealed class FixtureTextEncoder(ImageTextModel model, IReadOnlyDictionary<string, float[]> vectors) : IImageTextEncoder
  {
    public ImageTextModel Model { get; } = model;

    public int Calls { get; private set; }

    public int TextsEmbedded { get; private set; }

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
      Calls++;
      TextsEmbedded += texts.Count;
      var result = texts.Select(text => vectors.TryGetValue(text, out var vector)
              ? vector.ToArray()
              : throw new InvalidOperationException($"The fixture has no vector for the prompt '{text}'.")).ToArray();
      return Task.FromResult<IReadOnlyList<float[]>>(result);
    }
  }
}
