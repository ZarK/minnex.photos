using System.Diagnostics;
using System.Globalization;
using System.Text;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Renders non-destructive video edits (<see cref="EditRecipe"/>) via <c>ffmpeg</c> without modifying the original file.
/// When only whole quarter-turn rotations are applied, stream-copies with container rotation metadata (<c>-c copy</c>).
/// When straightening, cropping, or exposure adjustment is applied, transcodes with <c>transpose</c>/<c>rotate</c>/<c>crop</c>/<c>exposure</c> filters.
/// </summary>
internal static class VideoDerivativeRenderer
{
  private const double Tolerance = 1e-9;

  /// <summary>The container extension and format name used for rendered video derivatives.</summary>
  public static (string Format, string Extension, string ContentType) OutputFormatOf(string sourceFormat)
  {
    var normalized = MediaFormatCatalog.NormalizeExtension(sourceFormat);
    return normalized == "webm"
        ? ("webm", "webm", "video/webm")
        : ("mp4", "mp4", "video/mp4");
  }

  /// <summary>
  /// Whether the recipe (combined with the source's existing quarter turns) only applies whole 90-degree rotations,
  /// allowing lossless stream-copy with container display-matrix rotation metadata.
  /// </summary>
  public static bool IsQuarterTurnOnly(EditRecipe recipe, int sourceQuarterTurns = 0)
  {
    ArgumentNullException.ThrowIfNull(recipe);
    foreach (var op in recipe.Ops)
    {
      switch (op)
      {
        case CropOp crop when crop.Changes:
        case ExposureOp exposure when exposure.Changes:
          return false;
        case RotateOp rotate when Math.Abs(rotate.Degrees) > Tolerance:
          return false;
      }
    }

    return true;
  }

  /// <summary>
  /// Maps clockwise quarter turns (0..3) to ffmpeg's <c>-display_rotation:v:0</c> value (counter-clockwise degrees).
  /// </summary>
  public static int DisplayRotationDegrees(int quarterTurns) => (((quarterTurns % 4) + 4) % 4) switch
  {
    1 => -90,
    2 => 180,
    3 => 90,
    _ => 0,
  };

