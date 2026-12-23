using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>Databases, seeded files, fake metadata tools and recounts for the evidence tests.</summary>
internal static class MetadataEvidenceTestSupport
{
  public const string JobId = "job_metadata_extraction";
  public const string SubtaskId = "subtask_job_metadata_extraction_metadata_extraction";
  public static readonly DateTimeOffset ExtractedAt = DateTimeOffset.Parse("2026-01-01T00:00:02.000Z", System.Globalization.CultureInfo.InvariantCulture);

  public static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "metadata-evidence-db", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-metadata-evidence.sqlite");
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                    migration_id TEXT PRIMARY KEY,
                    applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                    description TEXT NOT NULL
            );
            """;
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();
    return new TestDatabase(root, databasePath);
  }

  public static TemporaryDirectory CreateEmptyRoot()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "metadata-evidence-media", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return new TemporaryDirectory(root);
  }

  /// <summary>Three images (one empty) and one AVI video directly in a new folder.</summary>
  public static TemporaryDirectory CreateMediaRoot()
  {
    var root = CreateEmptyRoot();
    File.WriteAllBytes(Path.Combine(root.Path, "IMG_0001.JPG"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
    File.WriteAllBytes(Path.Combine(root.Path, "IMG_0002.PNG"), new byte[] { 0x89, 0x50, 0x4E, 0x47 });
    File.WriteAllBytes(Path.Combine(root.Path, "SPARSE_0003.JPG"), Array.Empty<byte>());
    File.WriteAllBytes(Path.Combine(root.Path, "CLIP_0004.AVI"), new byte[] { 0x52, 0x49, 0x46, 0x46 });
    return root;
  }

  /// <summary>Seeds a job with its extraction subtask.</summary>
  public static void SeedJob(string databasePath, string jobId, string subtaskId)
  {
    Execute(databasePath, """
            INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
            VALUES ($jobId, 'import', 'Metadata extraction test', 'running', '["discovery","metadata_extraction"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
            INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at)
            VALUES ($subtaskId, $jobId, 'metadata_extraction', 'Extract Metadata', '2026-01-01T00:00:00.000Z');
            """,
            ("$jobId", jobId),
            ("$subtaskId", subtaskId));
  }

  /// <summary>
  /// Seeds the test job and one file found new per media file (by default every file directly in
  /// the root, which becomes a source folder), and returns the work items.
  /// </summary>
  public static IReadOnlyList<PipelineWorkItem> SeedDiscoveredFiles(string databasePath, string mediaRoot, IReadOnlyList<string>? mediaFiles = null)
  {
    SeedJob(databasePath, JobId, SubtaskId);
    var items = new List<PipelineWorkItem>();
    foreach (var filePath in mediaFiles ?? Directory.EnumerateFiles(mediaRoot).Order(StringComparer.Ordinal).ToArray())
    {
      var file = LibraryTestRecords.AddFile(
              databasePath,
              JobId,
              mediaRoot,
              Path.GetRelativePath(mediaRoot, filePath),
              key: Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant(),
              size: new FileInfo(filePath).Length);
      items.Add(new PipelineWorkItem($"item_{file.DiscoveredFileId}", items.Count, file.DiscoveredFilePath, file.DiscoveredFileId, null));
    }

    return items;
  }

  /// <summary>The revision a discovered file recorded.</summary>
  public static string RevisionOf(string databasePath, string discoveredFileId) =>
          Scalar<string>(databasePath, $"SELECT revision_id FROM discovered_files WHERE id = '{discoveredFileId}';");

  public static MetadataExtractionStageExecutor CreateExecutor(string databasePath, Func<ExternalToolSlotSource, MetadataToolAdapterSet> adapterFactory) =>
          new(databasePath, () => ExtractedAt, adapterFactory);

  /// <summary>Tools that read every image with <see cref="ExiftoolImageJson"/> and every video with both tools.</summary>
  public static MetadataToolAdapterSet FakeTools(ExternalToolSlotSource _) => new(
          new FakeImageAdapter(filePaths => filePaths.Select(ExiftoolJsonFor).ToArray()),
          new FakeVideoAdapter(filePath => MetadataToolInvocationResult.Success(filePath, FfprobeJson())));

  public static MetadataToolInvocationResult ExiftoolJsonFor(string filePath) => IsVideo(filePath) ? ExiftoolVideoJson(filePath) : ExiftoolImageJson(filePath);

  public static bool IsVideo(string filePath) => Path.GetExtension(filePath).Equals(".avi", StringComparison.OrdinalIgnoreCase);

  public static IReadOnlyList<StageItemResult> RunBatch(
          MetadataExtractionStageExecutor executor,
          string databasePath,
          IReadOnlyList<PipelineWorkItem> items,
          CancellationToken token = default,
          string jobId = JobId,
          string subtaskId = SubtaskId) =>
          PipelineEngineTestSupport.RunLaneBatch(
                  executor,
                  databasePath,
                  jobId,
                  subtaskId,
                  PipelineReferenceStages.MetadataExtractionStageId,
                  items,
                  EmptyJobParams(),
                  token);

  /// <summary>The stored evidence of the revision a discovered file recorded.</summary>
  public static StoredEvidence Stored(string databasePath, string discoveredFileId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return MetadataEvidenceStore.Read(connection, RevisionOf(databasePath, discoveredFileId))
            ?? throw new InvalidOperationException($"No evidence is stored for '{discoveredFileId}'.");
  }

  /// <summary>Maps a stored document with its stored evidence version, as a reader does.</summary>
  public static MappedEvidence MapStored(string databasePath, string discoveredFileId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var file = ImportDiscoveryRepository.ReadDiscoveredFile(connection, discoveredFileId)
            ?? throw new InvalidOperationException($"No discovered file '{discoveredFileId}'.");
    var evidence = MetadataEvidenceStore.Read(connection, file.RevisionId)
            ?? throw new InvalidOperationException($"No evidence is stored for '{discoveredFileId}'.");
    return MetadataEvidenceMapper.Map(evidence.Document, evidence.EvidenceVersion, file);
  }

  public static IReadOnlyList<SubtaskCount> Counters(string databasePath, string subtaskId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return SubtaskCounts.Read(connection, subtaskId);
  }

  /// <summary>The extraction counters recounted from the stored documents of the given files.</summary>
  public static IReadOnlyList<SubtaskCount> Recount(string databasePath, IEnumerable<string> discoveredFileIds)
  {
    var totals = new Dictionary<(string Counter, string Label), long>();
    void Add(string counter, string label, long value) => totals[(counter, label)] = totals.GetValueOrDefault((counter, label)) + value;
    foreach (var discoveredFileId in discoveredFileIds)
    {
      var mapped = MapStored(databasePath, discoveredFileId);
      foreach (var candidate in mapped.Candidates)
      {
        Add(ExtractionCounters.FieldCategory, candidate.SourceCategory, 1);
      }

      Add(ExtractionCounters.Warnings, string.Empty, mapped.Warnings.Count);
      Add(ExtractionCounters.TechnicalProfileFiles, string.Empty, mapped.TechnicalProfile.Count > 0 ? 1 : 0);
      Add(ExtractionCounters.TechnicalProperties, string.Empty, mapped.TechnicalProfile.Count);
      foreach (var sidecar in mapped.Sidecars)
      {
        Add(ExtractionCounters.SidecarType, sidecar.SidecarType, 1);
      }
    }

    return totals
            .Where(entry => entry.Value != 0)
            .Select(entry => new SubtaskCount(entry.Key.Counter, entry.Key.Label, entry.Value))
            .OrderBy(count => count.Counter, StringComparer.Ordinal)
            .ThenBy(count => count.Label, StringComparer.Ordinal)
            .ToArray();
  }

  /// <summary>exiftool output of an image with precise groups, the path keys and a thumbnail orientation included.</summary>
  public static MetadataToolInvocationResult ExiftoolImageJson(string filePath) => ExiftoolResult(filePath, new Dictionary<string, object>
  {
    ["ExifTool:ExifToolVersion"] = 13.59,
    ["System:FileName"] = Path.GetFileName(filePath),
    ["System:Directory"] = Path.GetDirectoryName(filePath)!.Replace('\\', '/'),
    ["System:FileSize"] = 4,
    ["File:MIMEType"] = "image/jpeg",
    ["File:ImageWidth"] = 1076,
    ["File:ImageHeight"] = 773,
    ["IFD0:Orientation"] = 1,
    ["ExifIFD:DateTimeOriginal"] = "2019:06:15 14:32:00",
    ["IFD1:Orientation"] = 6,
  });

  /// <summary>exiftool output of an AVI video with precise groups.</summary>
  public static MetadataToolInvocationResult ExiftoolVideoJson(string filePath) => ExiftoolResult(filePath, new Dictionary<string, object>
  {
    ["ExifTool:ExifToolVersion"] = 13.59,
    ["System:FileName"] = Path.GetFileName(filePath),
    ["System:Directory"] = Path.GetDirectoryName(filePath)!.Replace('\\', '/'),
    ["File:FileType"] = "AVI",
    ["File:MIMEType"] = "video/x-msvideo",
    ["RIFF:ImageWidth"] = 320,
    ["RIFF:ImageHeight"] = 240,
    ["RIFF:DateTimeOriginal"] = "2019:06:15 14:32:00",
  });

  public static MetadataToolInvocationResult ExiftoolErrorJson(string filePath, string error) => ExiftoolResult(filePath, new Dictionary<string, object>
  {
    ["ExifTool:Error"] = error,
  });

  /// <summary>exiftool output of an XMP sidecar file with precise groups.</summary>
  public static MetadataToolInvocationResult XmpSidecarJson(string sidecarPath) => ExiftoolResult(sidecarPath, new Dictionary<string, object>
  {
    ["System:FileName"] = Path.GetFileName(sidecarPath),
    ["File:MIMEType"] = "application/rdf+xml",
    ["XMP-dc:Title"] = "Sidecar title",
    ["XMP-xmp:CreateDate"] = "2019:06:14 10:00:00",
  });

  public static JsonElement FfprobeJson()
  {
    using var document = JsonDocument.Parse("""
            {
              "streams": [ { "codec_type": "video", "codec_name": "mpeg4", "width": 320, "height": 240 } ],
              "format": { "filename": "CLIP_0004.AVI", "format_name": "avi", "duration": "6.360000", "bit_rate": "794296" }
            }
            """);
    return document.RootElement.Clone();
  }

  public static JsonElement EmptyJobParams()
  {
    using var document = JsonDocument.Parse("{}");
    return document.RootElement.Clone();
  }

  /// <summary>Every string of a JSON document, property names included.</summary>
  public static IEnumerable<string> Strings(JsonElement element)
  {
    switch (element.ValueKind)
    {
      case JsonValueKind.Object:
        foreach (var property in element.EnumerateObject())
        {
          yield return property.Name;
          foreach (var text in Strings(property.Value))
          {
            yield return text;
          }
        }

        break;
      case JsonValueKind.Array:
        foreach (var item in element.EnumerateArray())
        {
          foreach (var text in Strings(item))
          {
            yield return text;
          }
        }

        break;
      case JsonValueKind.String:
        yield return element.GetString()!;
        break;
    }
  }

  public static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  public static void Execute(string databasePath, string sql, params (string Name, object Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    command.ExecuteNonQuery();
  }

  private static MetadataToolInvocationResult ExiftoolResult(string filePath, Dictionary<string, object> tags)
  {
    var output = new Dictionary<string, object> { ["SourceFile"] = filePath.Replace('\\', '/') };
    foreach (var (key, value) in tags)
    {
      output[key] = value;
    }

    using var document = JsonDocument.Parse(JsonSerializer.Serialize(output));
    return MetadataToolInvocationResult.Success(filePath, document.RootElement.Clone());
  }

  internal sealed class FakeImageAdapter : IImageMetadataToolAdapter
  {
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<MetadataToolInvocationResult>> resultFactory;

    public FakeImageAdapter(Func<IReadOnlyList<string>, IReadOnlyList<MetadataToolInvocationResult>> resultFactory) =>
            this.resultFactory = resultFactory;

    public string AdapterName => "exiftool";

    public MetadataToolAvailability ProbeAvailability() => new(true, "exiftool", "fake://exiftool", "13.59-test", null);

    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
            resultFactory(filePaths);

    public void Dispose()
    {
    }
  }

  internal sealed class FakeVideoAdapter : IVideoMetadataToolAdapter
  {
    private readonly Func<string, MetadataToolInvocationResult> resultFactory;

    public FakeVideoAdapter(Func<string, MetadataToolInvocationResult> resultFactory) => this.resultFactory = resultFactory;

    public string AdapterName => "ffprobe";

    public MetadataToolAvailability ProbeAvailability() => new(true, "ffprobe", "fake://ffprobe", "8.1.2-test", null);

    public MetadataToolInvocationResult Probe(string filePath, CancellationToken cancellationToken) => resultFactory(filePath);

    public void Dispose()
    {
    }
  }

  internal sealed record TemporaryDirectory(string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Path);
  }

  internal sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root);
  }
}
