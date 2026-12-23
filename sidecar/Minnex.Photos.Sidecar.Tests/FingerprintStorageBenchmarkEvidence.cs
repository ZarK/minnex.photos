using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Minnex.Photos.Sidecar;
using static FingerprintRepositoryTestSupport;

internal static class FingerprintStorageBenchmarkEvidence
{
  private static void Require(bool condition, string message) =>
          FingerprintRepositoryTestSupport.Require(condition, message);

  public const int SchemaVersion = 1;
  public const string Kind = "fingerprint-storage-lookup";
  public const string RelativeExpectedPath = "testdata/expected/benchmarks/fingerprint-storage-lookup.json";
  public const string RelativeLastRunPath = "testdata/expected/generated/fingerprint-storage-lookup.last.json";

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  public static string ExpectedPath(string repoRoot) => Path.Combine(repoRoot, "testdata", "expected", "benchmarks", "fingerprint-storage-lookup.json");

  public static string LastRunPath(string repoRoot) => Path.Combine(repoRoot, "testdata", "expected", "generated", "fingerprint-storage-lookup.last.json");

  public static FingerprintStorageEvidenceDocument Create(
          FingerprintStorageMachineProfile machine,
          IReadOnlyList<FingerprintStorageScaleResult> scales,
          FingerprintImportShapeResult? importShape)
  {
    return new FingerprintStorageEvidenceDocument
    {
      SchemaVersion = SchemaVersion,
      Kind = Kind,
      SchemaMigrationId = LibraryMigrations.LatestId,
      Units = new FingerprintStorageEvidenceUnits(),
      Machine = new FingerprintStorageEvidenceMachine
      {
        OperatingSystem = machine.OperatingSystem,
        ProcessorCount = machine.ProcessorCount,
        Runtime = machine.Runtime,
        StorageProfile = machine.StorageProfile,
      },
      Targets = FingerprintStorageEvidenceTargets.Defaults,
      ImportShape = importShape is null ? null : ToImportShape(importShape),
      Scales = scales.Select(ToScale).ToArray(),
    };
  }

  public static void Write(string path, FingerprintStorageEvidenceDocument document)
  {
    var directory = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(directory))
    {
      Directory.CreateDirectory(directory);
    }

