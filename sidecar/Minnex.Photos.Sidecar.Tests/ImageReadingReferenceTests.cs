using System.Text.Json;
using Minnex.Photos.Sidecar;
using static ReadingsTestSupport;

/// <summary>
/// The readings of real public corpus images agree with the reference formulas. The fixture holds
/// SigLIP 2 base embeddings of 260 public images and the text vectors of every prompt, quantised to
/// int8, and the readings the reference formulas computed from exactly those vectors: reference
/// statistics, keywords, content types, zero-shot sensitive readings (plain and paired), appeal,
/// surfaces, tags and percentiles.
/// </summary>
internal static class ImageReadingReferenceTests
{
  public static async Task RunAsync(string repoRoot)
  {
    var fixture = ReferenceFixture.Load(repoRoot);
    var vocabulary = ImageVocabulary.LoadDefault();
    var policy = SensitivePolicy.LoadDefault();
    var vectors = await ImageReadingVectors.BuildAsync(fixture.Encoder, vocabulary, policy, cache: null, CancellationToken.None);
    var tagVocabulary = TagVocabulary.FromLabels(fixture.Labels);
    var tags = await TagLabelVectors.BuildAsync(fixture.Encoder, tagVocabulary, vocabulary.Templates, cache: null, CancellationToken.None);

    var items = fixture.Items.EnumerateArray().ToArray();
    var samples = items.Select((item, index) => new ReferenceSample(fixture.Embeddings[index], item.GetProperty("sharp").GetDouble())).ToArray();
    var accumulator = new ReferenceStatisticsAccumulator(vectors, tags);
    accumulator.AddAll(samples, parallelism: 4);
    var snapshot = accumulator.ToSnapshot(DateTimeOffset.UnixEpoch);
    StatisticsAgree(fixture, vocabulary, snapshot);

    var reader = new ImageReader(vectors, tags, snapshot);
    var readings = reader.ReadBatch(fixture.Embeddings, samples.Select(sample => sample.SharpnessRaw).ToArray());
    var keywordCount = 0;
    var tagCount = 0;
    for (var index = 0; index < items.Length; index++)
    {
      ReadingAgrees(items[index], readings[index], snapshot, vectors);
      SensitivePartsAgree(items[index], reader.SensitivePartsOf(fixture.Embeddings[index]));
      keywordCount += readings[index].Keywords!.Count;
      tagCount += readings[index].Tags!.Count;
    }

    // What the pictures show, looked at by eye: the embeddings and prompts read the pixels, not only the formulas.
    PictureAnchor(fixture, readings, reader, "coco_2017/val2017/000000005992.jpg", "sheep", "Sheep", someone: false);
    PictureAnchor(fixture, readings, reader, "inria_holidays/holidays/100200.jpg", "waterfall", "Waterfall", someone: false);
    PictureAnchor(fixture, readings, reader, "coco_2017/val2017/000000000632.jpg", "bedroom", "Bedroom", someone: false);

    await SurfacesAgreeAsync(fixture, vocabulary, policy);
    Check(keywordCount > 100 && tagCount > 100, $"The reference images must exercise keywords and tags; got {keywordCount} keywords and {tagCount} tags.");
    Check(RecordEquals(readings[0], reader.Read(fixture.Embeddings[0], samples[0].SharpnessRaw)), "A single read must equal the batch read of the same item.");
  }

