using System.Globalization;
using Minnex.Photos.Sidecar;
using static FingerprintRepositoryTestSupport;

internal static class FingerprintStorageBenchmarkTests
{
  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  public static void Run()
  {
    RunDefault();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
  }

  public static void RunDefault()
  {
    RejectsIncompleteEvidenceAndFalseScaleSuccess();
    RejectsHexOnlyContentHashStorage();
    var repoRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var contract = FingerprintStorageBenchmarkEvidence.Read(FingerprintStorageBenchmarkEvidence.ExpectedPath(repoRoot));
    var scale = FingerprintStorageBenchmark.MeasureSyntheticScale(FingerprintStorageBenchmark.DefaultScaleRows, measureIndexVariants: true);
    AssertIndexedPlans(scale);
    var targets = contract.Targets ?? FingerprintStorageEvidenceTargets.Defaults;
    FingerprintStorageBenchmarkEvidence.RequireMeetsTargets(scale, targets);
    var recorded10k = contract.Scales.FirstOrDefault(candidate => candidate.RequestedRows == FingerprintStorageBenchmark.DefaultScaleRows);
    if (recorded10k is not null && recorded10k.WriteRowsPerSecond > 0)
    {
      var regressionFloor = recorded10k.WriteRowsPerSecond * 0.25;
      Require(
              scale.WriteRowsPerSecond >= regressionFloor,
              $"10k write throughput {scale.WriteRowsPerSecond:F1} rows/sec dropped below 25% of the recorded baseline {recorded10k.WriteRowsPerSecond:F1} rows/sec.");
    }
    Require(
            scale.IndexVariants.Count == FingerprintStorageBenchmark.FingerprintLookupIndexes.Length,
            $"Index-on/off matrix must measure each fingerprint lookup index, got {scale.IndexVariants.Count}.");
    foreach (var variant in scale.IndexVariants)
    {
      Require(variant.RowCount == FingerprintStorageBenchmark.IndexVariantRows, $"Index variant '{variant.DroppedIndex}' must use {FingerprintStorageBenchmark.IndexVariantRows} rows.");
      Require(variant.RowsPerSecond > 0, $"Index variant '{variant.DroppedIndex}' must record insert throughput.");
    }

    var importShape = FingerprintStorageBenchmark.MeasurePinnedFixtures(repoRoot);
    Require(importShape.FixtureCount >= 100, $"Pinned fingerprint fixtures must provide a realistic import-shape set, got {importShape.FixtureCount}.");
    Require(importShape.CompleteCount > 0, "Pinned fixtures must include complete fingerprints.");
    Require(importShape.ByteIdenticalGroupCount > 0, "Pinned retrieval selection must supply byte-identical exact-match groups.");

    var evidence = FingerprintStorageBenchmarkEvidence.Create(
            FingerprintStorageBenchmark.CaptureMachineProfile(),
            new[] { scale },
            importShape);
    FingerprintStorageBenchmarkEvidence.ValidateMeasuredDocument(evidence);
    FingerprintStorageBenchmarkEvidence.Write(FingerprintStorageBenchmarkEvidence.LastRunPath(repoRoot), evidence);
    Console.WriteLine(
            $"Fingerprint storage benchmark 10k: write={scale.WriteRowsPerSecond:F1} rows/sec exact_p99={scale.ExactLookup.P99Ms:F3}ms db={scale.Storage.DatabaseBytes} bytes fixtures={importShape.FixtureCount}.");
  }

  public static void RunExplicitScale()
  {
    var maxRows = ParseScaleMax();
    Require(
            maxRows is FingerprintStorageBenchmark.HundredThousandRows or FingerprintStorageBenchmark.MillionRows,
            $"MINNEX_FINGERPRINT_SCALE_MAX must be 100000 or 1000000 when the fingerprint-scale gate is selected, got {maxRows}.");

    var repoRoot = FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory);
    var contract = FingerprintStorageBenchmarkEvidence.Read(FingerprintStorageBenchmarkEvidence.ExpectedPath(repoRoot));
    var scales = new List<FingerprintStorageScaleResult>
    {
            FingerprintStorageBenchmark.MeasureSyntheticScale(FingerprintStorageBenchmark.DefaultScaleRows, measureIndexVariants: false),
            FingerprintStorageBenchmark.MeasureSyntheticScale(FingerprintStorageBenchmark.HundredThousandRows, measureIndexVariants: maxRows == FingerprintStorageBenchmark.HundredThousandRows),
    };
    if (maxRows >= FingerprintStorageBenchmark.MillionRows)
    {
      scales.Add(FingerprintStorageBenchmark.MeasureSyntheticScale(FingerprintStorageBenchmark.MillionRows, measureIndexVariants: false));
    }

    foreach (var scale in scales)
    {
      AssertIndexedPlans(scale);
      FingerprintStorageBenchmarkEvidence.RequireMeetsTargets(scale, contract.Targets ?? FingerprintStorageEvidenceTargets.Defaults);
    }