  /// <summary>
  /// Builds the ffmpeg <c>-vf</c> filter chain for a recipe applied to a video with optional source quarter turns.
  /// Returns an empty string when no pixel filter is needed.
  /// </summary>
  public static string BuildFilterChain(EditRecipe recipe, int sourceQuarterTurns = 0, int? sourceWidth = null, int? sourceHeight = null)
  {
    ArgumentNullException.ThrowIfNull(recipe);
    var filters = new List<string>();
    var currentWidth = sourceWidth;
    var currentHeight = sourceHeight;

    var normalizedSourceTurns = ((sourceQuarterTurns % 4) + 4) % 4;
    AppendQuarterTurns(filters, normalizedSourceTurns, ref currentWidth, ref currentHeight);

    foreach (var op in recipe.Ops)
    {
      if (!op.Changes)
      {
        continue;
      }

      switch (op)
      {
        case RotateOp rotate:
          AppendQuarterTurns(filters, rotate.QuarterTurns, ref currentWidth, ref currentHeight);
          if (Math.Abs(rotate.Degrees) > Tolerance)
          {
            var radians = rotate.Degrees * Math.PI / 180d;
            var radText = radians.ToString("0.######", CultureInfo.InvariantCulture);
            var fill = rotate.Inscribed ? "black" : "white";
            filters.Add($"rotate={radText}:fillcolor={fill}:ow=rotw({radText}):oh=roth({radText})");
            if (rotate.Inscribed && currentWidth is > 0 && currentHeight is > 0)
            {
              var share = EditRecipe.InscribedShare(currentWidth.Value, currentHeight.Value, rotate.Degrees);
              var cropW = EvenAtLeastTwo(Math.Floor(currentWidth.Value * share));
              var cropH = EvenAtLeastTwo(Math.Floor(currentHeight.Value * share));
              filters.Add($"crop={cropW.ToString(CultureInfo.InvariantCulture)}:{cropH.ToString(CultureInfo.InvariantCulture)}:(iw-{cropW.ToString(CultureInfo.InvariantCulture)})/2:(ih-{cropH.ToString(CultureInfo.InvariantCulture)})/2");
              currentWidth = cropW;
              currentHeight = cropH;
            }
            else if (rotate.Inscribed)
            {
              // Fallback when source dimensions are not known ahead of time: keep a centered crop matching the input size.
              var share = EditRecipe.InscribedShare(16, 9, rotate.Degrees);
              var shareText = share.ToString("0.######", CultureInfo.InvariantCulture);
              filters.Add($"crop=max(2\\,trunc(iw*{shareText}/2)*2):max(2\\,trunc(ih*{shareText}/2)*2):(iw-out_w)/2:(ih-out_h)/2");
            }
          }

          break;
        case CropOp crop:
          var x = crop.X.ToString("0.######", CultureInfo.InvariantCulture);
          var y = crop.Y.ToString("0.######", CultureInfo.InvariantCulture);
          var w = crop.Width.ToString("0.######", CultureInfo.InvariantCulture);
          var h = crop.Height.ToString("0.######", CultureInfo.InvariantCulture);
          filters.Add($"crop=max(2\\,trunc(iw*{w}/2)*2):max(2\\,trunc(ih*{h}/2)*2):trunc(iw*{x}/2)*2:trunc(ih*{y}/2)*2");
          if (currentWidth is > 0 && currentHeight is > 0)
          {
            currentWidth = EvenAtLeastTwo(Math.Round(currentWidth.Value * crop.Width));
            currentHeight = EvenAtLeastTwo(Math.Round(currentHeight.Value * crop.Height));
          }

          break;
        case ExposureOp exposure:
          var evText = Math.Clamp(exposure.Ev, -EditRecipe.MaxExposure, EditRecipe.MaxExposure).ToString("0.######", CultureInfo.InvariantCulture);
          filters.Add($"exposure=exposure={evText}");
          break;
      }
    }

    return string.Join(',', filters);
  }

  /// <summary>
  /// Builds the full ffmpeg argument list for rendering <paramref name="recipe"/> from <paramref name="inputPath"/>
  /// into <paramref name="outputPath"/> without touching the input file.
  /// </summary>
  public static IReadOnlyList<string> BuildArgs(
      string inputPath,
      string outputPath,
      string outputFormat,
      EditRecipe recipe,
      int sourceQuarterTurns = 0,
      int? sourceWidth = null,
      int? sourceHeight = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
    ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
    ArgumentNullException.ThrowIfNull(recipe);

    var isWebm = string.Equals(MediaFormatCatalog.NormalizeExtension(outputFormat), "webm", StringComparison.Ordinal);
    var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };

    if (IsQuarterTurnOnly(recipe, sourceQuarterTurns))
    {
      var totalTurns = ((sourceQuarterTurns + recipe.Ops.OfType<RotateOp>().Sum(r => r.QuarterTurns)) % 4 + 4) % 4;
      var displayRotation = DisplayRotationDegrees(totalTurns);
      if (displayRotation != 0)
      {
        args.Add("-display_rotation:v:0");
        args.Add(displayRotation.ToString(CultureInfo.InvariantCulture));
      }

      args.Add("-i");
      args.Add(inputPath);
      args.Add("-c");
      args.Add("copy");
      if (!isWebm)
      {
        args.Add("-movflags");
        args.Add("+faststart");
      }

      args.Add(outputPath);
      return args;
    }

    var filterChain = BuildFilterChain(recipe, sourceQuarterTurns, sourceWidth, sourceHeight);
    args.Add("-i");
    args.Add(inputPath);
    if (!string.IsNullOrEmpty(filterChain))
    {
      args.Add("-vf");
      args.Add(filterChain);
    }

    if (isWebm)
    {
      args.Add("-c:v");
      args.Add("libvpx-vp9");
      args.Add("-crf");
      args.Add("30");
      args.Add("-b:v");
      args.Add("0");
    }
    else
    {
      // Built-in LGPL-safe MPEG-4 encoder ensures edits work on LGPL-only ffmpeg builds.
      args.Add("-c:v");
      args.Add("mpeg4");
      args.Add("-q:v");
      args.Add("3");
      args.Add("-pix_fmt");
      args.Add("yuv420p");
      args.Add("-movflags");
      args.Add("+faststart");
    }

