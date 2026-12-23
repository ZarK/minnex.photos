using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using static FingerprintRepositoryTestSupport;

internal static class FingerprintStorageBenchmark
{
  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  public const int DefaultScaleRows = 10_000;
  public const int IndexVariantRows = 2_500;
  public const int HundredThousandRows = 100_000;
  public const int MillionRows = 1_000_000;
  public const int MinRepositoryWriteRowsPerSecond = 50;
  public const string DuplicateContentHashHex = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

  public static readonly string[] FingerprintLookupIndexes =
  [
          "idx_fingerprints_content_hash",
          "idx_fingerprints_fast_hash",
  ];

  public static FingerprintStorageScaleResult MeasureSyntheticScale(int rowCount, bool measureIndexVariants)
  {
    Require(rowCount >= 4, "Synthetic fingerprint storage scale must plant at least four rows.");
    using var database = CreateDatabase();
    ApplyProductionJournal(database.Path);
    var jobId = $"job_fingerprint_storage_{rowCount}";
    var revisionIds = FingerprintStorageBenchmarkSeed.SeedRevisions(database.Path, jobId, rowCount);
    var repository = CreateRepository(database.Path);
    var batch = FingerprintStorageBenchmarkSeed.BuildSyntheticBatch(revisionIds, rowCount);

    var writeWatch = Stopwatch.StartNew();
    var written = repository.ReplaceFingerprints(batch);
    writeWatch.Stop();

    var fingerprintCount = Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;");
    Require(written.Count == rowCount, $"ReplaceFingerprints must write {rowCount} fingerprints, got {written.Count}.");
    Require(fingerprintCount == rowCount, $"Achieved fingerprint row count must equal requested {rowCount}, got {fingerprintCount}.");
    Require(
            Scalar<int>(database.Path, "SELECT COUNT(DISTINCT revision_id) FROM fingerprints;") == rowCount,
            "Every revision must keep its own fingerprint after the scale write.");
    Require(
            string.Equals(ScalarType(database.Path, "fingerprints", "content_hash"), "blob", StringComparison.OrdinalIgnoreCase),
            "Scale write must store content_hash as BLOB, not hex TEXT.");
    Require(
            Scalar<long>(database.Path, "SELECT length(content_hash) FROM fingerprints LIMIT 1;") == 32,
            "Scale write must keep 32-byte content_hash BLOBs.");

    var midpointId = FormatRevisionId(rowCount / 2);
    var standardHash = FingerprintHashCodec.ContentHashFromHex(StandardContentHashHex);
    var exactPlan = QueryPlanDetails(
            database.Path,
            $"EXPLAIN QUERY PLAN SELECT revision_id FROM fingerprints WHERE content_hash = x'{StandardContentHashHex}' AND hash_status = 'complete' ORDER BY revision_id;");

    IReadOnlyList<string>? exactMatches = null;
    var exactLatency = MeasureLatency(() =>
    {
      exactMatches = repository.FindRevisionIdsByContentHash(standardHash);
    });
    Require(exactMatches is not null, "Exact content-hash lookup produced no result list.");
    Require(
            exactMatches!.Count == 1,
            $"Exact content-hash lookup must find the single seeded standard hash at {rowCount} rows, got {exactMatches.Count}. Plan: {exactPlan}");
    Require(
            exactMatches[0] == midpointId,
            $"Exact content-hash lookup must resolve {midpointId}, got {exactMatches[0]}. Plan: {exactPlan}");

    var duplicateHash = FingerprintHashCodec.ContentHashFromHex(DuplicateContentHashHex);
    var duplicateMatches = repository.FindRevisionIdsByContentHash(duplicateHash);
    Require(
            duplicateMatches.Count == 2,
            $"Planted byte-identical pair must return two revision ids, got {duplicateMatches.Count}.");
    Require(
            duplicateMatches.SequenceEqual(new[] { FormatRevisionId(0), FormatRevisionId(1) }, StringComparer.Ordinal),
            $"Planted duplicate lookup must return stable ordered ids. Actual: {string.Join(", ", duplicateMatches)}");

    var writeSeconds = Math.Max(writeWatch.Elapsed.TotalSeconds, 0.001);
    var writeRowsPerSecond = rowCount / writeSeconds;
    var storage = MeasureStorage(database.Path);
    var indexVariants = measureIndexVariants
            ? MeasureIndexVariants(IndexVariantRows)
            : Array.Empty<FingerprintIndexVariantResult>();

    return new FingerprintStorageScaleResult(
            $"synthetic-{rowCount}",
            rowCount,
            fingerprintCount,
            writeWatch.Elapsed.TotalMilliseconds,
            writeRowsPerSecond,
            exactLatency,
            exactMatches.Count,
            exactPlan,
            storage,
            indexVariants);
  }

