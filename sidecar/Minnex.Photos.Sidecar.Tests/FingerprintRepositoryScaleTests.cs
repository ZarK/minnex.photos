using System.Globalization;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using static FingerprintRepositoryTestSupport;

internal static class FingerprintRepositoryScaleTests
{
  // Conservative regression floor for pure repository write path (not AM6 hash I/O targets).
  // 10k rows must complete well above this on normal CI hosts.
  private const int MinRepositoryWriteRowsPerSecond = 50;

  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  public static void Run()
  {
    UsesIndexesAndRepositoryWritePathAtSyntheticScale();
    DenseContentHashBucketLookupUsesCoveringIndexWithoutTempBTree();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
  }

  private static void UsesIndexesAndRepositoryWritePathAtSyntheticScale()
  {
    using var database = CreateDatabase();
    const int count = 10_000;
    const string jobId = "job_scale";
    var revisionIds = SeedRevisionsForScale(database.Path, jobId, count);

    var repository = CreateRepository(database.Path);
    var batch = BuildScaleFingerprintBatch(revisionIds, count);

    var writeStopwatch = System.Diagnostics.Stopwatch.StartNew();
    var written = repository.ReplaceFingerprints(batch);
    writeStopwatch.Stop();

    Require(written.Count == count, $"ReplaceFingerprints must write one fingerprint per revision at synthetic scale, got {written.Count}.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == count, "Synthetic scale repository write must persist the requested fingerprint count.");

    var writeSeconds = Math.Max(writeStopwatch.Elapsed.TotalSeconds, 0.001);
    var writeRowsPerSecond = count / writeSeconds;
    Require(
            writeRowsPerSecond >= MinRepositoryWriteRowsPerSecond,
            $"FingerprintRepository.ReplaceFingerprints write throughput at 10k rows must stay above {MinRepositoryWriteRowsPerSecond} rows/sec; measured {writeRowsPerSecond:F1} rows/sec in {writeStopwatch.ElapsedMilliseconds}ms.");

    // Real evidence: EXPLAIN QUERY PLAN must name the dedicated indexes, not only a generic INDEX token.
    // Match production ORDER BY so the covering (content_hash, revision_id) leaf order is required.
    var exactPlan = QueryPlanDetails(database.Path, $"EXPLAIN QUERY PLAN SELECT revision_id FROM fingerprints WHERE content_hash = x'{StandardContentHashHex}' AND hash_status <> 'partial' ORDER BY revision_id;");
    Require(exactPlan.Contains("idx_fingerprints_content_hash", StringComparison.Ordinal), $"Exact content-hash lookup must use idx_fingerprints_content_hash at synthetic scale. Plan: {exactPlan}");
    Require(!exactPlan.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase), $"Covering content-hash index must avoid TEMP B-TREE ORDER BY for revision_id. Plan: {exactPlan}");
    var fastPlan = QueryPlanDetails(database.Path, $"EXPLAIN QUERY PLAN SELECT revision_id FROM fingerprints WHERE fast_hash = {FingerprintHashCodec.UInt64HexToSignedInteger(StandardFastHashHex).ToString(CultureInfo.InvariantCulture)};");
    Require(fastPlan.Contains("idx_fingerprints_fast_hash", StringComparison.Ordinal), $"Fast-hash lookup must use idx_fingerprints_fast_hash at synthetic scale. Plan: {fastPlan}");
    var readStopwatch = System.Diagnostics.Stopwatch.StartNew();
    var matches = repository.FindRevisionIdsByContentHash(FingerprintHashCodec.ContentHashFromHex(StandardContentHashHex));
    readStopwatch.Stop();

    Require(matches.Count == 1, $"Synthetic scale exact lookup must find exactly the one seeded standard content hash, got {matches.Count}.");
    Require(matches[0] == revisionIds[count / 2], "Exact content-hash match must resolve the seeded midpoint revision.");
    Require(readStopwatch.Elapsed < TestWait.Limit, $"Indexed exact lookups at 10k rows should remain bounded; took {readStopwatch.ElapsedMilliseconds}ms.");
  }