    args.Add("-c:a");
    args.Add("copy");
    args.Add(outputPath);
    return args;
  }

  /// <summary>Executes ffmpeg with the constructed arguments to write the edited video derivative.</summary>
  public static void RenderToFile(
      string ffmpegPath,
      string inputPath,
      string outputPath,
      string outputFormat,
      EditRecipe recipe,
      int sourceQuarterTurns,
      int? sourceWidth,
      int? sourceHeight,
      CancellationToken cancellationToken)
  {
    var args = BuildArgs(inputPath, outputPath, outputFormat, recipe, sourceQuarterTurns, sourceWidth, sourceHeight);
    RunFfmpeg(ffmpegPath, args, cancellationToken, "The video edit could not be rendered.");
  }

  /// <summary>Extracts a single upright JPEG frame from a video for previews or posters.</summary>
  public static void ExtractFrameToFile(string ffmpegPath, string inputPath, string outputJpegPath, CancellationToken cancellationToken)
  {
    var args = new[]
    {
      "-hide_banner", "-loglevel", "error", "-y",
      "-i", inputPath,
      "-frames:v", "1",
      "-q:v", "2",
      outputJpegPath,
    };
    RunFfmpeg(ffmpegPath, args, cancellationToken, DerivativeEditor.DecodeFailure);
  }

  /// <summary>Resolves an <c>ffmpeg</c> executable from environment override or PATH; returns null when unavailable.</summary>
  public static string? ResolveFfmpeg()
  {
    var configured = Environment.GetEnvironmentVariable("MINNEX_DECODE_FFMPEG_PATH")
        ?? Environment.GetEnvironmentVariable("MINNEX_FINGERPRINT_FFMPEG_PATH");
    if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
    {
      return configured;
    }

    var fileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
    var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
    foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      var candidate = Path.Combine(dir, fileName);
      if (File.Exists(candidate))
      {
        return candidate;
      }
    }

    return null;
  }

  private static void AppendQuarterTurns(List<string> filters, int quarterTurns, ref int? width, ref int? height)
  {
    switch (((quarterTurns % 4) + 4) % 4)
    {
      case 1:
        filters.Add("transpose=1");
        (width, height) = (height, width);
        break;
      case 2:
        filters.Add("transpose=2");
        filters.Add("transpose=2");
        break;
      case 3:
        filters.Add("transpose=2");
        (width, height) = (height, width);
        break;
    }
  }

  private static int EvenAtLeastTwo(double value) => Math.Max(2, ((int)value / 2) * 2);

  private static void RunFfmpeg(string ffmpegPath, IReadOnlyList<string> args, CancellationToken cancellationToken, string failureMessage)
  {
    var startInfo = new ProcessStartInfo(ffmpegPath)
    {
      UseShellExecute = false,
      RedirectStandardError = true,
      RedirectStandardOutput = true,
      CreateNoWindow = true,
    };
    foreach (var arg in args)
    {
      startInfo.ArgumentList.Add(arg);
    }

    using var process = Process.Start(startInfo)
        ?? throw new DerivativeException("decode_failure", failureMessage);
    using var registration = cancellationToken.Register(() =>
    {
      try
      {
        if (!process.HasExited)
        {
          process.Kill(entireProcessTree: true);
        }
      }
      catch (InvalidOperationException)
      {
      }
    });

    var stderr = new StringBuilder();
    process.ErrorDataReceived += (_, e) =>
    {
      if (e.Data is not null)
      {
        stderr.AppendLine(e.Data);
      }
    };
    process.BeginErrorReadLine();
    process.WaitForExit();
    cancellationToken.ThrowIfCancellationRequested();

    if (process.ExitCode != 0)
    {
      Console.Error.WriteLine($"ffmpeg failed ({process.ExitCode}): {stderr}");
      throw new DerivativeException("decode_failure", failureMessage);
    }
  }
}
