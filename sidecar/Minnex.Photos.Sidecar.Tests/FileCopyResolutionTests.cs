using System.Text.Json;
using System.Text.RegularExpressions;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Resolve Metadata writes one resolution and one provenance document per revision of a file
/// copy, and the minnex item takes the values of its file copy's active revision.
/// </summary>
internal static class FileCopyResolutionTests
{
  public static void Run()
  {
    ResolvesEachFileCopyAndGivesItsMinnexItemTheValues();
    RerunsUpdateInPlaceAndRewriteProvenance();
    ResolvesSparseFilesAndBlocksMissingRawMetadata();
    RollsBackEveryWriteWhenProvenanceFails();
    CleansDisplayNamesAndUsesDeterministicFallbacks();
    WritesCameraSettings();
    CaptureDatePrecisionZoneAndNameFollowTheWinningSource();
    APendingRevisionLeavesTheMinnexItemValuesAlone();
    ACaptureDateRemovedByAnEditIsResolvedFromTheEarlierRevision();
    ReconstructsCandidatesForSingleAndMultiCopyProvenanceAndMigratesOldCaptureSourceSchema();
  }

  private static void ResolvesEachFileCopyAndGivesItsMinnexItemTheValues()
  {
    using var database = CreateDatabase();
    var first = AddFile(database, "job_materialize", "IMG_20230415_143022_HDR_4000x3000.jpg", "one");
    var second = AddFile(database, "job_materialize", "other.jpg", "two");
    EvidenceTestSupport.StoreEvidence(database.Path, first, Exiftool("Canon", "2024:01:02 03:04:05+00:00"));
    EvidenceTestSupport.StoreEvidence(database.Path, second, Exiftool("Other Camera", "2025:01:02 03:04:05+00:00"));

    var executor = new ResolveMetadataStageExecutor(database.Path, () => TestNow);
    var results = RunResolve(executor, database.Path, first);

    Require(results.Count == 1 && results[0].ItemId == ItemId(first), "Resolution should return one result for the claimed item.");
    var result = results[0].Result;
    Require(result.Success, "Resolution should resolve a file with raw metadata.");
    Require(result.MinnexItemId == first.MinnexItemId, "The result should hand the minnex item id to downstream items.");
    var outputFields = result.OutputFields!;
    Require(outputFields[PipelineReferenceStages.FileCopyResolutionField.Value] == first.FileCopyId, "The resolution field should carry the file copy id.");
    Require(outputFields[PipelineReferenceStages.MinnexItemValuesField.Value] == first.MinnexItemId, "The minnex item values field should carry the minnex item id.");
    Require(outputFields[PipelineReferenceStages.ResolutionProvenanceField.Value] == first.RevisionId, "The provenance field should carry the resolved revision.");
    Require(outputFields[PipelineReferenceStages.CapturedAtField.Value] == "2024-01-02T03:04:05+00:00", "Resolution should report the resolved capture time.");
    Require(outputFields[PipelineReferenceStages.CameraMakeField.Value] == "Canon", "Resolution should report the resolved camera make.");
    Require(outputFields.ContainsKey(PipelineReferenceStages.DimensionsField.Value) && outputFields.ContainsKey(PipelineReferenceStages.DisplayNameField.Value), "Resolution should report dimensions and display name when they have values.");
    Require(!outputFields.ContainsKey(PipelineReferenceStages.LatitudeField.Value) && !outputFields.ContainsKey(PipelineReferenceStages.LongitudeField.Value), "Absent GPS values must not be reported as produced fields.");
    Require(!outputFields.ContainsKey(PipelineReferenceStages.CameraModelField.Value), "An absent camera model must not be reported as a produced field.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_resolutions;") == 1, "Resolution must only resolve the requested file.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items;") == 2 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copies;") == 2, "Resolution must create no minnex items or file copies.");

