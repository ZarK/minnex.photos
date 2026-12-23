using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// Makes the reference statistics prior that the product carries for an image model
/// (<c>sidecar/Minnex.Photos.Sidecar/ReferencePriors/&lt;model id&gt;.prior</c>) from the public photos
/// of the test corpus, with the product's own code: each photo's medium tier as generate_thumbnails
/// writes it, its embedding and raw sharpness as embed_image stores them, and the statistics as
/// update_statistics sums them. The photos are the natural photographs of the public sources, one per
/// distinct picture: made copies of a picture (the Copydays attacks), face crops, test images, RAW,
/// panoramas, videos and every photo that is not public are left out.
/// </summary>
/// <remarks>
/// Opt-in: <c>MINNEX_SIDECAR_TEST_FILTER=reference-prior</c> with MINNEX_PACKS_DIR holding the image
/// model, MINNEX_TAG_LABELS_DIR holding the tag
/// labels and <see cref="WorkDirectoryVariable"/> naming a folder for the tiers and the embeddings
/// (kept there, so a second run reads no photo again). <c>reference-prior-agreement</c> reports how
/// readings against a prior agree with readings against a library's own snapshot, from the same
/// embeddings; <c>reference-prior-library</c> reports the same for the database of an imported
/// library named by MINNEX_PRIOR_LIBRARY_DB, in counts only.
/// </remarks>
internal static class ReferencePriorGenerator
{
  /// <summary>The version of the priors this generator makes; a new selection or rule is a new version.</summary>
  public const int Version = 1;

  public const string WorkDirectoryVariable = "MINNEX_PRIOR_WORK_DIR";

  /// <summary>The corpus profiles whose manifests name the public photos.</summary>
  private static readonly string[] Profiles = ["import-10k", "retrieval", "realworld", "standard", "faces"];

  /// <summary>The public sources of natural photographs the prior is made from.</summary>
  private static readonly HashSet<string> PriorDatasets = new(StringComparer.Ordinal)
  {
    "coco_2017", "open_images_v7", "inria_holidays", "wikimedia_commons", "stanford_mobile_visual_search",
  };

  /// <summary>Face crops: kept out of the prior, and read as a library of their own by the agreement report.</summary>
  private const string FaceCropDataset = "lfw";

  private const uint CacheMagic = 0x4D585045; // "MXPE"

  public static async Task RunAsync(string repoRoot)
  {
    var work = WorkDirectory();
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment());
    var modelId = runtime.Options.ImageModelId;
    var photos = PublicPhotos(repoRoot);
    var inPrior = photos.Where(photo => photo.InPrior).ToArray();
    Console.WriteLine($"Reference prior of {modelId}: {inPrior.Length} distinct public photos.");
    foreach (var group in inPrior.GroupBy(photo => photo.Group).OrderBy(group => group.Key, StringComparer.Ordinal))
    {
      Console.WriteLine($"  {group.Key}: {group.Count()}");
    }

