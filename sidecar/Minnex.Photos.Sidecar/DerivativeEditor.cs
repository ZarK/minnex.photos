using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.Photos.Pipeline;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>An edit that could not be made, with the reason the app shows: the same words as a preview or display that cannot be made.</summary>
internal sealed class DerivativeException : Exception
{
  public DerivativeException(string code, string message)
      : base(message)
  {
    Code = code;
  }

  public string Code { get; }
}

/// <summary>The picture of an edit, encoded.</summary>
internal sealed record EditedPicture(byte[] Bytes, int Width, int Height, string Format, string Extension, string ContentType)
{
  public string Sha256 => Convert.ToHexStringLower(SHA256.HashData(Bytes));
}

/// <summary>
/// The picture a recipe is drawn on: the file it was made from, the orientation that file was turned upright by, and the
/// quarter turns the user had given the photo. A version keeps the frame it was made on, so that editing it again and
/// making its file again start from the same picture after the photo is turned.
/// </summary>
internal sealed record EditFrame(string RevisionId, int? Orientation, int QuarterTurns)
{
  public JsonObject ToJson() => new() { ["revisionId"] = RevisionId, ["orientation"] = Orientation, ["quarterTurns"] = QuarterTurns };

  /// <summary>The frame a version keeps; null for a version that keeps none.</summary>
  public static EditFrame? Parse(JsonNode? node)
  {
    if (node is not JsonObject frame || frame["revisionId"]?.GetValue<string>() is not { } revisionId)
    {
      return null;
    }

    var turns = frame["quarterTurns"]?.GetValue<int>() ?? 0;
    return new EditFrame(revisionId, frame["orientation"]?.GetValue<int?>(), ((turns % 4) + 4) % 4);
  }
}

/// <summary>The file an edit starts from: the original a photo shows, how it is turned for the viewer, and how it was found.</summary>
internal sealed record EditSource(string RevisionId, string Path, string Format, int? Orientation, int QuarterTurns, int? Width, int? Height)
{
  /// <summary>The version of the original the preview sources are kept by: a different file, or a changed one, is a different source.</summary>
  public string Key => $"{RevisionId}|{Path}|{QuarterTurns}|{Orientation}";

  /// <summary>The frame of this source as it is now.</summary>
  public EditFrame Frame => new(RevisionId, Orientation, QuarterTurns);

  /// <summary>
  /// This source in a frame a version was made on: the user's quarter turns of that time, and the orientation it had when
  /// the file is still the same one (another file of the photo is turned upright by its own).
  /// </summary>
  public EditSource On(EditFrame? frame) => frame is null
      ? this
      : this with { QuarterTurns = frame.QuarterTurns, Orientation = frame.RevisionId == RevisionId ? frame.Orientation : Orientation };
}

/// <summary>
/// Crop, rotate and exposure in libvips, the one place the pixels of an edit are made. An edit starts from the original
/// file of the photo, in the orientation the viewer showed it in when the edit was begun (its resolved orientation, then
/// the quarter turns the user had given it: the edit's <see cref="EditFrame"/>), and applies the steps of its recipe in
/// order, so the same recipe on the same original always gives the same picture and an edit can be made again from the
/// original. Exposure is done in linear light. The original is only read. A picture that cannot be decoded is said so
/// with the decode failure the previews say. A video, and a picture of several frames or pages, is not edited: an edit
/// keeps one picture, and would lose the rest without a word.
/// </summary>
internal sealed class DerivativeEditor
{
  public const int JpegQuality = 92;

  /// <summary>What the app says of a file that cannot be decoded, as for a preview; the cause is in the log.</summary>
  public const string DecodeFailure = "A picture could not be made from this file.";

  public const string NotEditable = "not_editable";
  public const string VideoNotEditable = "Videos cannot be edited.";
  public const string AnimatedNotEditable = "Animated pictures cannot be edited.";
  public const string PagesNotEditable = "Pictures of several pages cannot be edited.";

  /// <summary>The longest side of a preview picture, which the editor draws while the user edits.</summary>
  public const int PreviewMaxEdge = 1600;