  public static FingerprintImportShapeResult MeasurePinnedFixtures(string repoRoot)
  {
    var fixtures = FingerprintStorageBenchmarkFixtures.LoadPinned(repoRoot);
    Require(fixtures.Count > 0, "Pinned fingerprint fixtures must be present under testdata/expected/fingerprints.");

    using var database = CreateDatabase();
    ApplyProductionJournal(database.Path);
    const string jobId = "job_fingerprint_import_shape";
    FingerprintStorageBenchmarkSeed.SeedFixtureRevisions(database.Path, jobId, fixtures);
    var repository = CreateRepository(database.Path);
    var batch = fixtures
            .Select(fixture => (fixture.RevisionId, fixture.Write))
            .ToArray();

    var writeWatch = Stopwatch.StartNew();
    var written = repository.ReplaceFingerprints(batch);
    writeWatch.Stop();

    var completeCount = fixtures.Count(fixture => fixture.Write.HashStatus == FingerprintHashStatus.Complete);
    var partialCount = fixtures.Count(fixture => fixture.Write.HashStatus == FingerprintHashStatus.Partial);
    Require(written.Count == fixtures.Count, $"Pinned fixture write must persist {fixtures.Count} fingerprints, got {written.Count}.");
    Require(
            Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints;") == fixtures.Count,
            "Pinned fixture write must persist one fingerprint per fixture.");
    Require(
            Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints WHERE hash_status = 'complete';") == completeCount,
            "Pinned fixture complete count must match parsed expectations.");
    Require(
            Scalar<int>(database.Path, "SELECT COUNT(*) FROM fingerprints WHERE hash_status = 'partial';") == partialCount,
            "Pinned fixture partial count must match parsed expectations.");

    var byteIdentical = FingerprintStorageBenchmarkFixtures.LoadByteIdenticalGroups(repoRoot, fixtures);
    Require(byteIdentical.Count > 0, "Retrieval selection must expose at least one byte-identical content-hash group.");
    foreach (var group in byteIdentical)
    {
      var matches = repository.FindRevisionIdsByContentHash(group.ContentHash);
      Require(
              matches.Count == group.RevisionIds.Count,
              $"Byte-identical group '{group.Label}' must return {group.RevisionIds.Count} ids, got {matches.Count} for {group.ContentHashHex}.");
      Require(
              matches.SequenceEqual(group.RevisionIds.Order(StringComparer.Ordinal), StringComparer.Ordinal),
              $"Byte-identical group '{group.Label}' lookup must return the expected revision ids.");
    }

    var writeSeconds = Math.Max(writeWatch.Elapsed.TotalSeconds, 0.001);
    return new FingerprintImportShapeResult(
            "pinned-fingerprint-fixtures",
            fixtures.Count,
            completeCount,
            partialCount,
            writeWatch.Elapsed.TotalMilliseconds,
            fixtures.Count / writeSeconds,
            byteIdentical.Count);
  }

  public static FingerprintStorageMachineProfile CaptureMachineProfile()
  {
    var tempPath = Path.GetTempPath();
    var storageProfile = "unknown";
    var root = Path.GetPathRoot(tempPath);
    if (!string.IsNullOrEmpty(root))
    {
      try
      {
        storageProfile = new DriveInfo(root).DriveType.ToString();
      }
      catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
      {
        storageProfile = "unreadable";
      }
    }

    return new FingerprintStorageMachineProfile(
            RuntimeInformation.OSDescription,
            Environment.ProcessorCount,
            RuntimeInformation.FrameworkDescription,
            storageProfile,
            tempPath);
  }

  public static string FormatRevisionKey(int index) =>
          string.Create(CultureInfo.InvariantCulture, $"scale_{index:D8}");

  public static string FormatRevisionId(int index) => FileCopyRevisions.IdPrefix + FormatRevisionKey(index);

  private static IReadOnlyList<FingerprintIndexVariantResult> MeasureIndexVariants(int rowCount)
  {
    var results = new List<FingerprintIndexVariantResult>(FingerprintLookupIndexes.Length);
    foreach (var indexName in FingerprintLookupIndexes)
    {
      using var database = CreateDatabase();
      ApplyProductionJournal(database.Path);
      Execute(database.Path, $"DROP INDEX IF EXISTS {indexName};");
      Require(
              Scalar<int>(database.Path, $"SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = '{indexName}';") == 0,
              $"Index variant must drop {indexName} before insert.");

      var jobId = $"job_fingerprint_index_{indexName}";
      var revisionIds = FingerprintStorageBenchmarkSeed.SeedRevisions(database.Path, jobId, rowCount);
      var repository = CreateRepository(database.Path);
      var batch = FingerprintStorageBenchmarkSeed.BuildSyntheticBatch(revisionIds, rowCount);
      var writeWatch = Stopwatch.StartNew();
      repository.ReplaceFingerprints(batch);
      writeWatch.Stop();
      var writeSeconds = Math.Max(writeWatch.Elapsed.TotalSeconds, 0.001);
      results.Add(new FingerprintIndexVariantResult(
              indexName,
              rowCount,
              writeWatch.Elapsed.TotalMilliseconds,
              rowCount / writeSeconds));
    }

    return results;
  }

