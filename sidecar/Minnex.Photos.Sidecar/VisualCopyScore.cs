using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The weights of the six visual copy quality factors.</summary>
public sealed record VisualCopyWeights(double Format, double Pixel, double Size, double Source, double Filename, double Folder)
{
  private static readonly string[] SettingKeys =
  {
    IntentSettings.FormatWeight,
    IntentSettings.PixelWeight,
    IntentSettings.SizeWeight,
    IntentSettings.SourceWeight,
    IntentSettings.FilenameWeight,
    IntentSettings.FolderWeight,
  };

  public static VisualCopyWeights Default { get; } = new(0.30, 0.20, 0.15, 0.05, 0.05, 0.05);

  /// <summary>Reads the six weights from <c>library_settings</c>, defaulting unset keys from <see cref="IntentSettings"/>.</summary>
  public static VisualCopyWeights Read(SqliteConnection connection, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var stored = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "SELECT key, value FROM library_settings WHERE key IN (SELECT value FROM json_each($keys));";
      command.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(SettingKeys));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (!reader.IsDBNull(1))
        {
          stored[reader.GetString(0)] = reader.GetString(1);
        }
      }
    }

    return new VisualCopyWeights(
        ReadWeight(IntentSettings.FormatWeight, stored),
        ReadWeight(IntentSettings.PixelWeight, stored),
        ReadWeight(IntentSettings.SizeWeight, stored),
        ReadWeight(IntentSettings.SourceWeight, stored),
        ReadWeight(IntentSettings.FilenameWeight, stored),
        ReadWeight(IntentSettings.FolderWeight, stored));
  }

  private static double ReadWeight(string key, Dictionary<string, string> stored)
  {
    if (!stored.TryGetValue(key, out var raw))
    {
      return DefaultWeight(key);
    }

    JsonNode? node;
    try
    {
      node = JsonNode.Parse(raw);
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException($"Library setting '{key}' contains malformed JSON '{raw}'.", ex);
    }

    if (node is not JsonValue value || !TryGetFiniteNonNegativeDouble(value, out var weight))
    {
      throw new InvalidOperationException($"Library setting '{key}' has invalid value '{raw}'; expected a number of 0 or more.");
    }

    return weight;
  }

  private static double DefaultWeight(string key) =>
      IntentSettings.Find(key)?.Default is JsonValue value && TryGetFiniteNonNegativeDouble(value, out var weight)
          ? weight
          : throw new InvalidOperationException($"Library setting '{key}' has no numeric default.");

  private static bool TryGetFiniteNonNegativeDouble(JsonValue value, out double number)
  {
    if (value.TryGetValue<double>(out number) && double.IsFinite(number) && number >= 0)
    {
      return true;
    }

    if (value.TryGetValue<long>(out var whole) && whole >= 0)
    {
      number = whole;
      return true;
    }

    number = 0;
    return false;
  }
}

/// <summary>The value of each factor for one file copy, and the seven parts of the technical factor.</summary>
public sealed record VisualCopyFactors(
    double Format,
    double Pixel,
    double Size,
    double Source,
    double Filename,
    double Folder,
    IReadOnlyDictionary<string, double> FormatParts);

/// <summary>A file copy's score, with the factors and weights it came from.</summary>
public sealed record VisualCopyScoring(double Score, VisualCopyFactors Factors, VisualCopyWeights Weights);