  private static void DenseContentHashBucketLookupUsesCoveringIndexWithoutTempBTree()
  {
    using var database = CreateDatabase();
    const int count = 2_500;
    const string jobId = "job_dense_content_hash";
    var revisionIds = SeedRevisionsForScale(database.Path, jobId, count);

    // Seed a dense content-hash bucket: many distinct revisions share one binary content hash.
    var repository = CreateRepository(database.Path);
    var sharedWrite = CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed);
    var batch = revisionIds.Select(revisionId => (revisionId, sharedWrite)).ToArray();
    repository.ReplaceFingerprints(batch);

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == count, "Dense content-hash fixture must persist one fingerprint per revision.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM fingerprints WHERE content_hash_hex = '{StandardContentHashHex}';") == count, "Dense content-hash fixture must share one content hash across all revisions.");
    Require(string.Equals(ScalarType(database.Path, "fingerprints", "content_hash"), "blob", StringComparison.OrdinalIgnoreCase), "Dense content-hash fixture must keep content_hash binary BLOB storage.");
    Require(Scalar<long>(database.Path, "SELECT length(content_hash) FROM fingerprints LIMIT 1;") == 32, "Dense content-hash fixture must keep 32-byte content_hash BLOBs.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(DISTINCT revision_id) FROM fingerprints;") == count, "Shared content hash must not collapse unique revision ownership.");

    var orderedProductionPlan = QueryPlanDetails(
            database.Path,
            $"EXPLAIN QUERY PLAN SELECT revision_id FROM fingerprints WHERE content_hash = x'{StandardContentHashHex}' AND hash_status = 'complete' ORDER BY revision_id;");
    Require(orderedProductionPlan.Contains("idx_fingerprints_content_hash", StringComparison.Ordinal), $"Dense content-hash ORDER BY must use idx_fingerprints_content_hash. Plan: {orderedProductionPlan}");
    Require(!orderedProductionPlan.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase), $"Dense content-hash ORDER BY revision_id must not build a TEMP B-TREE when the covering index includes revision_id. Plan: {orderedProductionPlan}");

    var matches = repository.FindRevisionIdsByContentHash(FingerprintHashCodec.ContentHashFromHex(StandardContentHashHex));
    Require(matches.Count == count, $"Dense content-hash repository lookup must return all {count} revision ids, got {matches.Count}.");
    Require(matches.SequenceEqual(matches.Order(StringComparer.Ordinal), StringComparer.Ordinal), "Dense content-hash repository lookup must return revision ids in stable order.");
    Require(matches[0] == revisionIds[0], "Dense content-hash lookup first id must be the lexicographically first seeded revision.");
    Require(matches[^1] == revisionIds[^1], "Dense content-hash lookup last id must be the lexicographically last seeded revision.");
    Require(matches.Distinct(StringComparer.Ordinal).Count() == count, "Dense content-hash lookup must not return duplicate revision ids.");
  }

  private static IReadOnlyList<string> SeedRevisionsForScale(string databasePath, string jobId, int count)
  {
    InsertJobIfMissing(databasePath, jobId);
    return LibraryTestRecords.SeedFiles(
            databasePath,
            jobId,
            @"C:\Photos",
            Enumerable.Range(0, count).Select(index => ($"scale_{index:D5}", $"scale_{index:D5}.jpg", 42_000L)).ToArray());
  }

  private static (string RevisionId, FingerprintWrite Write)[] BuildScaleFingerprintBatch(
          IReadOnlyList<string> revisionIds,
          int count)
  {
    var standardWrite = CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed);
    var batch = new (string RevisionId, FingerprintWrite Write)[count];
    for (var index = 0; index < count; index++)
    {
      var isStandard = index == count / 2;
      if (isStandard)
      {
        batch[index] = (revisionIds[index], standardWrite);
        continue;
      }

      var uniqueHex = index.ToString("x64", CultureInfo.InvariantCulture);
      var uniqueBlob = FingerprintHashCodec.ContentHashFromHex(uniqueHex);
      batch[index] = (
              revisionIds[index],
              new FingerprintWrite(
                      uniqueBlob,
                      FingerprintHashCodec.ContentHashToHex(uniqueBlob),
                      unchecked((long)(ulong)index),
                      FingerprintHashStatus.Complete,
                      1_000));
    }

    return batch;
  }
}
