using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A perceptual hash to store for a revision, with the decode that produced it and the
/// source it was decoded from. Hashes use the signed two's-complement encoding of
/// <see cref="FingerprintHashCodec"/>.
/// </summary>
public sealed record PerceptualHashWrite(
        string RevisionId,
        long Dhash,
        long Phash,
        int HashVersion,
        FingerprintDecodePath DecodePath,
        PerceptualInputArtifactClass ArtifactClass,
        long SourceSize,
        DateTimeOffset SourceModifiedAt);

/// <summary>
/// The current perceptual hash version of each decode path. A version changes when the pixels a
/// decode path hashes change; rows of an older version are rehashed by rerunning thumbnails for
/// that decode path.
/// </summary>
public static class PerceptualHashVersions
{
  /// <summary>The decoded still in its own orientation, flattened on white, shrunk to the hash grids.</summary>
  public const int DecodedStill = 1;

  /// <summary>A RAW file without a usable embedded preview, hashed from the ImageMagick proxy its tiers use.</summary>
  public const int RawFullProxy = 2;

  /// <summary>
  /// A HEIF still decoded by ffmpeg: whole primary RGB tile grids, upright. Earlier HEIC hashes
  /// came from ImageMagick decodes whose tile grids could be scrambled (v1-v2), or from FFmpeg 7.1
  /// decodes without explicit stream-group mapping that could pick an auxiliary grayscale matte (v3).
  /// </summary>
  public const int FfmpegHeif = 6;

  /// <summary>
  /// A RAW file hashed from its largest embedded JPEG when the preview is below the largest tier.
  /// Earlier RAW preview hashes came from the preview alone, which some cameras store small or
  /// letterboxed.
  /// </summary>
  public const int RawEmbeddedJpeg = 4;

  /// <summary>
  /// A video keyframe at its own size when it is smaller than the proxy bound. Earlier keyframe
  /// hashes came from frames enlarged to the proxy bound.
  /// </summary>
  public const int VideoKeyframe = 5;

  public static int For(FingerprintDecodePath decodePath) => decodePath switch
  {
    FingerprintDecodePath.RawFull => RawFullProxy,
    FingerprintDecodePath.FfmpegHeif => FfmpegHeif,
    FingerprintDecodePath.RawPreview => RawEmbeddedJpeg,
    FingerprintDecodePath.FfmpegKeyframe => VideoKeyframe,
    _ => DecodedStill,
  };
}

public sealed record PerceptualHashRow(
        string RevisionId,
        long? Dhash,
        long? Phash,
        int HashVersion,
        FingerprintDecodePath? DecodePath,
        PerceptualInputArtifactClass? ArtifactClass,
        long? SourceSize,
        string? SourceModifiedAt,
        string HashedAt)
{
  /// <summary>
  /// True when the row was hashed from a source of this size and modification time.
  /// </summary>
  public bool DescribesSource(long sourceSize, DateTimeOffset sourceModifiedAt) =>
          SourceSize == sourceSize
          && string.Equals(SourceModifiedAt, PerceptualHashRepository.FormatSourceModifiedAt(sourceModifiedAt), StringComparison.Ordinal);
}