/// <summary>Technical media evidence read from the mapped profile and large preview decode path of a file copy.</summary>
public sealed partial record VisualCopyEvidence(
    int? BitsPerSample,
    bool Lossless,
    bool ColorProfile,
    double ChromaShare,
    bool AlphaOrHdr,
    bool DecodedFromFile)
{
  private static readonly HashSet<string> LosslessNames = new(StringComparer.OrdinalIgnoreCase)
  {
    "Uncompressed",
    "LZW",
    "Deflate",
    "Adobe Deflate",
    "PackBits",
    "Deflate/Inflate",
  };

  private static readonly HashSet<string> LosslessTiffCodes = new(StringComparer.Ordinal)
  {
    "1",
    "5",
    "8",
    "32773",
    "32946",
  };

  /// <summary>
  /// Reads and maps the technical media profile for each copy's active revision from stored evidence,
  /// paired with the copy's large preview decode path.
  /// </summary>
  internal static IReadOnlyDictionary<string, VisualCopyEvidence> Read(
      SqliteConnection connection,
      IReadOnlyCollection<FusionCopy> copies,
      SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(copies);
    var result = new Dictionary<string, VisualCopyEvidence>(StringComparer.Ordinal);
    if (copies.Count == 0)
    {
      return result;
    }

    var revisionIds = copies
        .Where(copy => !string.IsNullOrEmpty(copy.RevisionId))
        .Select(copy => copy.RevisionId!)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    var stored = revisionIds.Length > 0
        ? MetadataEvidenceStore.ReadMany(connection, revisionIds, transaction)
        : new Dictionary<string, StoredEvidence>(StringComparer.Ordinal);

    foreach (var copy in copies)
    {
      var decoded = !string.IsNullOrEmpty(copy.LargeDecodePath)
          && !string.Equals(copy.LargeDecodePath, "raw-preview", StringComparison.Ordinal);
      if (copy.RevisionId is not null && stored.TryGetValue(copy.RevisionId, out var evidence))
      {
        var profile = MetadataEvidenceMapper.TechnicalProfile(
            evidence.Document,
            copy.RelativePath,
            copy.FileFormat,
            copy.Size);
        result[copy.FileCopyId] = FromProfile(profile, decoded);
      }
      else
      {
        result[copy.FileCopyId] = new VisualCopyEvidence(null, false, false, 1d, false, decoded);
      }
    }

    return result;
  }

  /// <summary>Builds <see cref="VisualCopyEvidence"/> from mapped technical profile rows and preview decode status.</summary>
  public static VisualCopyEvidence FromProfile(IReadOnlyList<TechnicalMediaProfileEvidenceWrite> profile, bool decodedFromFile)
  {
    ArgumentNullException.ThrowIfNull(profile);
    int? bitsPerSample = null;
    string? pixelFormat = null;
    string? videoCodecProfile = null;
    string? chromaSubsampling = null;
    var lossless = false;
    var colorProfile = false;
    var alphaOrHdr = false;

    foreach (var row in profile)
    {
      var value = row.PropertyValue?.Trim();
      switch (row.PropertyName)
      {
        case "bits_per_sample":
          if (bitsPerSample is null && value is { Length: > 0 }
              && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var bits)
              && double.IsFinite(bits) && bits > 0)
          {
            bitsPerSample = (int)Math.Round(bits);
          }

          break;
        case "pixel_format":
          if (pixelFormat is null && value is { Length: > 0 })
          {
            pixelFormat = value;
          }

          break;
        case "video_codec_profile":
          if (videoCodecProfile is null && value is { Length: > 0 })
          {
            videoCodecProfile = value;
          }

          break;
        case "compression_method":
          if (!lossless && IsLosslessCompression(row.Source, value ?? row.RawValue?.Trim()))
          {
            lossless = true;
          }

          break;
        case "icc_profile_present":
          if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
          {
            colorProfile = true;
          }

          break;
        case "color_space":
          if (value is { Length: > 0 })
          {
            colorProfile = true;
          }

          break;
        case "chroma_subsampling":
          if (chromaSubsampling is null && value is { Length: > 0 })
          {
            chromaSubsampling = value;
          }

          break;
        case "has_alpha":
          if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
          {
            alphaOrHdr = true;
          }

          break;
        case "hdr_indicator":
          if (value is { Length: > 0 })
          {
            alphaOrHdr = true;
          }

          break;
      }
    }

    bitsPerSample ??= VideoBitDepth(pixelFormat, videoCodecProfile);
    var chromaShare = ParseChromaShare(chromaSubsampling, pixelFormat, videoCodecProfile);
    return new VisualCopyEvidence(bitsPerSample, lossless, colorProfile, chromaShare, alphaOrHdr, decodedFromFile);
  }

  private static bool IsLosslessCompression(string? source, string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      return false;
    }

    if (LosslessNames.Contains(value))
    {
      return true;
    }

    // exiftool -n writes numeric enum values for PNG and TIFF compression tags.
    if (string.Equals(source, "PNG:Compression", StringComparison.Ordinal) && value == "0")
    {
      return true;
    }

    return string.Equals(source, "IFD0:Compression", StringComparison.Ordinal) && LosslessTiffCodes.Contains(value);
  }

  private static int? VideoBitDepth(string? pixelFormat, string? videoCodecProfile)
  {
    if (pixelFormat is { Length: > 0 })
    {
      if (pixelFormat.Contains("p10", StringComparison.OrdinalIgnoreCase))
      {
        return 10;
      }

      if (pixelFormat.Contains("p12", StringComparison.OrdinalIgnoreCase))
      {
        return 12;
      }

      return 8;
    }

    if (videoCodecProfile is { Length: > 0 })
    {
      if (BitDepth10().IsMatch(videoCodecProfile))
      {
        return 10;
      }

      if (BitDepth12().IsMatch(videoCodecProfile))
      {
        return 12;
      }

      return 8;
    }

    return null;
  }

  private static double ParseChromaShare(string? chromaSubsampling, string? pixelFormat, string? videoCodecProfile)
  {
    if (chromaSubsampling is { Length: > 0 })
    {
      var match = ParenthesizedSubsampling().Match(chromaSubsampling);
      if (!match.Success)
      {
        match = BareSubsampling().Match(chromaSubsampling);
      }

      if (match.Success
          && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
          && int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
          && h > 0 && v > 0)
      {
        return Math.Clamp(1d / (h * v), 0d, 1d);
      }
    }

    if (pixelFormat is { Length: > 0 })
    {
      if (pixelFormat.Contains("420", StringComparison.Ordinal))
      {
        return 0.25d;
      }

      if (pixelFormat.Contains("422", StringComparison.Ordinal))
      {
        return 0.5d;
      }

      if (pixelFormat.Contains("444", StringComparison.Ordinal))
      {
        return 1d;
      }
    }

    if (videoCodecProfile is { Length: > 0 })
    {
      if (videoCodecProfile.Contains("4:2:0", StringComparison.Ordinal))
      {
        return 0.25d;
      }

      if (videoCodecProfile.Contains("4:2:2", StringComparison.Ordinal))
      {
        return 0.5d;
      }

      if (videoCodecProfile.Contains("4:4:4", StringComparison.Ordinal))
      {
        return 1d;
      }
    }

    return 1d;
  }

  [GeneratedRegex(@"\(\s*(\d+)\s+(\d+)\s*\)", RegexOptions.CultureInvariant)]
  private static partial Regex ParenthesizedSubsampling();

  [GeneratedRegex(@"^\s*(\d+)\s+(\d+)\s*$", RegexOptions.CultureInvariant)]
  private static partial Regex BareSubsampling();

  [GeneratedRegex(@"(?<!\d)10(?!\d)", RegexOptions.CultureInvariant)]
  private static partial Regex BitDepth10();

  [GeneratedRegex(@"(?<!\d)12(?!\d)", RegexOptions.CultureInvariant)]
  private static partial Regex BitDepth12();
}

