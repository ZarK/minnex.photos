using Minnex.Photos.Sidecar;
using static ReadingsTestSupport;

/// <summary>
/// The tag vocabulary merge and its pins, the text vector cache, and the reference statistics:
/// percentile tables, the snapshot schedule, re-derivation, the codec and parallel accumulation.
/// </summary>
internal static class ReadingDataTests
{
  private const string DescriptionsCsv =
          "LabelName,DisplayName\n/m/011k07,Tortoise\n/m/012n7d,\"Ambulance, emergency\"\n/m/0138tl,Toy\n/m/0199g,Bicycle\n/m/0k4j,Car\n"
          + "/m/0x,Sailing (Sport)\n/m/0y,Sailing\n/m/0z,Jaguar (Animal)\n/m/0q,  Spaced name \n/m/notrain,Not trainable\n/m/0w,\"Quote \"\"inner\"\" word\"\n";

  private const string Trainable = "/m/011k07\n/m/012n7d /m/0138tl\n/m/0199g\n/m/0k4j\n/m/0x\n/m/0y\n/m/0z\n/m/0q\n/m/unknown\n/m/0w\n";

  private const string RecognizeAnything = "car\ntortoise\njaguar\ndance\n3d glasses\ntoy (object)\nmouse (animal)\nmouse (device)\nzebra crossing\n\n  apple  \nBicycle wheel\n";

  public static async Task RunAsync()
  {
    TagVocabularyMerge();
    TagVocabularyPins();
    await TextVectorCacheAsync();
    TextVectorCacheDirectory();
    PercentileTables();
    Schedule();
    await StatisticsAsync();
  }

  /// <summary>The expected list is what the reference merge makes of the same three excerpts.</summary>
  private static void TagVocabularyMerge()
  {
    var vocabulary = TagVocabulary.Merge(DescriptionsCsv, Trainable, RecognizeAnything);
    string[] expected = ["3d glasses", "Ambulance, emergency", "Apple", "Bicycle", "Bicycle wheel", "Car", "Dance", "Jaguar", "Mouse", "Quote \"inner\" word", "Sailing", "Spaced name", "Tortoise", "Toy", "Zebra crossing"];
    Check(vocabulary.Labels.SequenceEqual(expected), $"The merge must give [{string.Join(" | ", expected)}]; got [{string.Join(" | ", vocabulary.Labels)}].");
    Check(vocabulary.Id.StartsWith("tags-", StringComparison.Ordinal) && vocabulary.Id == TagVocabulary.Merge(DescriptionsCsv, Trainable, RecognizeAnything).Id, "The vocabulary id is stable for the same labels.");
    Check(vocabulary.Id != TagVocabulary.FromLabels(expected.Take(14)).Id, "Another label list has another id.");
    Check(TagVocabulary.PromptsOf("Sea Turtle", ["this is a photo of {}.", "a photo showing {}."]).SequenceEqual(["this is a photo of sea turtle.", "a photo showing sea turtle."]), "Label prompts are the lower-cased label in each template.");
    CheckThrows<ArgumentException>(() => TagVocabulary.FromLabels(["Car", "car"]), "Labels must differ with case ignored.");
  }

