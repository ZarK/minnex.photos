using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What particular cameras write in unusual places, as data per make or model family plus a few
/// rules: which software strings are a camera's own firmware or operating system, which maker
/// tags record an HDR-merged capture, and when a six-digit number at the start of a file name is
/// the time the camera took the photo. <c>classify_capture</c> and the capture-time resolution
/// read it. Every change here raises <see cref="Version"/>, and the items it can change are
/// derived again (<see cref="CameraQuirkVersions"/>).
/// </summary>
public static class CameraQuirks
{
  /// <summary>Changes whenever the tables or rules here change what they decide.</summary>
  public const int Version = 1;

  // ------------------------------------------------------------ camera software

  /// <summary>
  /// Software strings that a camera family writes itself, tested on the whole string after the
  /// general firmware pattern: a make pattern, an optional model pattern and the software.
  /// </summary>
  public static readonly IReadOnlyList<(Regex Make, Regex? Model, Regex Software)> CameraSoftware = new (Regex, Regex?, Regex)[]
  {
    // Firmware versions: "FS1.04.01.00.00" (Fusion), "H19.03.02.00.00".
    (Ci("gopro"), null, Ci(@"^[a-z]{1,4}\d+(\.\d+){2,}$")),
    // Firmware versions: "270:71:274:52:0:3:1:20:0.0.0", "2.6.5R/8727".
    (Ci("hasselblad"), null, Ci(@"^\d[\d.:]*[a-z]?(/\d+)?$")),
    // Firmware versions: "A2v055e".
    (Ci("minolta"), null, Ci(@"^[a-z0-9]{1,4}v\d{2,}[a-z]?$")),
    // The digital back's own software.
    (Ci("^leaf"), null, Ci("^Camera Library$")),
    // The operating system of the phone or tablet: "Version 15.1 (Build 19B74)".
    (Ci("^apple"), null, Ci(@"^Version \d+(\.\d+)* \(Build \w+\)$")),
    // A Mac's own camera writes the Mac's operating system.
    (Ci("^apple"), Ci("^(macbook|imac|mac ?(pro|mini|studio))"), Ci(@"^(Mac OS X|macOS)\b")),
  };

  /// <summary>
  /// Conversion tools that write their name into every file they convert or resize. Their name
  /// gives no origin.
  /// </summary>
  public static readonly Regex Converters = Ci(@"^(ImageMagick|GraphicsMagick|libvips|vips|HandBrake)\b");

  // "@(#)" marks a version string for the Unix what command: "@(#)ImageMagick 4.2.4 99/06/01".
  private static readonly Regex WhatMarker = new(@"^@\(#\)\s*", RegexOptions.CultureInvariant | RegexOptions.Compiled);

  /// <summary>The software value without a leading <c>@(#)</c> marker, trimmed.</summary>
  public static string CleanSoftware(string software)
  {
    ArgumentNullException.ThrowIfNull(software);
    return WhatMarker.Replace(software.Trim(), string.Empty);
  }