    var item = $"FROM minnex_items WHERE id = '{first.MinnexItemId}'";
    Require(Scalar<string>(database.Path, $"SELECT camera_make {item};") == "Canon", "Resolution must not read candidates from another file.");
    Require(Scalar<string>(database.Path, $"SELECT captured_at_precision {item};") == "datetime", "Resolved timestamps should include precision.");
    Require(Scalar<string>(database.Path, $"SELECT captured_at_timezone {item};") == "UTC", "Resolved UTC timestamps should include a timezone.");
    Require(Scalar<int>(database.Path, $"SELECT width {item};") == 4000 && Scalar<int>(database.Path, $"SELECT height {item};") == 3000, "The minnex item should take the resolved dimensions.");
    Require(Math.Abs(Scalar<double>(database.Path, $"SELECT aspect_ratio {item};") - (4d / 3d)) < 0.000001, "The minnex item should derive its aspect ratio from the dimensions.");
    Require(Scalar<double>(database.Path, $"SELECT duration_seconds {item};") == 12.5d, "The minnex item should take the resolved duration.");
    Require(Scalar<int>(database.Path, $"SELECT orientation {item};") == 1, "The minnex item should take the resolved orientation.");
    Require(Scalar<string>(database.Path, $"SELECT mime_type {item};") == "image/jpeg", "The minnex item should take the resolved MIME type.");
    Require(Scalar<string>(database.Path, $"SELECT title {item};") == "Family picnic", "The minnex item should take the resolved title.");
    Require(Scalar<string>(database.Path, $"SELECT keywords {item};") == "[\"family\"]", "The minnex item should take the keyword JSON.");
    Require(Scalar<string>(database.Path, $"SELECT display_name {item};") == "2024-01-02_IMG_20230415_143022", "Display names should remove processing and dimension markers before date prefixing.");
    Require(Scalar<string>(database.Path, $"SELECT resolution_version FROM file_copy_resolutions WHERE revision_id = '{first.RevisionId}';") == FileCopyResolutionStore.ResolutionVersion, "The resolution should record its version.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM minnex_items WHERE id = '{second.MinnexItemId}' AND camera_make IS NULL;") == 1, "A minnex item whose file was not resolved keeps empty values.");

    var provenance = ReadProvenance(database.Path, first.RevisionId);
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_provenance;") == 1, "The revision should have one provenance document.");
    var expectedFields = new[] { "camera_make", "captured_at", "dimensions", "display_name", "duration_seconds", "height", "keywords", "media_type", "mime_type", "orientation", "title", "width" };
    Require(
            provenance.Document.Fields.Keys.SequenceEqual(expectedFields, StringComparer.Ordinal),
            $"The document should hold exactly the decisions with a value or a candidate; got {string.Join(", ", provenance.Document.Fields.Keys)}.");
    var coreFieldCount = MetadataResolutionEngine.LibraryFields.Count(field => !MetadataResolutionEngine.IsPassThroughField(field));
    Require(provenance.NullFieldCount == coreFieldCount - expectedFields.Length, "The empty field count should count the resolution-core fields without a value, and never a camera setting.");
    var cameraMake = provenance.Document.Fields["camera_make"];
    Require(cameraMake.Source == "IFD0:Make" && cameraMake.By == "rule:camera_make:exif:IFD0:Make" && cameraMake.Category == "exif", "Provenance should retain the selected source and the rule that chose it.");
    Require(provenance.EvidenceVersion == 1 && provenance.ResolveJobId == "job_materialize", "Provenance should record the evidence version it was resolved from and the resolving job.");
  }

  private static void RerunsUpdateInPlaceAndRewriteProvenance()
  {
    using var database = CreateDatabase();
    var file = AddFile(database, "job_rerun", "Trip-copy.jpg", "rerun");
    var now = TestNow;
    DateTimeOffset NextTime() => now = now.AddSeconds(1);
    EvidenceTestSupport.StoreEvidence(database.Path, file, Exiftool("Canon", "2024:01:02 03:04:05+00:00"));
    var executor = new ResolveMetadataStageExecutor(database.Path, NextTime);

    var first = RunResolve(executor, database.Path, file).Single().Result;
    var createdAt = Scalar<string>(database.Path, "SELECT created_at FROM minnex_items;");
    var firstUpdatedAt = Scalar<string>(database.Path, "SELECT updated_at FROM minnex_items;");

    EvidenceTestSupport.StoreEvidence(database.Path, file, Exiftool("Nikon", "2024:01:02 03:04:05+00:00"));
    var second = RunResolve(executor, database.Path, file).Single().Result;
    Require(first.Success && second.Success && second.MinnexItemId == first.MinnexItemId, "A rerun should keep the same minnex item.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_resolutions;") == 1 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items;") == 1, "A rerun must not duplicate rows.");
    Require(Scalar<string>(database.Path, "SELECT created_at FROM minnex_items;") == createdAt, "A rerun must keep the minnex item's creation time.");
    Require(Scalar<string>(database.Path, "SELECT updated_at FROM minnex_items;") != firstUpdatedAt, "A rerun should advance the minnex item's update time.");
    Require(Scalar<string>(database.Path, "SELECT camera_make FROM minnex_items;") == "Nikon", "A rerun should replace the values.");
    var provenance = ReadProvenance(database.Path, file.RevisionId);
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_provenance;") == 1, "A rerun should replace the provenance document without duplicates.");
    Require(provenance.Document.Fields["camera_make"].Value == "Nikon" && provenance.EvidenceVersion == 2, "A rerun should replace provenance content with the new evidence version.");
  }

  private static void ResolvesSparseFilesAndBlocksMissingRawMetadata()
  {
    using var database = CreateDatabase();
    var sparse = AddFile(database, "job_sparse", "._hidden.jpg", "sparse");
    var missing = AddFile(database, "job_sparse", "missing.jpg", "missing");
    EvidenceTestSupport.StoreEvidence(database.Path, sparse, new Dictionary<string, object>());
    var executor = new ResolveMetadataStageExecutor(database.Path, () => TestNow);

    var results = RunResolve(executor, database.Path, sparse, missing).ToDictionary(result => result.ItemId, result => result.Result);
    var sparseResult = results[ItemId(sparse)];
    var missingResult = results[ItemId(missing)];

    var item = $"FROM minnex_items WHERE id = '{sparse.MinnexItemId}'";
    Require(sparseResult.Success, "Sparse metadata should still resolve.");
    Require(Scalar<string>(database.Path, $"SELECT display_name {item};") == "hidden", "A capture date from the file's modified time must not become part of the display name.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) {item} AND latitude IS NULL AND longitude IS NULL AND camera_make IS NULL AND width IS NULL AND height IS NULL;") == 1, "Sparse files should keep nullable values.");
    Require(Scalar<string>(database.Path, $"SELECT captured_at {item};") == "2026-01-01T00:00:00Z", "Without an embedded or name date, the file's modified time should be the capture date.");
    Require(
            Scalar<string>(database.Path, $"SELECT captured_at_precision {item};") == "datetime" && Scalar<string>(database.Path, $"SELECT captured_at_timezone {item};") == "UTC",
            "A file time is a UTC moment.");
    Require(!missingResult.Success && missingResult.BlockedReason == "Missing raw metadata" && missingResult.ErrorMessage is null, "Missing raw metadata should block only the current item.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM file_copy_resolutions WHERE revision_id = '{missing.RevisionId}';") == 0, "Blocked items must not leave a partial resolution.");
  }

  private static void RollsBackEveryWriteWhenProvenanceFails()
  {
    using var database = CreateDatabase();
    var file = AddFile(database, "job_transaction", "transaction.jpg", "transaction");
    var resolution = new MetadataResolutionEngine(() => TestNow).Resolve(Array.Empty<RawMetadataFieldRow>(), Array.Empty<ResolutionRule>());
    Execute(database.Path, "CREATE TRIGGER fail_provenance BEFORE INSERT ON file_copy_provenance BEGIN SELECT RAISE(ABORT, 'Provenance write failed'); END;");
    var displayName = Scalar<string>(database.Path, "SELECT display_name FROM minnex_items;");

    RequireThrows<SqliteException>(
        () =>
        {
          using var connection = PipelineSqlite.OpenReadWrite(database.Path);
          using var transaction = connection.BeginTransaction(deferred: false);
          using var command = connection.CreateCommand();
          command.Transaction = transaction;
          FileCopyResolutionStore.Write(command, file, resolution, true, 1, "job_transaction", "2026-01-01T00:00:00.000Z");
          transaction.Commit();
        },
        "A failed provenance write should propagate.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_resolutions;") == 0, "A failed transaction must roll back the resolution.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_provenance;") == 0, "A failed transaction must not leave a provenance document.");
    Require(Scalar<string>(database.Path, "SELECT display_name FROM minnex_items;") == displayName, "A failed transaction must leave the minnex item's values.");
  }

  private static void CleansDisplayNamesAndUsesDeterministicFallbacks()
  {
    const string capturedAt = "2024-04-15T14:30:22Z";
    Require(DisplayNameGenerator.Generate("C:\\Photos\\Photo Apr 15, 2023 at 2.30 PM (1).jpg", capturedAt, "file_copy_12345678", true) == "2024-04-15_Photo Apr 15, 2023 at 2.30 PM", "Display names should remove copy markers.");
    Require(DisplayNameGenerator.Generate("C:\\Photos\\trip_final-copy_HDR_4000x3000.jpg", capturedAt, "file_copy_12345678", true) == "2024-04-15_trip", "Display names should remove edit, processing, and dimension markers.");
    var guidName = DisplayNameGenerator.Generate("C:\\Photos\\a1b2c3d4-e5f6-7890-abcd-ef1234567890.jpg", capturedAt, "file_copy_12345678", true);
    Require(guidName == "2024-04-15_143022", $"GUID-only names should use the capture-time fallback. Actual: {guidName}");
    Require(DisplayNameGenerator.Generate("C:\\Photos\\IMG.jpg", null, "file_copy_12345678abcdef", true) == "IMG_12345678", "Generic names without a capture time should use the file copy id after its prefix.");
    var dayName = DisplayNameGenerator.Generate("C:\\Photos\\000000110638.jpg", "2010-06-06T00:00:00", "file_copy_12345678", true, NameDatePrecision.Date);
    Require(dayName == "2010-06-06", $"A generic name with a capture day should use the day without an invented time. Actual: {dayName}");
    Require(DisplayNameGenerator.Generate("C:\\Photos\\Paris__Trip_-_001.jpg", capturedAt, "file_copy_12345678", false) == "Paris_Trip_001", "Display names should collapse duplicate delimiters and honor disabled date prefixes.");
  }

  /// <summary>The camera settings land in their typed columns and in the detail API, with nulls where the file has none.</summary>
  private static void WritesCameraSettings()
  {
    using var database = CreateDatabase();
    var file = AddFile(database, "job_camera", "camera.jpg", "camera");
    var bare = AddFile(database, "job_camera", "bare.png", "bare");
    var settings = new Dictionary<string, object>(Exiftool("Canon", "2024:01:02 03:04:05+02:00"))
    {
      ["ExifIFD:FNumber"] = 1.8,
      ["ExifIFD:ExposureTime"] = 0.004,
      ["ExifIFD:ISO"] = 100,
      ["ExifIFD:FocalLength"] = 4.2,
      ["ExifIFD:Flash"] = 16,
    };
    EvidenceTestSupport.StoreEvidence(database.Path, file, settings);
    EvidenceTestSupport.StoreEvidence(database.Path, bare, new Dictionary<string, object> { ["File:MIMEType"] = "image/png" });
    var executor = new ResolveMetadataStageExecutor(database.Path, () => TestNow);
    RunResolve(executor, database.Path, file);
    RunResolve(executor, database.Path, bare);

    var item = $"FROM minnex_items WHERE id = '{file.MinnexItemId}'";
    Require(
            Scalar<double>(database.Path, $"SELECT aperture {item};") == 1.8
                    && Scalar<double>(database.Path, $"SELECT exposure_time {item};") == 0.004
                    && Scalar<int>(database.Path, $"SELECT iso {item};") == 100
                    && Scalar<double>(database.Path, $"SELECT focal_length {item};") == 4.2
                    && Scalar<int>(database.Path, $"SELECT flash_fired {item};") == 0,
            "The camera settings should be written to their columns; flash code 16 did not fire.");
    var provenance = ReadProvenance(database.Path, file.RevisionId);
    Require(
            provenance.Document.Fields["aperture"].Source == "ExifIFD:FNumber" && provenance.Document.Fields["flash_fired"].Value == "0",
            "Provenance should record the camera settings like any other field.");
    Require(
            Scalar<int>(database.Path, $"SELECT COUNT(*) FROM minnex_items WHERE id = '{bare.MinnexItemId}' AND aperture IS NULL AND exposure_time IS NULL AND iso IS NULL AND focal_length IS NULL AND flash_fired IS NULL;") == 1,
            "A file without camera settings should keep the columns empty.");
    var bareProvenance = ReadProvenance(database.Path, bare.RevisionId);
    Require(
            bareProvenance.NullFieldCount == MetadataResolutionEngine.LibraryFields.Count(field => !MetadataResolutionEngine.IsPassThroughField(field)) - bareProvenance.Document.Fields.Count,
            "Missing camera settings must not count as empty fields.");

    var detail = new ResolutionQueryService(database.Path).GetFileCopyResolution(file.FileCopyId);
    Require(detail.Aperture == 1.8 && detail.ExposureTime == 0.004 && detail.Iso == 100 && detail.FocalLength == 4.2 && detail.FlashFired == false, "The detail API should return the camera settings.");
    Require(detail.FileCopy.RevisionId == file.RevisionId && detail.FileCopy.MinnexItemId == file.MinnexItemId && detail.FileCopy.RelativePath == "camera.jpg", "The detail API should name the file copy, its revision and its minnex item.");
    var bareDetail = new ResolutionQueryService(database.Path).GetFileCopyResolution(bare.FileCopyId);
    Require(bareDetail.Aperture is null && bareDetail.ExposureTime is null && bareDetail.Iso is null && bareDetail.FocalLength is null && bareDetail.FlashFired is null, "The detail API should return null for unknown camera settings.");
  }

  /// <summary>
  /// The capture date keeps the precision of its source and the time zone written in its value,
  /// and only a day or a moment that is not a file time becomes part of the display name. A generic
  /// name with a day and no time becomes the day alone, and a capture day takes the time of a
  /// capture date on the same day.
  /// </summary>
  private static void CaptureDatePrecisionZoneAndNameFollowTheWinningSource()
  {
    using var database = CreateDatabase();
    var executor = new ResolveMetadataStageExecutor(database.Path, () => TestNow);
    var cases = new (string FileName, Dictionary<string, object> Exiftool, string CapturedAt, string Precision, string? Zone, string Name)[]
    {
      ("naive.jpg", new() { ["ExifIFD:DateTimeOriginal"] = "2019:06:15 14:32:00" }, "2019-06-15T14:32:00", "datetime", null, "2019-06-15_naive"),
      ("offset.jpg", new() { ["Composite:SubSecDateTimeOriginal"] = "2019:06:15 14:32:00.25+02:00" }, "2019-06-15T14:32:00.25+02:00", "datetime", "+02:00", "2019-06-15_offset"),
      ("zulu.jpg", new() { ["ExifIFD:DateTimeOriginal"] = "2019:06:15 14:32:00Z" }, "2019-06-15T14:32:00+00:00", "datetime", "UTC", "2019-06-15_zulu"),
      ("dayonly.jpg", new() { ["ExifIFD:DateTimeOriginal"] = "2019:06:15" }, "2019-06-15T00:00:00", "date", null, "2019-06-15_dayonly"),
      ("IMG_20190615.jpg", new(), "2019-06-15T00:00:00", "date", null, "2019-06-15_IMG_20190615"),
      ("2007/08/03/beach.jpg", new(), "2007-08-03T00:00:00", "date", null, "2007-08-03_beach"),
      ("2007/08/harbour.jpg", new(), "2007-08-15T12:00:00", "month", null, "harbour"),
      ("2007/fjord.jpg", new(), "2007-07-01T12:00:00", "year", null, "fjord"),
      ("2007/1234.jpg", new(), "2007-07-01T12:00:00", "year", null, "IMG_"),
      ("000000110638.jpg", new() { ["IPTC:DateCreated"] = "2010:06:06" }, "2010-06-06T00:00:00", "date", null, "2010-06-06"),
      ("2007/08/03/0001.jpg", new(), "2007-08-03T00:00:00", "date", null, "2007-08-03"),
      ("000000023899.jpg", new() { ["XMP-photoshop:DateCreated"] = "2010:05:10", ["Composite:DateTimeCreated"] = "2010:05:10 20:11:28-05:00" }, "2010-05-10T20:11:28-05:00", "datetime", "-05:00", "2010-05-10_201128"),
    };
    var index = 0;
    foreach (var (fileName, exiftool, capturedAt, precision, zone, name) in cases)
    {
      var file = AddFile(database, "job_capture", fileName, $"capture_{index++}");
      EvidenceTestSupport.StoreEvidence(database.Path, file, exiftool);
      RunResolve(executor, database.Path, file);
      var where = $"FROM minnex_items WHERE id = '{file.MinnexItemId}'";
      Require(Scalar<string>(database.Path, $"SELECT captured_at {where};") == capturedAt, $"{fileName}: the capture date should be {capturedAt}.");
      Require(Scalar<string>(database.Path, $"SELECT captured_at_precision {where};") == precision, $"{fileName}: the precision should be {precision}.");
      Require(
              zone is null
                      ? Scalar<int>(database.Path, $"SELECT COUNT(*) {where} AND captured_at_timezone IS NULL;") == 1
                      : Scalar<string>(database.Path, $"SELECT captured_at_timezone {where};") == zone,
              $"{fileName}: the time zone should be {zone ?? "empty"}.");
      var displayName = Scalar<string>(database.Path, $"SELECT display_name {where};");
      Require(
              name == "IMG_" ? Regex.IsMatch(displayName, "^IMG_[0-9a-z_]{8}$") : displayName == name,
              $"{fileName}: the display name should be {name}, got {displayName}.");
    }
  }

  /// <summary>
  /// A changed version waits for its checks as a pending revision. Its resolution is stored, but
  /// the minnex item keeps the values of the active revision until the pending one is activated.
  /// </summary>
  private static void APendingRevisionLeavesTheMinnexItemValuesAlone()
  {
    using var database = CreateDatabase();
    var file = AddFile(database, "job_pending", "edited.jpg", "edited");
    EvidenceTestSupport.StoreEvidence(database.Path, file, Exiftool("Canon", "2024:01:02 03:04:05+00:00"));
    var executor = new ResolveMetadataStageExecutor(database.Path, () => TestNow);
    RunResolve(executor, database.Path, file);
    // A later job's scan finds the edit.
    LibraryTestRecords.EnsureJob(database.Path, "job_pending_rescan", PipelineReferenceStages.ResolveMetadataStageId.Value);
    var pending = LibraryTestRecords.AddPendingRevision(database.Path, "job_pending_rescan", file.FileCopyId, "edited_v2", 43_000, TestNow.AddHours(1));
    EvidenceTestSupport.StoreEvidence(database.Path, pending, Exiftool("Nikon", "2024:01:02 03:04:05+00:00"));

    var result = RunResolve(executor, database.Path, pending).Single().Result;

    Require(result.Success && result.MinnexItemId == file.MinnexItemId, "A pending revision should resolve for the same minnex item.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_resolutions;") == 2 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copy_provenance;") == 2, "Each revision should keep its own resolution and provenance.");
    Require(Scalar<string>(database.Path, "SELECT camera_make FROM minnex_items;") == "Canon", "The minnex item should keep the values of the active revision while the new one is pending.");
    Require(new ResolutionQueryService(database.Path).GetFileCopyResolution(file.FileCopyId).CameraMake == "Canon", "The file copy's resolution is the one of its active revision.");
  }

  /// <summary>
  /// An editor that drops the capture date writes a version without it. Once that version is
  /// active, the capture date still resolves from the earlier revision, while for a source the new
  /// version gives, such as the camera make, the new version wins.
  /// </summary>
  private static void ACaptureDateRemovedByAnEditIsResolvedFromTheEarlierRevision()
  {
    using var database = CreateDatabase();
    var file = AddFile(database, "job_before_edit", "dated.jpg", "before_edit");
    EvidenceTestSupport.StoreEvidence(database.Path, file, Exiftool("Canon", "2024:01:02 03:04:05+00:00"));
    var executor = new ResolveMetadataStageExecutor(database.Path, () => TestNow);
    RunResolve(executor, database.Path, file);
    var capturedAt = Scalar<string>(database.Path, $"SELECT captured_at FROM minnex_items WHERE id = '{file.MinnexItemId}';");
    LibraryTestRecords.EnsureJob(database.Path, "job_after_edit", PipelineReferenceStages.ResolveMetadataStageId.Value);
    var edited = LibraryTestRecords.AddPendingRevision(database.Path, "job_after_edit", file.FileCopyId, "after_edit", 43_000, TestNow.AddHours(1));
    var withoutDate = Exiftool("Nikon", "2024:01:02 03:04:05+00:00");
    withoutDate.Remove("Composite:SubSecDateTimeOriginal");
    EvidenceTestSupport.StoreEvidence(database.Path, edited, withoutDate);
    using (var connection = OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      const string now = "2026-01-01T01:00:00.000Z";
      RevisionChecks.CheckBytes(command, edited.RevisionId, "jpg", 43_000, partial: false, trailingZeroBytes: 0, contentHashHex: new string('e', 64), now);
      var activated = RevisionChecks.CheckPicture(command, edited.RevisionId, SamePhotoVerdict.SamePhoto, now);
      Require(activated.Result == RevisionCheckResult.Activated, "Both checks passed, so the edited version should become active.");
      transaction.Commit();
    }

    var result = RunResolve(executor, database.Path, edited).Single().Result;

    Require(result.Success && result.MinnexItemId == file.MinnexItemId, "The active edited version should resolve for the same minnex item.");
    var item = $"FROM minnex_items WHERE id = '{file.MinnexItemId}'";
    Require(Scalar<string>(database.Path, $"SELECT captured_at {item};") == capturedAt, "The capture date should still resolve from the earlier revision.");
    Require(Scalar<string>(database.Path, $"SELECT camera_make {item};") == "Nikon", "For a source the edited version gives, its candidate should win.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM file_copy_resolutions WHERE revision_id = '{file.RevisionId}';") == 0, "The superseded revision should keep no resolution of its own.");
  }

  private static string ItemId(DiscoveredFileRow file) => "item_" + file.DiscoveredFileId;

  private static IReadOnlyList<StageItemResult> RunResolve(ResolveMetadataStageExecutor executor, string databasePath, params DiscoveredFileRow[] files)
  {
    var items = files
            .Select((file, index) => new PipelineWorkItem(ItemId(file), index, file.DiscoveredFilePath, file.DiscoveredFileId, null))
            .ToArray();
    using var jobParams = JsonDocument.Parse("{}");
    return PipelineEngineTestSupport.RunLaneBatch(
            executor,
            databasePath,
            files[0].JobId,
            LibraryTestRecords.SubtaskId(files[0].JobId, PipelineReferenceStages.ResolveMetadataStageId.Value),
            PipelineReferenceStages.ResolveMetadataStageId,
            items,
            jobParams.RootElement);
  }

  /// <summary>exiftool output with precise groups: a capture date with its offset, a camera, size, duration and XMP text.</summary>
  private static Dictionary<string, object> Exiftool(string cameraMake, string capturedAt) => new()
  {
    ["File:FileType"] = "JPEG",
    ["File:MIMEType"] = "image/jpeg",
    ["File:ImageWidth"] = 4000,
    ["File:ImageHeight"] = 3000,
    ["IFD0:Make"] = cameraMake,
    ["IFD0:Orientation"] = 1,
    ["Composite:SubSecDateTimeOriginal"] = capturedAt,
    ["QuickTime:Duration"] = 12.5,
    ["XMP-dc:Title"] = "Family picnic",
    ["XMP-dc:Subject"] = "family",
  };

  private static StoredProvenance ReadProvenance(string databasePath, string revisionId)
  {
    using var connection = OpenConnection(databasePath);
    return ItemProvenanceStore.Read(connection, revisionId) ?? throw new InvalidOperationException($"No provenance is stored for '{revisionId}'.");
  }

  private static DiscoveredFileRow AddFile(TestDatabase database, string jobId, string relativePath, string key)
  {
    LibraryTestRecords.EnsureJob(database.Path, jobId, PipelineReferenceStages.ResolveMetadataStageId.Value);
    return LibraryTestRecords.AddFile(database.Path, jobId, Path.Combine(database.Root, "Photos"), relativePath, key: key, modified: TestNow);
  }

  private static void ReconstructsCandidatesForSingleAndMultiCopyProvenanceAndMigratesOldCaptureSourceSchema()
  {
    using var database = CreateDatabase();
    var primary = AddFile(database, "job_cands", "2021/05/20190615_143200.jpg", "primary");
    var sibling = AddFile(database, "job_cands", "backup/IMG_0001.JPG", "sibling");
    var setAside = AddFile(database, "job_cands", "ignored/IMG_0002.JPG", "aside");
    var otherItem = AddFile(database, "job_cands", "other/IMG_0003.JPG", "other");
    // Attach sibling and setAside to primary's minnex item, plus an alias pointing to primary's minnex item.
    Execute(database.Path, $"""
        UPDATE file_copies SET minnex_item_id = '{primary.MinnexItemId}' WHERE id IN ('{sibling.FileCopyId}', '{setAside.FileCopyId}');
        INSERT INTO file_copy_intent (file_copy_id, set_aside, set_aside_change_id) VALUES ('{setAside.FileCopyId}', 1, 'chg_1');
        INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ('minnex_item_alias_cands', '{primary.MinnexItemId}', '2026-01-01T00:00:00Z');
        """);
    sibling = sibling with { MinnexItemId = primary.MinnexItemId };
    setAside = setAside with { MinnexItemId = primary.MinnexItemId };

    EvidenceTestSupport.StoreEvidence(database.Path, primary, new Dictionary<string, object>
    {
      ["ExifIFD:DateTimeOriginal"] = "2019:06:15 14:32:00",
      ["XMP-xmp:CreateDate"] = "2020:01:10 09:00:00",
      ["QuickTime:CreateDate"] = "1970:01:01 00:00:00",
    });
    EvidenceTestSupport.StoreEvidence(database.Path, sibling, new Dictionary<string, object>
    {
      ["ExifIFD:DateTimeOriginal"] = "2018:04:01 08:15:00",
    });
    EvidenceTestSupport.StoreEvidence(database.Path, setAside, new Dictionary<string, object>
    {
      ["ExifIFD:DateTimeOriginal"] = "2017:02:02 07:00:00",
    });
    EvidenceTestSupport.StoreEvidence(database.Path, otherItem, new Dictionary<string, object>
    {
      ["ExifIFD:DateTimeOriginal"] = "2022:08:08 12:00:00",
    });

    var executor = new ResolveMetadataStageExecutor(database.Path, () => TestNow);
    RunResolve(executor, database.Path, primary, sibling, setAside, otherItem);

    var queries = new ResolutionQueryService(database.Path);
    var single = queries.GetFieldProvenanceWithCandidates(primary.FileCopyId, "captured_at");
    Require(single.Provenance.Source == "ExifIFD:DateTimeOriginal", "Single-copy provenance reports the EXIF winner.");
    Require(single.Candidates.Count >= 5, $"Expected EXIF, XMP, filename, folder, filesystem, and invalid QuickTime candidates; got {single.Candidates.Count}.");
    Require(single.Candidates[0] is { Selected: true, Source: "ExifIFD:DateTimeOriginal", Valid: true, Precision: "datetime", FileCopyId: var fc } && fc == primary.FileCopyId, "Selected winner comes first with primary fileCopyId.");
    Require(single.Candidates.Any(c => c.Source == "XMP-xmp:CreateDate" && c.CountsAsConflict && c.Valid && !c.Selected), "Disagreeing XMP date marks countsAsConflict.");
    Require(single.Candidates.Any(c => c.SourceCategory == "folder" && c.Precision == "month" && c.Valid), "Folder month candidate keeps precision month.");
    Require(single.Candidates.Any(c => c.Source == "QuickTime:CreateDate" && !c.Valid && !c.CountsAsConflict), "Invalid epoch candidate is marked invalid.");
    Require(single.Candidates.All(c => !c.SourceFile.Contains('/') && !c.SourceFile.Contains('\\')), "Candidate source files never contain directory separators.");

    // Multi-copy query via alias resolves to primary's item, includes sibling copy, and excludes set-aside copy.
    var multi = queries.GetFieldProvenanceWithCandidates(primary.FileCopyId, "captured_at", "minnex_item_alias_cands");
    Require(multi.Candidates.Any(c => c.FileCopyId == sibling.FileCopyId && c.Source == "ExifIFD:DateTimeOriginal" && !c.Selected && c.CountsAsConflict), "Multi-copy query includes sibling copy candidate and marks disagreement against winner.");
    Require(multi.Candidates.All(c => c.FileCopyId != setAside.FileCopyId), "Multi-copy query excludes set-aside copies.");

    // Negative: mismatched minnexItemId and missing minnexItemId throw clear errors.
    RequireThrows<PipelineSchedulerException>(() => queries.GetFieldProvenanceWithCandidates(primary.FileCopyId, "captured_at", otherItem.MinnexItemId), "Mismatched minnexItemId must throw validation error.");
    RequireThrows<PipelineSchedulerException>(() => queries.GetFieldProvenanceWithCandidates(primary.FileCopyId, "captured_at", "minnex_item_missing"), "Missing minnexItemId must throw not found.");

    // Graceful empty candidates when file_evidence row is absent for a resolved copy.
    Execute(database.Path, $"DELETE FROM file_evidence WHERE revision_id = '{otherItem.RevisionId}';");
    var noEvidence = queries.GetFieldProvenanceWithCandidates(otherItem.FileCopyId, "captured_at");
    Require(noEvidence.Candidates.Count == 0 && noEvidence.Provenance.Source == "ExifIFD:DateTimeOriginal", "Missing file_evidence should return empty candidates without failing.");

    // Startup schema migration: older CHECK constraints without 'sidecar' and older default rulesets upgrade cleanly.
    Execute(database.Path, """
        DROP TABLE file_copy_capture_times;
        CREATE TABLE file_copy_capture_times (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            local_time TEXT,
            offset_minutes INTEGER,
            is_utc INTEGER NOT NULL CHECK (is_utc IN (0, 1)),
            precision TEXT NOT NULL CHECK (precision IN ('datetime', 'date', 'month', 'season', 'year', 'range', 'about', 'unknown')),
            source TEXT NOT NULL CHECK (source IN ('camera', 'file_name', 'folder', 'file_date', 'user', 'copy', 'none')),
            source_key TEXT,
            stand_in INTEGER NOT NULL CHECK (stand_in IN (0, 1)),
            subsecond TEXT,
            folder_month TEXT,
            resolved_at TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE INDEX idx_capture_times_path_source ON file_copy_capture_times(revision_id) WHERE source IN ('file_name', 'folder');
        INSERT INTO file_copy_capture_times (revision_id, local_time, is_utc, precision, source, source_key, stand_in, resolved_at)
        VALUES ('file_copy_revision_primary', '2019-06-15T14:32:00', 0, 'datetime', 'camera', 'ExifIFD:DateTimeOriginal', 0, '2026-01-01T00:00:00Z');
        DROP TABLE effective_values;
        CREATE TABLE effective_values (
            minnex_item_id TEXT PRIMARY KEY,
            captured_at_local TEXT,
            captured_at_offset INTEGER,
            captured_at_precision TEXT NOT NULL CHECK (captured_at_precision IN ('datetime', 'date', 'month', 'season', 'year', 'range', 'about', 'unknown')),
            captured_at_source TEXT NOT NULL CHECK (captured_at_source IN ('user', 'camera', 'copy', 'file_name', 'folder', 'file_date', 'none')),
            captured_at_from TEXT,
            captured_at_sort_key INTEGER,
            rough_date TEXT CHECK (rough_date IS NULL OR json_valid(rough_date)),
            folder_month_disagrees TEXT,
            subsecond TEXT,
            keep_date_only INTEGER NOT NULL DEFAULT 0 CHECK (keep_date_only IN (0, 1)),
            camera_moment TEXT,
            camera_moment_offset INTEGER,
            latitude REAL,
            longitude REAL,
            location_source TEXT CHECK (location_source IS NULL OR location_source IN ('user', 'gps')),
            location_from TEXT,
            location_stand_in INTEGER NOT NULL DEFAULT 0 CHECK (location_stand_in IN (0, 1)),
            device_label TEXT,
            is_video INTEGER NOT NULL DEFAULT 0 CHECK (is_video IN (0, 1)),
            is_scan INTEGER NOT NULL DEFAULT 0 CHECK (is_scan IN (0, 1)),
            canonical_chosen_by TEXT NOT NULL CHECK (canonical_chosen_by IN ('user', 'score')),
            preservation_file_copy_id TEXT,
            shown_file_count INTEGER NOT NULL,
            byte_identical_copies INTEGER NOT NULL DEFAULT 0 CHECK (byte_identical_copies IN (0, 1)),
            set_aside_count INTEGER NOT NULL DEFAULT 0,
            format_count INTEGER NOT NULL DEFAULT 1,
            has_gps INTEGER NOT NULL DEFAULT 0 CHECK (has_gps IN (0, 1)),
            provenance BLOB NOT NULL CHECK (json_valid(provenance, 4)),
            signature TEXT NOT NULL,
            fused_at TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE INDEX idx_effective_values_sort_key ON effective_values(captured_at_sort_key) WHERE captured_at_sort_key IS NOT NULL;
        CREATE INDEX idx_effective_values_item ON effective_values(minnex_item_id);
        UPDATE resolution_rulesets SET priority = 999 WHERE field_name = 'captured_at' AND source_category = 'filename';
        """);
    using (var connection = OpenConnection(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      LibrarySchema.Apply(command);
      transaction.Commit();
    }

    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM file_copy_capture_times WHERE revision_id = 'file_copy_revision_primary';") == 1, "Existing capture time rows must survive CHECK migration.");
    Execute(database.Path, $"""
        INSERT INTO file_copy_capture_times (revision_id, local_time, is_utc, precision, source, source_key, stand_in, resolved_at)
        VALUES ('{sibling.RevisionId}', '2023-05-01T10:00:00', 0, 'datetime', 'sidecar', 'osxphotos:date', 0, '2026-01-01T00:00:00Z');
        INSERT INTO effective_values (minnex_item_id, captured_at_local, captured_at_precision, captured_at_source, canonical_chosen_by, shown_file_count, provenance, signature, fused_at)
        VALUES ('{primary.MinnexItemId}', '2023-05-01T10:00:00', 'datetime', 'sidecar', 'score', 1, jsonb(json_object()), 'sig', '2026-01-01T00:00:00Z');
        """);
    var filenamePrio = Scalar<long>(database.Path, "SELECT priority FROM resolution_rulesets WHERE field_name = 'captured_at' AND source_category = 'filename' AND source_pattern = '*';");
    var osxDatePrio = Scalar<long>(database.Path, "SELECT priority FROM resolution_rulesets WHERE field_name = 'captured_at' AND source_category = 'osxphotos' AND source_pattern = 'osxphotos:date';");
    var osxChangedPrio = Scalar<long>(database.Path, "SELECT priority FROM resolution_rulesets WHERE field_name = 'captured_at' AND source_category = 'osxphotos' AND source_pattern = 'osxphotos:date_changed';");
    Require(osxChangedPrio == 0 && filenamePrio < osxDatePrio, $"Migrated rulesets must keep osxphotos:date_changed at 0 ({osxChangedPrio}) and filename ({filenamePrio}) before osxphotos:date ({osxDatePrio}).");

    // Multi-copy provenance must include all active copies beyond 50 (no silent LIMIT truncation).
    using var manyDb = CreateDatabase();
    var manyRoot = Path.Combine(manyDb.Root, "many-copies");
    var first = LibraryTestRecords.AddFile(manyDb.Path, "job_many", manyRoot, "copy_00.jpg", "many_00");
    EvidenceTestSupport.StoreEvidence(manyDb.Path, first, new Dictionary<string, object> { ["ExifIFD:DateTimeOriginal"] = "2020:01:01 10:00:00" });
    var manyFiles = new List<DiscoveredFileRow> { first };
    for (var i = 1; i <= 51; i++)
    {
      var copy = LibraryTestRecords.AddFile(manyDb.Path, "job_many", manyRoot, $"copy_{i:00}.jpg", $"many_{i:00}");
      Execute(manyDb.Path, $"UPDATE file_copies SET minnex_item_id = '{first.MinnexItemId}' WHERE id = '{copy.FileCopyId}';");
      EvidenceTestSupport.StoreEvidence(manyDb.Path, copy, new Dictionary<string, object> { ["ExifIFD:DateTimeOriginal"] = $"2020:02:{(i % 28) + 1:00} 10:{i:00}:00" });
      manyFiles.Add(copy);
    }

    Execute(manyDb.Path, "INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_resolve_many', 'job_many', 'resolve_metadata', 'Resolve Metadata', '2026-01-01T00:00:00.000Z');");
    var manyExecutor = new ResolveMetadataStageExecutor(manyDb.Path, () => TestNow);
    var manyWork = manyFiles.Select((file, idx) => new PipelineWorkItem(file.DiscoveredFileId, idx, null, file.DiscoveredFileId, file.MinnexItemId)).ToList();
    var manyResults = PipelineEngineTestSupport.RunLaneBatch(manyExecutor, manyDb.Path, "job_many", "subtask_resolve_many", PipelineReferenceStages.ResolveMetadataStageId, manyWork, JsonDocument.Parse("{}").RootElement.Clone());
    Require(manyResults.All(result => result.Result.Success), "All 52 copies must resolve.");
    var manyDetail = new ResolutionQueryService(manyDb.Path).GetFieldProvenanceWithCandidates(first.FileCopyId, "captured_at", first.MinnexItemId);
    var distinctCopyIds = manyDetail.Candidates.Select(candidate => candidate.FileCopyId).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
    Require(distinctCopyIds.Count == 52 && distinctCopyIds.Contains(manyFiles[51].FileCopyId), $"Multi-copy provenance must include all 52 active copies including copy 52; got {distinctCopyIds.Count}.");
  }

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "file-copy-resolution-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var path = Path.Combine(root, "library.sqlite");
    using var connection = OpenConnection(path, SqliteOpenMode.ReadWriteCreate);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "CREATE TABLE schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();
    return new TestDatabase(root, path);
  }

  private static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null or DBNull) throw new InvalidOperationException($"Expected a value for: {sql}");
    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static void Execute(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static SqliteConnection OpenConnection(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = ON;";
    command.ExecuteNonQuery();
    return connection;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition) throw new InvalidOperationException(message);
  }

  private static void RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException(message);
  }

  private static readonly DateTimeOffset TestNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private sealed record TestDatabase(string Root, string Path) : IDisposable { public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root); }
}
