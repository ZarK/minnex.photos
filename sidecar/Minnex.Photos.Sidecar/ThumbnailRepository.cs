using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Thumbnail artifact storage, one set of tiers per revision. Binary thumbnail files stay in the
/// cache directory; SQLite keeps only structured browsing metadata. A minnex item shows the tiers
/// of the revision it shows. The rows store the tier files relative to the library folder
/// (<see cref="LibraryFiles"/>); the repository takes and gives their full paths.
/// </summary>
public sealed class ThumbnailRepository
{
  public const string ArtifactsTable = "thumbnail_artifacts";

  public static LibrarySchemaPart SchemaPart { get; } = new("thumbnails", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS thumbnail_artifacts (
            id TEXT PRIMARY KEY,
            revision_id TEXT NOT NULL REFERENCES file_copy_revisions(id),
            size_tier TEXT NOT NULL CHECK (size_tier IN ('small', 'medium', 'large', 'display')),
            file_path TEXT NOT NULL,
            width INTEGER NOT NULL CHECK (width > 0),
            height INTEGER NOT NULL CHECK (height > 0),
            file_size_bytes INTEGER NOT NULL CHECK (file_size_bytes >= 0),
            format TEXT NOT NULL CHECK (format IN ('jpeg', 'webp')),
            generated_at TEXT NOT NULL,
            artifact_class TEXT NOT NULL CHECK (artifact_class = 'derived_thumbnail'),
            decode_path TEXT NOT NULL CHECK (decode_path IN ('libvips-still', 'libvips-heic', 'raw-preview', 'raw-full', 'image-prep', 'ffmpeg-keyframe', 'ffmpeg-heif')),
            encode_path TEXT NOT NULL,
            quality INTEGER NOT NULL CHECK (quality BETWEEN 1 AND 100),
            settings TEXT NOT NULL CHECK (json_valid(settings)),
            source_lineage TEXT NOT NULL CHECK (json_valid(source_lineage)),
            content_sha256 TEXT CHECK (content_sha256 IS NULL OR length(content_sha256) = 64),
            UNIQUE (revision_id, size_tier)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_thumbs_tier ON thumbnail_artifacts(size_tier);",
  }, RevisionTables: new[] { ArtifactsTable });

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<string, string, string> artifactIdFactory;
  private readonly string? explicitCacheRoot;
  private readonly bool allowDynamicCacheRoot;

  private string LibraryFolder => LibraryFiles.Folder(databasePath);

  private string? CacheRoot => explicitCacheRoot ?? (allowDynamicCacheRoot ? ThumbnailCacheRoot.Resolve(databasePath) : null);