    File.WriteAllText(path, JsonSerializer.Serialize(document, JsonOptions) + Environment.NewLine);
  }

  public static FingerprintStorageEvidenceDocument Read(string path)
  {
    Require(File.Exists(path), $"Fingerprint storage evidence is missing at {path}.");
    var document = JsonSerializer.Deserialize<FingerprintStorageEvidenceDocument>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidOperationException($"Fingerprint storage evidence at {path} deserialized to null.");
    ValidateSchema(document);
    return document;
  }

  public static void ValidateSchema(FingerprintStorageEvidenceDocument document)
  {
    Require(document.SchemaVersion == SchemaVersion, $"Evidence schema_version must be {SchemaVersion}, got {document.SchemaVersion}.");
    Require(document.Kind == Kind, $"Evidence kind must be '{Kind}', got '{document.Kind}'.");
    Require(document.SchemaMigrationId == LibraryMigrations.LatestId, $"Evidence schema_migration_id must be '{LibraryMigrations.LatestId}', got '{document.SchemaMigrationId}'.");
    Require(document.Units is not null, "Evidence units must be present.");
    Require(document.Units!.Elapsed == "milliseconds", $"Evidence elapsed unit must be milliseconds, got '{document.Units.Elapsed}'.");
    Require(document.Units.Throughput == "rows_per_second", $"Evidence throughput unit must be rows_per_second, got '{document.Units.Throughput}'.");
    Require(document.Units.Size == "bytes", $"Evidence size unit must be bytes, got '{document.Units.Size}'.");
    Require(document.Units.Latency == "milliseconds", $"Evidence latency unit must be milliseconds, got '{document.Units.Latency}'.");
    Require(document.Targets is not null, "Evidence targets must be present.");
    Require(document.Targets!.MinWriteRowsPerSecond > 0, "Evidence min_write_rows_per_second must be positive.");
  }

  public static void ValidateMeasuredDocument(FingerprintStorageEvidenceDocument document)
  {
    ValidateSchema(document);
    var scales = document.Scales ?? Array.Empty<FingerprintStorageEvidenceScale>();
    Require(scales.Count > 0, "Evidence must contain at least one scale measurement.");
    foreach (var scale in scales)
    {
      Require(!string.IsNullOrWhiteSpace(scale.Profile), "Evidence scale profile must be non-empty.");
      Require(scale.RequestedRows > 0, $"Evidence scale '{scale.Profile}' requested_rows must be positive.");
      Require(scale.AchievedFingerprintRows == scale.RequestedRows, $"Evidence scale '{scale.Profile}' achieved_fingerprint_rows must equal requested_rows {scale.RequestedRows}, got {scale.AchievedFingerprintRows}.");
      Require(scale.WriteRowsPerSecond > 0, $"Evidence scale '{scale.Profile}' write_rows_per_second must be non-empty.");
      Require(scale.ExactLookup is not null && scale.ExactLookup.P99Ms >= 0, $"Evidence scale '{scale.Profile}' exact lookup p99_ms must be present.");
      var storage = scale.Storage ?? throw new InvalidOperationException($"Evidence scale '{scale.Profile}' storage must be present.");
      Require(storage.DatabaseBytes > 0, $"Evidence scale '{scale.Profile}' storage.database_bytes must be positive.");
      Require(storage.FingerprintTableBytes > 0, $"Evidence scale '{scale.Profile}' fingerprint table bytes must be positive.");
      Require(storage.IndexBytes is not null && storage.IndexBytes.Count > 0, $"Evidence scale '{scale.Profile}' must record index sizes.");
    }
  }

  public static void RequireMeetsTargets(FingerprintStorageScaleResult scale, FingerprintStorageEvidenceTargets targets)
  {
    Require(
            scale.WriteRowsPerSecond >= targets.MinWriteRowsPerSecond,
            $"Write throughput at {scale.RequestedRows} rows must stay at or above {targets.MinWriteRowsPerSecond.ToString(CultureInfo.InvariantCulture)} rows/sec; measured {scale.WriteRowsPerSecond:F1} rows/sec in {scale.WriteElapsedMs:F1}ms.");

    var exactLimit = ExactLookupLimitMs(scale.RequestedRows, targets);
    Require(
            scale.ExactLookup.P99Ms <= exactLimit,
            $"Exact content-hash lookup p99 at {scale.RequestedRows} rows must stay at or below {exactLimit.ToString(CultureInfo.InvariantCulture)}ms; measured min={scale.ExactLookup.MinMs:F3} p50={scale.ExactLookup.P50Ms:F3} p99={scale.ExactLookup.P99Ms:F3} max={scale.ExactLookup.MaxMs:F3}. Plan: {scale.ExactQueryPlan}");
  }

  public static double ExactLookupLimitMs(int rowCount, FingerprintStorageEvidenceTargets targets) =>
          rowCount >= FingerprintStorageBenchmark.MillionRows
                  ? targets.MaxExactLookupP99Ms1m
                  : rowCount >= FingerprintStorageBenchmark.HundredThousandRows
                          ? targets.MaxExactLookupP99Ms100k
                          : targets.MaxExactLookupP99Ms10k;

  private static FingerprintStorageEvidenceScale ToScale(FingerprintStorageScaleResult scale) =>
          new()
          {
            Profile = scale.Profile,
            RequestedRows = scale.RequestedRows,
            AchievedFingerprintRows = scale.AchievedFingerprintRows,
            WriteElapsedMs = scale.WriteElapsedMs,
            WriteRowsPerSecond = scale.WriteRowsPerSecond,
            ExactLookup = ToLatency(scale.ExactLookup, scale.ExactMatchCount, scale.ExactQueryPlan),
            Storage = new FingerprintStorageEvidenceStorage
            {
              DatabaseBytes = scale.Storage.DatabaseBytes,
              FingerprintTableBytes = scale.Storage.FingerprintTableBytes,
              IndexBytes = new Dictionary<string, long>(scale.Storage.IndexBytes, StringComparer.Ordinal),
            },
            IndexVariants = scale.IndexVariants
                    .Select(variant => new FingerprintStorageEvidenceIndexVariant
                    {
                      DroppedIndex = variant.DroppedIndex,
                      RowCount = variant.RowCount,
                      ElapsedMs = variant.ElapsedMs,
                      RowsPerSecond = variant.RowsPerSecond,
                    })
                    .ToArray(),
          };

  private static FingerprintStorageEvidenceImportShape ToImportShape(FingerprintImportShapeResult importShape) =>
          new()
          {
            Profile = importShape.Profile,
            FixtureCount = importShape.FixtureCount,
            CompleteCount = importShape.CompleteCount,
            PartialCount = importShape.PartialCount,
            WriteElapsedMs = importShape.WriteElapsedMs,
            WriteRowsPerSecond = importShape.WriteRowsPerSecond,
            ByteIdenticalGroupCount = importShape.ByteIdenticalGroupCount,
          };

  private static FingerprintStorageEvidenceLatency ToLatency(FingerprintLatency latency, int matchCount, string queryPlan) =>
          new()
          {
            MinMs = latency.MinMs,
            P50Ms = latency.P50Ms,
            P99Ms = latency.P99Ms,
            MaxMs = latency.MaxMs,
            MatchCount = matchCount,
            QueryPlan = queryPlan,
          };
}