/// <summary>
/// Perceptual hash storage, one row per decoded revision. A row is replaced by a new decode and
/// never deleted because a read failed. Every method runs on the caller's command and inside the
/// caller's transaction, so the hash commits with the rest of the item's write.
/// </summary>
public sealed class PerceptualHashRepository
{
  public static LibrarySchemaPart SchemaPart { get; } = new("perceptual_hashes", new[]
  {
    """
    -- The perceptual hash of a decoded revision, with the decode that produced it.
    -- dhash and phash use the same two's-complement INTEGER encoding as fingerprints.
    -- source_size and source_mtime describe the source the hash was decoded from.
    CREATE TABLE IF NOT EXISTS perceptual_hashes (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            dhash INTEGER,
            phash INTEGER,
            hash_version INTEGER NOT NULL CHECK (hash_version >= 1),
            decode_path TEXT CHECK (decode_path IS NULL OR decode_path IN ('libvips-still', 'libvips-heic', 'raw-preview', 'raw-full', 'image-prep', 'ffmpeg-keyframe', 'ffmpeg-heif')),
            artifact_class TEXT CHECK (artifact_class IS NULL OR artifact_class IN ('source_decode', 'embedded_preview', 'rendered_proxy', 'video_keyframe')),
            source_size INTEGER CHECK (source_size IS NULL OR source_size >= 0),
            source_mtime TEXT,
            hashed_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  }, RevisionTables: new[] { "perceptual_hashes" });

  private readonly Func<DateTimeOffset> utcNow;

  public PerceptualHashRepository(Func<DateTimeOffset>? utcNow = null)
  {
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  /// <summary>
  /// Source modification times are stored in the discovery timestamp format, UTC with millisecond precision.
  /// </summary>
  public static string FormatSourceModifiedAt(DateTimeOffset value) =>
          value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  /// <summary>Inserts or replaces the perceptual hash of a revision.</summary>
  public PerceptualHashRow Upsert(SqliteCommand command, PerceptualHashWrite write)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(write);
    ValidateRevisionId(write.RevisionId);
    if (write.HashVersion < 1)
    {
      throw Invalid($"Perceptual hash version must be at least 1, got {write.HashVersion}.");
    }

    if (write.DecodePath == FingerprintDecodePath.None)
    {
      throw Invalid("A perceptual hash needs a decode path.");
    }

    if (write.ArtifactClass == PerceptualInputArtifactClass.None)
    {
      throw Invalid("A perceptual hash needs an input artifact class.");
    }

    if (write.SourceSize < 0)
    {
      throw Invalid($"Source size must be non-negative, got {write.SourceSize}.");
    }

    var row = new PerceptualHashRow(
            write.RevisionId,
            write.Dhash,
            write.Phash,
            write.HashVersion,
            write.DecodePath,
            write.ArtifactClass,
            write.SourceSize,
            FormatSourceModifiedAt(write.SourceModifiedAt),
            FormatSourceModifiedAt(utcNow()));

    command.Parameters.Clear();
    command.CommandText = """
                        INSERT INTO perceptual_hashes (
                                revision_id, dhash, phash, hash_version, decode_path, artifact_class,
                                source_size, source_mtime, hashed_at)
                        VALUES ($revisionId, $dhash, $phash, $hashVersion, $decodePath, $artifactClass,
                                $sourceSize, $sourceMtime, $hashedAt)
                        ON CONFLICT (revision_id) DO UPDATE SET
                                dhash = excluded.dhash,
                                phash = excluded.phash,
                                hash_version = excluded.hash_version,
                                decode_path = excluded.decode_path,
                                artifact_class = excluded.artifact_class,
                                source_size = excluded.source_size,
                                source_mtime = excluded.source_mtime,
                                hashed_at = excluded.hashed_at;
                        """;
    command.Parameters.AddWithValue("$revisionId", row.RevisionId);
    command.Parameters.AddWithValue("$dhash", write.Dhash);
    command.Parameters.AddWithValue("$phash", write.Phash);
    command.Parameters.AddWithValue("$hashVersion", write.HashVersion);
    command.Parameters.AddWithValue("$decodePath", FingerprintStorageValues.FormatDecodePath(write.DecodePath));
    command.Parameters.AddWithValue("$artifactClass", FingerprintStorageValues.FormatArtifactClass(write.ArtifactClass));
    command.Parameters.AddWithValue("$sourceSize", write.SourceSize);
    command.Parameters.AddWithValue("$sourceMtime", row.SourceModifiedAt);
    command.Parameters.AddWithValue("$hashedAt", row.HashedAt);
    command.ExecuteNonQuery();
    return row;
  }

  public PerceptualHashRow? FindByRevisionId(SqliteCommand command, string revisionId)
  {
    ArgumentNullException.ThrowIfNull(command);
    ValidateRevisionId(revisionId);
    command.Parameters.Clear();
    command.CommandText = """
                        SELECT dhash, phash, hash_version, decode_path, artifact_class, source_size, source_mtime, hashed_at
                        FROM perceptual_hashes
                        WHERE revision_id = $revisionId;
                        """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    return new PerceptualHashRow(
            revisionId,
            reader.IsDBNull(0) ? null : reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.GetInt32(2),
            reader.IsDBNull(3) ? null : FingerprintStorageValues.ParseDecodePath(reader.GetString(3)),
            reader.IsDBNull(4) ? null : FingerprintStorageValues.ParseArtifactClass(reader.GetString(4)),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7));
  }

  private static void ValidateRevisionId(string revisionId)
  {
    if (string.IsNullOrWhiteSpace(revisionId))
    {
      throw Invalid("Revision id must be non-empty.");
    }
  }

  private static PipelineSchedulerException Invalid(string message) =>
          new(PipelineErrorCode.ValidationError, "invalid_perceptual_hash", message);
}
