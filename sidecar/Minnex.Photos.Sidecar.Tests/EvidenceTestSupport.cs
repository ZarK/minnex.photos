using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// Stores evidence documents for tests without running the metadata tools: a document is built with
/// the evidence builder from exiftool output shaped like <c>-a -G1</c> (and optionally ffprobe
/// output and XMP sidecar files), and stored in its own write transaction.
/// </summary>
internal static class EvidenceTestSupport
{
  public const string ExtractionJobId = "job_evidence_extraction";
  public const string ExtractedAt = "2026-01-01T00:00:02.000Z";

  /// <summary>An XMP sidecar file of the media file, next to it, with its exiftool output.</summary>
  public sealed record XmpSidecar(string FileName, IReadOnlyDictionary<string, object> Exiftool, SidecarForm Form = SidecarForm.FullFilename);

  /// <summary>Stores the evidence of a file's revision and returns its evidence version.</summary>
  public static int StoreEvidence(
          string databasePath,
          DiscoveredFileRow file,
          IReadOnlyDictionary<string, object>? exiftool,
          IReadOnlyList<XmpSidecar>? sidecars = null,
          string? ffprobeJson = null,
          string? created = null)
  {
    var folder = Path.GetDirectoryName(file.DiscoveredFilePath) ?? string.Empty;
    var captured = (sidecars ?? Array.Empty<XmpSidecar>())
            .Select(sidecar => new CapturedSidecar(
                    new DetectedSidecarCandidate(Path.Combine(folder, sidecar.FileName), MetadataSidecarDetector.XmpSidecarType, sidecar.Form),
                    "read",
                    MetadataEvidenceBuilder.ExiftoolTool,
                    Json(sidecar.Exiftool)))
            .ToArray();
    var tools = new Dictionary<string, string>(StringComparer.Ordinal);
    if (exiftool is not null || captured.Length > 0)
    {
      tools[MetadataEvidenceBuilder.ExiftoolTool] = "13.59-test";
    }

    if (ffprobeJson is not null)
    {
      tools[MetadataEvidenceBuilder.FfprobeTool] = "8.1.2-test";
    }

    var document = MetadataEvidenceBuilder.Build(
            file.DiscoveredFilePath,
            tools,
            exiftool is null ? null : Json(exiftool),
            ffprobeJson is null ? null : Parse(ffprobeJson),
            captured,
            created,
            Array.Empty<EvidenceNote>());
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var version = MetadataEvidenceStore.Upsert(
            command,
            file.RevisionId,
            ExtractionJobId,
            ExtractedAt,
            Encoding.UTF8.GetString(MetadataEvidenceBuilder.Serialize(document)));
    transaction.Commit();
    return version;
  }

  /// <summary>
  /// The candidates of a media file whose only evidence is <paramref name="exiftool"/>, mapped as
  /// resolve maps stored evidence. The file lies under a folder without a date.
  /// </summary>
  public static IReadOnlyList<RawMetadataFieldRow> MapExiftoolOutput(string relativePath, JsonElement exiftool)
  {
    var root = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "fixture-media");
    var mediaPath = Path.Combine(root, relativePath);
    var document = MetadataEvidenceBuilder.Build(
            mediaPath,
            new Dictionary<string, string>(StringComparer.Ordinal) { [MetadataEvidenceBuilder.ExiftoolTool] = "13.59-test" },
            exiftool,
            null,
            Array.Empty<CapturedSidecar>(),
            null,
            Array.Empty<EvidenceNote>());
    var file = new DiscoveredFileRow(
            "fixture-file",
            "fixture-job",
            null,
            "file_copy_fixture",
            "file_copy_revision_fixture",
            "minnex_item_fixture",
            "new",
            mediaPath,
            relativePath.Replace('\\', '/'),
            root,
            1,
            "2026-01-01T00:00:00.000Z",
            Path.GetExtension(mediaPath).TrimStart('.').ToLowerInvariant(),
            "2026-01-01T00:00:00.000Z",
            mediaPath,
            FileCopyRevisions.Active,
            "file_copy_revision_fixture");
    return MetadataEvidenceMapper.Map(document, 1, file).Candidates;
  }

  private static JsonElement Json(IReadOnlyDictionary<string, object> tags) => Parse(JsonSerializer.Serialize(tags));

  private static JsonElement Parse(string text)
  {
    using var document = JsonDocument.Parse(text);
    return document.RootElement.Clone();
  }
}