  private static void TagVocabularyPins()
  {
    var directory = TempDirectory("labels");
    try
    {
      File.WriteAllText(Path.Combine(directory, TagVocabulary.OpenImagesDescriptionsFile), DescriptionsCsv);
      File.WriteAllText(Path.Combine(directory, TagVocabulary.OpenImagesTrainableFile), Trainable);
      var missing = CheckThrows<FileNotFoundException>(() => TagVocabulary.Load(new TagVocabularyOptions(directory)), "A missing label file is reported.");
      Check(missing.Message.Contains(TagVocabulary.RecognizeAnythingFile, StringComparison.Ordinal), "The report names the missing file.");
      File.WriteAllText(Path.Combine(directory, TagVocabulary.RecognizeAnythingFile), RecognizeAnything);
      var changed = CheckThrows<InvalidDataException>(() => TagVocabulary.Load(new TagVocabularyOptions(directory)), "A label file that does not match its pin is refused.");
      Check(changed.Message.Contains("SHA-256", StringComparison.Ordinal), "The refusal names the pin.");
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }

    Check(TagVocabulary.PinnedSources.Count == 3 && TagVocabulary.PinnedSources.All(source => source.Sha256.Length == 64), "Three label files, each pinned by SHA-256.");
    Check(TagVocabulary.PinnedSources.Select(source => source.Licence).SequenceEqual(["CC BY 4.0", "CC BY 4.0", "Apache-2.0"]), "The label files record their licences.");
    var configured = TagVocabularyOptions.FromEnvironment(name => name == TagVocabularyOptions.LabelsDirectoryVariable ? " D:/labels " : null);
    Check(configured.LabelsDirectory == "D:/labels", "MINNEX_TAG_LABELS_DIR names the label directory.");
    var fallback = TagVocabularyOptions.FromEnvironment(_ => null);
    Check(fallback.LabelsDirectory.Contains(TagVocabularyOptions.Pack, StringComparison.Ordinal), "Without it the labels are read from the pack.");
  }

