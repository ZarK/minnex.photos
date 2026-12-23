using System.Security.Cryptography;
using Minnex.Node.Runtime;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// Unit and integration tests for <see cref="StoreCopyDescriptorsStageExecutor"/> and <c>copy_descriptors</c>
/// lifecycle: storing 512-byte int8 descriptors, idempotency on unchanged tiers, re-describing on a new shown
/// revision, merge cleanup, import undo cleanup, missing/mismatched model blocking, and undecodable tier failures.
/// </summary>
internal static class CopyDescriptorStageTests
{
  public static void Run()
  {
    StoresOne512ByteRowPerMinnexItemAndSkipsUnchangedOnSecondRun();
    NewShownRevisionGetsUpdatedDescriptor();
    MergeDeletesRetiredRowAndKeepsSurvivor();
    ImportUndoRemovesDescriptorRows();
    MissingAndMismatchedModelBlockItemsCleanly();
    UndecodableTierWritesFailedRowAndFailsItem();
    Console.WriteLine("CopyDescriptorStageTests passed.");
  }

  private static void StoresOne512ByteRowPerMinnexItemAndSkipsUnchangedOnSecondRun()
  {
    using var library = new CopyStageTestLibrary();
    var a = library.AddFile("a", "2025/a.jpg");
    var b = library.AddFile("b", "2025/b.jpg");
    var shaA = SetMediumTier(library, "a", 11);
    var shaB = SetMediumTier(library, "b", 22);

    var vecA = BasisVector(0);
    var vecB = BasisVector(1);
    var encoder = new FakeCopyDescriptorEncoder(
        ModelCatalog.CopyNceId,
        pictures => pictures.Select((_, idx) => idx == 0 ? vecA : vecB).ToArray());
    var stage = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, encoder, library.Clock);

    var first = library.Run(stage, a, b);
    Require(first.Count == 2 && first.All(r => r.Result.Success), "Both items should succeed on the first run.");
    Require(first.All(r => r.Result.OutputFields?[CopyDescriptorStageContracts.CopyDescriptorField.Value] == ModelCatalog.CopyNceId), "Output field copy_descriptor should report the model id.");
    Require(encoder.DescribeCalls == 1 && encoder.DescribedPictures == 2, $"Expected 1 batch of 2 pictures, got {encoder.DescribeCalls} calls / {encoder.DescribedPictures} pictures.");

    using (var connection = library.Open())
    {
      var rowA = CopyDescriptorStore.Find(connection, a.MinnexItemId!);
      var rowB = CopyDescriptorStore.Find(connection, b.MinnexItemId!);
      Require(rowA is { IsRead: true, ModelId: ModelCatalog.CopyNceId, Dimension: 512, Descriptor.Length: 512 }, "Item a should have a 512-byte read row.");
      Require(rowB is { IsRead: true, ModelId: ModelCatalog.CopyNceId, Dimension: 512, Descriptor.Length: 512 }, "Item b should have a 512-byte read row.");
      Require(rowA!.SourceRevisionId == $"{FileCopyRevisions.IdPrefix}a" && rowA.SourceTier == ThumbnailTiers.Medium && rowA.SourceTierSha256 == shaA && rowA.StageVersion == StoreCopyDescriptorsStageExecutor.StageVersion, "Item a row should record its source revision, medium tier, SHA-256 and stage version.");
      Require(rowB!.SourceRevisionId == $"{FileCopyRevisions.IdPrefix}b" && rowB.SourceTier == ThumbnailTiers.Medium && rowB.SourceTierSha256 == shaB, "Item b row should record its source revision, medium tier and SHA-256.");
      Require(rowA.Descriptor![0] == 127 && rowA.Descriptor[1] == 0, "Descriptor a should be quantized with clip(round(v * 127), -127, 127).");
      Require(rowB.Descriptor![1] == 127 && rowB.Descriptor[0] == 0, "Descriptor b should be quantized with clip(round(v * 127), -127, 127).");
    }

