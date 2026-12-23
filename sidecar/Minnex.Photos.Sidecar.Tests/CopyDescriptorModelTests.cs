using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Node.Runtime;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using NetVips;

/// <summary>
/// Real-model tests for <c>copynce-vits-224</c>: verifies that <see cref="StoreCopyDescriptorsStageExecutor"/> matches
/// the benchmark <see cref="CopyDescriptorSession"/> (cosine >= 0.999) on medium tiers of the retrieval corpus and that
/// <c>POST /api/app/query</c> with <c>distance.picture = 0.598908</c> returns the Copydays original, crop, recompression
/// and 90-degree turn, and excludes the unrelated Holidays photo.
/// </summary>
internal static class CopyDescriptorModelTests
{
  public static async Task RunAsync(string repoRoot)
  {
    var packsRoot = PackStoreRoot.Resolve();
    var registry = new ModelRegistry(packsRoot);
    if (registry.Status(ModelCatalog.CopyNceId).State == ModelInstallState.NotInstalled)
    {
      Console.WriteLine("The copy-detection model is not installed; the descriptor model tests did not run.");
      return;
    }

    TestResources.RequireCorpus(repoRoot, "retrieval");
    var retrieval = Path.Combine(repoRoot, "testdata", "corpora", "retrieval", "photos", "inria_holidays");
    var originalPath = Path.Combine(retrieval, "copydays", "original", "200000.jpg");
    var cropPath = Path.Combine(retrieval, "copydays", "crop", "crops", "30", "200000.jpg");
    var jpegPath = Path.Combine(retrieval, "copydays", "jpeg", "jpegqual", "30", "200000.jpg");
    var holidaysPath = Path.Combine(retrieval, "holidays", "100000.jpg");

    foreach (var required in new[] { originalPath, cropPath, jpegPath, holidaysPath })
    {
      Require(File.Exists(required), $"Expected retrieval corpus photo at {required}.");
    }

    await using var library = new LibraryViewTestLibrary();
    var tierDir = Path.Combine(Path.GetDirectoryName(library.DatabasePath)!, "model-tiers");
    Directory.CreateDirectory(tierDir);

    var mediumSpec = CopyDescriptorTier.All.Single(t => t.Name == ThumbnailTiers.Medium);
    var entries = new (string Key, byte[] MediumBytes)[]
    {
      ("original", new CopyDescriptorPicture(originalPath).Tier(mediumSpec)),
      ("crop", new CopyDescriptorPicture(cropPath).Tier(mediumSpec)),
      ("jpeg", new CopyDescriptorPicture(jpegPath).Tier(mediumSpec)),
      ("turn", new CopyDescriptorPicture(originalPath, CopyDescriptorPicture.Rot90).Tier(mediumSpec)),
      ("holidays", new CopyDescriptorPicture(holidaysPath).Tier(mediumSpec)),
    };

    var items = new Dictionary<string, (string Id, int Ordinal, string TierPath)>(StringComparer.Ordinal);
    var workItems = new List<PipelineWorkItem>(entries.Length);
    var index = 0;
    foreach (var (key, bytes) in entries)
    {
      var (id, ordinal) = library.AddItem(key, $"2025/{key}.jpg", "2025-05-01T12:00:00", tiers: false);
      var tierPath = Path.Combine(tierDir, $"{key}_medium.jpg");
      await File.WriteAllBytesAsync(tierPath, bytes);
      var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
      var revisionId = library.RevisionOf(id);
      library.Execute(
          """
          INSERT INTO thumbnail_artifacts (
              id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
              decode_path, encode_path, quality, settings, source_lineage, content_sha256)
          VALUES ($id, $rev, 'medium', $path, 512, 512, $size, 'jpeg', '2026-01-01T00:00:00.000Z', 'derived_thumbnail',
              'libvips-still', 'libvips-jpeg', 82, '{}', '{}', $sha);
          """,
          ("$id", $"thumb_medium_{key}"),
          ("$rev", revisionId),
          ("$path", tierPath),
          ("$size", bytes.Length),
          ("$sha", sha));
      items[key] = (id, ordinal, tierPath);
      workItems.Add(new PipelineWorkItem($"work_{key}", index++, null, null, id));
    }

    LibraryTestRecords.EnsureJob(library.DatabasePath, LibraryViewTestLibrary.JobId, CopyDescriptorStageContracts.StoreCopyDescriptorsStageId.Value);

    using (var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment()))
    {
      var stage = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, new RuntimeCopyDescriptorEncoder(runtime));
      var results = PipelineEngineTestSupport.RunLaneBatch(
          stage,
          library.DatabasePath,
          LibraryViewTestLibrary.JobId,
          LibraryTestRecords.SubtaskId(LibraryViewTestLibrary.JobId, stage.StageId.Value),
          stage.StageId,
          workItems,
          System.Text.Json.JsonDocument.Parse("{}").RootElement);
      Require(results.Count == entries.Length && results.All(r => r.Result.Success), "All five retrieval photos should be described cleanly.");
    }

    // Compare each stored descriptor against the benchmark CopyDescriptorSession on the exact same medium tier.
    var verifiedModel = registry.Verify(ModelCatalog.CopyNceId, CancellationToken.None);
    using var benchSession = new CopyDescriptorSession(CopyDescriptorModelSpec.CopyNce, verifiedModel.PathOf(ModelFileRole.Model), ModelDevice.Cpu);
    var benchInputs = new List<float[]>(entries.Length);
    foreach (var (key, bytes) in entries)
    {
      using var image = CopyDescriptorDescriber.Rgb(Image.NewFromBuffer(bytes));
      var tensor = new float[CopyDescriptorModelSpec.CopyNce.TensorLength];
      CopyDescriptorModelSpec.CopyNce.Write(image, tensor);
      benchInputs.Add(tensor);
    }

    var benchVectors = benchSession.Describe(benchInputs);
    var storedVectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
    using (var connection = library.Open())
    {
      for (var i = 0; i < entries.Length; i++)
      {
        var key = entries[i].Key;
        var stored = CopyDescriptorStore.Find(connection, items[key].Id);
        Require(stored is { IsRead: true, Dimension: 512, Descriptor.Length: 512 }, $"Stored descriptor missing for {key}.");
        var dequantized = ImageEmbeddingMath.Dequantize(stored!.Descriptor!);
        var benchQuantized = ImageEmbeddingMath.Dequantize(ImageEmbeddingMath.Quantize(benchVectors[i]));
        storedVectors[key] = dequantized;
        var cosineInt8 = ImageEmbeddingMath.Dot(dequantized, benchQuantized);
        var cosineFloat = ImageEmbeddingMath.Dot(dequantized, benchVectors[i]);
        Console.WriteLine($"  copynce-vits-224 agreement for {key}: int8-vs-int8={cosineInt8:F6}, int8-vs-f32={cosineFloat:F6}");
        Require(cosineInt8 >= 0.999f, $"Stage descriptor for {key} must agree with benchmark CopyDescriptorSession (cosine >= 0.999); got {cosineInt8:F6}.");
      }
    }

    var origVec = storedVectors["original"];
    foreach (var variant in new[] { "crop", "jpeg", "turn" })
    {
      var dist = 1.0 - ImageEmbeddingMath.Dot(origVec, storedVectors[variant]);
      Console.WriteLine($"  copynce-vits-224 distance original -> {variant}: {dist:F6}");
      Require(dist <= LibraryCopyDistance.Default, $"Variant {variant} should lie within {LibraryCopyDistance.Default}; got {dist:F6}.");
    }

    var holidaysDist = 1.0 - ImageEmbeddingMath.Dot(origVec, storedVectors["holidays"]);
    Console.WriteLine($"  copynce-vits-224 distance original -> holidays: {holidaysDist:F6}");
    Require(holidaysDist > LibraryCopyDistance.Default, $"Unrelated Holidays photo should lie beyond {LibraryCopyDistance.Default}; got {holidaysDist:F6}.");

    // Mark the synthetic test job completed before booting the sidecar scheduler, then verify through POST /api/app/query.
    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = $id;", ("$id", LibraryViewTestLibrary.JobId));
    library.MarkAllChecked();
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var queryBody = $$$"""{"distance":{"minnexItemId":"{{{items["original"].Id}}}","picture":0.598908}}""";
    using var response = await sidecar.Http.PostAsync("/api/app/query", new StringContent(queryBody, Encoding.UTF8, "application/json"));
    var jsonText = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"Query failed ({(int)response.StatusCode}): {jsonText}");
    var parsed = JsonNode.Parse(jsonText)!;
    var members = parsed["columns"]!["members"]!.AsArray().Select(n => n!.GetValue<int>()).ToHashSet();
    Require(members.Contains(items["original"].Ordinal)
        && members.Contains(items["crop"].Ordinal)
        && members.Contains(items["jpeg"].Ordinal)
        && members.Contains(items["turn"].Ordinal)
        && !members.Contains(items["holidays"].Ordinal),
        $"Expected original, crop, jpeg, and turn within 0.598908 and not holidays; got ordinals [{string.Join(", ", members)}].");
    Console.WriteLine("CopyDescriptorModelTests passed.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