  private static async Task TextVectorCacheAsync()
  {
    var directory = TempDirectory("vectors");
    try
    {
      var cache = new TextVectorCache(directory);
      var encoder = new HashedTextEncoder(new ImageTextModel("hashed-a", 12, 100, -10));
      var texts = new[] { "a photo of a dog.", "a photo of a cat." };
      var first = await cache.GetOrEmbedAsync(encoder, "concepts", texts, CancellationToken.None);
      var second = await cache.GetOrEmbedAsync(encoder, "concepts", texts, CancellationToken.None);
      Check(encoder.Calls == 1 && first.Values.SequenceEqual(second.Values), "Vectors are embedded once and then read from the cache.");
      Check(Math.Abs(ImageEmbeddingMath.Dot(first.Row(0), first.Row(0)) - 1) < 1e-5, "Cached vectors are unit vectors.");

      await cache.GetOrEmbedAsync(encoder, "concepts", [texts[0], "a photo of a horse."], CancellationToken.None);
      Check(encoder.Calls == 2, "Another prompt list is embedded again.");
      var otherModel = new HashedTextEncoder(new ImageTextModel("hashed-b", 12, 100, -10));
      await cache.GetOrEmbedAsync(otherModel, "concepts", texts, CancellationToken.None);
      Check(otherModel.Calls == 1, "Another model never reads this model's vectors.");
      Check(TextVectorCache.KeyOf("m", ["ab", "c"]) != TextVectorCache.KeyOf("m", ["a", "bc"]), "The key separates the prompts.");
      var otherRevision = new HashedTextEncoder(new ImageTextModel("hashed-a", 12, 100, -10, Revision: "other-bytes"));
      await cache.GetOrEmbedAsync(otherRevision, "concepts", texts, CancellationToken.None);
      Check(otherRevision.Calls == 1, "The same model id with another pinned revision never reads these vectors.");
      Check(
          TextVectorCache.KeyOf(new ImageTextModel("m", 12, 100, -10), texts) == TextVectorCache.KeyOf("m", texts)
              && TextVectorCache.KeyOf(new ImageTextModel("m", 12, 100, -10, Revision: "r1"), texts) != TextVectorCache.KeyOf(new ImageTextModel("m", 12, 100, -10, Revision: "r2"), texts),
          "The key holds the model's revision when it is known.");

      foreach (var file in Directory.GetFiles(directory, "concepts-*.vec"))
      {
        var bytes = File.ReadAllBytes(file);
        File.WriteAllBytes(file, bytes[..^4]);
      }

      var repaired = await cache.GetOrEmbedAsync(encoder, "concepts", texts, CancellationToken.None);
      Check(encoder.Calls == 3 && repaired.Values.SequenceEqual(first.Values), "A damaged cache file is computed again.");
      await CheckThrowsAsync(() => TextVectorCache.EmbedAsync(new WrongDimensionEncoder(), texts, CancellationToken.None), "An encoder answer of the wrong dimension is refused.");
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  /// <summary>The cache folder belongs to the machine, not to a library.</summary>
  private static void TextVectorCacheDirectory()
  {
    var cache = Path.GetFullPath("D:/cache");
    Check(TextVectorCache.ResolveDirectory(cache) == Path.Combine(cache, "text-vectors"), "The vectors are kept in the cache folder of Minnex Photos.");
    Check(TextVectorCache.ResolveDirectory() == Path.Combine(LibraryLocation.CacheFolder, "text-vectors"), "Without a folder given, the cache folder of this process is used.");
    var siglip = ModelCatalog.Models.Single(model => model.Id == ModelCatalog.SiglipBaseId);
    var revision = SiglipPromptEncoder.RevisionOf(siglip);
    Check(
        revision.Contains(siglip.File(ModelFileRole.TextModel).Sha256, StringComparison.Ordinal)
            && revision.Contains(siglip.File(ModelFileRole.Tokenizer).Sha256, StringComparison.Ordinal)
            && !revision.Contains(siglip.File(ModelFileRole.VisionModel).Sha256, StringComparison.Ordinal),
        "The revision of a SigLIP text side pins its text model and tokenizer files.");
  }

  private static void PercentileTables()
  {
    var table = PercentileTable.FromValues([5, 1, 3, 2, 4]);
    Check(table.Percentile(1) == 0 && table.Percentile(3) == 40 && table.Percentile(5.5) == 100 && table.Percentile(0) == 0, "A percentile is round(values below ÷ values × 100).");
    Check(table.Percentile(2.5) == 40 && table.Percentile(double.NaN) is null, "Values between points count those below; a non-finite value has none.");
    Check(PercentileTable.FromValues([double.NaN, 1, double.PositiveInfinity]).Values.Length == 1, "Non-finite values never enter a table.");
    Check(PercentileTable.FromValues([]).Percentile(1) is null, "An empty table gives no percentile.");
    Check(new PercentileTable([1, 1, 1, 2]).Percentile(1) == 0 && new PercentileTable([1, 1, 1, 2]).Percentile(2) == 75, "Ties count as not below.");

    var values = Enumerable.Range(0, 250_000).Select(index => (double)((index * 7919L) % 250_000)).ToArray();
    var large = PercentileTable.FromValues(values);
    Check(large.Values.Length == PercentileTable.MaximumPoints, "A large sample keeps 10,001 order statistics.");
    var worst = 0;
    foreach (var probe in new[] { 0d, 1234, 62_500, 124_999.5, 187_345, 249_999 })
    {
      var exact = (int)Math.Round(values.Count(value => value < probe) / (double)values.Length * 100, MidpointRounding.ToEven);
      worst = Math.Max(worst, Math.Abs(exact - large.Percentile(probe)!.Value));
    }

    Check(worst <= 1, $"A quantile table places a value within rounding of its exact percentile; off by {worst}.");
    CheckThrows<ArgumentException>(() => new PercentileTable([2, 1]), "Table values must be sorted.");
  }

  private static void Schedule()
  {
    Check(!ReferenceStatisticsSchedule.IsFirstSnapshotDue(9_999, firstImportFullyRead: false), "Not before 10,000 items while the first import is still being read.");
    Check(ReferenceStatisticsSchedule.IsFirstSnapshotDue(10_000, firstImportFullyRead: false), "At 10,000 items.");
    Check(ReferenceStatisticsSchedule.IsFirstSnapshotDue(250, firstImportFullyRead: true), "Or when the first import is fully read.");
    Check(!ReferenceStatisticsSchedule.IsFirstSnapshotDue(0, firstImportFullyRead: true), "Never over no items.");
    Check(!ReferenceStatisticsSchedule.IsPriorReplacementDue(20, importFullyRead: true) && !ReferenceStatisticsSchedule.IsPriorReplacementDue(999, importFullyRead: true), "The prior stays while the library has fewer than 1,000 read items, even after an import is fully read.");
    Check(ReferenceStatisticsSchedule.IsPriorReplacementDue(1_000, importFullyRead: true) && !ReferenceStatisticsSchedule.IsPriorReplacementDue(1_000, importFullyRead: false), "From 1,000 read items the first-snapshot rule replaces the prior at the end of an import.");
    Check(ReferenceStatisticsSchedule.IsPriorReplacementDue(10_000, importFullyRead: false), "Or at 10,000 items.");
    Check(!ReferenceStatisticsSchedule.IsRenewalDue(50_000, 54_999) && ReferenceStatisticsSchedule.IsRenewalDue(50_000, 55_000), "Renewed when the library grew by 10%.");
    Check(!ReferenceStatisticsSchedule.IsRenewalDue(500_000, 509_999) && ReferenceStatisticsSchedule.IsRenewalDue(500_000, 510_000), "Or by 10,000 items, whichever comes first.");
    Check(!ReferenceStatisticsSchedule.IsRenewalDue(1_000, 1_000), "Not without growth.");
  }

  private static async Task StatisticsAsync()
  {
    var model = new ImageTextModel("hashed-stats", 24, 100, -10);
    var encoder = new HashedTextEncoder(model);
    var vocabulary = ImageVocabulary.LoadDefault();
    var policy = SensitivePolicy.LoadDefault();
    var vectors = await ImageReadingVectors.BuildAsync(encoder, vocabulary, policy, null, CancellationToken.None);
    var tags = await TagLabelVectors.BuildAsync(encoder, TagVocabulary.Merge(DescriptionsCsv, Trainable, RecognizeAnything), vocabulary.Templates, null, CancellationToken.None);
    var random = new Random(3);
    var samples = Enumerable.Range(0, 1_000)
            .Select(index => new ReferenceSample(
                    ImageEmbeddingMath.Quantize(ImageEmbeddingMath.Normalized(Enumerable.Range(0, 24).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray())),
                    index % 97 == 0 ? double.NaN : random.NextDouble() * 500))
            .ToArray();

    var parallel = new ReferenceStatisticsAccumulator(vectors, tags);
    parallel.AddAll(samples, parallelism: 8);
    var sequential = new ReferenceStatisticsAccumulator(vectors, tags);
    foreach (var sample in samples)
    {
      sequential.AddBatch([sample]);
    }

    var created = new DateTimeOffset(2026, 9, 29, 1, 2, 3, TimeSpan.FromHours(2));
    var a = parallel.ToSnapshot(created);
    var b = sequential.ToSnapshot(created);
    Check(a.ItemCount == 1_000 && a.Id == b.Id, "Both count every item.");
    for (var index = 0; index < a.ConceptMean.Length; index++)
    {
      CheckClose(a.ConceptMean[index], b.ConceptMean[index], 1e-6, "Parallel and sequential concept means agree.");
      CheckClose(a.ConceptSpread[index], b.ConceptSpread[index], 1e-6, "Parallel and sequential concept spreads agree.");
    }

    Check(a.Sharpness.Values.Length == 1_000 - 11 && a.Appeal.Values.Length == 1_000, "Items without a sharpness value stay out of the sharpness table.");
    Check(a.Matches(model.Id, vocabulary.Id, tags.Vocabulary.Id) && !a.Matches("other", vocabulary.Id, tags.Vocabulary.Id), "A snapshot matches its model and vocabularies only.");

    // An exact check of one concept's mean and population spread.
    var images = samples.Select(sample => ImageEmbeddingMath.Dequantize(sample.Embedding)).ToArray();
    var cosines = images.Select(image => (double)ImageEmbeddingMath.Dot(image, vectors.Concepts.Row(5))).ToArray();
    var mean = cosines.Average();
    CheckClose(a.ConceptMean[5], mean, 1e-6, "The concept mean is the mean cosine.");
    CheckClose(a.ConceptSpread[5], Math.Sqrt(cosines.Select(cosine => (cosine - mean) * (cosine - mean)).Average()), 1e-6, "The concept spread is the population standard deviation.");

    var decoded = ReferenceStatisticsCodec.Decode(ReferenceStatisticsCodec.Encode(a));
    Check(decoded.Id == a.Id && decoded.ModelId == a.ModelId && decoded.VocabularyId == a.VocabularyId && decoded.TagVocabularyId == a.TagVocabularyId
            && decoded.ItemCount == a.ItemCount && decoded.CreatedAt == a.CreatedAt
            && decoded.ConceptMean.SequenceEqual(a.ConceptMean) && decoded.ConceptSpread.SequenceEqual(a.ConceptSpread)
            && decoded.LabelMean!.SequenceEqual(a.LabelMean!) && decoded.LabelSpread!.SequenceEqual(a.LabelSpread!)
            && decoded.Appeal.Values.SequenceEqual(a.Appeal.Values) && decoded.Sharpness.Values.SequenceEqual(a.Sharpness.Values), "The codec round-trips a snapshot.");
    var withoutTags = new ReferenceStatisticsAccumulator(vectors, null);
    withoutTags.AddBatch(samples[..10]);
    var decodedWithoutTags = ReferenceStatisticsCodec.Decode(ReferenceStatisticsCodec.Encode(withoutTags.ToSnapshot(created)));
    Check(decodedWithoutTags.LabelMean is null && decodedWithoutTags.TagVocabularyId is null, "A snapshot without tags round-trips without label statistics.");
    CheckThrows<InvalidDataException>(() => ReferenceStatisticsCodec.Decode(ReferenceStatisticsCodec.Encode(a)[..40]), "A truncated snapshot is refused.");
    CheckThrows<InvalidOperationException>(() => new ReferenceStatisticsAccumulator(vectors, null).ToSnapshot(created), "A snapshot needs items.");

    // Re-derivation: read the same items under a snapshot of half the library and under the whole one.
    var half = new ReferenceStatisticsAccumulator(vectors, tags);
    half.AddAll(samples[..500], 4);
    var halfSnapshot = half.ToSnapshot(created);
    var before = new ImageReader(vectors, tags, halfSnapshot).ReadBatch(samples.Select(sample => sample.Embedding).ToArray(), samples.Select(sample => sample.SharpnessRaw).ToArray());
    var after = new ImageReader(vectors, tags, a).ReadBatch(samples.Select(sample => sample.Embedding).ToArray(), samples.Select(sample => sample.SharpnessRaw).ToArray());
    var changes = before.Zip(after, (old, renewed) => ReferenceStatisticsRederivation.Compare(old, renewed, policy)).ToArray();
    for (var index = 0; index < changes.Length; index++)
    {
      var keywordsMoved = !before[index].Keywords!.Select(keyword => keyword.ConceptId).SequenceEqual(after[index].Keywords!.Select(keyword => keyword.ConceptId));
      var tagsMoved = !before[index].Tags!.SequenceEqual(after[index].Tags!);
      Check(changes[index].HasFlag(ReadingChanges.Keywords) == keywordsMoved && changes[index].HasFlag(ReadingChanges.Tags) == tagsMoved, $"Item {index}: keyword and tag changes are reported exactly.");
    }

    Check(ReferenceStatisticsRederivation.Compare(before[0], before[0], policy) == ReadingChanges.None, "The same reading needs no re-derivation.");
    var withPerson = before[0] with { Keywords = [new KeywordReading("subject", "selfie", 0.3, 4)] };
    var withoutPerson = before[0] with { Keywords = [new KeywordReading("subject", "dog", 0.3, 4)] };
    Check(ReferenceStatisticsRederivation.Compare(withPerson, withoutPerson, policy) == (ReadingChanges.Keywords | ReadingChanges.SensitivitySignals), "Losing a person keyword re-derives the keywords and the assessment.");
    var retagged = before[0] with { Tags = [.. before[0].Tags!, 99] };
    Check(ReferenceStatisticsRederivation.Compare(before[0], retagged, policy) == ReadingChanges.Tags, "A tag crossing 2.5 re-derives the tags only.");
    Check(changes.Any(change => change != ReadingChanges.None), "A snapshot of twice the library moves some decisions.");
  }

  private static async Task CheckThrowsAsync(Func<Task> action, string message)
  {
    try
    {
      await action();
    }
    catch (InvalidOperationException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private sealed class WrongDimensionEncoder : IImageTextEncoder
  {
    public ImageTextModel Model { get; } = new("wrong", 12, 100, -10);

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<float[]>>(texts.Select(_ => new float[] { 1, 0, 0 }).ToArray());
  }
}
