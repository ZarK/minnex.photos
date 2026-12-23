using System.Security.Cryptography;
using Minnex.Photos.Pipeline;
using NetVips;

namespace Minnex.Photos.Sidecar;

public interface IThumbnailArtifactEncoder
{
  /// <summary>
  /// Opens the decoded still once and takes both views from it: the tier files, written in sRGB
  /// with the requests' shared orientation, and the perceptual hash input, taken in the still's
  /// own orientation and colour before any conversion or lossy encode. Every request must name the same still and orientation.
  /// </summary>
  ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default);
}

public sealed record ThumbnailEncodeRequest(
        string DestinationPath,
        string SizeTier,
        int Width,
        int Height,
        int Quality,
        string Format,
        string SourcePath,
        int? Orientation = null);

/// <param name="ContentSha256">Lowercase hex SHA-256 of the encoded bytes; it changes whenever the tier's pixels or encoding change.</param>
public sealed record ThumbnailEncodedFile(string FilePath, long FileSizeBytes, string ContentSha256);

/// <summary>The tier files of one item and the perceptual hash input from the same decoded pixels.</summary>
public sealed record ThumbnailRender(IReadOnlyList<ThumbnailEncodedFile> Files, PerceptualPixelInputs HashPixels);

/// <summary>
/// Writes derived JPEG or WebP thumbnail files from one already-decoded still and takes the
/// perceptual hash input from the same open. Source media is opened read-only; destination
/// writes stay in the cache tree.
/// </summary>
public sealed class ThumbnailArtifactFiles : IThumbnailArtifactEncoder
{
  private const string IccProfileField = "icc-profile-data";

  public ThumbnailArtifactFiles()
  {
    LibvipsRuntime.EnsureConfigured();
  }

