using System.Text;
using Minnex.Photos.Sidecar;
using static ReadingsTestSupport;

/// <summary>
/// Every threshold of the image readings, tested at and around its bar with cosines chosen to give
/// exact match probabilities and z-scores.
/// </summary>
internal static class ImageReadingRuleTests
{
  private static readonly ImageTextModel Model = new("test-model", 8, 112.67, -16.77);

  public static void Run()
  {
    VocabularyShape();
    VocabularyValidation();
    KeywordRule();
    ContentTypeRule();
    TagRule();
    SurfaceRule();
    PlainAndPairedReadings();
    StoredSharpness();
    TagSplitMergesCuratedLabels();
    ReaderMissingStatesAndGuards();
  }

  /// <summary>The cosine at which the model's match probability is exactly <paramref name="p"/>.</summary>
  private static float CosineFor(double p) => (float)((Math.Log(p / (1 - p)) - Model.LogitBias) / Model.LogitScale);

  private static void VocabularyShape()
  {
    var vocabulary = ImageVocabulary.LoadDefault();
    Check(vocabulary.Groups.Select(group => (group.Id, group.Concepts.Count)).SequenceEqual([("scene", 46), ("subject", 64), ("activity", 30)]), "46 scenes, 64 things and people, 30 activities.");
    Check(vocabulary.Concepts.Count == 140, "140 curated concepts.");
    Check(vocabulary.Groups.Select(group => group.Label).SequenceEqual(["Scenes", "Things and people", "Activities and occasions"]), "Group labels.");
    Check(vocabulary.ContentTypes.Select(type => type.Id).SequenceEqual(["photo", "screenshot", "document", "receipt", "meme", "whiteboard", "handwriting", "map", "artwork", "print", "sign", "code", "chart", "slide", "logo"]), "15 content types in the filter order.");
    Check(vocabulary.ContentTypes.All(type => type.Prompts.Count >= 1), "Every content type has prompts.");
    var artwork = vocabulary.ContentTypes.Single(type => type.Id == "artwork");
    Check(artwork is { Label: "Drawings and paintings", Singular: "Drawing or painting", IncomingWord: "drawings" }, "Content types carry three label forms.");
    Check(vocabulary.ContentTypes.Single(type => type.Id == "photo").IncomingWord is null, "Photos are not listed in the Incoming note.");
    Check(vocabulary.Templates.SequenceEqual(["this is a photo of {}.", "a photo showing {}."]), "Two prompt templates.");
    Check(ImageVocabulary.Templated(vocabulary.Templates, ["A Dog"]).SequenceEqual(["this is a photo of a dog.", "a photo showing a dog."]), "Templated prompts are lower-cased, each phrase in every template.");
    Check(vocabulary.Surfaces.Minimum == 0.1 && vocabulary.Surfaces.Kinds.Select(kind => (kind.Id, kind.Prompts.Count)).SequenceEqual([("screen", 5), ("print", 4)]), "Five screen and four print prompts; a surface needs 0.1.");
    Check(vocabulary.Appeal.Good.Count == 2 && vocabulary.Appeal.Bad.Count == 2, "Two prompts on each side of the appeal direction.");
    Check(vocabulary.Concepts.Any(concept => concept.Id == "bunad") && vocabulary.Concepts.Any(concept => concept.Id == "fjord"), "The vocabulary holds the owner's locale concepts.");
  }

