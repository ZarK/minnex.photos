using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class ThumbnailTestSupport
{
  public static readonly DateTimeOffset TestNow = new(2026, 4, 19, 14, 32, 0, TimeSpan.Zero);

  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();

  public static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static TException RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  public static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "thumbnail-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "library.sqlite");
    using var connection = OpenConnection(databasePath, SqliteOpenMode.ReadWriteCreate);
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

  public static GenerateThumbnailsStageExecutor CreateExecutor(
          TestDatabase database,
          Func<DateTimeOffset>? utcNow = null,
          IMediaDecodeAdapter? decoder = null,
          IThumbnailArtifactEncoder? encoder = null,
          string? cacheRoot = null) =>
          new(
                  database.Path,
                  cacheRoot ?? database.CacheRoot,
                  utcNow ?? (() => TestNow),
                  encoder ?? new ThumbnailStubEncoder(),
                  mediaDecoder: decoder ?? new MediaDecodeFixtureAdapter());

  /// <summary>
  /// Runs one thumbnail item, seeded by its minnex item, as a lane batch and commits its write, the
  /// way the engine does. Returns null when a cancellation released the item.
  /// </summary>
  public static StageExecutionResult? RunItem(
          GenerateThumbnailsStageExecutor executor,
          TestDatabase database,
          string minnexItemId,
          CancellationToken cancellationToken = default) =>
          PipelineEngineTestSupport.RunLaneBatch(
                  executor,
                  database.Path,
                  "job_thumbnails",
                  "subtask_thumbs",
                  PipelineReferenceStages.GenerateThumbnailsStageId,
                  new[] { new PipelineWorkItem($"item_{minnexItemId}", 0, FilePath: null, DiscoveredFileId: null, minnexItemId) },
                  NoJobParams,
                  cancellationToken).SingleOrDefault()?.Result;

  /// <summary>Runs one thumbnail item, seeded by its minnex item, with the given job parameters.</summary>
  public static StageExecutionResult? RunItemWith(
          GenerateThumbnailsStageExecutor executor,
          TestDatabase database,
          string minnexItemId,
          string jobParamsJson,
          CancellationToken cancellationToken = default) =>
          PipelineEngineTestSupport.RunLaneBatch(
                  executor,
                  database.Path,
                  "job_thumbnails",
                  "subtask_thumbs",
                  PipelineReferenceStages.GenerateThumbnailsStageId,
                  new[] { new PipelineWorkItem($"item_{minnexItemId}", 0, FilePath: null, DiscoveredFileId: null, minnexItemId) },
                  JsonDocument.Parse(jobParamsJson).RootElement.Clone(),
                  cancellationToken).SingleOrDefault()?.Result;

  /// <summary>Replaces an artifact set of a revision in its own write transaction.</summary>
  public static IReadOnlyList<ThumbnailArtifactRow> ReplaceArtifactSet(
          this ThumbnailRepository repository,
          TestDatabase database,
          string revisionId,
          IReadOnlyList<ThumbnailArtifactWrite> artifacts,
          IReadOnlyList<string> enabledTiers,
          double? correctedAspectRatio = null)
  {
    using var connection = PipelineSqlite.OpenReadWrite(database.Path);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var rows = repository.ReplaceArtifactSet(command, revisionId, artifacts, enabledTiers, correctedAspectRatio);
    transaction.Commit();
    return rows;
  }

  /// <summary>
  /// Seeds a file found new by a job, resolved to the given dimensions and orientation. Its minnex
  /// item and its revision both have the id <paramref name="id"/>, so tests address tiers and work
  /// items by one name; its file copy is <c>file_copy_{id}</c>. The source file is written when
  /// it does not exist.
  /// </summary>
  public static SeededLibraryItem SeedLibraryItem(
          string databasePath,
          string id,
          string sourcePath,
          int? width,
          int? height,
          int? orientation = 1,
          long fileSize = 42_000,
          string? relativePath = null,
          string jobId = "job_thumbnails")
  {
    Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
    if (!File.Exists(sourcePath))
    {
      File.WriteAllBytes(sourcePath, System.Text.Encoding.UTF8.GetBytes($"source {id}"));
    }

    relativePath ??= Path.GetFileName(sourcePath);
    var root = sourcePath[..^relativePath.Replace('/', Path.DirectorySeparatorChar).Length].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    var file = LibraryTestRecords.AddFile(
            databasePath,
            jobId,
            root,
            relativePath,
            key: id.Replace('-', '_').Replace('.', '_'),
            size: fileSize,
            modified: new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero),
            revisionId: id,
            minnexItemId: id);
    Execute(databasePath, """
                        INSERT INTO file_copy_resolutions (revision_id, width, height, orientation, display_name, resolution_version, resolved_at)
                        VALUES ($id, $width, $height, $orientation, $id, 'v1', '2026-01-01T00:00:00.000Z');
                        UPDATE minnex_items SET width = $width, height = $height, orientation = $orientation WHERE id = $id;
                        """,
            ("$id", id),
            ("$width", width is null or <= 0 ? DBNull.Value : width.Value),
            ("$height", height is null or <= 0 ? DBNull.Value : height.Value),
            ("$orientation", orientation is null ? DBNull.Value : orientation.Value));
    return new SeededLibraryItem(jobId, file.DiscoveredFileId, file.FileCopyId, id, id, sourcePath);
  }

  public static ThumbnailArtifactWrite Artifact(
          string revisionId,
          string tier,
          string filePath,
          int width,
          int height,
          long bytes,
          string decodePath = ThumbnailDecodePaths.LibvipsStill,
          string relativePath = "photo.jpg",
          long sourceBytes = 42_000) =>
          new(
                  tier,
                  filePath,
                  width,
                  height,
                  bytes,
                  ThumbnailTiers.JpegFormat,
                  ThumbnailTiers.DerivedThumbnailClass,
                  decodePath,
                  ThumbnailTiers.JpegEncodePath,
                  ThumbnailTiers.DefaultQuality(tier),
                  ThumbnailPaths.SettingsJson(tier, ThumbnailTiers.DefaultQuality(tier), ThumbnailTiers.JpegFormat),
                  new ThumbnailSourceLineage(revisionId, relativePath, sourceBytes, Sha256: null),
                  ContentSha256(File.Exists(filePath) ? File.ReadAllBytes(filePath) : System.Text.Encoding.UTF8.GetBytes(filePath)));

  public static string ContentSha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

  public static IReadOnlyList<ThumbnailArtifactWrite> CompleteSet(string revisionId, string cacheRoot, int width, int height)
  {
    var (correctedWidth, correctedHeight) = ThumbnailGeometry.CorrectDimensions(width, height, 1);
    return ThumbnailTiers.DefaultEnabled.Select(tier =>
    {
      var (fittedWidth, fittedHeight) = ThumbnailGeometry.Fit(correctedWidth, correctedHeight, ThumbnailTiers.MaxDimension(tier));
      var path = ThumbnailPaths.AbsoluteFile(cacheRoot, revisionId, tier, ThumbnailTiers.JpegFormat);
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      File.WriteAllText(path, $"{tier}:{fittedWidth}x{fittedHeight}");
      return Artifact(revisionId, tier, path, fittedWidth, fittedHeight, new FileInfo(path).Length);
    }).ToArray();
  }

  public static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null or DBNull)
    {
      throw new InvalidOperationException($"Expected a scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
  }

  public static object? ScalarOrNull(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    return value is null or DBNull ? null : value;
  }

  public static void Execute(string databasePath, string sql, params (string Name, object Value)[] parameters)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    command.ExecuteNonQuery();
  }

  public static string QueryPlan(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var details = new List<string>();
    while (reader.Read())
    {
      details.Add(reader.GetString(3));
    }

    return string.Join(" | ", details);
  }

  public static SqliteConnection OpenConnection(string databasePath, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = mode, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = ON;";
    command.ExecuteNonQuery();
    return connection;
  }

  public sealed record SeededLibraryItem(string JobId, string DiscoveredFileId, string FileCopyId, string RevisionId, string MinnexItemId, string SourcePath);

  public sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public string CacheRoot => System.IO.Path.Combine(Root, "thumbnails");

    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root);
  }

  /// <summary>
  /// Writes a small text payload per tier and reports hash pixels it chooses, so tests control the
  /// perceptual hash without decoding anything.
  /// </summary>
  internal sealed class ThumbnailStubEncoder : IThumbnailArtifactEncoder
  {
    /// <summary>The hash pixels every stub render reports: fixed patterns for the dHash and pHash grids.</summary>
    public static readonly PerceptualPixelInputs HashPixels = new(
            Enumerable.Range(0, PerceptualHash.DhashWidth * PerceptualHash.DhashHeight).Select(index => (byte)((index * 53) % 251)).ToArray(),
            Enumerable.Range(0, PerceptualHash.PhashSize * PerceptualHash.PhashSize).Select(index => (byte)((index * 37) % 251)).ToArray());

    public static PerceptualHashValues Hash => PerceptualHash.Compute(HashPixels);

    public ThumbnailEncodedFile Encode(ThumbnailEncodeRequest request)
    {
      var directory = Path.GetDirectoryName(request.DestinationPath);
      if (!string.IsNullOrWhiteSpace(directory))
      {
        Directory.CreateDirectory(directory);
      }

      var payload = System.Text.Encoding.UTF8.GetBytes(
              $"derived-thumbnail {request.SizeTier} {request.Width}x{request.Height} q{request.Quality} {request.Format}\n");
      File.WriteAllBytes(request.DestinationPath, payload);
      return new ThumbnailEncodedFile(request.DestinationPath, payload.LongLength, ContentSha256(payload));
    }

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default) =>
            new(requests.Select(Encode).ToArray(), HashPixels);
  }
}
