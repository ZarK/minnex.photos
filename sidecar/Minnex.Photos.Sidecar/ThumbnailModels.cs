using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

public static class ThumbnailTiers
{
  public const string Small = "small";
  public const string Medium = "medium";
  public const string Large = "large";
  public const string JpegFormat = "jpeg";
  public const string WebpFormat = "webp";
  public const string DerivedThumbnailClass = "derived_thumbnail";
  public const string JpegEncodePath = "libvips-jpeg";
  public const string WebpEncodePath = "libvips-webp";

  public static readonly IReadOnlyList<string> DefaultEnabled = new[] { Small, Medium, Large };

  /// <summary>
  /// The display rendition the viewer shows for a format it cannot show from the original. It is made
  /// on first view and stored next to the tiers; <see cref="MaxDimension"/> rejects it, so an import job
  /// cannot enable it.
  /// </summary>
  public const string Display = "display";
  public const int DisplayMaxDimension = 2048;
  public const int DisplayQuality = 85;

  public static int MaxDimension(string sizeTier) => sizeTier switch
  {
    Small => 256,
    Medium => 512,
    Large => 1024,
    _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_tier", $"Unknown thumbnail size tier '{sizeTier}'."),
  };

  public static int DefaultQuality(string sizeTier) => sizeTier switch
  {
    Small => 82,
    Medium => 85,
    Large => 88,
    _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_tier", $"Unknown thumbnail size tier '{sizeTier}'."),
  };

  public static string EncodePathFor(string format) => format switch
  {
    JpegFormat => JpegEncodePath,
    WebpFormat => WebpEncodePath,
    _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_format", $"Unknown thumbnail format '{format}'."),
  };
}

public static class ThumbnailBlockedReasons
{
  public const string MissingRevision = "Missing revision";
  public const string MissingSourceFileContext = "Missing source file context";
  public const string SourceFileUnreadable = "Source file unreadable";
}

public static class ThumbnailDecodePaths
{
  public const string LibvipsStill = "libvips-still";
  public const string LibvipsHeic = "libvips-heic";
  public const string RawPreview = "raw-preview";
  public const string RawFull = "raw-full";
  public const string ImagePrep = "image-prep";
  public const string FfmpegKeyframe = "ffmpeg-keyframe";
  public const string FfmpegHeif = "ffmpeg-heif";

  public static string Format(FingerprintDecodePath path) => FingerprintStorageValues.FormatDecodePath(path);
}

public sealed record ThumbnailSourceLineage(
        string ItemId,
        string? RelativePath,
        long ByteSize,
        string? Sha256);

/// <param name="ContentSha256">
/// Lowercase hex SHA-256 of the encoded tier bytes. It is the tier's content version: a stage that
/// reads a tier records it, and a changed value means the tier's pixels or encoding changed.
/// </param>
public sealed record ThumbnailArtifactWrite(
        string SizeTier,
        string FilePath,
        int Width,
        int Height,
        long FileSizeBytes,
        string Format,
        string ArtifactClass,
        string DecodePath,
        string EncodePath,
        int Quality,
        string SettingsJson,
        ThumbnailSourceLineage SourceLineage,
        string ContentSha256);

/// <param name="TierVersion">When the revision's tiers were generated, or null while it has no tier set.</param>
/// <param name="FilePath">The display rendition file, or null when the revision has none.</param>
public sealed record DisplayArtifactState(string? TierVersion, string? FilePath, string? ContentSha256);

public enum DisplayArtifactWrite
{
  Stored,
  RevisionMissing,

  /// <summary>The revision's tiers were generated again after the rendition's render started.</summary>
  TiersChanged,
}

public sealed record ThumbnailArtifactRow(
        string Id,
        string RevisionId,
        string SizeTier,
        string FilePath,
        int Width,
        int Height,
        long FileSizeBytes,
        string Format,
        string GeneratedAt,
        string ArtifactClass,
        string DecodePath,
        string EncodePath,
        int Quality,
        string SettingsJson,
        string SourceLineageJson,
        string? ContentSha256);

/// <summary>What a render of one revision needs to know about it, its file copy and its minnex item.</summary>
/// <param name="TierVersion">When the revision's tiers were generated, or null while it has none.</param>
/// <param name="Width">The resolved width of the revision; null before it was resolved.</param>
/// <param name="Orientation">The resolved orientation, applied to the tiers unless the decoder turned the still upright.</param>
/// <param name="SourcePath">The file on this host; null when its source folder has no location here.</param>
/// <param name="RenameCandidateFileCopyId">A file copy that went missing in the scan that found this new one, with the same name.</param>
public sealed record ThumbnailSourceContext(
        string RevisionId,
        string FileCopyId,
        string MinnexItemId,
        string? RevisionState,
        string? ActiveRevisionId,
        string? TierVersion,
        int? Width,
        int? Height,
        int? Orientation,
        string? SourcePath,
        long? SourceSize,
        string? FileFormat,
        string? RelativePath,
        string? SourceFolderRoot,
        string? RenameCandidateFileCopyId = null);

public static class ThumbnailGeometry
{
  public static (int Width, int Height) CorrectDimensions(int width, int height, int? orientation) =>
          orientation is 5 or 6 or 7 or 8 ? (height, width) : (width, height);