    var importShape = FingerprintStorageBenchmark.MeasurePinnedFixtures(repoRoot);
    var evidence = FingerprintStorageBenchmarkEvidence.Create(
            FingerprintStorageBenchmark.CaptureMachineProfile(),
            scales,
            importShape);
    FingerprintStorageBenchmarkEvidence.ValidateMeasuredDocument(evidence);
    FingerprintStorageBenchmarkEvidence.Write(FingerprintStorageBenchmarkEvidence.LastRunPath(repoRoot), evidence);
    foreach (var scale in scales)
    {
      Console.WriteLine(
              $"Fingerprint storage benchmark {scale.RequestedRows}: write={scale.WriteRowsPerSecond:F1} rows/sec exact_p99={scale.ExactLookup.P99Ms:F3}ms db={scale.Storage.DatabaseBytes} bytes.");
    }
  }

  private static void AssertIndexedPlans(FingerprintStorageScaleResult scale)
  {
    Require(
            scale.ExactQueryPlan.Contains("idx_fingerprints_content_hash", StringComparison.Ordinal),
            $"Exact content-hash lookup must use idx_fingerprints_content_hash at {scale.RequestedRows} rows. Plan: {scale.ExactQueryPlan}");
    Require(
            !scale.ExactQueryPlan.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase),
            $"Exact content-hash lookup must not build a TEMP B-TREE at {scale.RequestedRows} rows. Plan: {scale.ExactQueryPlan}");
    Require(scale.Storage.IndexBytes["idx_fingerprints_content_hash"] > 0, "Content-hash index size must be recorded.");
  }

  private static void RejectsIncompleteEvidenceAndFalseScaleSuccess()
  {
    var empty = new FingerprintStorageEvidenceDocument();
    var emptyError = RequireThrows<InvalidOperationException>(
            () => FingerprintStorageBenchmarkEvidence.ValidateSchema(empty),
            "Evidence schema validation must reject an empty document.");
    Require(emptyError.Message.Contains("schema_version", StringComparison.Ordinal), $"Empty evidence must mention schema_version. Actual: {emptyError.Message}");

    var missingScale = FingerprintStorageBenchmarkEvidence.Create(
            FingerprintStorageBenchmark.CaptureMachineProfile(),
            Array.Empty<FingerprintStorageScaleResult>(),
            importShape: null);
    var missingScaleError = RequireThrows<InvalidOperationException>(
            () => FingerprintStorageBenchmarkEvidence.ValidateMeasuredDocument(missingScale),
            "Measured evidence must reject a document with no scale rows.");
    Require(missingScaleError.Message.Contains("scale", StringComparison.OrdinalIgnoreCase), $"Missing-scale evidence must mention scale. Actual: {missingScaleError.Message}");

    var underCount = new FingerprintStorageEvidenceDocument
    {
      SchemaVersion = FingerprintStorageBenchmarkEvidence.SchemaVersion,
      Kind = FingerprintStorageBenchmarkEvidence.Kind,
      SchemaMigrationId = LibraryMigrations.LatestId,
      Units = new FingerprintStorageEvidenceUnits(),
      Targets = FingerprintStorageEvidenceTargets.Defaults,
      Scales =
      [
              new FingerprintStorageEvidenceScale
              {
                Profile = "synthetic-1000000",
                RequestedRows = 1_000_000,
                AchievedFingerprintRows = 10_000,
                WriteRowsPerSecond = 1_000,
                ExactLookup = new FingerprintStorageEvidenceLatency { P99Ms = 1, MatchCount = 1, QueryPlan = "idx_fingerprints_content_hash" },
                Storage = new FingerprintStorageEvidenceStorage
                {
                  DatabaseBytes = 1,
                  FingerprintTableBytes = 1,
                  IndexBytes = new Dictionary<string, long> { ["idx_fingerprints_content_hash"] = 1 },
                },
              },
      ],
    };
    var underCountError = RequireThrows<InvalidOperationException>(
            () => FingerprintStorageBenchmarkEvidence.ValidateMeasuredDocument(underCount),
            "A 1M claim with only 10k rows must fail.");
    Require(underCountError.Message.Contains("1000000", StringComparison.Ordinal), $"False 1M success must mention the requested count. Actual: {underCountError.Message}");
  }

  private static void RejectsHexOnlyContentHashStorage()
  {
    using var database = CreateDatabase();
    ApplyProductionJournal(database.Path);
    var file = SeedDiscoveredFile(database.Path, "job_hex_only", "hex_only", @"C:\Photos\hex-only.jpg");
    var repository = CreateRepository(database.Path);
    repository.ReplaceFingerprint(
            file.RevisionId,
            CreateCompleteWrite(StandardContentHashHex, StandardFastHashHex, StandardBytesHashed));

    Require(
            string.Equals(ScalarType(database.Path, "fingerprints", "content_hash"), "blob", StringComparison.OrdinalIgnoreCase),
            "content_hash must remain a 32-byte BLOB; hex-only TEXT storage is a regression.");
    Require(
            Scalar<long>(database.Path, $"SELECT length(content_hash) FROM fingerprints WHERE revision_id = '{file.RevisionId}';") == 32,
            "content_hash BLOB length must stay 32.");
    var contentHashColumn = Scalar<string>(database.Path, "SELECT type FROM pragma_table_info('fingerprints') WHERE name = 'content_hash';");
    Require(
            contentHashColumn.Contains("BLOB", StringComparison.OrdinalIgnoreCase),
            $"fingerprints.content_hash column type must stay BLOB, got '{contentHashColumn}'.");
  }

  private static int ParseScaleMax()
  {
    var raw = Environment.GetEnvironmentVariable("MINNEX_FINGERPRINT_SCALE_MAX");
    if (string.IsNullOrWhiteSpace(raw))
    {
      return FingerprintStorageBenchmark.HundredThousandRows;
    }

    if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
    {
      throw new InvalidOperationException($"MINNEX_FINGERPRINT_SCALE_MAX must be an integer row count, got '{raw}'.");
    }

    return parsed;
  }
}