    var embeddings = await EmbedAsync(runtime, work, inPrior);
    var setup = ReadingSetup(runtime);
    var accumulator = new ReferenceStatisticsAccumulator(setup.Vectors, setup.Tags);
    accumulator.AddAll(inPrior.Where(photo => embeddings.ContainsKey(photo.Sha256)).Select(photo => embeddings[photo.Sha256]).ToArray(), Environment.ProcessorCount);
    var prior = accumulator.ToSnapshot(DateTimeOffset.UtcNow, ReferenceStatisticsPriors.IdOf(modelId, Version, accumulator.Count));
    var path = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar", ReferenceStatisticsPriors.Folder, ReferenceStatisticsPriors.FileName(modelId));
    var bytes = ReferenceStatisticsCodec.Encode(prior);
    File.WriteAllBytes(path, bytes);
    Console.WriteLine($"Wrote {prior.Id} ({bytes.Length:N0} bytes): vocabulary {prior.VocabularyId}, tag vocabulary {prior.TagVocabularyId ?? "none"}, "
        + $"{prior.ConceptMean.Length} concepts, {prior.LabelMean?.Length ?? 0} labels, {prior.Appeal.Values.Length} appeal and {prior.Sharpness.Values.Length} sharpness points, to {path}.");
    Console.WriteLine($"Photos that could not be read: {inPrior.Length - accumulator.Count}.");
  }

  /// <summary>
  /// Reports how readings against a prior agree with readings against a library's own snapshot. The
  /// photos of the prior are split by their SHA-256 into two halves: a prior made from one half reads
  /// libraries drawn from the other half, as a library would be read before its first snapshot, and
  /// the same items are read against the snapshot that library makes of itself. The prior the product
  /// carries also reads a library of face crops, which it was not made from.
  /// </summary>
  public static async Task ReportAgreementAsync(string repoRoot)
  {
    var work = WorkDirectory();
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment());
    var modelId = runtime.Options.ImageModelId;
    var photos = PublicPhotos(repoRoot);
    var embeddings = await EmbedAsync(runtime, work, photos);
    var setup = ReadingSetup(runtime);
    var assessor = new SensitivityAssessor(SensitivePolicy.LoadDefault());
    var inPrior = photos.Where(photo => photo.InPrior && embeddings.ContainsKey(photo.Sha256)).ToArray();
    var halfA = inPrior.Where(photo => photo.Sha256[0] < '8').ToArray();
    var halfB = inPrior.Where(photo => photo.Sha256[0] >= '8').OrderBy(photo => photo.Sha256, StringComparer.Ordinal).ToArray();
    var priorA = Statistics(setup, halfA.Select(photo => embeddings[photo.Sha256]), $"{modelId}@half-a");
    Console.WriteLine($"Agreement of readings against a prior with readings against the library's own snapshot ({modelId}; tags of {setup.TagVocabularyId ?? "no tag vocabulary"}).");
    Console.WriteLine($"Prior of half A: {halfA.Length} photos. Libraries from half B (never in that prior).");
    Report(setup, assessor, priorA, "Half B, all photos", halfB.Select(photo => embeddings[photo.Sha256]).ToArray());
    Report(setup, assessor, priorA, "Half B, 1,000 photos", halfB.Take(1_000).Select(photo => embeddings[photo.Sha256]).ToArray());
    Report(setup, assessor, priorA, "Half B, 300 photos", halfB.Take(300).Select(photo => embeddings[photo.Sha256]).ToArray());
    var faces = photos.Where(photo => photo.Group == FaceCropDataset && embeddings.ContainsKey(photo.Sha256)).Select(photo => embeddings[photo.Sha256]).ToArray();
    var shipped = ReferenceStatisticsPriors.For(setup.VocabularyId).GetValueOrDefault(modelId);
    if (shipped is not null && faces.Length > 0)
    {
      Console.WriteLine($"The shipped prior {shipped.Id}, reading a library of face crops it was not made from:");
      Report(setup, assessor, shipped, "Face crops", faces);
    }
  }

  /// <summary>
  /// Reports, for the library database of an import, how its items read against the model's shipped
  /// prior and against the library's own current snapshot, which replaced the prior: the decisions the
  /// snapshot changed. It reads the stored embeddings and detector readings of the revisions the
  /// minnex items show, and reports counts only.
  /// </summary>
  public static void ReportLibraryAgreement(string databasePath)
  {
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment());
    var setup = ReadingSetup(runtime);
    var prior = ReferenceStatisticsPriors.For(setup.VocabularyId)[setup.ModelId];
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var library = new ReferenceStatisticsStore().Current(connection, setup.ModelId)
        ?? throw new InvalidOperationException("The library has no reference statistics of its own.");
    var samples = new List<ReferenceSample>();
    var detector = new List<double?>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT embedding.embedding, embedding.sharpness_raw, detector.score
          FROM image_embeddings AS embedding
          JOIN minnex_items AS item ON item.id = embedding.minnex_item_id AND item.state = 'active' AND item.shown_revision_id = embedding.source_revision_id
          LEFT JOIN sensitivity_detector_readings AS detector ON detector.minnex_item_id = embedding.minnex_item_id AND detector.state = 'read' AND detector.source_revision_id = embedding.source_revision_id
          WHERE embedding.model_id = $modelId AND embedding.state = 'read';
          """;
      command.Parameters.AddWithValue("$modelId", setup.ModelId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        samples.Add(new ReferenceSample(ImageReadingStore.ToSignedBytes((byte[])reader.GetValue(0)), reader.IsDBNull(1) ? null : reader.GetDouble(1)));
        detector.Add(reader.IsDBNull(2) ? null : reader.GetDouble(2));
      }
    }

    Console.WriteLine($"The library's items against the shipped prior {prior.Id} and against the library's own snapshot of {library.Snapshot.ItemCount} items, with their detector readings:");
    Report(setup, new SensitivityAssessor(SensitivePolicy.LoadDefault()), prior, "Library", samples, library.Snapshot, detector);
  }

  private static string WorkDirectory()
  {
    var work = Environment.GetEnvironmentVariable(WorkDirectoryVariable);
    if (string.IsNullOrWhiteSpace(work))
    {
      throw new InvalidOperationException($"Set {WorkDirectoryVariable} to a folder for the tiers and embeddings of the public photos.");
    }

    Directory.CreateDirectory(work);
    return Path.GetFullPath(work);
  }

  private static ImageReadingSetup ReadingSetup(ModelRuntime runtime)
  {
    var vocabularies = ImageReadingVocabularies.Load(runtime.Options.PacksRoot, Environment.GetEnvironmentVariable);
    if (vocabularies.Tags is null)
    {
      throw new InvalidOperationException($"The tag labels must be installed ({TagVocabularyOptions.LabelsDirectoryVariable}): {vocabularies.TagsProblem}");
    }

    return new SiglipReadingSetup(runtime, vocabularies, new TextVectorCache(TextVectorCache.ResolveDirectory())).Get(CancellationToken.None);
  }

  private static ReferenceStatisticsSnapshot Statistics(ImageReadingSetup setup, IEnumerable<ReferenceSample> samples, string id)
  {
    var accumulator = new ReferenceStatisticsAccumulator(setup.Vectors, setup.Tags);
    accumulator.AddAll(samples.ToArray(), Environment.ProcessorCount);
    return accumulator.ToSnapshot(DateTimeOffset.UtcNow, id);
  }

  /// <param name="own">The library's own snapshot; the statistics of <paramref name="library"/> when none.</param>
  /// <param name="detector">Each item's detector reading, none when the detector did not read it.</param>
  private static void Report(ImageReadingSetup setup, SensitivityAssessor assessor, ReferenceStatisticsSnapshot prior, string name, IReadOnlyList<ReferenceSample> library, ReferenceStatisticsSnapshot? own = null, IReadOnlyList<double?>? detector = null)
  {
    own ??= Statistics(setup, library, $"{prior.ModelId}@library");
    var embeddings = library.Select(sample => sample.Embedding).ToArray();
    var sharpness = library.Select(sample => sample.SharpnessRaw).ToArray();
    var fromPrior = setup.ReaderFor(prior).Reader.ReadBatch(embeddings, sharpness);
    var fromOwn = setup.ReaderFor(own).Reader.ReadBatch(embeddings, sharpness);
    var policy = SensitivePolicy.LoadDefault();
    int sameKeywords = 0, sameTags = 0, samePerson = 0, sameContext = 0, sameAppeal = 0, sameSharpness = 0;
    double keywordOverlap = 0, tagOverlap = 0, appealDifference = 0, sharpnessDifference = 0;
    long keywordsFromPrior = 0, keywordsFromOwn = 0, tagsFromPrior = 0, tagsFromOwn = 0;
    var sameState = Enum.GetValues<SensitivityLevel>().ToDictionary(level => level, _ => 0);
    var flaggedPrior = Enum.GetValues<SensitivityLevel>().ToDictionary(level => level, _ => 0);
    var flaggedOwn = Enum.GetValues<SensitivityLevel>().ToDictionary(level => level, _ => 0);
    for (var index = 0; index < library.Count; index++)
    {
      var a = fromPrior[index];
      var b = fromOwn[index];
      var keywordsA = a.Keywords!.Select(keyword => keyword.ConceptId).ToHashSet(StringComparer.Ordinal);
      var keywordsB = b.Keywords!.Select(keyword => keyword.ConceptId).ToHashSet(StringComparer.Ordinal);
      sameKeywords += keywordsA.SetEquals(keywordsB) ? 1 : 0;
      keywordOverlap += Jaccard(keywordsA, keywordsB);
      keywordsFromPrior += keywordsA.Count;
      keywordsFromOwn += keywordsB.Count;
      var tagsA = (a.Tags ?? []).ToHashSet();
      var tagsB = (b.Tags ?? []).ToHashSet();
      sameTags += tagsA.SetEquals(tagsB) ? 1 : 0;
      tagOverlap += Jaccard(tagsA, tagsB);
      tagsFromPrior += tagsA.Count;
      tagsFromOwn += tagsB.Count;
      samePerson += SensitivitySignals.PersonKeyword(a.Keywords, policy) == SensitivitySignals.PersonKeyword(b.Keywords, policy) ? 1 : 0;
      sameContext += SensitivitySignals.Context(a.Keywords, policy) == SensitivitySignals.Context(b.Keywords, policy) ? 1 : 0;
      var score = detector?[index];
      var detectorState = score is null ? DetectorState.NotInstalled : DetectorState.Read;
      var outcomesA = assessor.AssessAllLevels(new SensitivityInputs(a, false, detectorState, score, FaceDetectionState.NotEnabled, false, null), checking: true);
      var outcomesB = assessor.AssessAllLevels(new SensitivityInputs(b, false, detectorState, score, FaceDetectionState.NotEnabled, false, null), checking: true);
      foreach (var level in Enum.GetValues<SensitivityLevel>())
      {
        var stateA = outcomesA[level].Assessment!.ClassifierState;
        var stateB = outcomesB[level].Assessment!.ClassifierState;
        sameState[level] += stateA == stateB ? 1 : 0;
        flaggedPrior[level] += stateA != SensitiveState.NotSensitive ? 1 : 0;
        flaggedOwn[level] += stateB != SensitiveState.NotSensitive ? 1 : 0;
      }

      var appealA = prior.AppealPercentile(a.AppealRaw)!.Value;
      var appealB = own.AppealPercentile(b.AppealRaw)!.Value;
      sameAppeal += QualityBands.Appeal(appealA) == QualityBands.Appeal(appealB) ? 1 : 0;
      appealDifference += Math.Abs(appealA - appealB);
      var sharpA = prior.SharpnessPercentile(a.SharpnessRaw) ?? 0;
      var sharpB = own.SharpnessPercentile(b.SharpnessRaw) ?? 0;
      sameSharpness += QualityBands.Sharpness(sharpA) == QualityBands.Sharpness(sharpB) ? 1 : 0;
      sharpnessDifference += Math.Abs(sharpA - sharpB);
    }

    var n = (double)library.Count;
    string Share(int count) => $"{(count / n).ToString("P1", CultureInfo.InvariantCulture)} ({count})";
    string Mean(double value) => (value / n).ToString("0.000", CultureInfo.InvariantCulture);
    Console.WriteLine($"  {name} ({library.Count} items):");
    Console.WriteLine($"    keywords: same set {Share(sameKeywords)}, mean Jaccard {Mean(keywordOverlap)}, per item {keywordsFromPrior / n:0.00} from the prior and {keywordsFromOwn / n:0.00} from the library");
    Console.WriteLine($"    tags: same set {Share(sameTags)}, mean Jaccard {Mean(tagOverlap)}, per item {tagsFromPrior / n:0.00} from the prior and {tagsFromOwn / n:0.00} from the library");
    Console.WriteLine($"    person signal same {Share(samePerson)}, context signal same {Share(sameContext)}");
    foreach (var level in new[] { SensitivityLevel.Strictest, SensitivityLevel.Strict, SensitivityLevel.Standard })
    {
      Console.WriteLine($"    {SensitivityLevels.ToId(level)}: same classifier state {Share(sameState[level])}; flagged {flaggedPrior[level]} with the prior, {flaggedOwn[level]} with the library");
    }

    Console.WriteLine($"    appeal band same {Share(sameAppeal)} (mean percentile difference {Mean(appealDifference)}), sharpness band same {Share(sameSharpness)} (mean difference {Mean(sharpnessDifference)})");
  }

  private static double Jaccard<T>(HashSet<T> first, HashSet<T> second)
  {
    if (first.Count == 0 && second.Count == 0)
    {
      return 1;
    }

    var shared = first.Count(second.Contains);
    return shared / (double)(first.Count + second.Count - shared);
  }

  /// <summary>One distinct public photo: its SHA-256, the group it counts in and its path.</summary>
  private sealed record PublicPhoto(string Sha256, string Group, string Path, bool InPrior);

  /// <summary>
  /// The public photos of the corpus manifests, one per SHA-256: the natural photographs of the prior's
  /// sources (the Copydays originals, not the copies made of them), and the face crops for the report.
  /// </summary>
  private static IReadOnlyList<PublicPhoto> PublicPhotos(string repoRoot)
  {
    var photos = new Dictionary<string, PublicPhoto>(StringComparer.Ordinal);
    foreach (var profile in Profiles)
    {
      using var manifest = JsonDocument.Parse(File.ReadAllBytes(System.IO.Path.Combine(repoRoot, "testdata", "manifests", $"{profile}.manifest.json")));
      foreach (var item in manifest.RootElement.GetProperty("items").EnumerateArray())
      {
        if (item.GetProperty("kind").GetString() != "image" || item.GetProperty("media_class").GetString() != "native_real"
            || !item.TryGetProperty("source", out var source) || !source.TryGetProperty("dataset", out var datasetElement))
        {
          continue;
        }

        var dataset = datasetElement.GetString()!;
        var relativePath = item.GetProperty("relative_path").GetString()!;
        var format = item.GetProperty("format").GetString();
        var inPrior = PriorDatasets.Contains(dataset)
            && format is "jpg" or "jpeg" or "webp"
            && (dataset != "inria_holidays" || !relativePath.Contains("/copydays/", StringComparison.Ordinal) || relativePath.Contains("/copydays/original/", StringComparison.Ordinal));
        if (!inPrior && dataset != FaceCropDataset)
        {
          continue;
        }

        var path = System.IO.Path.Combine(repoRoot, "testdata", "corpora", profile, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        var sha256 = item.GetProperty("sha256").GetString()!;
        if (File.Exists(path))
        {
          photos.TryAdd(sha256, new PublicPhoto(sha256, dataset, path, inPrior));
        }
      }
    }

    return photos.Values.OrderBy(photo => photo.Sha256, StringComparer.Ordinal).ToArray();
  }

  /// <summary>
  /// The stored embedding and raw sharpness of each photo, as embed_image stores them for the medium
  /// tier generate_thumbnails writes; read from the work folder's cache, else made and added to it.
  /// </summary>
  private static async Task<Dictionary<string, ReferenceSample>> EmbedAsync(ModelRuntime runtime, string work, IReadOnlyList<PublicPhoto> photos)
  {
    var modelId = runtime.Options.ImageModelId;
    var cachePath = System.IO.Path.Combine(work, $"embeddings-{modelId}.bin");
    var embeddings = ReadCache(cachePath);
    var missing = photos.Where(photo => !embeddings.ContainsKey(photo.Sha256)).ToArray();
    if (missing.Length == 0)
    {
      return embeddings;
    }

    var model = new SiglipImageEncoder(runtime, SiglipModel.Load(runtime.Registry.Verify(modelId)));
    var encoder = new ThumbnailArtifactFiles();
    var settings = ThumbnailStageSettings.CreateDefault();
    var tiers = System.IO.Path.Combine(work, "tiers");
    Directory.CreateDirectory(tiers);
    var started = DateTime.UtcNow;
    var unreadable = 0;
    foreach (var chunk in missing.Chunk(512))
    {
      var prepared = new (float[]? Input, double? Sharpness)[chunk.Length];
      Parallel.For(0, chunk.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, index =>
      {
        var tier = System.IO.Path.Combine(tiers, $"{chunk[index].Sha256}.jpg");
        try
        {
          WriteMediumTier(encoder, settings, chunk[index].Path, tier);
          var (pixels, sharpness) = EmbedImageStageExecutor.Decode(tier, CancellationToken.None);
          prepared[index] = (model.Prepare(pixels), sharpness);
        }
        catch (Exception ex) when (ex is VipsException or IOException or PipelineSchedulerException)
        {
          Console.WriteLine($"  {chunk[index].Group} {chunk[index].Sha256[..12]} could not be read: {ex.Message.Split('\n')[0]}");
          Interlocked.Increment(ref unreadable);
        }
        finally
        {
          File.Delete(tier);
        }
      });

      var readable = Enumerable.Range(0, chunk.Length).Where(index => prepared[index].Input is not null).ToArray();
      var vectors = await model.EmbedAsync(readable.Select(index => prepared[index].Input!).ToArray(), ModelWorkPriority.Background("reference_prior", 0));
      for (var position = 0; position < readable.Length; position++)
      {
        var index = readable[position];
        embeddings[chunk[index].Sha256] = new ReferenceSample(EmbeddingVectors.Quantize(vectors[position]), prepared[index].Sharpness);
      }

      WriteCache(cachePath, embeddings, model.Model.Dimension);
      Console.WriteLine($"  embedded {embeddings.Count:N0} photos ({(DateTime.UtcNow - started).TotalSeconds:0.0} s)");
    }

    Console.WriteLine($"Embedded {missing.Length - unreadable:N0} photos with {modelId} in {(DateTime.UtcNow - started).TotalSeconds:0.0} s on {runtime.DeviceFor(model.Model.VisionModelPath).Key}; {unreadable} could not be read.");
    return embeddings;
  }

  /// <summary>The medium tier of a still, as generate_thumbnails writes it: turned by its orientation, fitted to 512 px, encoded at the tier's quality.</summary>
  private static void WriteMediumTier(ThumbnailArtifactFiles encoder, ThumbnailStageSettings settings, string source, string destination)
  {
    int width, height;
    int? orientation;
    using (var header = LibvipsRuntime.Open(source, Enums.Access.Sequential))
    {
      width = header.Width;
      height = header.Height;
      orientation = header.Contains("orientation") ? Convert.ToInt32(header.Get("orientation"), CultureInfo.InvariantCulture) : null;
    }

    var (uprightWidth, uprightHeight) = ThumbnailGeometry.CorrectDimensions(width, height, orientation);
    var (tierWidth, tierHeight) = ThumbnailGeometry.Fit(uprightWidth, uprightHeight, ThumbnailTiers.MaxDimension(ThumbnailTiers.Medium));
    encoder.EncodeAll([new ThumbnailEncodeRequest(destination, ThumbnailTiers.Medium, tierWidth, tierHeight, settings.QualityFor(ThumbnailTiers.Medium), settings.Format, source, orientation)]);
  }

  private static Dictionary<string, ReferenceSample> ReadCache(string path)
  {
    var embeddings = new Dictionary<string, ReferenceSample>(StringComparer.Ordinal);
    if (!File.Exists(path))
    {
      return embeddings;
    }

    var bytes = File.ReadAllBytes(path);
    if (bytes.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != CacheMagic)
    {
      return embeddings;
    }

    var dimension = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
    var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
    var record = 32 + 8 + dimension;
    for (var index = 0; index < count; index++)
    {
      var offset = 12 + (index * record);
      var sha256 = Convert.ToHexStringLower(bytes.AsSpan(offset, 32));
      var sharpness = BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(offset + 32));
      var embedding = bytes.AsSpan(offset + 40, dimension).ToArray().Select(value => unchecked((sbyte)value)).ToArray();
      embeddings[sha256] = new ReferenceSample(embedding, double.IsNaN(sharpness) ? null : sharpness);
    }

    return embeddings;
  }

  private static void WriteCache(string path, IReadOnlyDictionary<string, ReferenceSample> embeddings, int dimension)
  {
    var record = 32 + 8 + dimension;
    var bytes = new byte[12 + (embeddings.Count * record)];
    BinaryPrimitives.WriteUInt32LittleEndian(bytes, CacheMagic);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), dimension);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), embeddings.Count);
    var index = 0;
    foreach (var (sha256, sample) in embeddings)
    {
      var offset = 12 + (index++ * record);
      Convert.FromHexString(sha256).CopyTo(bytes.AsSpan(offset));
      BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset + 32), sample.SharpnessRaw ?? double.NaN);
      for (var value = 0; value < dimension; value++)
      {
        bytes[offset + 40 + value] = unchecked((byte)sample.Embedding[value]);
      }
    }

    var temporary = path + ".tmp";
    File.WriteAllBytes(temporary, bytes);
    File.Move(temporary, path, overwrite: true);
  }
}