/// <summary>Computes the weighted visual quality score and stored breakdown for the file copies of one minnex item.</summary>
public static partial class VisualCopyScore
{
  private static readonly HashSet<string> DemotedFolders = new(StringComparer.OrdinalIgnoreCase)
  {
    "backup",
    "temp",
    "trash",
  };

  /// <summary>The scoring of each scored file copy of one minnex item, keyed by file copy id.</summary>
  public static IReadOnlyDictionary<string, VisualCopyScoring> Of(IReadOnlyList<FileCopyValues> copies, VisualCopyWeights weights)
  {
    ArgumentNullException.ThrowIfNull(copies);
    ArgumentNullException.ThrowIfNull(weights);

    var scored = copies.Where(copy => copy.CanShow && copy.Role != FileCopyRole.RawSource).ToArray();
    var results = new Dictionary<string, VisualCopyScoring>(scored.Length, StringComparer.Ordinal);
    if (scored.Length == 0)
    {
      return results;
    }

    var maxArea = 0d;
    var maxBitDepth = 0;
    var maxCompressionByFormat = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    var copyAreas = new double[scored.Length];
    var copyCompression = new double[scored.Length];

    for (var i = 0; i < scored.Length; i++)
    {
      var copy = scored[i];
      var area = copy.Width > 0 && copy.Height > 0 ? (double)copy.Width * copy.Height : 0d;
      copyAreas[i] = area;
      if (area > maxArea)
      {
        maxArea = area;
      }

      if (copy.Evidence?.BitsPerSample is > 0 and var bits && bits > maxBitDepth)
      {
        maxBitDepth = bits;
      }

      var q = copy.Size > 0
          ? copy.Size / Math.Max(1d, area) / (copy.Evidence?.BitsPerSample is > 0 and var depth ? depth : 8)
          : 0d;
      copyCompression[i] = q;
      var formatKey = copy.Format ?? string.Empty;
      if (!maxCompressionByFormat.TryGetValue(formatKey, out var currentMax) || q > currentMax)
      {
        maxCompressionByFormat[formatKey] = q;
      }
    }

    var weightSum = weights.Format + weights.Pixel + weights.Size + weights.Source + weights.Filename + weights.Folder;
    for (var i = 0; i < scored.Length; i++)
    {
      var copy = scored[i];
      var rawPart = copy.IsRaw ? 1d : 0d;
      var bitDepthPart = maxBitDepth > 0 && copy.Evidence?.BitsPerSample is > 0 and var bits ? (double)bits / maxBitDepth : 0d;
      var losslessPart = copy.Evidence?.Lossless == true ? 1d : 0d;
      var colorProfilePart = copy.Evidence?.ColorProfile == true ? 1d : 0d;
      var chromaPart = copy.Evidence is { } ev ? Math.Clamp(ev.ChromaShare, 0d, 1d) : 1d;
      var alphaHdrPart = copy.Evidence?.AlphaOrHdr == true ? 1d : 0d;
      var decodePart = copy.Evidence?.DecodedFromFile == true ? 1d : 0d;

      var formatParts = new Dictionary<string, double>(7, StringComparer.Ordinal)
      {
        ["raw"] = rawPart,
        ["bitDepth"] = bitDepthPart,
        ["lossless"] = losslessPart,
        ["colorProfile"] = colorProfilePart,
        ["chroma"] = chromaPart,
        ["alphaHdr"] = alphaHdrPart,
        ["decode"] = decodePart,
      };
      var formatFactor = (rawPart + bitDepthPart + losslessPart + colorProfilePart + chromaPart + alphaHdrPart + decodePart) / 7d;
      var pixelFactor = maxArea > 0 ? copyAreas[i] / maxArea : 0d;
      var formatKey = copy.Format ?? string.Empty;
      var maxQ = maxCompressionByFormat[formatKey];
      var sizeFactor = maxQ > 0 ? copyCompression[i] / maxQ : 0d;
      var sourceFactor = copy.IsRaw ? 1d : 0d;
      var filenameFactor = FilenameSignal(copy.EvidencePath);
      var folderFactor = FolderSignal(copy.EvidencePath);

      var factors = new VisualCopyFactors(formatFactor, pixelFactor, sizeFactor, sourceFactor, filenameFactor, folderFactor, formatParts);
      var score = weightSum > 0 && double.IsFinite(weightSum)
          ? ((weights.Format * formatFactor)
              + (weights.Pixel * pixelFactor)
              + (weights.Size * sizeFactor)
              + (weights.Source * sourceFactor)
              + (weights.Filename * filenameFactor)
              + (weights.Folder * folderFactor)) / weightSum
          : 0d;
      results[copy.FileCopyId] = new VisualCopyScoring(score, factors, weights);
    }

    return results;
  }

