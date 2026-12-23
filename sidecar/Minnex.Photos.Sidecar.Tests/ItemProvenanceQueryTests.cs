using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The provenance layer: resolve writes one provenance document per resolved revision and its
/// counters in the item's transaction, and the provenance API and resolution summary read them.
/// </summary>
internal static class ItemProvenanceQueryTests
{
  private const string JobId = "job_provenance";
  private const string SubtaskId = "subtask_job_provenance_resolve";
  private const string RerunJobId = "job_provenance_rerun";
  private const string RerunSubtaskId = "subtask_job_provenance_rerun_resolve";
  private static readonly DateTimeOffset TestNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    WritesOneDocumentOfTheNonEmptyDecisionsAndCountersEqualARecount();
    ARerunUpdatesTheOneDocumentWithTheNewEvidenceVersion();
    ReleasesAnItemWhoseEvidenceWasReplacedAfterTheLaneRead();
    ACommitAppliedAgainAfterARollbackAddsItsCountersOnce();
    ProvenanceFillsInEveryLibraryFieldAndNamesFilesAndAddresses();
    ProvenanceKeepsItsSourceFileAfterAReExtraction();
    FieldProvenanceAnswersNotFoundForOtherNamesAndUnresolvedItems();
    ResolutionSummaryReadsTheJobsItemCountsCountersAndProblemItems();
    SummaryQueriesSearchByKeyAndReadNoEvidence();
  }

  private static void WritesOneDocumentOfTheNonEmptyDecisionsAndCountersEqualARecount()
  {
    using var fixture = CreateFixture();
    var results = Resolve(fixture, fixture.Items);

    Require(results.Count == 3, "Every item of the batch should get a result.");
    var blocked = results.Single(result => result.ItemId == fixture.Items[2].ItemId).Result;
    Require(!blocked.Success && blocked.BlockedReason == "Missing raw metadata", "A file without evidence should still block with Missing raw metadata.");
    Require(Scalar<int>(fixture.Path, $"SELECT COUNT(*) FROM file_copy_resolutions WHERE revision_id = '{fixture.Files[2].RevisionId}';") == 0, "A blocked item should write no resolution.");
    Require(Scalar<int>(fixture.Path, "SELECT COUNT(*) FROM file_copy_provenance;") == 2, "Each resolved revision should have one provenance document.");

    foreach (var revisionId in RevisionIds(fixture.Path))
    {
      var stored = Read(fixture.Path, revisionId);
      var decisions = ResolveAgain(fixture, revisionId);
      var expected = decisions.Where(decision => decision.Value is not null || decision.CandidateCount > 0).Select(decision => decision.FieldName);
      Require(stored.Document.Fields.Keys.SequenceEqual(expected, StringComparer.Ordinal), $"The document should hold exactly the decisions with a value or a candidate; got {string.Join(", ", stored.Document.Fields.Keys)}.");
      Require(stored.ConflictCount == stored.Document.Fields.Values.Count(entry => entry.Conflict), "The conflict count should count the fields with a conflict.");
      var coreFields = MetadataResolutionEngine.LibraryFields.Where(field => !MetadataResolutionEngine.IsPassThroughField(field)).ToArray();
      Require(
              stored.NullFieldCount == coreFields.Count(field => stored.Document.Fields.GetValueOrDefault(field)?.Value is null),
              "The empty field count should count the resolution-core fields without a value.");
      Require(stored.ConflictCount <= coreFields.Length && stored.NullFieldCount <= coreFields.Length, "The counts should never exceed the resolution-core field count.");
      Require(stored.EvidenceVersion == 1 && stored.ResolveJobId == JobId && stored.ResolvedAt == "2026-01-01T00:00:00.000Z", "The document should record its evidence version, job and time.");
    }

    var first = Read(fixture.Path, fixture.Files[0].RevisionId);
    Require(first.Document.Fields["camera_make"] == new ProvenanceEntry("Canon", "rule:camera_make:exif:IFD0:Make", null, "IFD0:Make", 0, "exif", 1, false), "A media-file decision should name its rule, source and category.");
    Require(first.Document.Fields["title"].File == "IMG_0001.JPG.xmp" && first.Document.Fields["title"].By == "rule:title:xmp_sidecar:XMP-dc:Title", "A sidecar decision should name its sidecar file and rule.");
    Require(!first.Document.Fields.ContainsKey("description") && !first.Document.Fields.ContainsKey("duration_seconds"), "A field without a value and without candidates should have no entry.");
    Require(!first.Document.Fields["captured_at"].Conflict, "File times and a sidecar date hours apart should not conflict with the capture date.");

    var second = Read(fixture.Path, fixture.Files[1].RevisionId);
    Require(second.Document.Fields["description"] == new ProvenanceEntry(null, "no_valid_candidates", null, null, 0, null, 1, false), "A field whose candidates were all invalid should keep an entry without a value.");
    Require(second.Document.Fields["keywords"] is { Value: "[\"park\"]", File: "IMG_0002.JPG.xmp", Position: 1 }, "A later candidate of one source should record its position, and the value is the list of valid keywords of that source.");
    Require(second.Document.Fields["captured_at"].Conflict && second.ConflictCount >= 1, "Two embedded capture dates days apart should conflict.");

    var text = Scalar<string>(fixture.Path, $"SELECT json(doc) FROM file_copy_provenance WHERE revision_id = '{fixture.Files[0].RevisionId}';");
    using (var json = JsonDocument.Parse(text))
    {
      var cameraMake = json.RootElement.GetProperty("fields").GetProperty("camera_make");
      Require(
              !cameraMake.TryGetProperty("file", out _) && !cameraMake.TryGetProperty("position", out _) && !cameraMake.TryGetProperty("conflict", out _),
              "A stored entry should leave out the media file, position 0 and no conflict.");
    }

    Require(ItemProvenanceStore.Serialize(ItemProvenanceStore.Parse(text)) == text, "A stored document should read back to the same document.");
    Require(SameCounts(Counters(fixture.Path, SubtaskId), Recount(fixture.Path, JobId)), "The resolve counters should equal a recount over the stored documents.");

    Execute(fixture.Path, "UPDATE file_copy_provenance SET schema_version = 2;");
    RequireThrows<InvalidOperationException>(() => Read(fixture.Path, fixture.Files[0].RevisionId), "A document of an unknown schema version should not be read.");
  }

  private static void ARerunUpdatesTheOneDocumentWithTheNewEvidenceVersion()
  {
    using var fixture = CreateFixture();
    Resolve(fixture, fixture.Items);
    var revisionId = fixture.Files[0].RevisionId;
    Require(EvidenceTestSupport.StoreEvidence(fixture.Path, fixture.Files[0], Photo("Nikon"), PhotoSidecars()) == 2, "The second extraction should store evidence version 2.");

    SeedJob(fixture.Path, RerunJobId, RerunSubtaskId);
    var rerun = Resolve(fixture, new[] { RerunItem(fixture.Items[0]) }, RerunJobId, RerunSubtaskId).Single().Result;

    Require(rerun.Success && rerun.MinnexItemId == fixture.Files[0].MinnexItemId, "A rerun should resolve for the same minnex item.");
    Require(Scalar<int>(fixture.Path, $"SELECT COUNT(*) FROM file_copy_provenance WHERE revision_id = '{revisionId}';") == 1, "A rerun should update the one document of the revision.");
    var stored = Read(fixture.Path, revisionId);
    Require(stored.EvidenceVersion == 2 && stored.ResolveJobId == RerunJobId && stored.Document.Fields["camera_make"].Value == "Nikon", "The updated document should name the new evidence version, the rerun job and the new value.");
    Require(SameCounts(Counters(fixture.Path, RerunSubtaskId), Recount(fixture.Path, RerunJobId)), "The rerun's counters should count its own item.");
  }

  /// <summary>
  /// A second extraction replaces a file's evidence after the lane read it. The commit gives that
  /// item no result, so the engine releases it, and counts only the items it wrote.
  /// </summary>
  private static void ReleasesAnItemWhoseEvidenceWasReplacedAfterTheLaneRead()
  {
    using var fixture = CreateFixture();
    using var lane = OpenLane(fixture.Path, JobId, SubtaskId);
    var commit = lane.ExecuteBatch(fixture.Items, CancellationToken.None);
    EvidenceTestSupport.StoreEvidence(fixture.Path, fixture.Files[0], Photo("Nikon"), PhotoSidecars());

    var results = Apply(fixture.Path, commit, rollBackFirst: false);

    Require(results.All(result => result.ItemId != fixture.Items[0].ItemId), "An item whose evidence changed after the lane read should get no result.");
    Require(results.Count == 2 && results.Single(result => result.ItemId == fixture.Items[1].ItemId).Result.Success, "The other items should commit as usual.");
    Require(Scalar<int>(fixture.Path, $"SELECT COUNT(*) FROM file_copy_resolutions WHERE revision_id = '{fixture.Files[0].RevisionId}';") == 0, "The released item should write no resolution.");
    Require(SameCounts(Counters(fixture.Path, SubtaskId), Recount(fixture.Path, JobId)), "The counters should count only the written items.");

    var again = Resolve(fixture, new[] { fixture.Items[0] }).Single().Result;
    var stored = Read(fixture.Path, fixture.Files[0].RevisionId);
    Require(again.Success && stored.EvidenceVersion == 2 && stored.Document.Fields["camera_make"].Value == "Nikon", "The released item should resolve from the new evidence.");
    Require(SameCounts(Counters(fixture.Path, SubtaskId), Recount(fixture.Path, JobId)), "The counters should equal a recount after the item resolves.");
  }

  /// <summary>The writer applies a commit again after a busy rollback; the counters count the batch once.</summary>
  private static void ACommitAppliedAgainAfterARollbackAddsItsCountersOnce()
  {
    using var fixture = CreateFixture();
    using var lane = OpenLane(fixture.Path, JobId, SubtaskId);
    var commit = lane.ExecuteBatch(fixture.Items, CancellationToken.None);

    var results = Apply(fixture.Path, commit, rollBackFirst: true);

    Require(results.Count == 3 && results.Count(result => result.Result.Success) == 2, "The applied commit should give every item its result.");
    Require(Scalar<int>(fixture.Path, "SELECT COUNT(*) FROM file_copy_provenance;") == 2 && Scalar<int>(fixture.Path, "SELECT COUNT(*) FROM file_copy_resolutions;") == 2, "The applied commit should write each item once.");
    Require(SameCounts(Counters(fixture.Path, SubtaskId), Recount(fixture.Path, JobId)), "A commit applied again after a rollback should add its counters once.");
  }

  private static void ProvenanceFillsInEveryLibraryFieldAndNamesFilesAndAddresses()
  {
    using var fixture = CreateFixture();
    Resolve(fixture, fixture.Items);
    var queries = new ResolutionQueryService(fixture.Path);
    var firstId = fixture.Files[0].FileCopyId;
    var entries = queries.GetProvenance(firstId);

    Require(entries.Select(entry => entry.FieldName).SequenceEqual(MetadataResolutionEngine.LibraryFields), "Provenance should list every library field once, sorted by name.");
    Require(entries.All(entry => entry.ResolvedAt == "2026-01-01T00:00:00.000Z"), "Every entry should carry the resolve time.");
    var description = entries.Single(entry => entry.FieldName == "description");
    Require(
            description == new ResolutionProvenanceEntry("description", null, null, null, null, null, "no_valid_candidates", 0, false, "2026-01-01T00:00:00.000Z"),
            "A field without an entry should be filled in with no value, no source, no candidates and no conflict.");

    var cameraMake = entries.Single(entry => entry.FieldName == "camera_make");
    Require(cameraMake.SourceFile == "IMG_0001.JPG" && cameraMake.RawFieldId == "1//IFD0:Make#0", "A media-file decision should name the media file and its address.");
    var title = entries.Single(entry => entry.FieldName == "title");
    Require(title.SourceFile == "IMG_0001.JPG.xmp" && title.RawFieldId == "1/IMG_0001.JPG.xmp/XMP-dc:Title#0" && title.SelectedValue == "Beach day", "A sidecar decision should name the sidecar file and its address.");
    foreach (var derived in entries.Where(entry => entry.FieldName is "dimensions" or "display_name"))
    {
      Require(derived.SourceFile is null && derived.RawFieldId is null && derived.Source is null && derived.SelectedValue is not null, $"The derived {derived.FieldName} decision should have a value and no source.");
    }

    var mapped = MetadataEvidenceTestSupport.MapStored(fixture.Path, fixture.Files[1].DiscoveredFileId);
    var keywords = queries.GetProvenance(fixture.Files[1].FileCopyId).Single(entry => entry.FieldName == "keywords");
    Require(keywords.RawFieldId == "1/IMG_0002.JPG.xmp/XMP-dc:Subject#1" && keywords.SourceFile == "IMG_0002.JPG.xmp", "A later candidate's address should carry its position.");
    Require(
            JsonSerializer.Serialize(new[] { mapped.Candidates.Single(candidate => candidate.FieldId == keywords.RawFieldId).NormalizedValue }) == keywords.SelectedValue,
            "The address should point at the selected candidate of the stored evidence.");
    Require(queries.GetFieldProvenance(firstId, "camera_make") == cameraMake && queries.GetFieldProvenance(firstId, "description") == description, "Field provenance should return the same entries.");
    var minnexItem = queries.GetMinnexItemProvenance(fixture.Files[0].MinnexItemId);
    Require(minnexItem.FileCopyId == firstId && minnexItem.Entries.SequenceEqual(entries), "A minnex item's provenance should be the provenance of its canonical copy.");
  }

  private static void ProvenanceKeepsItsSourceFileAfterAReExtraction()
  {
    using var fixture = CreateFixture();
    Resolve(fixture, fixture.Items);
    EvidenceTestSupport.StoreEvidence(fixture.Path, fixture.Files[0], Photo("Canon"));

    var title = new ResolutionQueryService(fixture.Path).GetFieldProvenance(fixture.Files[0].FileCopyId, "title");

    Require(
            title.SourceFile == "IMG_0001.JPG.xmp" && title.RawFieldId == "1/IMG_0001.JPG.xmp/XMP-dc:Title#0" && title.SelectedValue == "Beach day",
            "Provenance should keep its sidecar file and address in the evidence version it was resolved from after a re-extraction.");
  }

  private static void FieldProvenanceAnswersNotFoundForOtherNamesAndUnresolvedItems()
  {
    using var fixture = CreateFixture();
    Resolve(fixture, fixture.Items);
    var queries = new ResolutionQueryService(fixture.Path);
    var fileCopyId = fixture.Files[1].FileCopyId;

    var altitude = queries.GetFieldProvenance(fileCopyId, "altitude");
    Require(altitude.SelectedBy == "no_valid_candidates" && altitude.CandidateCount == 0 && altitude.SelectedValue is null, "A library field without an entry should return its filled-in entry.");
    RequireError(() => queries.GetFieldProvenance(fileCopyId, "not_a_field"), PipelineErrorCode.NotFound, "resolution_provenance_not_found");
    RequireError(() => queries.GetFieldProvenance(fileCopyId, "rating"), PipelineErrorCode.NotFound, "resolution_provenance_not_found");
    RequireError(() => queries.GetFieldProvenance(fileCopyId, "Not-A-Field"), PipelineErrorCode.ValidationError, "invalid_field_name");
    RequireError(() => queries.GetProvenance("file_copy_missing"), PipelineErrorCode.NotFound, "file_copy_not_found");
    RequireError(() => queries.GetFieldProvenance("file_copy_missing", "captured_at"), PipelineErrorCode.NotFound, "file_copy_not_found");
    RequireError(() => queries.GetMinnexItemProvenance("minnex_item_missing"), PipelineErrorCode.NotFound, "minnex_item_not_found");

    Execute(fixture.Path, $"DELETE FROM file_copy_provenance WHERE revision_id = '{fixture.Files[1].RevisionId}';");
    Require(queries.GetProvenance(fileCopyId).Count == 0, "A file copy without a provenance document should list no entries.");
    RequireError(() => queries.GetFieldProvenance(fileCopyId, "captured_at"), PipelineErrorCode.NotFound, "resolution_provenance_not_found");
  }

  /// <summary>
  /// The summary reads the resolve subtask's item counts and blocked reasons, the counters it added
  /// and its problem items. A rerun job reports its own work; the first job's counts are history.
  /// </summary>
  private static void ResolutionSummaryReadsTheJobsItemCountsCountersAndProblemItems()
  {
    using var fixture = CreateFixture();
    Resolve(fixture, fixture.Items);
    Execute(fixture.Path, $$"""
            UPDATE job_subtasks SET completed_items = 2, blocked_items = 3,
                   blocked_reasons = '{"Missing raw metadata":1,"Missing raw_metadata_record":2,"Missing file_copy_resolution":4}'
            WHERE id = '{{SubtaskId}}';
            INSERT INTO job_warnings (job_id, subtask_id, warning_type, message, item_count, created_at)
            VALUES ('{{JobId}}', '{{SubtaskId}}', 'metadata_conflict', 'Valid candidates disagree.', 3, '2026-01-01T00:00:00.000Z');
            """);
    var queries = new ResolutionQueryService(fixture.Path);

    var summary = queries.GetJobSummary(JobId);
    Require(summary.ResolvedItemCount == 2 && summary.MissingRawMetadataCount == 3, "The resolved and missing counts should come from the resolve subtask's item counts and blocked reasons.");
    Require(summary.WarningCountsByType.Count == 1 && summary.WarningCountsByType["metadata_conflict"] == 3, "The warning counts should come from the job's resolve warnings.");
    RequireSummaryEqualsRecount(summary, Recount(fixture.Path, JobId));
    Require(summary.ProblemItems.SequenceEqual(ExpectedProblemItems(fixture.Path, JobId)) && summary.ProblemItems.Count == 2, "The problem items should be the job's items in conflict and empty-field order.");

    SeedJob(fixture.Path, RerunJobId, RerunSubtaskId);
    Resolve(fixture, new[] { RerunItem(fixture.Items[0]) }, RerunJobId, RerunSubtaskId);
    var rerun = queries.GetJobSummary(RerunJobId);
    RequireSummaryEqualsRecount(rerun, Recount(fixture.Path, RerunJobId));
    Require(rerun.ProblemItems.Select(item => item.FileCopyId).SequenceEqual(new[] { fixture.Files[0].FileCopyId }), "The rerun's problem items should be the item it resolved.");

    var after = queries.GetJobSummary(JobId);
    Require(
            after.ConflictCount == summary.ConflictCount
                    && after.SourceDistribution.SequenceEqual(summary.SourceDistribution)
                    && after.NullableFieldCounts.SequenceEqual(summary.NullableFieldCounts),
            "The first job's counts should not change when a rerun resolves the same item.");
    Require(after.ProblemItems.Select(item => item.FileCopyId).SequenceEqual(new[] { fixture.Files[1].FileCopyId }), "The first job's problem items should be the items whose current provenance it wrote.");
    RequireError(() => queries.GetJobSummary("job_missing"), PipelineErrorCode.NotFound, "job_not_found");
  }

  private static void SummaryQueriesSearchByKeyAndReadNoEvidence()
  {
    using var fixture = CreateFixture();
    Resolve(fixture, fixture.Items);

    foreach (var (sql, index) in new[]
    {
      (ResolutionQueryService.ResolveSubtasksSql, "idx_subtasks_job"),
      (SubtaskCounts.ReadSql, "subtask_counts"),
      (ItemProvenanceStore.ProblemItemsSql, "idx_file_copy_provenance_problems"),
    })
    {
      var plan = QueryPlan(fixture.Path, sql);
      Require(plan.Contains(index, StringComparison.Ordinal) && plan.Contains("SEARCH", StringComparison.Ordinal), $"The summary query should search {index}. Plan: {plan}");
      Require(!plan.Contains("SCAN", StringComparison.Ordinal) && !plan.Contains("TEMP B-TREE", StringComparison.Ordinal), $"The summary query should neither scan nor sort. Plan: {plan}");
      Require(!plan.Contains("file_evidence", StringComparison.Ordinal), $"The summary query should not read evidence. Plan: {plan}");
    }

    var warnings = QueryPlan(fixture.Path, ResolutionQueryService.WarningCountsSql);
    Require(!warnings.Contains("file_copy_provenance", StringComparison.Ordinal) && !warnings.Contains("file_evidence", StringComparison.Ordinal), $"The warning query should read neither provenance nor evidence. Plan: {warnings}");
  }

  // ---- fixture ----

  private sealed record Fixture(MetadataEvidenceTestSupport.TestDatabase Database, IReadOnlyList<DiscoveredFileRow> Files, IReadOnlyList<PipelineWorkItem> Items) : IDisposable
  {
    public string Path => Database.Path;

    public void Dispose() => Database.Dispose();
  }

  /// <summary>
  /// Three photos of one job: the first with a GPS, camera, lens and an XMP sidecar with title and
  /// keywords; the second with two capture dates days apart, an invalid first keyword and an invalid
  /// description in its sidecar; the third without evidence.
  /// </summary>
  private static Fixture CreateFixture()
  {
    var database = MetadataEvidenceTestSupport.CreateDatabase();
    SeedJob(database.Path, JobId, SubtaskId);
    var files = new[] { "IMG_0001.JPG", "IMG_0002.JPG", "IMG_0003.JPG" }.Select(name => AddFile(database, name)).ToArray();
    EvidenceTestSupport.StoreEvidence(database.Path, files[0], Photo("Canon"), PhotoSidecars());
    EvidenceTestSupport.StoreEvidence(
            database.Path,
            files[1],
            new Dictionary<string, object>
            {
              ["File:FileType"] = "JPEG",
              ["File:MIMEType"] = "image/jpeg",
              ["IFD0:Make"] = "Nikon",
              ["ExifIFD:DateTimeOriginal"] = "2019:06:15 14:32:00",
              ["ExifIFD:CreateDate"] = "2019:06:18 10:00:00",
            },
            new[]
            {
              new EvidenceTestSupport.XmpSidecar("IMG_0002.JPG.xmp", new Dictionary<string, object>
              {
                ["XMP-dc:Subject"] = new[] { "unknown", "park" },
                ["XMP-dc:Description"] = "Unknown",
              }),
            });
    var items = files
            .Select((file, index) => new PipelineWorkItem($"item_{file.DiscoveredFileId}", index, file.DiscoveredFilePath, file.DiscoveredFileId, null))
            .ToArray();
    return new Fixture(database, files, items);
  }

  private static Dictionary<string, object> Photo(string cameraMake) => new()
  {
    ["File:FileType"] = "JPEG",
    ["File:MIMEType"] = "image/jpeg",
    ["File:ImageWidth"] = 4000,
    ["File:ImageHeight"] = 3000,
    ["IFD0:Make"] = cameraMake,
    ["IFD0:Model"] = "EOS R5",
    ["IFD0:Orientation"] = 1,
    ["ExifIFD:DateTimeOriginal"] = "2019:06:15 14:32:00",
    ["ExifIFD:ExifImageWidth"] = 4000,
    ["ExifIFD:ExifImageHeight"] = 3000,
    ["ExifIFD:LensModel"] = "RF24-105mm F4 L IS USM",
    ["Composite:GPSLatitude"] = 59.91,
    ["Composite:GPSLongitude"] = 10.75,
    ["Composite:GPSAltitude"] = 12.3,
  };

  private static EvidenceTestSupport.XmpSidecar[] PhotoSidecars() => new[]
  {
    new EvidenceTestSupport.XmpSidecar("IMG_0001.JPG.xmp", new Dictionary<string, object>
    {
      ["XMP-dc:Title"] = "Beach day",
      ["XMP-dc:Subject"] = new[] { "family", "park" },
      ["XMP-photoshop:DateCreated"] = "2019:06:15 14:32:00+02:00",
    }),
  };

  private static void SeedJob(string databasePath, string jobId, string subtaskId) => MetadataEvidenceTestSupport.Execute(
          databasePath,
          """
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
          VALUES ($jobId, 'import', 'Provenance test', 'running', '["discovery","metadata_extraction","resolve_metadata"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at)
          VALUES ($subtaskId, $jobId, 'resolve_metadata', 'Resolve Metadata', '2026-01-01T00:00:00.000Z');
          """,
          ("$jobId", jobId),
          ("$subtaskId", subtaskId));

  private static DiscoveredFileRow AddFile(MetadataEvidenceTestSupport.TestDatabase database, string fileName) =>
          LibraryTestRecords.AddFile(
                  database.Path,
                  JobId,
                  Path.Combine(database.Root, "Library", "Trip"),
                  fileName,
                  key: Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant(),
                  size: 42_000,
                  modified: TestNow,
                  fileFormat: "jpg");

  private static PipelineWorkItem RerunItem(PipelineWorkItem item) => item with { ItemId = $"rerun_{item.ItemId}", ItemIndex = 0 };

  // ---- running resolve ----

  private static IStageLane OpenLane(string databasePath, string jobId, string subtaskId) =>
          new ResolveMetadataStageExecutor(databasePath, () => TestNow).OpenLane(new StageLaneContext(
                  databasePath,
                  jobId,
                  subtaskId,
                  PipelineReferenceStages.ResolveMetadataStageId,
                  PipelineExecutionClass.StreamingItemWorker,
                  MetadataEvidenceTestSupport.EmptyJobParams(),
                  0,
                  (_, _) => { }));

  private static IReadOnlyList<StageItemResult> Resolve(Fixture fixture, IReadOnlyList<PipelineWorkItem> items, string jobId = JobId, string subtaskId = SubtaskId) =>
          PipelineEngineTestSupport.RunLaneBatch(
                  new ResolveMetadataStageExecutor(fixture.Path, () => TestNow),
                  fixture.Path,
                  jobId,
                  subtaskId,
                  PipelineReferenceStages.ResolveMetadataStageId,
                  items,
                  MetadataEvidenceTestSupport.EmptyJobParams());

  /// <summary>Runs a commit in a write transaction; with <paramref name="rollBackFirst"/> it is first applied and rolled back.</summary>
  private static IReadOnlyList<StageItemResult> Apply(string databasePath, StageBatchCommit commit, bool rollBackFirst)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    if (rollBackFirst)
    {
      using var rolledBack = connection.BeginTransaction(deferred: false);
      using var first = connection.CreateCommand();
      first.Transaction = rolledBack;
      commit(first);
      rolledBack.Rollback();
      Require(Scalar<int>(databasePath, "SELECT COUNT(*) FROM file_copy_provenance;") == 0 && Scalar<int>(databasePath, "SELECT COUNT(*) FROM subtask_counts;") == 0, "A rolled-back commit should leave no documents and no counters.");
    }

    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();
    return results;
  }

  /// <summary>The decisions of a stored revision resolved again from its stored evidence with the stored rules.</summary>
  private static IReadOnlyList<ResolutionDecision> ResolveAgain(Fixture fixture, string revisionId)
  {
    var fileId = Scalar<string>(fixture.Path, $"SELECT id FROM discovered_files WHERE revision_id = '{revisionId}' AND job_id = '{JobId}';");
    using var connection = PipelineSqlite.OpenRead(fixture.Path);
    var rules = ResolutionRulesetRepository.GetRules(connection);
    var decisions = new MetadataResolutionEngine(() => TestNow).Resolve(MetadataEvidenceTestSupport.MapStored(fixture.Path, fileId).Candidates, rules).Decisions;
    var displayName = Scalar<string>(fixture.Path, $"SELECT display_name FROM file_copy_resolutions WHERE revision_id = '{revisionId}';");
    return MetadataResolutionEngine.LibraryFields
            .Select(field => field == "display_name"
                    ? new ResolutionDecision(field, displayName, "derived:display_name", null, null, 0, false, Array.Empty<ResolutionWarning>())
                    : decisions[field])
            .ToArray();
  }

  // ---- reading back ----

  private static StoredProvenance Read(string databasePath, string revisionId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return ItemProvenanceStore.Read(connection, revisionId) ?? throw new InvalidOperationException($"No provenance is stored for '{revisionId}'.");
  }

  private static IReadOnlyList<string> RevisionIds(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT revision_id FROM file_copy_provenance ORDER BY revision_id;";
    using var reader = command.ExecuteReader();
    var ids = new List<string>();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  private static IReadOnlyList<SubtaskCount> Counters(string databasePath, string subtaskId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return SubtaskCounts.Read(connection, subtaskId);
  }

  /// <summary>The resolve counters recounted from the documents whose current version the job wrote.</summary>
  private static IReadOnlyList<SubtaskCount> Recount(string databasePath, string jobId)
  {
    var totals = new Dictionary<(string Counter, string Label), long>();
    void Add(string counter, string label, long value) => totals[(counter, label)] = totals.GetValueOrDefault((counter, label)) + value;
    foreach (var revisionId in RevisionIds(databasePath))
    {
      var stored = Read(databasePath, revisionId);
      if (stored.ResolveJobId != jobId)
      {
        continue;
      }

      Add(ResolutionCounters.ConflictFields, string.Empty, stored.ConflictCount);
      foreach (var field in MetadataResolutionEngine.LibraryFields)
      {
        var entry = stored.Document.Fields.GetValueOrDefault(field);
        if (entry?.Category is { } category)
        {
          Add(ResolutionCounters.SelectedCategory, category, 1);
        }

        if (entry?.Value is null && !MetadataResolutionEngine.IsPassThroughField(field))
        {
          Add(ResolutionCounters.NullField, field, 1);
        }
      }
    }

    return totals
            .Where(total => total.Value != 0)
            .Select(total => new SubtaskCount(total.Key.Counter, total.Key.Label, total.Value))
            .OrderBy(count => count.Counter, StringComparer.Ordinal)
            .ThenBy(count => count.Label, StringComparer.Ordinal)
            .ToArray();
  }

  private static bool SameCounts(IReadOnlyList<SubtaskCount> stored, IReadOnlyList<SubtaskCount> recount) => stored.Count > 0 && stored.SequenceEqual(recount);

  private static void RequireSummaryEqualsRecount(ResolutionJobSummary summary, IReadOnlyList<SubtaskCount> recount)
  {
    Dictionary<string, int> Distribution(string counter) => recount.Where(count => count.Counter == counter).ToDictionary(count => count.Label, count => (int)count.Total, StringComparer.Ordinal);
    Require(summary.ConflictCount == recount.Where(count => count.Counter == ResolutionCounters.ConflictFields).Sum(count => count.Total), "The conflict count should equal the recount.");
    Require(summary.SourceDistribution.OrderBy(entry => entry.Key, StringComparer.Ordinal).SequenceEqual(Distribution(ResolutionCounters.SelectedCategory).OrderBy(entry => entry.Key, StringComparer.Ordinal)), "The source distribution should equal the recount.");
    Require(summary.NullableFieldCounts.OrderBy(entry => entry.Key, StringComparer.Ordinal).SequenceEqual(Distribution(ResolutionCounters.NullField).OrderBy(entry => entry.Key, StringComparer.Ordinal)), "The empty field counts should equal the recount.");
  }

  private static IReadOnlyList<ResolutionProblemItem> ExpectedProblemItems(string databasePath, string jobId) =>
          RevisionIds(databasePath)
                  .Select(revisionId => Read(databasePath, revisionId))
                  .Where(stored => stored.ResolveJobId == jobId && (stored.ConflictCount > 0 || stored.NullFieldCount > 0))
                  .OrderByDescending(stored => stored.ConflictCount)
                  .ThenByDescending(stored => stored.NullFieldCount)
                  .ThenBy(stored => stored.RevisionId, StringComparer.Ordinal)
                  .Select(stored => new ResolutionProblemItem(
                          Scalar<string>(databasePath, $"SELECT file_copy_id FROM file_copy_revisions WHERE id = '{stored.RevisionId}';"),
                          Scalar<string>(databasePath, $"SELECT display_name FROM file_copy_resolutions WHERE revision_id = '{stored.RevisionId}';"),
                          stored.ConflictCount,
                          stored.NullFieldCount))
                  .ToArray();

  private static string QueryPlan(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    command.Parameters.AddWithValue("$jobId", JobId);
    command.Parameters.AddWithValue("$stageId", "resolve_metadata");
    command.Parameters.AddWithValue("$subtaskId", SubtaskId);
    command.Parameters.AddWithValue("$limit", ResolutionQueryService.MaximumProblemItems);
    using var reader = command.ExecuteReader();
    var details = new List<string>();
    while (reader.Read())
    {
      details.Add(reader.GetString(3));
    }

    return string.Join("\n", details);
  }

  private static T Scalar<T>(string databasePath, string sql) => MetadataEvidenceTestSupport.Scalar<T>(databasePath, sql);

  private static void Execute(string databasePath, string sql) => MetadataEvidenceTestSupport.Execute(databasePath, sql);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static void RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static void RequireError(Action action, PipelineErrorCode code, string rule)
  {
    try
    {
      action();
    }
    catch (PipelineSchedulerException ex) when (ex.Code == code && ex.Rule == rule)
    {
      return;
    }

    throw new InvalidOperationException($"Expected {code} '{rule}'.");
  }
}