  /// <summary>
  /// True when the software is the camera's own firmware or operating system, never an app that
  /// changed the file: the general firmware pattern or a camera family's own software string
  /// (<see cref="CameraSoftware"/>).
  /// </summary>
  public static bool IsCameraSoftware(string software, string? make, string? model)
  {
    ArgumentNullException.ThrowIfNull(software);
    if (CaptureProfileTables.Firmware.IsMatch(software))
    {
      return true;
    }

    foreach (var (makePattern, modelPattern, softwarePattern) in CameraSoftware)
    {
      if (make is not null && makePattern.IsMatch(make)
          && (modelPattern is null || (model is not null && modelPattern.IsMatch(model)))
          && softwarePattern.IsMatch(software))
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>True when the software is a conversion tool (<see cref="Converters"/>).</summary>
  public static bool IsConverter(string software) => Converters.IsMatch(software);

  // ------------------------------------------------------------ HDR capture

  /// <summary>
  /// Maker tags that record an HDR-merged capture, in exiftool's numeric form: the tag and a test
  /// of its numbers. A number that is 0 means Off in each of them. Sony writes a second number
  /// that is 0 on the uncorrected frame it keeps next to the merged one.
  /// </summary>
  public static readonly IReadOnlyList<(string Tag, Func<double[], bool> Merged)> HdrCaptureTags = new (string, Func<double[], bool>)[]
  {
    ("Canon:HDR", numbers => numbers[0] != 0),
    ("Nikon:HDR", numbers => numbers[0] != 0),
    ("Panasonic:HDR", numbers => numbers[0] != 0),
    ("Pentax:HDR", numbers => numbers[0] != 0),
    ("Sony:HDR", numbers => numbers.Length >= 2 && numbers[0] != 0 && numbers[1] != 0),
  };

  /// <summary>
  /// True when a maker tag of <see cref="HdrCaptureTags"/> records an HDR-merged capture. The
  /// value is a number or numbers separated by spaces; any other text records nothing.
  /// </summary>
  public static bool HdrCaptureTagMerged(string tag, JsonElement value)
  {
    ArgumentNullException.ThrowIfNull(tag);
    double[] numbers;
    if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
    {
      numbers = new[] { number };
    }
    else if (value.ValueKind == JsonValueKind.String && Numbers(value.GetString()) is { } parsed)
    {
      numbers = parsed;
    }
    else
    {
      return false;
    }

    foreach (var (name, merged) in HdrCaptureTags)
    {
      if (name == tag)
      {
        return merged(numbers);
      }
    }

    return false;
  }

  /// <summary>
  /// Keys whose presence marks an HDR gain map or an HDR rendition: the picture can be shown with
  /// extended range on an HDR screen. This is not an HDR capture mode.
  /// </summary>
  public static bool IsHdrDisplayKey(string key) =>
      key.StartsWith("XMP-HDRGainMap:", StringComparison.Ordinal)
      || key.StartsWith("XMP-hdrgm:", StringComparison.Ordinal)
      || key.StartsWith("XMP-hdr:", StringComparison.Ordinal);

  /// <summary>An auxiliary image type (Apple) that is an HDR gain map.</summary>
  public static bool IsHdrGainMapAuxiliary(string auxiliaryTypes) => auxiliaryTypes.Contains("hdrgainmap", StringComparison.OrdinalIgnoreCase);

  // ------------------------------------------------------------ file-name times

  /// <summary>
  /// The fewest files in one folder whose names start with a six-digit number, every one of them
  /// readable as a time of day, that make a series of times.
  /// </summary>
  public const int NameTimeSeriesMinimum = 3;

  /// <summary>The fewest files of one camera whose leading number equals their camera time that prove the camera writes it.</summary>
  public const int NameTimeProofMinimum = 2;

  /// <summary>
  /// The share of a camera's files with a camera time and a leading number whose number equals
  /// that time, at or above which the camera is proven to write its capture time there.
  /// </summary>
  public const double NameTimeProofShare = 0.9;

  /// <summary>How far a leading number may be from the camera time and still equal it.</summary>
  public static readonly TimeSpan NameTimeTolerance = TimeSpan.FromSeconds(1);

  /// <summary>The key of a camera, make and model: trimmed and in lower case; null without a model.</summary>
  public static string? CameraKey(string? make, string? model)
  {
    if (string.IsNullOrWhiteSpace(model))
    {
      return null;
    }

    return string.Create(CultureInfo.InvariantCulture, $"{make?.Trim().ToLowerInvariant()}|{model.Trim().ToLowerInvariant()}");
  }

  /// <summary>
  /// The camera key of mapped candidates: for make and model, the candidate with the highest
  /// confidence (the first on a tie).
  /// </summary>
  public static string? CameraKey(IEnumerable<RawMetadataFieldRow> candidates)
  {
    ArgumentNullException.ThrowIfNull(candidates);
    RawMetadataFieldRow? make = null;
    RawMetadataFieldRow? model = null;
    foreach (var candidate in candidates)
    {
      if (string.IsNullOrWhiteSpace(candidate.NormalizedValue))
      {
        continue;
      }

      if (candidate.NormalizedName == "camera_make" && (make is null || candidate.ConfidenceHint > make.ConfidenceHint))
      {
        make = candidate;
      }
      else if (candidate.NormalizedName == "camera_model" && (model is null || candidate.ConfidenceHint > model.ConfidenceHint))
      {
        model = candidate;
      }
    }

    return CameraKey(make?.NormalizedValue, model?.NormalizedValue);
  }

  /// <summary>True when the leading number equals the camera's time of day within <see cref="NameTimeTolerance"/>, also across midnight.</summary>
  public static bool NameTimeAgrees(TimeSpan cameraTimeOfDay, TimeSpan nameTime)
  {
    var apart = Math.Abs((cameraTimeOfDay - nameTime).Ticks) % TimeSpan.TicksPerDay;
    return Math.Min(apart, TimeSpan.TicksPerDay - apart) <= NameTimeTolerance.Ticks;
  }

  /// <summary>
  /// True when a camera's files prove it writes its capture time as the leading number: at least
  /// <see cref="NameTimeProofMinimum"/> of them agree, and they are at least
  /// <see cref="NameTimeProofShare"/> of the camera's files with a camera time and a leading number.
  /// </summary>
  public static bool NameTimeProven(long agreeing, long compared) =>
      agreeing >= NameTimeProofMinimum && agreeing >= NameTimeProofShare * compared;

  private static double[]? Numbers(string? text)
  {
    var words = (text ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (words.Length == 0)
    {
      return null;
    }

    var numbers = new double[words.Length];
    for (var index = 0; index < words.Length; index++)
    {
      if (!double.TryParse(words[index], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[index]))
      {
        return null;
      }
    }

    return numbers;
  }

  private static Regex Ci(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