  private static FingerprintStorageSizes MeasureStorage(string databasePath)
  {
    var databaseBytes = CheckpointAndMeasureDatabaseBytes(databasePath);
    var pages = TryQueryDbstatBytes(databasePath);
    if (pages is not null)
    {
      pages.TryGetValue("fingerprints", out var fingerprintTableBytes);
      var indexBytes = new Dictionary<string, long>(StringComparer.Ordinal);
      foreach (var indexName in FingerprintLookupIndexes)
      {
        pages.TryGetValue(indexName, out var size);
        indexBytes[indexName] = size;
      }

      Require(fingerprintTableBytes > 0, "dbstat must report a positive fingerprints table size.");
      Require(indexBytes.Values.Any(size => size > 0), "dbstat must report at least one fingerprint lookup index size.");
      return new FingerprintStorageSizes(databaseBytes, fingerprintTableBytes, indexBytes);
    }

    return MeasureStorageByDropDelta(databasePath, databaseBytes);
  }

  private static FingerprintStorageSizes MeasureStorageByDropDelta(string databasePath, long databaseBytes)
  {
    var copyPath = databasePath + ".size";
    File.Copy(databasePath, copyPath, overwrite: true);
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = copyPath,
      Mode = SqliteOpenMode.ReadWrite,
      Pooling = false,
    }.ToString();
    try
    {
      using (var connection = new SqliteConnection(connectionString))
      {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = DELETE;";
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        command.ExecuteNonQuery();

        var indexBytes = new Dictionary<string, long>(StringComparer.Ordinal);
        var previous = new FileInfo(copyPath).Length;
        foreach (var indexName in FingerprintLookupIndexes)
        {
          command.CommandText = $"DROP INDEX IF EXISTS {indexName};";
          command.ExecuteNonQuery();
          command.CommandText = "VACUUM;";
          command.ExecuteNonQuery();
          var next = new FileInfo(copyPath).Length;
          indexBytes[indexName] = Math.Max(0, previous - next);
          previous = next;
        }

        command.CommandText = "DROP TABLE IF EXISTS fingerprints;";
        command.ExecuteNonQuery();
        command.CommandText = "VACUUM;";
        command.ExecuteNonQuery();
        var afterFingerprints = new FileInfo(copyPath).Length;
        var fingerprintTableBytes = Math.Max(0, previous - afterFingerprints);

        Require(fingerprintTableBytes > 0, "Drop-delta measurement must report a positive fingerprints table size.");
        Require(indexBytes.Values.Any(size => size > 0), "Drop-delta measurement must report at least one fingerprint lookup index size.");
        return new FingerprintStorageSizes(databaseBytes, fingerprintTableBytes, indexBytes);
      }
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      if (File.Exists(copyPath))
      {
        File.Delete(copyPath);
      }
    }
  }

  private static FingerprintLatency MeasureLatency(Action action, int iterations = 40)
  {
    action();
    var samples = new double[iterations];
    for (var index = 0; index < iterations; index++)
    {
      var watch = Stopwatch.StartNew();
      action();
      watch.Stop();
      samples[index] = watch.Elapsed.TotalMilliseconds;
    }

    Array.Sort(samples);
    var percentileIndex = Math.Clamp((int)Math.Ceiling(iterations * 0.99) - 1, 0, iterations - 1);
    return new FingerprintLatency(samples[0], samples[iterations / 2], samples[percentileIndex], samples[^1]);
  }

}

internal sealed record FingerprintLatency(double MinMs, double P50Ms, double P99Ms, double MaxMs);

internal sealed record FingerprintStorageSizes(
        long DatabaseBytes,
        long FingerprintTableBytes,
        IReadOnlyDictionary<string, long> IndexBytes);

internal sealed record FingerprintIndexVariantResult(
        string DroppedIndex,
        int RowCount,
        double ElapsedMs,
        double RowsPerSecond);

internal sealed record FingerprintStorageScaleResult(
        string Profile,
        int RequestedRows,
        int AchievedFingerprintRows,
        double WriteElapsedMs,
        double WriteRowsPerSecond,
        FingerprintLatency ExactLookup,
        int ExactMatchCount,
        string ExactQueryPlan,
        FingerprintStorageSizes Storage,
        IReadOnlyList<FingerprintIndexVariantResult> IndexVariants);

internal sealed record FingerprintImportShapeResult(
        string Profile,
        int FixtureCount,
        int CompleteCount,
        int PartialCount,
        double WriteElapsedMs,
        double WriteRowsPerSecond,
        int ByteIdenticalGroupCount);

internal sealed record FingerprintStorageMachineProfile(
        string OperatingSystem,
        int ProcessorCount,
        string Runtime,
        string StorageProfile,
        string TempPath);