  /// <param name="cacheRoot">
  /// The thumbnail cache this repository writes into. <see cref="DeleteOrphanedFiles"/> deletes
  /// only inside this directory; without it no file is deleted unless <paramref name="dynamicCacheRoot"/> is true.
  /// </param>
  public ThumbnailRepository(
          string databasePath,
          Func<DateTimeOffset>? utcNow = null,
          Func<string, string, string>? artifactIdFactory = null,
          string? cacheRoot = null,
          bool dynamicCacheRoot = false)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.artifactIdFactory = artifactIdFactory ?? ((revisionId, sizeTier) => $"{revisionId}_{sizeTier}");
    explicitCacheRoot = string.IsNullOrWhiteSpace(cacheRoot) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot));
    allowDynamicCacheRoot = dynamicCacheRoot;
  }

  /// <summary>
  /// Replaces the artifact rows of one revision, using only <paramref name="command"/> inside the
  /// caller's write transaction. When every enabled tier exists and the revision is the one its
  /// minnex item shows, the minnex item's aspect ratio becomes the corrected one. The tier files of
  /// the previous set that the new set no longer names (a removed tier, a changed format and
  /// extension, the display rendition of the previous tiers) are added to
  /// <paramref name="orphanedFiles"/>. No file is deleted here: the caller passes them to
  /// <see cref="DeleteOrphanedFiles"/> once the transaction committed, so a rollback never leaves
  /// rows that name deleted files.
  /// </summary>
  public IReadOnlyList<ThumbnailArtifactRow> ReplaceArtifactSet(
          SqliteCommand command,
          string revisionId,
          IReadOnlyList<ThumbnailArtifactWrite> artifacts,
          IReadOnlyList<string> enabledTiers,
          double? correctedAspectRatio = null,
          ICollection<string>? orphanedFiles = null)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    ArgumentNullException.ThrowIfNull(artifacts);
    ArgumentNullException.ThrowIfNull(enabledTiers);
    ValidateArtifactSet(revisionId, artifacts, enabledTiers);
    var generatedAt = ThumbnailPaths.FormatUtc(utcNow());
    var complete = IsCompleteSet(artifacts, enabledTiers);

    EnsureRevisionExists(command, revisionId);
    var previousPaths = DeleteArtifacts(command, revisionId, LibraryFolder);
    var rows = new List<ThumbnailArtifactRow>(artifacts.Count);
    foreach (var artifact in artifacts.OrderBy(item => item.SizeTier, StringComparer.Ordinal))
    {
      rows.Add(InsertArtifact(command, revisionId, artifact, generatedAt));
    }

    var currentPaths = artifacts.Select(artifact => artifact.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    foreach (var path in previousPaths.Where(path => !currentPaths.Contains(path)))
    {
      orphanedFiles?.Add(path);
    }

    if (complete && artifacts.Count > 0)
    {
      var aspectRatio = correctedAspectRatio ?? ThumbnailGeometry.AspectRatio(artifacts[0].Width, artifacts[0].Height);
      if (aspectRatio <= 0)
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_aspect_ratio", "Corrected aspect ratio must be greater than zero.");
      }

      command.Parameters.Clear();
      command.CommandText = """
                        UPDATE minnex_items
                        SET aspect_ratio = $aspectRatio, updated_at = $generatedAt
                        WHERE id = (SELECT c.minnex_item_id FROM file_copy_revisions AS r JOIN file_copies AS c ON c.id = r.file_copy_id WHERE r.id = $revisionId)
                          AND shown_revision_id = $revisionId;
                        """;
      command.Parameters.AddWithValue("$aspectRatio", aspectRatio);
      command.Parameters.AddWithValue("$generatedAt", generatedAt);
      command.Parameters.AddWithValue("$revisionId", revisionId);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    return rows;
  }

  /// <summary>
  /// Writes the display rendition row of one revision in its own write transaction, replacing an
  /// earlier one, when the revision's tiers are still the ones the rendition was made with
  /// (<paramref name="tierVersion"/>, when they were generated at the start of the render). A later
  /// <see cref="ReplaceArtifactSet"/> removes the row and its file with the tiers it replaces.
  /// </summary>
  public DisplayArtifactWrite UpsertDisplayArtifact(string revisionId, ThumbnailArtifactWrite artifact, string? tierVersion)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    ArgumentNullException.ThrowIfNull(artifact);
    if (artifact.SizeTier != ThumbnailTiers.Display
            || artifact.Width <= 0
            || artifact.Height <= 0
            || !IsContentSha256(artifact.ContentSha256))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_display_rendition", "A display rendition row needs the display tier, positive dimensions and the SHA-256 of its bytes.");
    }

    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"SELECT EXISTS (SELECT 1 FROM file_copy_revisions WHERE id = $revisionId), {TierVersionSql};";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read() || reader.GetInt64(0) == 0)
      {
        return DisplayArtifactWrite.RevisionMissing;
      }

      if ((reader.IsDBNull(1) ? null : reader.GetString(1)) != tierVersion)
      {
        return DisplayArtifactWrite.TiersChanged;
      }
    }

    command.Parameters.Clear();
    command.CommandText = "DELETE FROM thumbnail_artifacts WHERE revision_id = $revisionId AND size_tier = $sizeTier;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$sizeTier", ThumbnailTiers.Display);
    command.ExecuteNonQuery();
    InsertArtifact(command, revisionId, artifact, ThumbnailPaths.FormatUtc(utcNow()));
    transaction.Commit();
    return DisplayArtifactWrite.Stored;
  }

  /// <summary>
  /// The display rendition row of a revision and the version of its tiers, in one read. Null when
  /// the revision does not exist.
  /// </summary>
  public DisplayArtifactState? FindDisplayArtifact(string revisionId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
                        SELECT {TierVersionSql}, artifact.file_path, artifact.content_sha256
                        FROM file_copy_revisions AS revision
                        LEFT JOIN thumbnail_artifacts AS artifact
                                ON artifact.revision_id = revision.id AND artifact.size_tier = $sizeTier
                        WHERE revision.id = $revisionId;
                        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$sizeTier", ThumbnailTiers.Display);
    using var reader = command.ExecuteReader();
    return reader.Read()
            ? new DisplayArtifactState(
                    reader.IsDBNull(0) ? null : reader.GetString(0),
                    reader.IsDBNull(1) ? null : LibraryFiles.FullPath(LibraryFolder, reader.GetString(1)),
                    reader.IsDBNull(2) ? null : reader.GetString(2))
            : null;
  }

  /// <summary>
  /// What a render of one revision needs: its file on this host, its resolved dimensions and
  /// orientation, its tier version, and its file copy's and minnex item's state. Null when the
  /// revision does not exist.
  /// </summary>
  public ThumbnailSourceContext? FindSourceContext(string revisionId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return FindSourceContext(connection, revisionId);
  }

  public static ThumbnailSourceContext? FindSourceContext(SqliteConnection connection, string revisionId, DiscoveredFileRow? file = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    file ??= ImportDiscoveryRepository.ReadRevision(connection, revisionId);
    if (file is null)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
                        SELECT resolution.width, resolution.height, resolution.orientation, {TierVersionSql}
                        FROM file_copy_revisions AS revision
                        LEFT JOIN file_copy_resolutions AS resolution ON resolution.revision_id = revision.id
                        WHERE revision.id = $revisionId;
                        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    return new ThumbnailSourceContext(
            revisionId,
            file.FileCopyId,
            file.MinnexItemId,
            file.RevisionState,
            file.ActiveRevisionId,
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(0) ? null : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            file.DiscoveredFilePath.Length == 0 ? null : file.DiscoveredFilePath,
            file.FileSize,
            file.FileFormat,
            file.RelativePath,
            file.SourceFolderRoot.Length == 0 ? null : file.SourceFolderRoot,
            file.RenameCandidateFileCopyId);
  }

  public IReadOnlyList<ThumbnailArtifactRow> ListByRevisionId(string revisionId)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = ArtifactSelectSql + " WHERE revision_id = $revisionId ORDER BY size_tier;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    return ReadArtifacts(command, LibraryFolder);
  }

  public IReadOnlyList<ThumbnailArtifactRow> ListBySizeTier(string sizeTier)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(sizeTier);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = ArtifactSelectSql + " WHERE size_tier = $sizeTier ORDER BY revision_id;";
    command.Parameters.AddWithValue("$sizeTier", sizeTier);
    return ReadArtifacts(command, LibraryFolder);
  }

  /// <summary>
  /// Whether a revision already holds the tier set a job asks for: every enabled tier in the
  /// format and quality of <paramref name="settings"/>, and a perceptual hash of the current hash
  /// version of its decode path, with every tier file still on disk. Such a revision is not decoded again; one whose
  /// files are gone (the OS or a clean-up tool emptied the cache folder, or the library came back from a backup without
  /// its previews) is, so its previews are made again.
  /// </summary>
  public static bool HasCurrentTiers(SqliteConnection connection, string revisionId, ThumbnailStageSettings settings)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT artifact.size_tier, artifact.format, artifact.quality, artifact.decode_path, hash.hash_version, artifact.file_path
        FROM thumbnail_artifacts AS artifact
        LEFT JOIN perceptual_hashes AS hash ON hash.revision_id = artifact.revision_id
        WHERE artifact.revision_id = $revisionId AND artifact.size_tier <> 'display';
        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    var tiers = new Dictionary<string, (string Format, int Quality)>(StringComparer.Ordinal);
    string? decodePath = null;
    int? hashVersion = null;
    var filesFolder = LibraryFiles.Folder(connection);
    var filesThere = true;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        tiers[reader.GetString(0)] = (reader.GetString(1), reader.GetInt32(2));
        filesThere &= File.Exists(LibraryFiles.FullPath(filesFolder, reader.GetString(5)));
        decodePath = reader.GetString(3);
        hashVersion = reader.IsDBNull(4) ? null : reader.GetInt32(4);
      }
    }

    return filesThere
        && tiers.Count == settings.EnabledTiers.Count
        && settings.EnabledTiers.All(tier => tiers.TryGetValue(tier, out var stored) && stored.Format == settings.Format && stored.Quality == settings.QualityFor(tier))
        && decodePath is not null
        && hashVersion == PerceptualHashVersions.For(FingerprintStorageValues.ParseDecodePath(decodePath));
  }

  /// <summary>
  /// Deletes tier files that no artifact row names any more. Call it only after the transaction
  /// that replaced the artifact set committed. Only files in the cache root are deleted. A file
  /// that cannot be deleted now stays.
  /// </summary>
  public void DeleteOrphanedFiles(IEnumerable<string> filePaths)
  {
    ArgumentNullException.ThrowIfNull(filePaths);
    var root = CacheRoot;
    if (root is null)
    {
      return;
    }

    foreach (var filePath in filePaths)
    {
      try
      {
        if (ThumbnailCacheRoot.Contains(root, filePath))
        {
          ThumbnailArtifactFiles.DeleteFiles(new[] { filePath });
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
      {
      }
    }
  }

  public ThumbnailCacheSummary SummarizeCache()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var tiers = new List<ThumbnailCacheTierSummary>();
    long totalBytes = 0;
    var totalFiles = 0;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
                        SELECT size_tier, COALESCE(SUM(file_size_bytes), 0), COUNT(*)
                        FROM thumbnail_artifacts
                        GROUP BY size_tier
                        ORDER BY size_tier;
                        """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var bytes = reader.GetInt64(1);
        var files = reader.GetInt32(2);
        tiers.Add(new ThumbnailCacheTierSummary(reader.GetString(0), bytes, files));
        totalBytes += bytes;
        totalFiles += files;
      }
    }

    var jobs = new List<ThumbnailCacheJobSummary>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
                        SELECT discovered.job_id, COALESCE(SUM(artifact.file_size_bytes), 0), COUNT(*)
                        FROM thumbnail_artifacts AS artifact
                        INNER JOIN discovered_files AS discovered ON discovered.revision_id = artifact.revision_id
                        GROUP BY discovered.job_id
                        ORDER BY discovered.job_id;
                        """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        jobs.Add(new ThumbnailCacheJobSummary(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2)));
      }
    }

    return new ThumbnailCacheSummary(tiers, jobs, totalBytes, totalFiles);
  }

  /// <summary>The version of a revision's tier set: when its tiers were generated; null while it has none.</summary>
  private const string TierVersionSql = """
      (SELECT MIN(tier.generated_at) FROM thumbnail_artifacts AS tier WHERE tier.revision_id = $revisionId AND tier.size_tier <> 'display')
      """;

  private ThumbnailArtifactRow InsertArtifact(
          SqliteCommand command,
          string revisionId,
          ThumbnailArtifactWrite artifact,
          string generatedAt)
  {
    var artifactId = artifactIdFactory(revisionId, artifact.SizeTier);
    if (string.IsNullOrWhiteSpace(artifactId))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_artifact_id", "Thumbnail artifact ids must be non-empty.");
    }

    var lineageJson = ThumbnailPaths.SourceLineageJson(artifact.SourceLineage);
    command.Parameters.Clear();
    command.CommandText = """
                        INSERT INTO thumbnail_artifacts (
                                id, revision_id, size_tier, file_path, width, height, file_size_bytes,
                                format, generated_at, artifact_class, decode_path, encode_path, quality,
                                settings, source_lineage, content_sha256)
                        VALUES (
                                $id, $revisionId, $sizeTier, $filePath, $width, $height, $fileSizeBytes,
                                $format, $generatedAt, $artifactClass, $decodePath, $encodePath, $quality,
                                $settings, $sourceLineage, $contentSha256);
                        """;
    command.Parameters.AddWithValue("$id", artifactId);
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$sizeTier", artifact.SizeTier);
    command.Parameters.AddWithValue("$filePath", LibraryFiles.Stored(LibraryFolder, artifact.FilePath));
    command.Parameters.AddWithValue("$width", artifact.Width);
    command.Parameters.AddWithValue("$height", artifact.Height);
    command.Parameters.AddWithValue("$fileSizeBytes", artifact.FileSizeBytes);
    command.Parameters.AddWithValue("$format", artifact.Format);
    command.Parameters.AddWithValue("$generatedAt", generatedAt);
    command.Parameters.AddWithValue("$artifactClass", artifact.ArtifactClass);
    command.Parameters.AddWithValue("$decodePath", artifact.DecodePath);
    command.Parameters.AddWithValue("$encodePath", artifact.EncodePath);
    command.Parameters.AddWithValue("$quality", artifact.Quality);
    command.Parameters.AddWithValue("$settings", artifact.SettingsJson);
    command.Parameters.AddWithValue("$sourceLineage", lineageJson);
    command.Parameters.AddWithValue("$contentSha256", artifact.ContentSha256);
    command.ExecuteNonQuery();
    return new ThumbnailArtifactRow(
            artifactId,
            revisionId,
            artifact.SizeTier,
            artifact.FilePath,
            artifact.Width,
            artifact.Height,
            artifact.FileSizeBytes,
            artifact.Format,
            generatedAt,
            artifact.ArtifactClass,
            artifact.DecodePath,
            artifact.EncodePath,
            artifact.Quality,
            artifact.SettingsJson,
            lineageJson,
            artifact.ContentSha256);
  }

  /// <summary>Deletes the revision's artifact rows and returns the full paths of the tier files they named.</summary>
  private static List<string> DeleteArtifacts(SqliteCommand command, string revisionId, string libraryFolder)
  {
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM thumbnail_artifacts WHERE revision_id = $revisionId RETURNING file_path;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    var paths = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      paths.Add(LibraryFiles.FullPath(libraryFolder, reader.GetString(0)));
    }

    return paths;
  }

  private static void EnsureRevisionExists(SqliteCommand command, string revisionId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM file_copy_revisions WHERE id = $revisionId;";
    command.Parameters.AddWithValue("$revisionId", revisionId);
    if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "revision_not_found", $"Revision '{revisionId}' was not found.");
    }
  }

  private static void ValidateArtifactSet(
          string revisionId,
          IReadOnlyList<ThumbnailArtifactWrite> artifacts,
          IReadOnlyList<string> enabledTiers)
  {
    var enabled = enabledTiers
            .Select(NormalizeTier)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    if (enabled.Length == 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_tiers", "At least one thumbnail size tier must be enabled.");
    }

    var seenTiers = new HashSet<string>(StringComparer.Ordinal);
    foreach (var artifact in artifacts)
    {
      ArgumentNullException.ThrowIfNull(artifact);
      var tier = NormalizeTier(artifact.SizeTier);
      if (!enabled.Contains(tier, StringComparer.Ordinal))
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "disabled_thumbnail_tier", $"Thumbnail artifact tier '{tier}' is not enabled.");
      }

      if (!seenTiers.Add(tier))
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "duplicate_thumbnail_tier", $"Duplicate thumbnail artifact for revision '{revisionId}' and tier '{tier}'.");
      }

      if (string.IsNullOrWhiteSpace(artifact.FilePath))
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_path", "Thumbnail artifact path must be non-empty.");
      }

      if (artifact.Width <= 0 || artifact.Height <= 0)
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_dimensions", "Thumbnail artifact dimensions must be positive.");
      }

      if (artifact.FileSizeBytes < 0)
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_file_size", "Thumbnail artifact byte size must not be negative.");
      }

      if (artifact.ArtifactClass != ThumbnailTiers.DerivedThumbnailClass)
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_artifact_class", "Thumbnail artifacts must use the derived_thumbnail class.");
      }

      if (string.IsNullOrWhiteSpace(artifact.SettingsJson) || string.IsNullOrWhiteSpace(artifact.DecodePath) || string.IsNullOrWhiteSpace(artifact.EncodePath))
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_settings", "Thumbnail artifacts must record decode path, encode path, and output settings.");
      }

      if (!IsContentSha256(artifact.ContentSha256))
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_content_version", "Thumbnail artifacts must record the lowercase hex SHA-256 of their encoded bytes.");
      }
    }
  }

  private static bool IsContentSha256(string? value) =>
          value is { Length: 64 } && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

  private static bool IsCompleteSet(IReadOnlyList<ThumbnailArtifactWrite> artifacts, IReadOnlyList<string> enabledTiers)
  {
    var enabled = enabledTiers.Select(NormalizeTier).ToHashSet(StringComparer.Ordinal);
    var present = artifacts.Select(artifact => NormalizeTier(artifact.SizeTier)).ToHashSet(StringComparer.Ordinal);
    return enabled.SetEquals(present);
  }

  private static string NormalizeTier(string sizeTier)
  {
    if (string.IsNullOrWhiteSpace(sizeTier))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_tier", "Thumbnail size tier must be non-empty.");
    }

    var normalized = sizeTier.Trim().ToLowerInvariant();
    _ = ThumbnailTiers.MaxDimension(normalized);
    return normalized;
  }

  private static IReadOnlyList<ThumbnailArtifactRow> ReadArtifacts(SqliteCommand command, string libraryFolder)
  {
    using var reader = command.ExecuteReader();
    var rows = new List<ThumbnailArtifactRow>();
    while (reader.Read())
    {
      rows.Add(new ThumbnailArtifactRow(
              reader.GetString(0),
              reader.GetString(1),
              reader.GetString(2),
              LibraryFiles.FullPath(libraryFolder, reader.GetString(3)),
              reader.GetInt32(4),
              reader.GetInt32(5),
              reader.GetInt64(6),
              reader.GetString(7),
              reader.GetString(8),
              reader.GetString(9),
              reader.GetString(10),
              reader.GetString(11),
              reader.GetInt32(12),
              reader.GetString(13),
              reader.GetString(14),
              reader.IsDBNull(15) ? null : reader.GetString(15)));
    }

    return rows;
  }

  private const string ArtifactSelectSql = """
                SELECT
                        id, revision_id, size_tier, file_path, width, height, file_size_bytes,
                        format, generated_at, artifact_class, decode_path, encode_path, quality,
                        settings, source_lineage, content_sha256
                FROM thumbnail_artifacts
                """;
}
