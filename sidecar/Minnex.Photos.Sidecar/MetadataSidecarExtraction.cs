using System.Text;
using System.Text.Json;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One detected sidecar file as captured: its status (<c>read</c>, <c>detected</c> or
/// <c>warning</c>) and, when read, the reader and the reader's output (XMP: the exiftool object;
/// Takeout: the parsed JSON; Apple XML plist: the key and value pairs).
/// </summary>
public sealed record CapturedSidecar(
        DetectedSidecarCandidate Candidate,
        string Status,
        string? Reader,
        JsonElement? Payload);

/// <summary>
/// The sidecar files of one media file in detection order, the notes that the stored payloads
/// cannot show again (unreadable files, signature mismatches, binary plists) and the error that
/// fails the item, if any.
/// </summary>
public sealed record SidecarCaptureOutcome(
        IReadOnlyList<CapturedSidecar> Sidecars,
        IReadOnlyList<RawMetadataWarningWrite> Notes,
        string? FatalError = null)
{
  public static SidecarCaptureOutcome Empty { get; } = new(
          Array.Empty<CapturedSidecar>(),
          Array.Empty<RawMetadataWarningWrite>());
}

/// <summary>
/// Detects and reads companion sidecars for one media file. XMP sidecars
/// route through the same exiftool adapter as embedded metadata; Takeout JSON
/// and Apple plist/AAE payloads parse natively. Malformed declared-sidecar
/// payloads fail the item, while unrecognized adjacent files and unsupported
/// binary plists only warn. The evidence document stores what
/// <see cref="Capture"/> read, and the evidence mapping turns it into candidates.
/// </summary>
public sealed class MetadataSidecarExtractor
{
  private const string DetectorName = "sidecar_detector";
  private readonly MetadataSidecarDetector detector;

  public MetadataSidecarExtractor(MetadataSidecarDetector? detector = null)
  {
    this.detector = detector ?? new MetadataSidecarDetector();
  }

  /// <summary>Detects the sidecar files of a media file and reads each one.</summary>
  public SidecarCaptureOutcome Capture(
          string mediaFilePath,
          IImageMetadataToolAdapter xmpAdapter,
          CancellationToken cancellationToken)
  {
    var candidates = detector.Detect(mediaFilePath);
    if (candidates.Count == 0)
    {
      return SidecarCaptureOutcome.Empty;
    }

    var sidecars = new List<CapturedSidecar>(candidates.Count);
    var notes = new List<RawMetadataWarningWrite>();
    foreach (var candidate in candidates)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var error = candidate.SidecarType switch
      {
        MetadataSidecarDetector.XmpSidecarType => CaptureXmp(candidate, xmpAdapter, sidecars, cancellationToken),
        MetadataSidecarDetector.VideoThmSidecarType => CaptureVideoThm(candidate, xmpAdapter, sidecars, notes, cancellationToken),
        MetadataSidecarDetector.TakeoutJsonSidecarType => CaptureTakeoutJson(candidate, sidecars, notes),
        MetadataSidecarDetector.TakeoutOriginalJsonSidecarType => CaptureTakeoutOriginalJson(candidate, sidecars, notes),
        MetadataSidecarDetector.LifelogMetaSidecarType => Detected(candidate, sidecars),
        MetadataSidecarDetector.OsxPhotosSidecarType => CaptureOsxPhotos(candidate, sidecars, notes),
        _ => CaptureApplePlist(candidate, sidecars, notes),
      };
      if (error is not null)
      {
        return new SidecarCaptureOutcome(sidecars, notes, error);
      }
    }

    return new SidecarCaptureOutcome(sidecars, notes);
  }

  /// <summary>A sidecar whose presence is the evidence: kept as detected, not read.</summary>
  private static string? Detected(DetectedSidecarCandidate candidate, List<CapturedSidecar> sidecars)
  {
    sidecars.Add(new CapturedSidecar(candidate, "detected", null, null));
    return null;
  }

  private static string? CaptureXmp(
          DetectedSidecarCandidate candidate,
          IImageMetadataToolAdapter xmpAdapter,
          List<CapturedSidecar> sidecars,
          CancellationToken cancellationToken)
  {
    var result = xmpAdapter.ExtractBatch(new[] { candidate.SidecarPath }, cancellationToken).FirstOrDefault();
    if (result is null || result.Outcome != MetadataToolInvocationOutcome.Success || result.Output is null)
    {
      return $"XMP sidecar '{candidate.SidecarPath}' could not be parsed: {result?.ErrorMessage ?? "no tool output"}";
    }

    if (result.Output.Value.ValueKind == JsonValueKind.Object
            && ExiftoolKeys.TryGetPrimary(result.Output.Value, "ExifTool:Error", out var embeddedError)
            && embeddedError.ValueKind == JsonValueKind.String)
    {
      return $"XMP sidecar '{candidate.SidecarPath}' could not be parsed: {embeddedError.GetString()}";
    }

    sidecars.Add(new CapturedSidecar(candidate, "read", MetadataEvidenceBuilder.ExiftoolTool, result.Output.Value));
    return null;
  }

  /// <summary>
  /// Reads a companion video <c>.thm</c> JPEG thumbnail through ExifTool to supply camera/date/exposure metadata.
  /// Corrupt or unreadable <c>.thm</c> files record a warning without failing the companion video.
  /// </summary>
  private static string? CaptureVideoThm(
          DetectedSidecarCandidate candidate,
          IImageMetadataToolAdapter xmpAdapter,
          List<CapturedSidecar> sidecars,
          List<RawMetadataWarningWrite> notes,
          CancellationToken cancellationToken)
  {
    var result = xmpAdapter.ExtractBatch(new[] { candidate.SidecarPath }, cancellationToken).FirstOrDefault();
    if (result is null || result.Outcome != MetadataToolInvocationOutcome.Success || result.Output is null)
    {
      notes.Add(SidecarNote(candidate, "sidecar_unreadable", $"THM sidecar '{candidate.SidecarPath}' could not be parsed: {result?.ErrorMessage ?? "no tool output"}"));
      sidecars.Add(new CapturedSidecar(candidate, "warning", null, null));
      return null;
    }

    if (result.Output.Value.ValueKind == JsonValueKind.Object
            && ExiftoolKeys.TryGetPrimary(result.Output.Value, "ExifTool:Error", out var embeddedError)
            && embeddedError.ValueKind == JsonValueKind.String)
    {
      notes.Add(SidecarNote(candidate, "sidecar_unreadable", $"THM sidecar '{candidate.SidecarPath}' could not be parsed: {embeddedError.GetString()}"));
      sidecars.Add(new CapturedSidecar(candidate, "warning", null, null));
      return null;
    }

    sidecars.Add(new CapturedSidecar(candidate, "read", MetadataEvidenceBuilder.ExiftoolTool, result.Output.Value));
    return null;
  }

  private static string? CaptureTakeoutJson(
          DetectedSidecarCandidate candidate,
          List<CapturedSidecar> sidecars,
          List<RawMetadataWarningWrite> notes)
  {
    var (document, error) = ReadJsonSidecar(candidate, sidecars, notes, unreadableStatus: "detected", failOnMalformedSupplemental: true);
    if (document is null)
    {
      return error;
    }

    using (document)
    {
      if (ExiftoolListing(document.RootElement) is { } listing)
      {
        // An ExifTool listing is no Google Takeout file and no reason for a warning; it is read for what the photo and the other files lack.
        sidecars.Add(new CapturedSidecar(candidate with { SidecarType = MetadataSidecarDetector.ExiftoolJsonSidecarType }, "read", ExiftoolJsonReader, listing.Clone()));
        return null;
      }

      if (!MetadataSidecarDetector.HasTakeoutSignature(document.RootElement))
      {
        notes.Add(SidecarNote(candidate, "sidecar_signature_mismatch", $"Adjacent JSON file '{candidate.SidecarPath}' lacks a Google Takeout schema signature and contributes no fields."));
        sidecars.Add(new CapturedSidecar(candidate, "warning", null, null));
        return null;
      }

      sidecars.Add(new CapturedSidecar(candidate, "read", TakeoutJsonParser.AdapterName, document.RootElement.Clone()));
      return null;
    }
  }

  /// <summary>
  /// Checks the Google Takeout JSON of an <c>-edited</c> file's original name. With the Takeout schema signature it is
  /// kept as <c>detected</c> with no payload so it records the derivation fact without contributing candidates or person
  /// names; otherwise it records a warning.
  /// </summary>
  private static string? CaptureTakeoutOriginalJson(
          DetectedSidecarCandidate candidate,
          List<CapturedSidecar> sidecars,
          List<RawMetadataWarningWrite> notes)
  {
    var (document, error) = ReadJsonSidecar(candidate, sidecars, notes, unreadableStatus: "warning", failOnMalformedSupplemental: false);
    if (document is null)
    {
      return error;
    }

    using (document)
    {
      if (!MetadataSidecarDetector.HasTakeoutSignature(document.RootElement))
      {
        notes.Add(SidecarNote(candidate, "sidecar_signature_mismatch", $"Adjacent JSON file '{candidate.SidecarPath}' lacks a Google Takeout schema signature and contributes no fields."));
        sidecars.Add(new CapturedSidecar(candidate, "warning", null, null));
        return null;
      }

      sidecars.Add(new CapturedSidecar(candidate, "detected", null, null));
      return null;
    }
  }

  private static (JsonDocument? Document, string? FatalError) ReadJsonSidecar(
          DetectedSidecarCandidate candidate,
          List<CapturedSidecar> sidecars,
          List<RawMetadataWarningWrite> notes,
          string unreadableStatus,
          bool failOnMalformedSupplemental)
  {
    string content;
    try
    {
      content = File.ReadAllText(candidate.SidecarPath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      notes.Add(SidecarNote(candidate, "sidecar_unreadable", $"Sidecar '{candidate.SidecarPath}' could not be read: {ex.Message}"));
      sidecars.Add(new CapturedSidecar(candidate, unreadableStatus, null, null));
      return (null, null);
    }

    try
    {
      return (JsonDocument.Parse(content), null);
    }
    catch (JsonException ex)
    {
      if (failOnMalformedSupplemental && candidate.Form == SidecarForm.Supplemental)
      {
        // The supplemental-metadata naming is Takeout-specific, so a payload
        // that fails to parse is a malformed declared sidecar.
        return (null, $"Takeout sidecar '{candidate.SidecarPath}' is not valid JSON: {ex.Message}");
      }

      notes.Add(SidecarNote(candidate, "sidecar_signature_mismatch", $"Adjacent JSON file '{candidate.SidecarPath}' is not parseable and is not treated as a Takeout sidecar: {ex.Message}"));
      sidecars.Add(new CapturedSidecar(candidate, "warning", null, null));
      return (null, null);
    }
  }

  /// <summary>The reader of an ExifTool listing that a file holds (<c>exiftool -json</c> output kept beside the photo).</summary>
  public const string ExiftoolJsonReader = "exiftool_json";

  /// <summary>The one object of an ExifTool listing: a list whose first item is an object that names its <c>SourceFile</c>.</summary>
  private static JsonElement? ExiftoolListing(JsonElement root) =>
          root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1
          && root[0].ValueKind == JsonValueKind.Object && root[0].TryGetProperty("SourceFile", out _) ? root[0] : null;

  /// <summary>
  /// An osxphotos file is kept whole as the evidence of the photo. One that cannot be read, or that names no osxphotos
  /// schema, is a warning and the photo imports without it.
  /// </summary>
  private static string? CaptureOsxPhotos(
          DetectedSidecarCandidate candidate,
          List<CapturedSidecar> sidecars,
          List<RawMetadataWarningWrite> notes)
  {
    string content;
    try
    {
      content = File.ReadAllText(candidate.SidecarPath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      notes.Add(SidecarNote(candidate, "sidecar_unreadable", $"Sidecar '{candidate.SidecarPath}' could not be read: {ex.Message}"));
      sidecars.Add(new CapturedSidecar(candidate, "detected", null, null));
      return null;
    }

    JsonDocument document;
    try
    {
      document = JsonDocument.Parse(content);
    }
    catch (JsonException ex)
    {
      notes.Add(SidecarNote(candidate, "sidecar_unreadable", $"The osxphotos file '{candidate.SidecarPath}' is not valid JSON and contributes no fields: {ex.Message}"));
      sidecars.Add(new CapturedSidecar(candidate, "warning", null, null));
      return null;
    }

    using (document)
    {
      if (!OsxPhotosJson.HasSignature(document.RootElement))
      {
        notes.Add(SidecarNote(candidate, "sidecar_signature_mismatch", $"The file '{candidate.SidecarPath}' names no osxphotos schema and contributes no fields."));
        sidecars.Add(new CapturedSidecar(candidate, "warning", null, null));
        return null;
      }

      // The evidence holds no path of the exporter's computer: the record is kept without them.
      using var kept = JsonDocument.Parse(OsxPhotosJson.Kept(document.RootElement).ToJsonString());
      sidecars.Add(new CapturedSidecar(candidate, "read", OsxPhotosJson.AdapterName, kept.RootElement.Clone()));
      return null;
    }
  }

  private static string? CaptureApplePlist(
          DetectedSidecarCandidate candidate,
          List<CapturedSidecar> sidecars,
          List<RawMetadataWarningWrite> notes)
  {
    byte[] content;
    try
    {
      content = File.ReadAllBytes(candidate.SidecarPath);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      notes.Add(SidecarNote(candidate, "sidecar_unreadable", $"Sidecar '{candidate.SidecarPath}' could not be read: {ex.Message}"));
      sidecars.Add(new CapturedSidecar(candidate, "detected", null, null));
      return null;
    }

    if (ApplePlistParser.IsBinaryPlist(content))
    {
      notes.Add(SidecarNote(candidate, "binary_plist_unsupported", $"Apple sidecar '{candidate.SidecarPath}' uses the binary plist format, which is detected but not parsed."));
      sidecars.Add(new CapturedSidecar(candidate, "detected", null, null));
      return null;
    }

    var read = ApplePlistParser.ReadEntries(candidate.SidecarPath, Encoding.UTF8.GetString(content));
    if (read.FatalError is not null)
    {
      return read.FatalError;
    }

    sidecars.Add(new CapturedSidecar(candidate, "read", ApplePlistParser.AdapterName, ApplePlistParser.ToPayload(read.Entries)));
    return null;
  }

  private static RawMetadataWarningWrite SidecarNote(DetectedSidecarCandidate candidate, string warningType, string message) =>
          new(
                  warningType,
                  "warning",
                  message,
                  candidate.SidecarType,
                  "sidecar",
                  DetectorName,
                  candidate.SidecarPath);
}