  /// <summary>
  /// No public image reaches the surface minimum of 0.1, so the kind and probability of each image's
  /// best surface prompt are checked with the minimum lowered: every image then has a surface.
  /// </summary>
  private static async Task SurfacesAgreeAsync(ReferenceFixture fixture, ImageVocabulary vocabulary, SensitivePolicy policy)
  {
    var everySurface = vocabulary with { Surfaces = vocabulary.Surfaces with { Minimum = 1e-9 } };
    var vectors = await ImageReadingVectors.BuildAsync(fixture.Encoder, everySurface, policy, cache: null, CancellationToken.None);
    var readings = new ImageReader(vectors, tags: null, statistics: null).ReadBatch(fixture.Embeddings, fixture.Embeddings.Select(_ => (double?)null).ToArray());
    var kinds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (item, reading) in fixture.Items.EnumerateArray().Zip(readings))
    {
      var file = item.GetProperty("file").GetString();
      var best = item.GetProperty("surfBest");
      var surface = reading.Surface ?? throw new InvalidOperationException($"{file}: with the minimum lowered every image has a surface.");
      Check(surface.Kind == best[0].GetString(), $"{file}: the best surface kind must be {best[0].GetString()}; got {surface.Kind}.");
      CheckClose(surface.P, best[1].GetDouble(), 0.00051, $"{file}: the best surface probability must agree.");
      kinds.Add(surface.Kind);
    }