  private static void VocabularyValidation()
  {
    static ImageVocabulary Parse(string json) => ImageVocabulary.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json)));
    const string Valid = """
      {"id": "v1", "templates": ["a {}."], "groups": [{"id": "scene", "label": "Scenes", "concepts": [{"id": "beach", "label": "Beach", "prompts": ["a beach"]}]}],
       "contentTypes": [{"id": "photo", "label": "Photos", "singular": "Photo", "incomingWord": null, "prompts": ["a photo"]}],
       "appeal": {"good": ["good"], "bad": ["bad"]}, "surfaces": {"minimum": 0.1, "kinds": [{"id": "screen", "prompts": ["a screen"]}]}}
      """;
    Check(Parse(Valid).Concepts.Single().Id == "beach", "A minimal vocabulary parses.");
    CheckThrows<InvalidDataException>(() => Parse(Valid.Replace("\"id\": \"photo\"", "\"id\": \"picture\"")), "The content types must include photo.");
    CheckThrows<InvalidDataException>(() => Parse(Valid.Replace("a {}.", "a photo.")), "A template must hold one '{}'.");
    CheckThrows<InvalidDataException>(() => Parse(Valid.Replace("\"prompts\": [\"a beach\"]", "\"prompts\": []")), "A concept needs prompts.");
    CheckThrows<InvalidDataException>(() => Parse(Valid.Replace("\"minimum\": 0.1", "\"minimum\": 1.5")), "The surface minimum is a probability.");
    CheckThrows<InvalidDataException>(() => Parse(Valid.Replace("{\"id\": \"beach\", \"label\": \"Beach\", \"prompts\": [\"a beach\"]}", "{\"id\": \"beach\", \"label\": \"Beach\", \"prompts\": [\"a beach\"]}, {\"id\": \"beach\", \"label\": \"Beach 2\", \"prompts\": [\"x\"]}")), "Concept ids are unique.");
  }

  private static void KeywordRule()
  {
    var concepts = Enumerable.Range(0, 6).Select(index => new CuratedConcept("scene", $"c{index}", $"C{index}", ["x"])).ToArray();
    var spread = Enumerable.Repeat(0.01f, 6).ToArray();
    float[] MeanFor(float[] cosines, double[] z) => cosines.Select((cosine, index) => (float)(cosine - (z[index] * (0.01 + ImageReader.ConceptSpreadEpsilon)))).ToArray();

    var cosines = new[] { CosineFor(0.0301), CosineFor(0.0299), CosineFor(0.0101), CosineFor(0.0101), CosineFor(0.0099), CosineFor(0.5) };
    var z = new[] { 0d, 0, 3.01, 2.99, 5, 0 };
    var kept = ImageReader.KeywordRule(concepts, cosines, MeanFor(cosines, z), spread, Model);
    Check(kept.Select(keyword => keyword.ConceptId).SequenceEqual(["c5", "c2", "c0"]),
            $"p ≥ 0.03 keeps a concept; z ≥ 3 keeps it at p ≥ 0.01; below both it is dropped; kept in 4p + z/10 order. Got [{string.Join(", ", kept.Select(keyword => keyword.ConceptId))}].");
    Check(kept[0].P == 0.5 && kept[1].Z == 3.0 && kept[1].P == 0.01 && kept[2].P == 0.03, "Kept keywords store p to 3 and z to 1 decimal.");

    // Order: 4p + z/10 ranks a z of 6 at p 0.011 (0.644) over p 0.1 at z 0 (0.4).
    var ordered = ImageReader.KeywordRule(concepts[..2], new[] { CosineFor(0.1), CosineFor(0.011) }, MeanFor(new[] { CosineFor(0.1), CosineFor(0.011) }, [0, 6]), spread[..2], Model);
    Check(ordered.Select(keyword => keyword.ConceptId).SequenceEqual(["c1", "c0"]), "A concept that stands out strongly can outrank a more probable one.");

    var many = Enumerable.Range(0, 20).Select(index => new CuratedConcept("subject", $"k{index}", $"K{index}", ["x"])).ToArray();
    var manyCosines = Enumerable.Range(0, 20).Select(index => CosineFor(0.03 + (index * 0.01))).ToArray();
    var fourteen = ImageReader.KeywordRule(many, manyCosines, new float[20], Enumerable.Repeat(1f, 20).ToArray(), Model);
    Check(fourteen.Count == ImageReader.MaximumKeywords && fourteen[0].ConceptId == "k19" && fourteen[^1].ConceptId == "k6", "At most 14 keywords, strongest first.");
  }

  private static void ContentTypeRule()
  {
    Check(ImageReader.ContentTypeRule([0.3, 0.59, 0.11], photoIndex: 0) == 0, "Another type below 0.6 leaves the item a photo (2).");
    Check(ImageReader.ContentTypeRule([0.3, 0.6, 0.1], photoIndex: 0) == 1, "Another type at 0.6 wins.");
    Check(ImageReader.ContentTypeRule([0.2, 0.35, 0.45], photoIndex: 1) == 1, "The photo index need not be first.");
    Check(ImageReader.ContentTypeRule([0.5, 0.25, 0.25], photoIndex: 0) == 0, "A photo that wins stays a photo, whatever its share.");
    Check(ImageReader.ContentTypeRule([0.2, 0.4, 0.4], photoIndex: 0) == 0, "A tie below 0.6 stays a photo.");
    var shares = ImageEmbeddingMath.ScaledSoftmax(new[] { 0.10f, 0.11f }, 100);
    CheckClose(shares[1], 1 / (1 + Math.Exp(-1)), 1e-6, "The content softmax uses the logit scale and no bias.");
    Check(new ContentTypeReading("photo", 0.59).Unsure && !new ContentTypeReading("photo", 0.6).Unsure, "A share below 0.6 reads as unsure.");
  }

  private static void TagRule()
  {
    var spread = Enumerable.Repeat(0.02f, 5).ToArray();
    var cosines = new[] { CosineFor(0.0051), CosineFor(0.0051), CosineFor(0.0049), CosineFor(0.3), CosineFor(0.3) };
    var z = new[] { 3.51, 3.49, 5, 4, 6 };
    var mean = cosines.Select((cosine, index) => (float)(cosine - (z[index] * 0.02))).ToArray();
    var tags = ImageReader.TagRule(cosines, mean, spread, Model);
    Check(tags.SequenceEqual([4, 3, 0]), $"A tag needs z ≥ 3.5 and p ≥ 0.005, strongest z first; got [{string.Join(", ", tags)}].");

    var many = Enumerable.Range(0, 30).Select(_ => CosineFor(0.5)).ToArray();
    var manyMean = Enumerable.Range(0, 30).Select(index => (float)(many[index] - ((4 + (index * 0.1)) * 0.02))).ToArray();
    var ten = ImageReader.TagRule(many, manyMean, Enumerable.Repeat(0.02f, 30).ToArray(), Model);
    Check(ten.Count == ImageReader.MaximumTags && ten[0] == 29 && ten[^1] == 20, "At most 10 tags, highest z first.");
  }

  private static void SurfaceRule()
  {
    Check(ImageReader.SurfaceRule(["screen", "print"], [0.1, 0.05], 0.1) == new SurfaceReading("screen", 0.1), "A surface at 0.1 is stored.");
    Check(ImageReader.SurfaceRule(["screen", "print"], [0.0999, 0.05], 0.1) is null, "Below 0.1 there is no surface.");
    Check(ImageReader.SurfaceRule(["screen", "print"], [0.2, 0.4], 0.1)!.Kind == "print", "The kind with the better prompt wins.");
    Check(ImageReader.SurfaceRule(["screen", "print"], [0.3, 0.3], 0.1)!.Kind == "screen", "On a tie the first kind wins.");
  }

  private static void PlainAndPairedReadings()
  {
    var p = ImageEmbeddingMath.MatchProbability(CosineFor(0.4), Model);
    CheckClose(ImageReader.PlainRule(CosineFor(0.4), CosineFor(0.3), Model), Math.Round(p, 4), 1e-12, "A reading that beats the hard negatives counts in full.");
    CheckClose(ImageReader.PlainRule(CosineFor(0.4), CosineFor(0.4), Model), Math.Round(p * 0.5, 4), 1e-12, "A reading that does not beat them is halved (a tie does not beat).");
    CheckClose(ImageReader.PlainRule(CosineFor(0.00004), CosineFor(0.3), Model), 0, 1e-12, "Readings are rounded to 4 decimals.");

    var fits = new[] { CosineFor(0.2), CosineFor(0.6) };
    var clothed = new[] { CosineFor(0.1), CosineFor(0.9) };
    CheckClose(ImageReader.PairedRule(fits, clothed, someone: true, Model), Math.Max(ImageEmbeddingMath.MatchProbability(fits[0], Model), ImageEmbeddingMath.MatchProbability(fits[1], Model) * 0.1), 1e-9,
            "A phrase counts in full only where it fits better than its clothed counterpart, else a tenth.");
    CheckClose(ImageReader.PairedRule(fits, clothed, someone: false, Model), ImageEmbeddingMath.MatchProbability(fits[0], Model) * 0.1, 1e-9, "Without anyone in the photo the reading counts a tenth again.");
    CheckClose(ImageReader.PairedRule(new[] { CosineFor(0.5) }, new[] { CosineFor(0.5) }, someone: true, Model), 0.05, 1e-6, "A phrase that only ties its counterpart counts a tenth.");
  }

  private static void StoredSharpness()
  {
    Check(ImageReader.StoredSharpness(double.NaN) is null && ImageReader.StoredSharpness(double.PositiveInfinity) is null, "A non-finite sharpness is stored as no value.");
    Check(ImageReader.StoredSharpness(null) is null, "No sharpness stays none.");
    Check(ImageReader.StoredSharpness(123.456) == 123.5 && ImageReader.StoredSharpness(0) == 0, "Sharpness is stored to one decimal.");
  }

  private static void TagSplitMergesCuratedLabels()
  {
    var vocabulary = ImageVocabulary.LoadDefault();
    var tags = TagVocabulary.FromLabels(["Airplane", "Car", "Carousel", "Dog", "Fjord", "Zebra"]);
    var matches = tags.CuratedMatches(vocabulary);
    Check(matches.Keys.Order().SequenceEqual([0, 1, 3, 4]) && matches[1].Id == "car" && matches[1].Group == "subject", "Labels equal to curated labels (case ignored) map to their concepts.");
    var split = TagSplit.Of([5, 1, 2, 3], matches);
    Check(split.CuratedConceptIds.SequenceEqual(["car", "dog"]) && split.OpenTags.SequenceEqual([5, 2]), "A tag named like a curated keyword counts as that keyword; the rest stay open tags in order (4).");
  }

  private static void ReaderMissingStatesAndGuards()
  {
    var encoder = new HashedTextEncoder(new ImageTextModel("hashed", 16, 100, -10));
    var vectors = ImageReadingVectors.BuildAsync(encoder, ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), cache: null, CancellationToken.None).GetAwaiter().GetResult();
    var embedding = ImageEmbeddingMath.Quantize(ImageEmbeddingMath.Normalized(Enumerable.Range(0, 16).Select(index => (float)Math.Sin(index + 1)).ToArray()));
    var before = new ImageReader(vectors, tags: null, statistics: null).Read(embedding, 12.34);
    Check(before.Keywords is null && before.Tags is null && before.StatisticsId is null, "Before the first snapshot an item has no keywords and no tags.");
    Check(before.SensitiveScores.Count == 7 && before.ContentType.Id.Length > 0 && before.SharpnessRaw == 12.3, "... but it has sensitive readings, a content type and its sharpness.");
    Check(before.SensitiveScores.Values.All(double.IsFinite) && double.IsFinite(before.AppealRaw), "No reading is NaN or infinite.");

    var accumulator = new ReferenceStatisticsAccumulator(vectors, tags: null);
    accumulator.AddBatch([new ReferenceSample(embedding, 10)]);
    var snapshot = accumulator.ToSnapshot(DateTimeOffset.UnixEpoch);
    var after = new ImageReader(vectors, tags: null, snapshot).Read(embedding, null);
    Check(after.Keywords is not null && after.Tags is null && after.SharpnessRaw is null, "With a snapshot but no tag vocabulary: keywords, and tags missing.");

    var other = ImageReadingVectors.BuildAsync(new HashedTextEncoder(new ImageTextModel("other", 16, 100, -10)), ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), null, CancellationToken.None).GetAwaiter().GetResult();
    CheckThrows<ArgumentException>(() => new ImageReader(other, null, snapshot), "A snapshot of another model is refused.");
    CheckThrows<ArgumentException>(() => new ImageReader(vectors, null, null).Read(Enumerable.Repeat((sbyte)1, 8).ToArray(), null), "An embedding of another dimension is refused.");
    CheckThrows<ArgumentException>(() => ImageEmbeddingMath.Dequantize(new sbyte[16]), "An all-zero embedding has no direction.");
  }
}

/// <summary>A text encoder that turns each text into a fixed pseudo-random unit vector from its hash.</summary>
internal sealed class HashedTextEncoder(ImageTextModel model) : IImageTextEncoder
{
  public ImageTextModel Model { get; } = model;

  public int Calls { get; private set; }

  public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
  {
    Calls++;
    var vectors = texts.Select(text =>
    {
      var random = new Random(BitConverter.ToInt32(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0));
      return ImageEmbeddingMath.Normalized(Enumerable.Range(0, Model.Dimension).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray());
    }).ToArray();
    return Task.FromResult<IReadOnlyList<float[]>>(vectors);
  }
}