    // Second run on unchanged items reads no tier and invokes the encoder zero times (even if tier file is removed).
    var tierPathA = library.Scalar<string>("SELECT file_path FROM thumbnail_artifacts WHERE revision_id = $rev AND size_tier = 'medium';", ("$rev", $"{FileCopyRevisions.IdPrefix}a"))!;
    File.Delete(tierPathA);
    var second = library.Run(stage, a, b);
    Require(second.Count == 2 && second.All(r => r.Result.Success), "Unchanged items should complete without reading tiers.");
    Require(encoder.DescribeCalls == 1, $"Second run on unchanged items must not call encoder; got {encoder.DescribeCalls} calls.");
  }

  private static void NewShownRevisionGetsUpdatedDescriptor()
  {
    using var library = new CopyStageTestLibrary();
    var a = library.AddFile("a", "2025/a.jpg");
    SetMediumTier(library, "a", 31);

    var pass = 0;
    var encoder = new FakeCopyDescriptorEncoder(
        ModelCatalog.CopyNceId,
        pictures =>
        {
          pass++;
          return pictures.Select(_ => BasisVector(pass == 1 ? 2 : 3)).ToArray();
        });
    var stage = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, encoder, library.Clock);

    var first = library.Run(stage, a);
    Require(first.Single().Result.Success, "First run should succeed.");

    // Replace the shown revision with a new revision and medium tier.
    var newRevisionId = "revision_a_v2";
    var newTierPath = WriteTierImage(library, "a_v2", 44);
    var newSha = Sha256Hex(newTierPath);
    library.Execute(
        """
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ($rev, 'file_copy_a', 2, 'active', 2000, 1000, '2026-09-30T10:00:00.000Z');
        UPDATE file_copies SET active_revision_id = $rev WHERE id = 'file_copy_a';
        UPDATE minnex_items SET shown_revision_id = $rev WHERE id = $item;
        INSERT INTO thumbnail_artifacts (
            id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
            decode_path, encode_path, quality, settings, source_lineage, content_sha256)
        VALUES ('tier_medium_a_v2', $rev, 'medium', $path, 64, 48, 1000, 'jpeg', '2026-09-30T10:00:00.000Z', 'derived_thumbnail',
            'libvips-still', 'libvips-jpeg', 82, '{}', '{}', $sha);
        """,
        ("$rev", newRevisionId),
        ("$item", a.MinnexItemId),
        ("$path", newTierPath),
        ("$sha", newSha));

    var second = library.Run(stage, a);
    Require(second.Single().Result.Success, "New shown revision should be described again.");
    Require(encoder.DescribeCalls == 2, "New shown revision must invoke encoder.");
    using var connection = library.Open();
    var updated = CopyDescriptorStore.Find(connection, a.MinnexItemId!);
    Require(updated is { IsRead: true } && updated.SourceRevisionId == newRevisionId && updated.SourceTierSha256 == newSha && updated.Descriptor![3] == 127,
        "Updated row should carry the new shown revision, SHA-256 and descriptor.");
  }

  private static void MergeDeletesRetiredRowAndKeepsSurvivor()
  {
    using var library = new CopyStageTestLibrary();
    var older = library.AddFile("a_older", "2025/older.jpg");
    var newer = library.AddFile("b_newer", "2025/newer.jpg");
    SetMediumTier(library, "a_older", 51);
    SetMediumTier(library, "b_newer", 52);

    var call = 0;
    var encoder = new FakeCopyDescriptorEncoder(
        ModelCatalog.CopyNceId,
        pictures => pictures.Select(_ => BasisVector(10 + (call++))).ToArray());
    var stage = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, encoder, library.Clock);
    Require(library.Run(stage, older, newer).All(r => r.Result.Success), "Both items should be described before merge.");

    var survivor = library.MinnexItems.Merge(older.MinnexItemId!, newer.MinnexItemId!, "test_merge");
    Require(survivor == older.MinnexItemId, $"Expected survivor {older.MinnexItemId}, got {survivor}.");

    var remaining = library.Rows("SELECT minnex_item_id FROM copy_descriptors;");
    Require(remaining.Count == 1 && remaining[0] == older.MinnexItemId, $"Only the survivor's row should remain after merge; got [{string.Join(", ", remaining)}].");
    using var connection = library.Open();
    var row = CopyDescriptorStore.Find(connection, older.MinnexItemId!);
    Require(row is { IsRead: true } && row.Descriptor![10] == 127, "Survivor's descriptor row should remain untouched.");
  }

  private static void ImportUndoRemovesDescriptorRows()
  {
    using var library = new CopyStageTestLibrary();
    var a = library.AddFile("u1", "2025/u1.jpg");
    var b = library.AddFile("u2", "2025/u2.jpg");
    SetMediumTier(library, "u1", 61);
    SetMediumTier(library, "u2", 62);

    var encoder = new FakeCopyDescriptorEncoder(
        ModelCatalog.CopyNceId,
        pictures => pictures.Select(_ => BasisVector(20)).ToArray());
    var stage = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, encoder, library.Clock);
    Require(library.Run(stage, a, b).All(r => r.Result.Success), "Items should be described before undo.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_descriptors;") == 2, "Expected 2 rows before undo.");

    var undone = ImportUndo.Undo(library.DatabasePath, CopyStageTestLibrary.JobId, library.Clock, new EngineDerivationRequests(library.DatabasePath));
    Require(undone is not null && undone.Value.Plan.Photos == 2, $"Expected undo to remove 2 photos, got {undone}.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_descriptors;") == 0, "Undoing the import should remove all copy_descriptors rows of its items.");
  }

  private static void MissingAndMismatchedModelBlockItemsCleanly()
  {
    using var library = new CopyStageTestLibrary();
    var a = library.AddFile("m1", "2025/m1.jpg");
    SetMediumTier(library, "m1", 71);

    var notInstalled = new FakeCopyDescriptorEncoder(
        ModelCatalog.CopyNceId,
        _ => throw new ModelUnavailableException(ModelCatalog.CopyNceId, ModelInstallState.NotInstalled, "not installed"));
    var stageMissing = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, notInstalled, library.Clock);
    var missingResults = library.Run(stageMissing, a);
    Require(missingResults.Count == 1 && !missingResults[0].Result.Success && missingResults[0].Result.BlockedReason == StoreCopyDescriptorsStageExecutor.ModelNotInstalledReason,
        $"Missing model should block with '{StoreCopyDescriptorsStageExecutor.ModelNotInstalledReason}', got '{missingResults[0].Result.BlockedReason}'.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_descriptors;") == 0, "Blocked missing-model run should write no rows.");

    var mismatched = new FakeCopyDescriptorEncoder(
        ModelCatalog.CopyNceId,
        _ => throw new ModelUnavailableException(ModelCatalog.CopyNceId, ModelInstallState.Failed, "hash mismatch"));
    var stageFailed = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, mismatched, library.Clock);
    var failedResults = library.Run(stageFailed, a);
    Require(failedResults.Count == 1 && !failedResults[0].Result.Success && failedResults[0].Result.BlockedReason == StoreCopyDescriptorsStageExecutor.ModelFailedReason,
        $"Mismatched model should block with '{StoreCopyDescriptorsStageExecutor.ModelFailedReason}', got '{failedResults[0].Result.BlockedReason}'.");
  }

  private static void UndecodableTierWritesFailedRowAndFailsItem()
  {
    using var library = new CopyStageTestLibrary();
    var bad = library.AddFile("bad", "2025/bad.jpg");
    var corruptPath = Path.Combine(Path.GetDirectoryName(library.DatabasePath)!, "tiers", "bad_medium.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
    File.WriteAllBytes(corruptPath, new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04 });
    var sha = Sha256Hex(corruptPath);
    library.Execute(
        """
        INSERT INTO thumbnail_artifacts (
            id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
            decode_path, encode_path, quality, settings, source_lineage, content_sha256)
        VALUES ('tier_medium_bad', $rev, 'medium', $path, 64, 48, 5, 'jpeg', '2026-09-29T10:00:00.000Z', 'derived_thumbnail',
            'libvips-still', 'libvips-jpeg', 82, '{}', '{}', $sha);
        """,
        ("$rev", $"{FileCopyRevisions.IdPrefix}bad"),
        ("$path", corruptPath),
        ("$sha", sha));

    var encoder = new FakeCopyDescriptorEncoder(ModelCatalog.CopyNceId, _ => throw new InvalidOperationException("Encoder should not be called for undecodable tier."));
    var stage = new StoreCopyDescriptorsStageExecutor(library.DatabasePath, encoder, library.Clock);
    var results = library.Run(stage, bad);
    Require(results.Count == 1 && !results[0].Result.Success && results[0].Result.BlockedReason is null && results[0].Result.ErrorMessage == TierProblems.Unreadable,
        $"Undecodable tier should fail with '{TierProblems.Unreadable}', got error='{results[0].Result.ErrorMessage}', blocked='{results[0].Result.BlockedReason}'.");

    using var connection = library.Open();
    var row = CopyDescriptorStore.Find(connection, bad.MinnexItemId!);
    Require(row is { IsRead: false, State: CopyDescriptorStore.FailedState, Descriptor: null } && row.Problem == TierProblems.Unreadable,
        $"Undecodable tier should store a failed row with problem '{TierProblems.Unreadable}', got {row}.");
  }

  private static string SetMediumTier(CopyStageTestLibrary library, string key, int seed)
  {
    var path = WriteTierImage(library, key, seed);
    var sha = Sha256Hex(path);
    var revisionId = $"{FileCopyRevisions.IdPrefix}{key}";
    library.Execute(
        """
        INSERT INTO thumbnail_artifacts (
            id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
            decode_path, encode_path, quality, settings, source_lineage, content_sha256)
        VALUES ($id, $revisionId, 'medium', $path, 64, 48, $size, 'jpeg', $now, 'derived_thumbnail',
            'libvips-still', 'libvips-jpeg', 82, '{}', '{}', $sha)
        ON CONFLICT (revision_id, size_tier) DO UPDATE SET file_path = excluded.file_path, content_sha256 = excluded.content_sha256;
        """,
        ("$id", $"tier_medium_{key}"),
        ("$revisionId", revisionId),
        ("$path", path),
        ("$size", new FileInfo(path).Length),
        ("$now", LibraryTestRecords.SeededAt),
        ("$sha", sha));
    return sha;
  }

  private static string WriteTierImage(CopyStageTestLibrary library, string key, int seed)
  {
    var dir = Path.Combine(Path.GetDirectoryName(library.DatabasePath)!, "tiers");
    Directory.CreateDirectory(dir);
    var path = Path.Combine(dir, $"{key}_medium.jpg");
    using var image = CopyStageTestLibrary.Scene(64, 48, seed);
    image.WriteToFile(path, new NetVips.VOption { { "Q", 82 } });
    return path;
  }

  private static string Sha256Hex(string path)
  {
    using var stream = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA256.HashData(stream));
  }

  private static float[] BasisVector(int axis)
  {
    var vector = new float[CopyDescriptorEncoder.Dimensions];
    vector[axis % vector.Length] = 1f;
    return vector;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class FakeCopyDescriptorEncoder : ICopyDescriptorEncoder
  {
    private readonly Func<IReadOnlyList<RgbPixels>, float[][]> describe;

    public FakeCopyDescriptorEncoder(string modelId, Func<IReadOnlyList<RgbPixels>, float[][]> describe, string? unavailable = null)
    {
      ModelId = modelId;
      this.describe = describe;
      Unavailable = unavailable;
    }

    public string ModelId { get; }

    public string? Unavailable { get; }

    public int DescribeCalls { get; private set; }

    public int DescribedPictures { get; private set; }

    public float[][] Describe(IReadOnlyList<RgbPixels> pictures, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
      DescribeCalls++;
      DescribedPictures += pictures.Count;
      return describe(pictures);
    }
  }
}