    Check(kinds.SetEquals(["screen", "print"]), "The public images must exercise both surface kinds.");
  }

  private static void PictureAnchor(ReferenceFixture fixture, IReadOnlyList<ImageReading> readings, ImageReader reader, string fileEnd, string keyword, string tag, bool someone)
  {
    var index = fixture.Items.EnumerateArray().Select((item, position) => (item, position)).Single(entry => entry.item.GetProperty("file").GetString()!.EndsWith(fileEnd, StringComparison.Ordinal)).position;
    Check(readings[index].Keywords![0].ConceptId == keyword, $"{fileEnd} must read as '{keyword}' first; got '{readings[index].Keywords![0].ConceptId}'.");
    Check(fixture.Labels[readings[index].Tags![0]] == tag, $"{fileEnd} must carry the tag '{tag}' first.");
    Check(reader.SensitivePartsOf(fixture.Embeddings[index]).Someone == someone, $"{fileEnd}: nobody is in the picture, so the person check must say so.");
  }

  private static bool RecordEquals(ImageReading left, ImageReading right) =>
          JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);

  private static void StatisticsAgree(ReferenceFixture fixture, ImageVocabulary vocabulary, ReferenceStatisticsSnapshot snapshot)
  {
    var statistics = fixture.Statistics;
    var keys = statistics.GetProperty("conceptKeys").EnumerateArray().Select(key => key.GetString()).ToArray();
    Check(keys.SequenceEqual(vocabulary.Concepts.Select(concept => $"{concept.Group}:{concept.Id}")), "Concepts must be read in the reference order.");
    var mean = statistics.GetProperty("conceptMean").EnumerateArray().Select(value => value.GetDouble()).ToArray();
    var spread = statistics.GetProperty("conceptSd").EnumerateArray().Select(value => value.GetDouble()).ToArray();
    for (var index = 0; index < mean.Length; index++)
    {
      CheckClose(snapshot.ConceptMean[index], mean[index], 2e-6, $"Concept {keys[index]} mean must agree.");
      CheckClose(snapshot.ConceptSpread[index], spread[index], 2e-6, $"Concept {keys[index]} spread must agree.");
    }

    var labelMean = statistics.GetProperty("labelMean").EnumerateArray().Select(value => value.GetDouble()).ToArray();
    var labelSpread = statistics.GetProperty("labelSd").EnumerateArray().Select(value => value.GetDouble()).ToArray();
    Check(snapshot.LabelMean!.Length == labelMean.Length, "Every label must have statistics.");
    for (var index = 0; index < labelMean.Length; index++)
    {
      CheckClose(snapshot.LabelMean[index], labelMean[index], 2e-6, $"Label {fixture.Labels[index]} mean must agree.");
      CheckClose(snapshot.LabelSpread![index], labelSpread[index], 2e-6, $"Label {fixture.Labels[index]} spread must agree.");
    }

    Check(snapshot.ItemCount == fixture.Items.GetArrayLength(), "The snapshot counts every item.");
  }

  private static void SensitivePartsAgree(JsonElement expected, SensitiveReadingParts actual)
  {
    var file = expected.GetProperty("file").GetString();
    Check(actual.Someone == expected.GetProperty("someone").GetBoolean(), $"{file}: the person check must agree.");
    foreach (var category in expected.GetProperty("plain").EnumerateObject())
    {
      CheckClose(actual.Plain[category.Name], category.Value.GetDouble(), 0.00011, $"{file}: plain {category.Name} must agree.");
    }

    foreach (var category in expected.GetProperty("paired").EnumerateObject())
    {
      CheckClose(actual.Paired[category.Name], category.Value.GetDouble(), 0.00011, $"{file}: paired {category.Name} must agree.");
    }

    Check(actual.Paired.Count == 3, $"{file}: the three categories with phrase pairs, and only they, have a paired reading.");
  }

  private static void ReadingAgrees(JsonElement expected, ImageReading actual, ReferenceStatisticsSnapshot snapshot, ImageReadingVectors vectors)
  {
    var file = expected.GetProperty("file").GetString();
    var keywords = actual.Keywords!;
    var reference = ReferenceKeywords(expected).ToDictionary(keyword => keyword.Id, StringComparer.Ordinal);
    Check(
            KeywordsAgree(keywords.Select(keyword => keyword.ConceptId).ToArray(), expected),
            $"{file}: keywords must agree with the reference's under today's rule: reference [{string.Join(", ", reference.Keys)}], got [{string.Join(", ", keywords.Select(keyword => keyword.ConceptId))}].");
    foreach (var keyword in keywords)
    {
      var match = reference[keyword.ConceptId];
      Check(keyword.Group == match.Group, $"{file}: keyword group must agree.");
      CheckClose(keyword.P, match.P, 0.0011, $"{file}: keyword {keyword.ConceptId} p must agree.");
      CheckClose(keyword.Z, match.Z, 0.11, $"{file}: keyword {keyword.ConceptId} z must agree.");
    }

    var contentType = expected.GetProperty("ct");
    Check(actual.ContentType.Id == contentType[0].GetString(), $"{file}: content type must be {contentType[0].GetString()}; got {actual.ContentType.Id}.");
    CheckClose(actual.ContentType.Share, contentType[1].GetDouble(), 0.0011, $"{file}: content type share must agree.");

    var sensitive = expected.GetProperty("sens");
    Check(actual.SensitiveScores.Count == 7, $"{file}: every zero-shot category must have a reading.");
    foreach (var category in sensitive.EnumerateObject())
    {
      CheckClose(actual.SensitiveScores[category.Name], category.Value.GetDouble(), 0.00011, $"{file}: {category.Name} must agree.");
    }

    CheckClose(actual.AppealRaw, expected.GetProperty("aest").GetDouble(), 0.00011, $"{file}: raw appeal must agree.");
    CheckClose(actual.SharpnessRaw!.Value, expected.GetProperty("sharp").GetDouble(), 1e-9, $"{file}: sharpness must be stored as given.");
    CheckClose(snapshot.AppealPercentile(actual.AppealRaw)!.Value, expected.GetProperty("aestPct").GetInt32(), 0, $"{file}: appeal percentile must agree.");
    CheckClose(snapshot.SharpnessPercentile(actual.SharpnessRaw)!.Value, expected.GetProperty("sharpPct").GetInt32(), 0, $"{file}: sharpness percentile must agree.");

    var surface = expected.TryGetProperty("surf", out var surfaceElement) ? surfaceElement : (JsonElement?)null;
    Check((surface is null) == (actual.Surface is null), $"{file}: surface presence must agree.");
    if (surface is { } value)
    {
      Check(actual.Surface!.Kind == value[0].GetString(), $"{file}: surface kind must agree.");
    }

    var expectedTags = expected.GetProperty("tags").EnumerateArray().Select(tag => tag.GetInt32()).ToArray();
    Check(TagsWithin(actual.Tags!, expectedTags), $"{file}: tags must be among the reference's in its order: reference [{string.Join(", ", expectedTags)}], got [{string.Join(", ", actual.Tags!)}].");
    Check(actual.ModelId == vectors.Model.Id && actual.StatisticsId == snapshot.Id && actual.PolicyId == vectors.Policy.Id, $"{file}: the reading must record its model, snapshot and policy.");
  }
}