  /// <summary>A few downscaled sources, so that the sliders of the editor do not decode the original at every move.</summary>
  private const int PreviewSources = 3;

  private static readonly string[] MetadataFields = { "exif-data", "xmp-data", "iptc-data", "icc-profile-data" };

  private readonly string databasePath;
  private readonly IMediaDecodeAdapter decoder;
  private readonly InteractiveRenderGate gate;
  private readonly object previewSync = new();
  private readonly List<(string Key, byte[] Pixels, int Width, int Height, int Bands, Enums.BandFormat Format)> previewSources = new();

  /// <param name="gate">The engine's one gate for the renders a viewer waits on, shared with the display renders.</param>
  public DerivativeEditor(string databasePath, IMediaDecodeAdapter decoder, InteractiveRenderGate? gate = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(decoder);
    this.databasePath = databasePath;
    this.decoder = decoder;
    this.gate = gate ?? new InteractiveRenderGate();
  }

  /// <summary>The original a minnex item shows, as an edit reads it; null when the item is not in the library.</summary>
  /// <exception cref="DerivativeException">
  /// The original cannot be read now (missing, or its folder is not connected), or it is not a picture an edit keeps whole
  /// (<see cref="NotEditable"/>: a video, or a picture of several frames or pages).
  /// </exception>
  public EditSource? FindSource(string minnexItemId)
  {
    var queries = new LibraryIdentityQueries(databasePath);
    var shown = queries.FindShownFile(minnexItemId);
    if (shown.Error == "minnex_item_not_found")
    {
      return null;
    }

    var format = shown.FileFormat ?? System.IO.Path.GetExtension(shown.FilePath ?? string.Empty);
    if (shown.FilePath is null || shown.RevisionId is null || !File.Exists(shown.FilePath))
    {
      throw new DerivativeException(shown.Error ?? ShownStates.OriginalMissing, shown.Error == "source_folder_not_connected" ? "The folder of this photo is not connected." : "The original file is missing.");
    }

    var isVideo = CaptureProfiles.FormatOf(format).Kind == CaptureProfiles.VideoKind;
    if (!isVideo && SeveralPictures(shown.FilePath, format) is { } reason)
    {
      throw new DerivativeException(NotEditable, reason);
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    var context = ThumbnailRepository.FindSourceContext(connection, shown.RevisionId);
    return new EditSource(
        shown.RevisionId,
        shown.FilePath,
        format,
        context?.Orientation,
        queries.QuarterTurnsOf(minnexItemId),
        context?.Width,
        context?.Height);
  }

  /// <summary>The edit at the original's full size, with the original's profile, EXIF and XMP; waits for a render slot on this thread.</summary>
  public EditedPicture Render(EditSource source, EditRecipe recipe, CancellationToken cancellationToken)
  {
    using var slot = gate.Acquire(() => true, cancellationToken);
    return RenderNow(source, recipe, cancellationToken);
  }

  /// <summary>The edit at the original's full size, for a request: waits for a render slot without a thread.</summary>
  public async Task<EditedPicture> RenderAsync(EditSource source, EditRecipe recipe, CancellationToken cancellationToken)
  {
    using var slot = await gate.AcquireAsync(() => true, cancellationToken).ConfigureAwait(false);
    return await Task.Run(() => RenderNow(source, recipe, cancellationToken), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The photo as Minnex Studio is given it: at its full size and upright (its orientation and the user's quarter turns
  /// are in the pixels), with its colour profile and no other metadata (no GPS, camera serial, EXIF, XMP, IPTC or maker
  /// notes leave Photos). A PNG (or GIF) stays a PNG; any other file is a JPEG of quality <see cref="StudioJpegQuality"/>.
  /// A picture of more than 8 bits a band is scaled to 8 bits, as Studio's tools work in 8 bits.
  /// </summary>
  public async Task<EditedPicture> RenderForStudioAsync(EditSource source, CancellationToken cancellationToken)
  {
    using var slot = await gate.AcquireAsync(() => true, cancellationToken).ConfigureAwait(false);
    return await Task.Run(
        () =>
        {
          using var lease = Lease(source);
          var picture = Read(source, previewEdge: null, cancellationToken, (upright, decodedFrom) =>
          {
            using var profiled = WithProfile(decodedFrom, upright);
            return EncodeForStudio(profiled, source.Format, cancellationToken);
          });
          if (!lease.SourceMetadataStillMatches())
          {
            throw new DerivativeException("source_changed", DisplayRenditionService.SourceChangedMessage);
          }

          return picture;
        },
        cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The picture of a version as Minnex Studio is given it: as <see cref="RenderForStudioAsync"/> does for a photo.</summary>
  /// <exception cref="DerivativeException">The file cannot be decoded.</exception>
  public static EditedPicture ForStudio(string path, string format, CancellationToken cancellationToken)
  {
    try
    {
      using var image = LibvipsRuntime.Open(path, Enums.Access.Random, Enums.FailOn.Error);
      return EncodeForStudio(image, format, cancellationToken);
    }
    catch (VipsException ex)
    {
      cancellationToken.ThrowIfCancellationRequested();
      Console.Error.WriteLine($"A version could not be made ready for Minnex Studio: {ex.Message}");
      throw new DerivativeException("decode_failure", DecodeFailure);
    }
  }

  /// <summary>The JPEG quality of a picture given to Minnex Studio: high, as Studio works on it again.</summary>
  public const int StudioJpegQuality = 95;

  /// <summary>The colour profile of the original goes with the picture; nothing else does.</summary>
  private static Image WithProfile(Image from, Image to) => to.Mutate(image =>
  {
    if (from.Contains("icc-profile-data") && !to.Contains("icc-profile-data"))
    {
      image.Set(GValue.BlobType, "icc-profile-data", from.Get("icc-profile-data"));
    }
  });

  private static EditedPicture EncodeForStudio(Image image, string sourceFormat, CancellationToken cancellationToken)
  {
    using var eight = EightBit(image);
    eight.SetProgress(progress: null, cancellationToken);
    if (MediaFormatCatalog.NormalizeExtension(sourceFormat) is "png" or "apng" or "gif")
    {
      var png = eight.PngsaveBuffer(compression: 6, keep: Enums.ForeignKeep.Icc);
      cancellationToken.ThrowIfCancellationRequested();
      return new EditedPicture(png, eight.Width, eight.Height, "png", "png", "image/png");
    }

    using var flat = eight.HasAlpha() ? eight.Flatten(background: new[] { 255d, 255d, 255d }) : eight.Copy();
    var jpeg = flat.JpegsaveBuffer(q: StudioJpegQuality, interlace: false, keep: Enums.ForeignKeep.Icc);
    cancellationToken.ThrowIfCancellationRequested();
    return new EditedPicture(jpeg, flat.Width, flat.Height, ThumbnailTiers.JpegFormat, "jpg", "image/jpeg");
  }

  /// <summary>
  /// The edit (or the original, for a recipe that changes nothing) as a JPEG of at most <see cref="PreviewMaxEdge"/>
  /// pixels, for the editor: the original is decoded at about that size, and the work stops with the request.
  /// </summary>
  public async Task<EditedPicture> PreviewAsync(EditSource source, EditRecipe recipe, CancellationToken cancellationToken)
  {
    using var slot = await gate.AcquireAsync(() => true, cancellationToken).ConfigureAwait(false);
    return await Task.Run(
        () =>
        {
          using var small = PreviewSource(source, cancellationToken);
          cancellationToken.ThrowIfCancellationRequested();
          using var edited = Apply(small, recipe);
          return Stoppable(() => EncodeJpeg(edited, Enums.ForeignKeep.None, cancellationToken), cancellationToken);
        },
        cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// The steps of a recipe on a picture that is upright, in order. Crop and rotate keep the pixels they keep; exposure
  /// multiplies the linear light of the colour bands and leaves alpha as it is.
  /// </summary>
  internal static Image Apply(Image upright, EditRecipe recipe)
  {
    ArgumentNullException.ThrowIfNull(upright);
    ArgumentNullException.ThrowIfNull(recipe);
    var image = upright.Copy();
    foreach (var op in recipe.Ops.Where(op => op.Changes))
    {
      var next = op switch
      {
        CropOp crop => Crop(image, crop),
        RotateOp rotate => Rotate(image, rotate),
        ExposureOp exposure => Expose(image, exposure.Ev),
        _ => throw new InvalidOperationException("Unknown edit step."),
      };
      image.Dispose();
      image = next;
    }

    return image;
  }

  /// <summary>
  /// The picture as 8 bits a band, as a JPEG and a preview hold it: the light of a deeper picture is scaled down (16-bit
  /// and linear light alike), never cut at the top of the 8-bit range.
  /// </summary>
  internal static Image EightBit(Image image)
  {
    ArgumentNullException.ThrowIfNull(image);
    if (image.Format == Enums.BandFormat.Uchar)
    {
      return image.Copy();
    }

    using var scaled = image.Interpretation switch
    {
      Enums.Interpretation.Rgb16 or Enums.Interpretation.Scrgb => image.Colourspace(Enums.Interpretation.Srgb),
      Enums.Interpretation.Grey16 => image.Colourspace(Enums.Interpretation.Bw),
      _ => image.Copy(),
    };
    return scaled.Format switch
    {
      Enums.BandFormat.Uchar => scaled.Copy(),
      Enums.BandFormat.Ushort => scaled.Cast(Enums.BandFormat.Uchar, shift: true),
      _ => scaled.Cast(Enums.BandFormat.Uchar),
    };
  }

  private static Image Crop(Image image, CropOp crop)
  {
    var left = Math.Clamp((int)Math.Round(crop.X * image.Width), 0, image.Width - 1);
    var top = Math.Clamp((int)Math.Round(crop.Y * image.Height), 0, image.Height - 1);
    var width = Math.Clamp((int)Math.Round(crop.Width * image.Width), 1, image.Width - left);
    var height = Math.Clamp((int)Math.Round(crop.Height * image.Height), 1, image.Height - top);
    return image.ExtractArea(left, top, width, height);
  }

  private static Image Rotate(Image image, RotateOp rotate)
  {
    var turned = rotate.QuarterTurns switch
    {
      1 => image.Rot(Enums.Angle.D90),
      2 => image.Rot(Enums.Angle.D180),
      3 => image.Rot(Enums.Angle.D270),
      _ => image.Copy(),
    };
    if (rotate.Degrees == 0)
    {
      return turned;
    }

    using (turned)
    {
      // libvips turns anticlockwise for a positive angle; a positive straighten angle is clockwise.
      using var bicubic = Interpolate.NewFromName("bicubic");
      using var straightened = turned.Rotate(-rotate.Degrees, interpolate: bicubic, background: Paper(turned));
      if (!rotate.Inscribed)
      {
        return straightened.Copy();
      }

      var share = EditRecipe.InscribedShare(turned.Width, turned.Height, rotate.Degrees);
      var width = Math.Clamp((int)Math.Floor(turned.Width * share), 1, straightened.Width);
      var height = Math.Clamp((int)Math.Floor(turned.Height * share), 1, straightened.Height);
      return straightened.ExtractArea((straightened.Width - width) / 2, (straightened.Height - height) / 2, width, height);
    }
  }

  /// <summary>
  /// What fills the corners of a straightened picture that keeps its whole frame: white paper. White is the top of the
  /// range in RGB and grey (65535 in 16 bits, 1 in linear light), no ink in CMYK; a picture with alpha has clear corners.
  /// </summary>
  private static double[] Paper(Image image)
  {
    var alpha = image.HasAlpha();
    var colourBands = alpha ? image.Bands - 1 : image.Bands;
    var white = image.Interpretation switch
    {
      Enums.Interpretation.Cmyk => 0d,
      Enums.Interpretation.Scrgb => 1d,
      _ => image.Format == Enums.BandFormat.Ushort ? 65535d : 255d,
    };
    return Enumerable.Repeat(white, colourBands).Concat(alpha ? new[] { 0d } : Array.Empty<double>()).ToArray();
  }

  private static Image Expose(Image image, double ev)
  {
    var wide = image.Format == Enums.BandFormat.Ushort || image.Interpretation is Enums.Interpretation.Rgb16 or Enums.Interpretation.Grey16;
    var alpha = image.HasAlpha();
    // Pixels in a profile other than sRGB are changed to sRGB first, and are sRGB from here on.
    using var srgb = image.Contains("icc-profile-data") ? image.IccTransform("srgb", embedded: true) : image.Copy();
    using var linear = srgb.Colourspace(Enums.Interpretation.Scrgb);
    var factors = Enumerable.Repeat(Math.Pow(2, ev), linear.Bands - (alpha ? 1 : 0)).Concat(alpha ? new[] { 1d } : Array.Empty<double>()).ToArray();
    using var lit = linear * factors;
    return lit.Colourspace(wide ? Enums.Interpretation.Rgb16 : Enums.Interpretation.Srgb);
  }

  private EditedPicture RenderNow(EditSource source, EditRecipe recipe, CancellationToken cancellationToken)
  {
    using var lease = Lease(source);
    var isVideo = CaptureProfiles.FormatOf(source.Format).Kind == CaptureProfiles.VideoKind;
    var picture = isVideo
        ? RenderVideo(source, recipe, cancellationToken)
        : Read(source, previewEdge: null, cancellationToken, (upright, decodedFrom) =>
        {
          using var withMetadata = WithMetadata(decodedFrom, upright);
          using var edited = Apply(withMetadata, recipe);
          using var reframed = Reframed(edited);
          return Encode(reframed, source.Format, cancellationToken);
        });
    if (!lease.SourceMetadataStillMatches())
    {
      throw new DerivativeException("source_changed", DisplayRenditionService.SourceChangedMessage);
    }

    return picture;
  }

  private static EditedPicture RenderVideo(EditSource source, EditRecipe recipe, CancellationToken cancellationToken)
  {
    var ffmpegPath = VideoDerivativeRenderer.ResolveFfmpeg()
        ?? throw new DerivativeException("decode_failure", "ffmpeg is required to edit videos.");
    var (format, extension, contentType) = VideoDerivativeRenderer.OutputFormatOf(source.Format);
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-video-edit-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    var outputPath = Path.Combine(tempDir, $"out.{extension}");
    try
    {
      VideoDerivativeRenderer.RenderToFile(ffmpegPath, source.Path, outputPath, format, recipe, source.QuarterTurns, source.Width, source.Height, cancellationToken);
      var bytes = File.ReadAllBytes(outputPath);
      var (width, height) = VideoDimensionsAfter(source.Width, source.Height, source.QuarterTurns, recipe);
      return new EditedPicture(bytes, width, height, format, extension, contentType);
    }
    finally
    {
      try
      {
        if (Directory.Exists(tempDir))
        {
          Directory.Delete(tempDir, recursive: true);
        }
      }
      catch (IOException)
      {
      }
    }
  }

  private static (int Width, int Height) VideoDimensionsAfter(int? sourceWidth, int? sourceHeight, int sourceQuarterTurns, EditRecipe recipe)
  {
    double w = sourceWidth is > 0 ? sourceWidth.Value : 1;
    double h = sourceHeight is > 0 ? sourceHeight.Value : 1;
    if (sourceQuarterTurns % 2 != 0)
    {
      (w, h) = (h, w);
    }

    foreach (var op in recipe.Ops)
    {
      switch (op)
      {
        case RotateOp rotate:
          if (rotate.QuarterTurns % 2 != 0)
          {
            (w, h) = (h, w);
          }

          if (rotate.Degrees != 0 && rotate.Inscribed)
          {
            var share = EditRecipe.InscribedShare(w, h, rotate.Degrees);
            w = Math.Max(1, Math.Floor(w * share));
            h = Math.Max(1, Math.Floor(h * share));
          }
          else if (rotate.Degrees != 0)
          {
            var radians = Math.Abs(rotate.Degrees) * Math.PI / 180d;
            var c = Math.Cos(radians);
            var s = Math.Sin(radians);
            (w, h) = (w * c + h * s, w * s + h * c);
          }

          break;
        case CropOp crop:
          w = Math.Max(1, Math.Round(w * crop.Width));
          h = Math.Max(1, Math.Round(h * crop.Height));
          break;
      }
    }

    return (Math.Max(1, (int)Math.Round(w)), Math.Max(1, (int)Math.Round(h)));
  }

  /// <summary>
  /// The original in the orientation the viewer shows it in, and the image the metadata is read from. A decoded still
  /// the decoder already turned upright is not turned again. With <paramref name="previewEdge"/> the file is decoded at
  /// about that size (shrink-on-load), for a preview.
  /// </summary>
  private T Read<T>(EditSource source, int? previewEdge, CancellationToken cancellationToken, Func<Image, Image, T> use)
  {
    try
    {
      return decoder.Decode(
          new MediaDecodeRequest(source.Path, source.Format, new MediaDecodeSettings(RawPreviewMinimumLongEdge: 4096), source.RevisionId, source.Width, source.Height),
          decoded =>
          {
            if (!decoded.Success)
            {
              Console.Error.WriteLine($"Edit of '{source.RevisionId}' could not decode the file: {decoded.Message}");
              throw new DerivativeException(decoded.WarningType ?? "decode_failure", DecodeFailure);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var path = decoded.StillImagePath ?? source.Path;
            using var raw = previewEdge is { } edge
                ? LibvipsRuntime.OpenShrunk(path, edge, Enums.FailOn.Error)
                : LibvipsRuntime.Open(path, Enums.Access.Random, Enums.FailOn.Error, revalidate: true);
            var orientation = decoded.OrientationApplied ? null : source.Orientation;
            using var oriented = ThumbnailArtifactFiles.ApplyOrientation(raw, orientation);
            using var upright = source.QuarterTurns switch
            {
              1 => oriented.Rot(Enums.Angle.D90),
              2 => oriented.Rot(Enums.Angle.D180),
              3 => oriented.Rot(Enums.Angle.D270),
              _ => oriented.Copy(),
            };
            cancellationToken.ThrowIfCancellationRequested();
            using var kept = decoded.StillImagePath is null || decoded.StillImagePath == source.Path ? null : OpenOriginal(source.Path);
            return use(upright, kept ?? raw);
          },
          cancellationToken);
    }
    catch (Exception ex) when (ex is VipsException)
    {
      cancellationToken.ThrowIfCancellationRequested();
      Console.Error.WriteLine($"Edit of '{source.RevisionId}' failed: {ex.Message}");
      throw new DerivativeException("decode_failure", DecodeFailure);
    }
  }

  /// <summary>Work in libvips that stops when the request leaves: a stopped evaluation is a cancellation, not a failure.</summary>
  private static T Stoppable<T>(Func<T> work, CancellationToken cancellationToken)
  {
    try
    {
      return work();
    }
    catch (VipsException)
    {
      cancellationToken.ThrowIfCancellationRequested();
      throw;
    }
  }

  /// <summary>The header of the original itself, which holds the metadata a decoded stand-in may not; null when libvips cannot open it.</summary>
  private static Image? OpenOriginal(string path)
  {
    try
    {
      return LibvipsRuntime.Open(path, Enums.Access.Sequential);
    }
    catch (VipsException)
    {
      return null;
    }
  }

  /// <summary>
  /// Why a file holds more than the one picture an edit keeps: an animated GIF, PNG or WebP, or a TIFF of several pages;
  /// null for a single picture. Only the formats that can hold more are read, and only their headers.
  /// </summary>
  private static string? SeveralPictures(string path, string format)
  {
    var normalized = MediaFormatCatalog.NormalizeExtension(format);
    if (normalized is not ("gif" or "png" or "apng" or "webp" or "tif" or "tiff"))
    {
      return null;
    }

    if (normalized is "png" or "apng" && HasAnimationChunk(path))
    {
      return AnimatedNotEditable;
    }

    try
    {
      using var header = LibvipsRuntime.Open(path, Enums.Access.Sequential);
      if (header.Contains("n-pages") && header.Get("n-pages") is int pages && pages > 1)
      {
        return normalized is "tif" or "tiff" ? PagesNotEditable : AnimatedNotEditable;
      }
    }
    catch (VipsException)
    {
      // A file libvips cannot open fails as a decode failure when the edit reads it.
    }

    return null;
  }

  /// <summary>Whether a PNG says it is animated: an acTL chunk before its first image data.</summary>
  private static bool HasAnimationChunk(string path)
  {
    try
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
      Span<byte> head = stackalloc byte[8];
      if (stream.Read(head) != 8 || !head.SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
      {
        return false;
      }

      for (var chunk = 0; chunk < 64; chunk++)
      {
        if (stream.Read(head) != 8)
        {
          return false;
        }

        var type = Encoding.ASCII.GetString(head[4..]);
        if (type == "acTL")
        {
          return true;
        }

        if (type is "IDAT" or "IEND")
        {
          return false;
        }

        stream.Seek(BinaryPrimitives.ReadUInt32BigEndian(head) + 4L, SeekOrigin.Current);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }

    return false;
  }

  private static SourceFileLease Lease(EditSource source)
  {
    try
    {
      return SourceFileLease.Acquire(source.Path);
    }
    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
    {
      throw new DerivativeException(ShownStates.OriginalMissing, "The original file is missing.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
    {
      Console.Error.WriteLine($"Edit of '{source.RevisionId}' could not read the file: {ex.Message}");
      throw new DerivativeException("source_busy", "The original cannot be read now.");
    }
  }

  /// <summary>The profile, EXIF, IPTC and XMP of the original go with the edit.</summary>
  private static Image WithMetadata(Image from, Image to) => to.Mutate(image =>
  {
    foreach (var field in MetadataFields)
    {
      if (from.Contains(field) && !to.Contains(field))
      {
        image.Set(GValue.BlobType, field, from.Get(field));
      }
    }
  });

  /// <summary>
  /// The metadata of the original, except what described the original's own frame: the turn is in the pixels now, so the
  /// orientation is upright (in EXIF and XMP); the sizes XMP gives are the edit's; and the EXIF preview of the original's
  /// pixels (IFD1) goes, as it would show what the edit cut or turned. Everything else, GPS and dates too, stays.
  /// </summary>
  private static Image Reframed(Image image) => image.Mutate(mutable =>
  {
    mutable.Set(GValue.GIntType, "orientation", 1);
    foreach (var field in image.GetFields())
    {
      if (field == "jpeg-thumbnail-data" || field.StartsWith("exif-ifd1-", StringComparison.Ordinal))
      {
        mutable.Remove(field);
      }
    }

    if (image.Contains("xmp-data") && image.Get("xmp-data") is byte[] xmp)
    {
      mutable.Set(GValue.BlobType, "xmp-data", XmpFrame.Reframe(xmp, image.Width, image.Height));
    }
  });

  private static EditedPicture Encode(Image image, string sourceFormat, CancellationToken cancellationToken)
  {
    var normalized = MediaFormatCatalog.NormalizeExtension(sourceFormat);
    return normalized is "png" or "apng" or "gif" ? EncodePng(image, cancellationToken) : EncodeJpeg(image, Enums.ForeignKeep.All, cancellationToken);
  }

  private static EditedPicture EncodeJpeg(Image image, Enums.ForeignKeep keep, CancellationToken cancellationToken)
  {
    using var eight = EightBit(image);
    using var flat = eight.HasAlpha() ? eight.Flatten(background: new[] { 255d, 255d, 255d }) : eight.Copy();
    flat.SetProgress(progress: null, cancellationToken);
    var bytes = flat.JpegsaveBuffer(q: JpegQuality, interlace: false, keep: keep);
    cancellationToken.ThrowIfCancellationRequested();
    return new EditedPicture(bytes, flat.Width, flat.Height, ThumbnailTiers.JpegFormat, "jpg", "image/jpeg");
  }

  private static EditedPicture EncodePng(Image image, CancellationToken cancellationToken)
  {
    using var copy = image.Copy();
    copy.SetProgress(progress: null, cancellationToken);
    var bytes = copy.PngsaveBuffer(compression: 6, keep: Enums.ForeignKeep.All);
    cancellationToken.ThrowIfCancellationRequested();
    return new EditedPicture(bytes, copy.Width, copy.Height, "png", "png", "image/png");
  }

  /// <summary>The original, upright, as 8-bit sRGB of at most <see cref="PreviewMaxEdge"/> pixels; kept for the next preview of the same photo.</summary>
  private Image PreviewSource(EditSource source, CancellationToken cancellationToken)
  {
    lock (previewSync)
    {
      var index = previewSources.FindIndex(entry => entry.Key == source.Key);
      if (index >= 0)
      {
        var entry = previewSources[index];
        previewSources.RemoveAt(index);
        previewSources.Add(entry);
        return Image.NewFromMemory(entry.Pixels, entry.Width, entry.Height, entry.Bands, entry.Format);
      }
    }

    using var lease = Lease(source);
    var made = Read(source, PreviewMaxEdge, cancellationToken, (upright, _) =>
    {
      var scale = Math.Min(1d, PreviewMaxEdge / (double)Math.Max(upright.Width, upright.Height));
      using var sized = scale < 1 ? upright.Resize(scale, kernel: Enums.Kernel.Lanczos3) : upright.Copy();
      using var shown = sized.Contains("icc-profile-data") ? sized.IccTransform("srgb", embedded: true) : sized.Interpretation is Enums.Interpretation.Srgb or Enums.Interpretation.Bw or Enums.Interpretation.Rgb16 or Enums.Interpretation.Grey16 ? sized.Copy() : sized.Colourspace(Enums.Interpretation.Srgb);
      using var eight = EightBit(shown);
      using var plain = eight.Mutate(mutable => mutable.Remove("icc-profile-data"));
      plain.SetProgress(progress: null, cancellationToken);
      var pixels = plain.WriteToMemory<byte>();
      cancellationToken.ThrowIfCancellationRequested();
      return (Pixels: pixels, plain.Width, plain.Height, plain.Bands, plain.Format);
    });
    lock (previewSync)
    {
      previewSources.RemoveAll(entry => entry.Key == source.Key);
      previewSources.Add((source.Key, made.Pixels, made.Width, made.Height, made.Bands, made.Format));
      while (previewSources.Count > PreviewSources)
      {
        previewSources.RemoveAt(0);
      }
    }

    return Image.NewFromMemory(made.Pixels, made.Width, made.Height, made.Bands, made.Format);
  }

  /// <summary>The fields of an XMP packet that describe the frame of a picture: its orientation and its size.</summary>
  private static class XmpFrame
  {
    private static readonly Regex Orientation = Field("tiff:Orientation");
    private static readonly (Regex Pattern, bool Width)[] Sizes =
    {
      (Field("tiff:ImageWidth"), true), (Field("exif:PixelXDimension"), true),
      (Field("tiff:ImageLength"), false), (Field("exif:PixelYDimension"), false),
    };

    /// <summary>The packet with the picture upright and of its new size; any other part stays as it was.</summary>
    public static byte[] Reframe(byte[] xmp, int width, int height)
    {
      var text = Encoding.UTF8.GetString(xmp);
      var changed = Orientation.Replace(text, match => Set(match, "1"));
      foreach (var (pattern, isWidth) in Sizes)
      {
        var value = (isWidth ? width : height).ToString(CultureInfo.InvariantCulture);
        changed = pattern.Replace(changed, match => Set(match, value));
      }

      return changed == text ? xmp : Encoding.UTF8.GetBytes(changed);
    }

    private static string Set(Match match, string value) => $"{match.Groups["before"].Value}{value}{match.Groups["after"].Value}";

    /// <summary>A field written as an attribute (<c>name="6"</c>) or as an element (<c>&lt;name&gt;6&lt;/name&gt;</c>).</summary>
    private static Regex Field(string name)
    {
      var escaped = Regex.Escape(name);
      return new Regex(
          $"""(?<before>{escaped}\s*=\s*["'])\s*\d+\s*(?<after>["'])|(?<before><{escaped}>)\s*\d+\s*(?<after></{escaped}>)""",
          RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }
  }
}