  public static double AspectRatio(int width, int height)
  {
    if (width <= 0 || height <= 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_dimensions", "Thumbnail aspect ratio requires positive width and height.");
    }

    return width / (double)height;
  }

  public static (int Width, int Height) Fit(int width, int height, int maxDimension)
  {
    if (width <= 0 || height <= 0 || maxDimension <= 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_dimensions", "Thumbnail resize requires positive source dimensions and max dimension.");
    }

    var longest = Math.Max(width, height);
    if (longest <= maxDimension)
    {
      return (width, height);
    }

    var scale = maxDimension / (double)longest;
    return (
            Math.Max(1, (int)Math.Round(width * scale, MidpointRounding.AwayFromZero)),
            Math.Max(1, (int)Math.Round(height * scale, MidpointRounding.AwayFromZero)));
  }

  public static bool IsSuspiciouslySmall(int width, int height) => Math.Max(width, height) < 32;
}

public static class ThumbnailPaths
{
  public static string Shard(string revisionId)
  {
    if (string.IsNullOrWhiteSpace(revisionId) || revisionId.Length < 2)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_revision_id", "Thumbnail cache sharding requires a revision id with at least two characters.");
    }

    var productionPrefix = FileCopyRevisions.IdPrefix;
    if (revisionId.StartsWith(productionPrefix, StringComparison.Ordinal)
            && revisionId.Length >= productionPrefix.Length + 2)
    {
      return revisionId.Substring(productionPrefix.Length, 2);
    }

    return revisionId[..2];
  }

  public static string Template(string revisionId, string format)
  {
    var extension = format == ThumbnailTiers.WebpFormat ? "webp" : "jpg";
    return $"thumbnails/{Shard(revisionId)}/{revisionId}_{{size}}.{extension}";
  }

  public static string RelativeFile(string revisionId, string sizeTier, string format)
  {
    var extension = format == ThumbnailTiers.WebpFormat ? "webp" : "jpg";
    return $"thumbnails/{Shard(revisionId)}/{revisionId}_{sizeTier}.{extension}";
  }

  public static string AbsoluteFile(string cacheRoot, string revisionId, string sizeTier, string format)
  {
    if (revisionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || revisionId.Contains("..", StringComparison.Ordinal)
            || Path.IsPathRooted(revisionId))
    {
      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "invalid_revision_id",
              "Thumbnail cache paths must stay under the cache root.");
    }

    var destination = Path.GetFullPath(Path.Combine(cacheRoot, Shard(revisionId), $"{revisionId}_{sizeTier}.{(format == ThumbnailTiers.WebpFormat ? "webp" : "jpg")}"));
    var root = ResolveExistingPath(cacheRoot);
    var destinationRoot = ResolveExistingPath(Path.GetDirectoryName(destination) ?? destination);
    if (!destination.StartsWith(root + Path.DirectorySeparatorChar, HostPaths.Comparison)
            && !destination.StartsWith(root + Path.AltDirectorySeparatorChar, HostPaths.Comparison)
            && !destinationRoot.StartsWith(root + Path.DirectorySeparatorChar, HostPaths.Comparison)
            && !string.Equals(destinationRoot, root, HostPaths.Comparison))
    {
      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "invalid_thumbnail_path",
              "Thumbnail cache paths must stay under the cache root.");
    }

    return destination;
  }

  private static string ResolveExistingPath(string path)
  {
    var full = Path.GetFullPath(path);
    try
    {
      if (Directory.Exists(full))
      {
        return new DirectoryInfo(full).ResolveLinkTarget(true)?.FullName ?? full;
      }

      if (File.Exists(full))
      {
        return new FileInfo(full).ResolveLinkTarget(true)?.FullName ?? full;
      }
    }
    catch (IOException)
    {
      return full;
    }

    return full;
  }

  public static string SettingsJson(string sizeTier, int quality, string format, long? decodeDurationMs = null)
  {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream))
    {
      writer.WriteStartObject();
      writer.WriteNumber("max_dimension", ThumbnailTiers.MaxDimension(sizeTier));
      writer.WriteNumber("quality", quality);
      writer.WriteString("format", format);
      if (decodeDurationMs is not null)
      {
        writer.WriteNumber("decode_duration_ms", decodeDurationMs.Value);
      }

      writer.WriteEndObject();
    }

    return System.Text.Encoding.UTF8.GetString(stream.ToArray());
  }

  public static string SourceLineageJson(ThumbnailSourceLineage lineage)
  {
    using var stream = new MemoryStream();
    using (var writer = new Utf8JsonWriter(stream))
    {
      writer.WriteStartObject();
      writer.WriteString("item_id", lineage.ItemId);
      if (lineage.RelativePath is null)
      {
        writer.WriteNull("relative_path");
      }
      else
      {
        writer.WriteString("relative_path", lineage.RelativePath);
      }

      writer.WriteNumber("byte_size", lineage.ByteSize);
      if (lineage.Sha256 is null)
      {
        writer.WriteNull("sha256");
      }
      else
      {
        writer.WriteString("sha256", lineage.Sha256);
      }

      writer.WriteEndObject();
    }

    return System.Text.Encoding.UTF8.GetString(stream.ToArray());
  }

  public static string FormatUtc(DateTimeOffset value) =>
          value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}