internal sealed class FingerprintStorageEvidenceDocument
{
  public int SchemaVersion { get; set; }
  public string Kind { get; set; } = string.Empty;
  public string SchemaMigrationId { get; set; } = string.Empty;
  public FingerprintStorageEvidenceUnits? Units { get; set; }
  public FingerprintStorageEvidenceMachine? Machine { get; set; }
  public FingerprintStorageEvidenceTargets? Targets { get; set; }
  public FingerprintStorageEvidenceImportShape? ImportShape { get; set; }
  public IReadOnlyList<FingerprintStorageEvidenceScale> Scales { get; set; } = Array.Empty<FingerprintStorageEvidenceScale>();
}

internal sealed class FingerprintStorageEvidenceUnits
{
  public string Elapsed { get; set; } = "milliseconds";
  public string Throughput { get; set; } = "rows_per_second";
  public string Size { get; set; } = "bytes";
  public string Latency { get; set; } = "milliseconds";
}

internal sealed class FingerprintStorageEvidenceMachine
{
  public string OperatingSystem { get; set; } = string.Empty;
  public int ProcessorCount { get; set; }
  public string Runtime { get; set; } = string.Empty;
  public string StorageProfile { get; set; } = string.Empty;
}

internal sealed class FingerprintStorageEvidenceTargets
{
  public static FingerprintStorageEvidenceTargets Defaults { get; } = new();

  public double MinWriteRowsPerSecond { get; set; } = FingerprintStorageBenchmark.MinRepositoryWriteRowsPerSecond;
  public double MaxExactLookupP99Ms10k { get; set; } = 50;
  public double MaxExactLookupP99Ms100k { get; set; } = 20;
  public double MaxExactLookupP99Ms1m { get; set; } = 5;
}

internal sealed class FingerprintStorageEvidenceScale
{
  public string Profile { get; set; } = string.Empty;
  public int RequestedRows { get; set; }
  public int AchievedFingerprintRows { get; set; }
  public double WriteElapsedMs { get; set; }
  public double WriteRowsPerSecond { get; set; }
  public FingerprintStorageEvidenceLatency? ExactLookup { get; set; }
  public FingerprintStorageEvidenceStorage? Storage { get; set; }
  public IReadOnlyList<FingerprintStorageEvidenceIndexVariant> IndexVariants { get; set; } = Array.Empty<FingerprintStorageEvidenceIndexVariant>();
}

internal sealed class FingerprintStorageEvidenceLatency
{
  public double MinMs { get; set; }
  public double P50Ms { get; set; }
  public double P99Ms { get; set; }
  public double MaxMs { get; set; }
  public int MatchCount { get; set; }
  public string QueryPlan { get; set; } = string.Empty;
}

internal sealed class FingerprintStorageEvidenceStorage
{
  public long DatabaseBytes { get; set; }
  public long FingerprintTableBytes { get; set; }
  public Dictionary<string, long>? IndexBytes { get; set; }
}

internal sealed class FingerprintStorageEvidenceIndexVariant
{
  public string DroppedIndex { get; set; } = string.Empty;
  public int RowCount { get; set; }
  public double ElapsedMs { get; set; }
  public double RowsPerSecond { get; set; }
}

internal sealed class FingerprintStorageEvidenceImportShape
{
  public string Profile { get; set; } = string.Empty;
  public int FixtureCount { get; set; }
  public int CompleteCount { get; set; }
  public int PartialCount { get; set; }
  public double WriteElapsedMs { get; set; }
  public double WriteRowsPerSecond { get; set; }
  public int ByteIdenticalGroupCount { get; set; }
}