  /// <summary>The breakdown as stored in <c>file_copies.duplicate_score_breakdown</c>.</summary>
  public static string Breakdown(VisualCopyScoring scoring)
  {
    ArgumentNullException.ThrowIfNull(scoring);
    var f = scoring.Factors;
    var w = scoring.Weights;
    return JsonSerializer.Serialize(new
    {
      format = new { weight = w.Format, value = f.Format, parts = f.FormatParts },
      pixel = new { weight = w.Pixel, value = f.Pixel },
      size = new { weight = w.Size, value = f.Size },
      source = new { weight = w.Source, value = f.Source },
      filename = new { weight = w.Filename, value = f.Filename },
      folder = new { weight = w.Folder, value = f.Folder },
    });
  }

  private static double FilenameSignal(string? evidencePath)
  {
    if (string.IsNullOrWhiteSpace(evidencePath))
    {
      return 1d;
    }

    var normalized = evidencePath.Replace('\\', '/');
    var slash = normalized.LastIndexOf('/');
    var fileName = slash >= 0 ? normalized[(slash + 1)..] : normalized;
    var stem = MinnexItemFileName.Stem(fileName);
    if (stem.Length == 0)
    {
      return 1d;
    }

    if (CopyWord().IsMatch(stem)
        || NumberedSuffix().IsMatch(stem)
        || stem.Contains("-edited", StringComparison.OrdinalIgnoreCase))
    {
      return 0d;
    }

    return 1d;
  }

  private static double FolderSignal(string? evidencePath)
  {
    if (string.IsNullOrWhiteSpace(evidencePath))
    {
      return 1d;
    }

    var segments = evidencePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
    // Every segment before the file name is a folder segment.
    for (var i = 0; i < segments.Length - 1; i++)
    {
      if (DemotedFolders.Contains(segments[i]))
      {
        return 0d;
      }
    }

    return 1d;
  }

  [GeneratedRegex(@"\bcopy\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex CopyWord();

  [GeneratedRegex(@"^.*\S\s*\(\d+\)$", RegexOptions.CultureInvariant)]
  private static partial Regex NumberedSuffix();
}