  public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(requests);
    cancellationToken.ThrowIfCancellationRequested();
    if (requests.Count == 0)
    {
      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "invalid_thumbnail_tiers",
              "At least one thumbnail size tier must be requested.");
    }

    var first = requests[0];
    ValidateRequest(first);
    foreach (var request in requests)
    {
      ValidateRequest(request);
      if (!string.Equals(request.SourcePath, first.SourcePath, StringComparison.Ordinal)
              || request.Orientation != first.Orientation)
      {
        throw new PipelineSchedulerException(
                PipelineErrorCode.ValidationError,
                "invalid_thumbnail_source",
                "All thumbnail tiers for one item must share one decoded still.");
      }
    }

    // A failure to open the still or to take its hash view is a still decode failure: it keeps
    // the libvips error as the inner exception, so a primary HEIC still or embedded RAW preview is
    // decoded again through its fallback. A failure in the tier view (orientation, colour
    // conversion, resize or save) only fails the item; it must not change how the item is hashed.
    Image source;
    try
    {
      // Random access decodes the still into memory on the first pixel read. The hash view
      // pays for that decode, and the tier view reuses the decoded pixels.
      source = LibvipsRuntime.Open(
              first.SourcePath,
              access: Enums.Access.Random,
              failOn: Enums.FailOn.Error,
              revalidate: true);
    }
    catch (Exception ex) when (ex is VipsException or InvalidOperationException or IOException)
    {
      throw EncodeFailure(first, ex, stillDecodeFailure: true);
    }

    using (source)
    {
      PerceptualPixelInputs hashPixels;
      try
      {
        hashPixels = PerceptualPixels.From(source, cancellationToken);
      }
      catch (Exception ex) when (ex is VipsException or InvalidOperationException or IOException)
      {
        throw EncodeFailure(first, ex, stillDecodeFailure: true);
      }

      try
      {
        using var oriented = ApplyOrientation(source, first.Orientation);
        using var flattened = oriented.HasAlpha()
                ? oriented.Flatten(background: new[] { 255d, 255d, 255d })
                : oriented.Copy();
        var encoded = new List<ThumbnailEncodedFile>(requests.Count);
        foreach (var request in requests)
        {
          cancellationToken.ThrowIfCancellationRequested();
          encoded.Add(WriteTier(flattened, request));
        }

        return new ThumbnailRender(encoded, hashPixels);
      }
      catch (Exception ex) when (ex is VipsException or InvalidOperationException or IOException)
      {
        throw EncodeFailure(first, ex, stillDecodeFailure: false);
      }
    }
  }

  /// <summary>
  /// Writes one display rendition from a decoded still, through the same view as the tiers: the
  /// request's orientation, alpha flattened on white, a Lanczos resize and sRGB. There is no hash
  /// view, so any libvips failure is a still decode failure and a primary HEIC still or embedded RAW
  /// preview is decoded again through its fallback.
  /// </summary>
  public ThumbnailEncodedFile EncodeDisplay(ThumbnailEncodeRequest request, CancellationToken cancellationToken = default)
  {
    ValidateRequest(request);
    cancellationToken.ThrowIfCancellationRequested();
    try
    {
      using var source = LibvipsRuntime.Open(
              request.SourcePath,
              access: Enums.Access.Random,
              failOn: Enums.FailOn.Error,
              revalidate: true);
      using var oriented = ApplyOrientation(source, request.Orientation);
      using var flattened = oriented.HasAlpha()
              ? oriented.Flatten(background: new[] { 255d, 255d, 255d })
              : oriented.Copy();
      return WriteTier(flattened, request);
    }
    catch (Exception ex) when (ex is VipsException or InvalidOperationException or IOException)
    {
      throw EncodeFailure(request, ex, stillDecodeFailure: true);
    }
  }

  private static PipelineSchedulerException EncodeFailure(ThumbnailEncodeRequest first, Exception exception, bool stillDecodeFailure) =>
          new(
                  PipelineErrorCode.ValidationError,
                  "thumbnail_encode_failure",
                  $"Could not encode thumbnails from '{first.SourcePath}': {exception.Message}",
                  stillDecodeFailure ? exception : null);

  public static void DeleteFiles(IEnumerable<string> filePaths)
  {
    ArgumentNullException.ThrowIfNull(filePaths);
    foreach (var filePath in filePaths)
    {
      if (string.IsNullOrWhiteSpace(filePath))
      {
        continue;
      }

      if (File.Exists(filePath))
      {
        File.Delete(filePath);
      }

      var leftoverTemp = filePath + ".tmp";
      if (File.Exists(leftoverTemp))
      {
        File.Delete(leftoverTemp);
      }
    }
  }

  private static void ValidateRequest(ThumbnailEncodeRequest request)
  {
    ArgumentNullException.ThrowIfNull(request);
    if (string.IsNullOrWhiteSpace(request.DestinationPath))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_path", "Thumbnail destination path must be non-empty.");
    }

    if (string.IsNullOrWhiteSpace(request.SourcePath))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_source", "Thumbnail encode requires a decoded still path.");
    }

    var directory = Path.GetDirectoryName(request.DestinationPath);
    if (string.IsNullOrWhiteSpace(directory))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_thumbnail_path", "Thumbnail destination path must include a cache directory.");
    }
  }

  private static ThumbnailEncodedFile WriteTier(Image source, ThumbnailEncodeRequest request)
  {
    var directory = Path.GetDirectoryName(request.DestinationPath)!;
    try
    {
      Directory.CreateDirectory(directory);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "unwritable_thumbnail_cache",
              $"The thumbnail cache directory '{directory}' is not writable.");
    }
    var tempPath = request.DestinationPath + ".tmp";
    if (File.Exists(tempPath))
    {
      File.Delete(tempPath);
    }

    byte[] bytes;
    using (var sized = ResizeTo(source, request.Width, request.Height))
    using (var display = ToSrgb(sized))
    {
      bytes = request.Format switch
      {
        ThumbnailTiers.WebpFormat => display.WebpsaveBuffer(q: request.Quality, keep: Enums.ForeignKeep.None),
        ThumbnailTiers.JpegFormat => display.JpegsaveBuffer(q: request.Quality, interlace: false, keep: Enums.ForeignKeep.None),
        _ => throw new PipelineSchedulerException(
                PipelineErrorCode.ValidationError,
                "invalid_thumbnail_format",
                $"Unknown thumbnail format '{request.Format}'."),
      };
    }

    try
    {
      File.WriteAllBytes(tempPath, bytes);
      File.Move(tempPath, request.DestinationPath, overwrite: true);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      if (File.Exists(tempPath))
      {
        File.Delete(tempPath);
      }

      throw new PipelineSchedulerException(
              PipelineErrorCode.ValidationError,
              "unwritable_thumbnail_cache",
              $"The thumbnail cache directory '{directory}' is not writable.");
    }
    catch
    {
      if (File.Exists(tempPath))
      {
        File.Delete(tempPath);
      }

      throw;
    }

    return new ThumbnailEncodedFile(request.DestinationPath, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes)));
  }

  /// <summary>
  /// Tiers are untagged sRGB. A device tier (8 or 16-bit sRGB, RGB16, B_W, GREY16 or CMYK, or
  /// device values that libvips calls multiband) with an ICC profile goes through that profile to
  /// sRGB; libvips uses its built-in fallback profile when the embedded one is corrupt or does not
  /// fit the image. Any other tier is converted by its interpretation and its profile is ignored:
  /// untagged CMYK (through the fallback profile) or 16-bit grey, and every float or
  /// device-independent tier such as scRGB, XYZ or Lab, whose values an ICC transform would read
  /// as device values (linear scRGB turns black). Untagged 8 or 16-bit sRGB, B_W and RGB16 tiers
  /// are left as they are. Only the tier view is converted: the hash view never is.
  /// </summary>
  private static Image ToSrgb(Image tier)
  {
    var device = tier.Format is Enums.BandFormat.Uchar or Enums.BandFormat.Ushort
            && tier.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Rgb16 or Enums.Interpretation.Bw
                    or Enums.Interpretation.Grey16 or Enums.Interpretation.Cmyk or Enums.Interpretation.Multiband;
    if (device && tier.Contains(IccProfileField))
    {
      return tier.IccTransform("srgb", embedded: true);
    }

    return device && tier.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Bw or Enums.Interpretation.Rgb16
            ? tier.Copy()
            : tier.Colourspace(Enums.Interpretation.Srgb);
  }

  private static Image ResizeTo(Image source, int width, int height)
  {
    if (source.Width == width && source.Height == height)
    {
      return source.Copy();
    }

    var horizontalScale = width / (double)source.Width;
    var verticalScale = height / (double)source.Height;
    return source.Resize(horizontalScale, kernel: Enums.Kernel.Lanczos3, vscale: verticalScale);
  }

  internal static Image ApplyOrientation(Image source, int? orientation)
  {
    return orientation switch
    {
      null or 1 => source.Copy(),
      2 => source.Flip(Enums.Direction.Horizontal),
      3 => source.Rot180(),
      4 => source.Flip(Enums.Direction.Vertical),
      5 => source.Flip(Enums.Direction.Horizontal).Rot270(),
      6 => source.Rot90(),
      7 => source.Flip(Enums.Direction.Horizontal).Rot90(),
      8 => source.Rot270(),
      _ => source.Copy(),
    };
  }
}
