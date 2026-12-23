using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static MetadataEvidenceTestSupport;

internal static class MetadataEvidenceQueriesTests
{
  public static void Run()
  {
    RecordDetailAndPagesEqualTheMappedEvidence();
    FieldValuesAreTheMappedCandidatesOfOneName();
    MissingFilesRecordsAndJobsAnswerNotFound();
    ExtractionSummaryEqualsARecountOfTheJobsDocuments();
    ASecondJobReportsItsOwnCountsAndLeavesTheFirstJobsCounts();
    SummaryQueriesReadNoEvidence();
  }

  private static void RecordDetailAndPagesEqualTheMappedEvidence()
  {
    using var root = CreateMediaRootWithSidecar();
    using var database = CreateDatabase();
    var items = SeedMedia(database.Path, root.Path);
    Extract(database.Path, items);
    var queries = new MetadataEvidenceQueries(database.Path);

    foreach (var item in items)
    {
      var fileId = FileCopyOf(database.Path, item);
      var revisionId = RevisionOf(database.Path, item.DiscoveredFileId!);
      var mapped = MapStored(database.Path, item.DiscoveredFileId!);
      var detail = queries.GetRawMetadataRecord(fileId, null, new RawMetadataCollectionPage(500, 0));
      Require(detail.Record.RecordId == $"{revisionId}@1" && detail.Record.FileCopyId == fileId && detail.Record.RevisionId == revisionId, "The record id should be the revision id and its evidence version.");
      Require(queries.GetRawMetadataRecord(fileId, revisionId, new RawMetadataCollectionPage(500, 0)).Record == detail.Record, "Asking for the active revision should give the same record.");
      Require(detail.Record.JobId == JobId, "The record should name the job that extracted the file.");
      Require(detail.Record.ExtractedAt == "2026-01-01T00:00:02.000Z", "The record should carry the extraction time.");
      Require(
              detail.Record.ExtractionVersion == (IsVideo(item.FilePath!)
                      ? $"evidence-v3; mapping-v{MetadataEvidenceMapper.Version}; exiftool 13.59-test; ffprobe 8.1.2-test"
                      : $"evidence-v3; mapping-v{MetadataEvidenceMapper.Version}; exiftool 13.59-test"),
              $"The extraction version should name the evidence schema, the mapping and each tool of the document; got '{detail.Record.ExtractionVersion}'.");
      Require(detail.Fields.SequenceEqual(mapped.Candidates) && detail.FieldTotal == mapped.Candidates.Count && detail.Record.FieldCount == mapped.Candidates.Count, "The fields should be the mapped candidates in mapping order.");
      Require(detail.Record.SourceCount == mapped.Candidates.Select(field => field.Source).Distinct(StringComparer.Ordinal).Count(), "The source count should count the distinct candidate sources.");
      Require(
              detail.Warnings.Select(warning => (warning.WarningType, warning.Message, warning.Source, warning.SourceCategory, warning.ExtractedByAdapter, warning.SourceFile))
                      .SequenceEqual(mapped.Warnings.Select(warning => (warning.WarningType, warning.Message, warning.Source, warning.SourceCategory, warning.ExtractedByAdapter, warning.SourceFile)))
                      && detail.Warnings.Select(warning => warning.WarningId).SequenceEqual(mapped.Warnings.Select((_, index) => $"w{index}"))
                      && detail.Warnings.All(warning => warning.CreatedAt == detail.Record.ExtractedAt),
              "The warnings should be the mapped warnings with synthetic ids and the extraction time.");
      Require(
              detail.Sidecars.Select(sidecar => (sidecar.SidecarPath, sidecar.SidecarType, sidecar.SourceCategory, sidecar.Relationship, sidecar.Status))
                      .SequenceEqual(mapped.Sidecars.Select(sidecar => (sidecar.SidecarPath, sidecar.SidecarType, sidecar.SourceCategory, sidecar.Relationship, sidecar.Status)))
                      && detail.Sidecars.All(sidecar => sidecar.DetectedAt == detail.Record.ExtractedAt),
              "The sidecar rows should be the mapped sidecar rows with the extraction time.");
      Require(
              detail.TechnicalProfileEvidence.Select(row => (row.PropertyName, row.PropertyValue, row.Source))
                      .SequenceEqual(mapped.TechnicalProfile.OrderBy(row => row.PropertyName, StringComparer.Ordinal).Select(row => (row.PropertyName, row.PropertyValue, row.Source)))
                      && detail.TechnicalEvidenceTotal == mapped.TechnicalProfile.Count,
              "The technical rows should be the mapped technical profile, ordered by property name.");
      Require(
              detail.Fields.All(field => IsBareName(field.SourceFile))
                      && detail.Warnings.All(warning => IsBareName(warning.SourceFile))
                      && detail.Sidecars.All(sidecar => IsBareName(sidecar.SidecarPath))
                      && detail.TechnicalProfileEvidence.All(row => IsBareName(row.SourceFile)),
              "Every source file of a record should be a bare file name.");

      var page = queries.GetRawMetadataRecord(fileId, null, new RawMetadataCollectionPage(2, 1));
      Require(page.Fields.SequenceEqual(mapped.Candidates.Skip(1).Take(2)) && page.FieldTotal == mapped.Candidates.Count, "A page of fields should be the matching slice of the candidates, with the full total.");
      Require(page.Warnings.Count == Math.Min(2, Math.Max(0, mapped.Warnings.Count - 1)) && page.WarningTotal == mapped.Warnings.Count, "A page of warnings should be the matching slice, with the full total.");
      Require(page.TechnicalProfileEvidence.SequenceEqual(detail.TechnicalProfileEvidence.Skip(1).Take(2)), "A page of technical rows should be the matching slice.");
    }

    var sidecarRecord = queries.GetRawMetadataRecord(FileCopyOf(database.Path, items.Single(item => item.FilePath!.EndsWith("IMG_0001.JPG", StringComparison.Ordinal))), null, new RawMetadataCollectionPage(500, 0));
    Require(sidecarRecord.Sidecars.Count == 1 && sidecarRecord.Sidecars[0].SidecarPath == "IMG_0001.JPG.xmp", "A record should list its sidecar file by name.");
    Require(sidecarRecord.Fields.Any(field => field.SourceFile == "IMG_0001.JPG.xmp" && field.FieldId == "1/IMG_0001.JPG.xmp/XMP-dc:Title#0"), "A sidecar candidate should carry the sidecar name and its evidence address.");
  }

  private static void FieldValuesAreTheMappedCandidatesOfOneName()
  {
    using var root = CreateMediaRootWithSidecar();
    using var database = CreateDatabase();
    var items = SeedMedia(database.Path, root.Path);
    Extract(database.Path, items);
    var queries = new MetadataEvidenceQueries(database.Path);
    var item = items.Single(item => item.FilePath!.EndsWith("IMG_0001.JPG", StringComparison.Ordinal));
    var fileId = FileCopyOf(database.Path, item);
    var mapped = MapStored(database.Path, item.DiscoveredFileId!);

    var timestamps = queries.GetFieldValues(fileId, null, "timestamp", new RawMetadataCollectionPage(500, 0));
    var expected = mapped.Candidates.Where(field => field.NormalizedName == "timestamp").ToArray();
    Require(expected.Length >= 3 && timestamps.Values.SequenceEqual(expected) && timestamps.Total == expected.Length, "Field values should be every candidate of that name, in mapping order.");
    var second = queries.GetFieldValues(fileId, null, "timestamp", new RawMetadataCollectionPage(1, 1));
    Require(second.Values.SequenceEqual(expected.Skip(1).Take(1)) && second.Total == expected.Length, "A page of field values should be the matching slice, with the full total.");
    Require(queries.GetFieldValues(fileId, null, "no_such_field", new RawMetadataCollectionPage(10, 0)).Total == 0, "A name without candidates should give no values.");
  }

  private static void MissingFilesRecordsAndJobsAnswerNotFound()
  {
    using var root = CreateMediaRootWithSidecar();
    using var database = CreateDatabase();
    var items = SeedMedia(database.Path, root.Path);
    Extract(database.Path, items.Skip(1).ToArray());
    var queries = new MetadataEvidenceQueries(database.Path);
    var page = new RawMetadataCollectionPage(100, 0);

    var unextracted = FileCopyOf(database.Path, items[0]);
    var extracted = FileCopyOf(database.Path, items[1]);
    RequireError(() => queries.GetRawMetadataRecord("file_copy_missing", null, page), PipelineErrorCode.NotFound, "file_copy_not_found");
    RequireError(() => queries.GetFieldValues("file_copy_missing", null, "timestamp", page), PipelineErrorCode.NotFound, "file_copy_not_found");
    RequireError(() => queries.GetRawMetadataRecord(extracted, "file_copy_revision_missing", page), PipelineErrorCode.NotFound, "revision_not_found");
    RequireError(() => queries.GetRawMetadataRecord(unextracted, null, page), PipelineErrorCode.NotFound, "metadata_record_not_found");
    RequireError(() => queries.GetFieldValues(unextracted, null, "timestamp", page), PipelineErrorCode.NotFound, "metadata_record_not_found");
    RequireError(() => queries.GetExtractionSummary("job_missing"), PipelineErrorCode.NotFound, "job_not_found");
    RequireError(() => queries.GetRawMetadataRecord(" ", null, page), PipelineErrorCode.ValidationError, "invalid_file_copy_id");
    RequireError(() => queries.GetRawMetadataRecord(extracted, null, new RawMetadataCollectionPage(501, 0)), PipelineErrorCode.ValidationError, "invalid_limit");
    RequireError(() => queries.GetRawMetadataRecord(extracted, null, new RawMetadataCollectionPage(10, -1)), PipelineErrorCode.ValidationError, "invalid_offset");
    RequireError(() => queries.GetFieldValues(extracted, null, "Timestamp", page), PipelineErrorCode.ValidationError, "invalid_field_name");
    RequireError(() => queries.GetExtractionSummary(""), PipelineErrorCode.ValidationError, "invalid_job_id");
  }

  private static void ExtractionSummaryEqualsARecountOfTheJobsDocuments()
  {
    using var root = CreateMediaRootWithSidecar();
    using var database = CreateDatabase();
    var items = SeedMedia(database.Path, root.Path);
    Extract(database.Path, items);
    Execute(database.Path, $"UPDATE job_subtasks SET completed_items = 4, failed_items = 2, blocked_items = 1 WHERE id = '{SubtaskId}';");

    var summary = new MetadataEvidenceQueries(database.Path).GetExtractionSummary(JobId);

    RequireSummaryEqualsRecount(summary, Recount(database.Path, items.Select(item => item.DiscoveredFileId!)));
    Require(summary.RecordCount == 4 && summary.FailedItemCount == 2 && summary.BlockedItemCount == 1, "The record, failed and blocked counts should come from the extraction subtask's item counts.");
    Require(summary.SourceCategoryCounts.ContainsKey("xmp_sidecar") && summary.SourceCategoryCounts.ContainsKey("filesystem"), "The category counts should include the sidecar and file-time candidates.");
    Require(summary.SidecarCount == 1 && summary.SidecarTypeCounts["xmp"] == 1, "The sidecar counts should count the detected sidecar file.");

    Execute(database.Path, "INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at) VALUES ('job_discovery_only', 'import', 'Discovery only', 'completed', '[\"discovery\"]', '[]', '{\"nodes\":[]}', '{\"subtaskSlots\":1,\"stageOverrides\":{}}', '{}', '2026-01-01T00:00:00.000Z');");
    var empty = new MetadataEvidenceQueries(database.Path).GetExtractionSummary("job_discovery_only");
    Require(empty.RecordCount == 0 && empty.FieldCount == 0 && empty.SourceCategoryCounts.Count == 0 && empty.SidecarTypeCounts.Count == 0, "A job without extraction should report zero counts.");
  }

  /// <summary>
  /// A later job meets the same files and a changed version of one of them. It reads only the
  /// changed version, its summary counts its own work, and the first job's counts are history
  /// and do not change.
  /// </summary>
  private static void ASecondJobReportsItsOwnCountsAndLeavesTheFirstJobsCounts()
  {
    using var root = CreateMediaRootWithSidecar();
    using var database = CreateDatabase();
    var items = SeedMedia(database.Path, root.Path);
    Extract(database.Path, items);
    var queries = new MetadataEvidenceQueries(database.Path);
    var first = queries.GetExtractionSummary(JobId);

    const string rerunJobId = "job_metadata_rerun";
    const string rerunSubtaskId = "subtask_job_metadata_rerun_metadata_extraction";
    SeedJob(database.Path, rerunJobId, rerunSubtaskId);
    var edited = items.Single(item => item.FilePath!.EndsWith("IMG_0002.PNG", StringComparison.Ordinal));
    var changed = LibraryTestRecords.AddPendingRevision(database.Path, rerunJobId, FileCopyOf(database.Path, edited), "img_0002_v2", 4, ExtractedAt.AddHours(1));
    var rerunItems = items.Skip(1)
            .Select((item, index) => item with { ItemId = $"rerun_{item.ItemId}", ItemIndex = index })
            .Append(new PipelineWorkItem($"rerun_{changed.DiscoveredFileId}", 3, changed.DiscoveredFilePath, changed.DiscoveredFileId, null))
            .ToArray();
    var results = RunBatch(CreateExecutor(database.Path, FakeTools), database.Path, rerunItems, jobId: rerunJobId, subtaskId: rerunSubtaskId);

    Require(results.All(result => result.Result.Success), "The later job should complete every item.");
    Require(
            results.Where(result => result.ItemId != $"rerun_{changed.DiscoveredFileId}").All(result => result.Result.OutputFields![PipelineReferenceStages.RawMetadataRecordField.Value].EndsWith("@1", StringComparison.Ordinal)),
            "Files whose revision already has evidence should keep it.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM file_evidence WHERE extraction_job_id = '{rerunJobId}';") == 1, "Only the changed version should be read by the later job.");
    var firstAfter = queries.GetExtractionSummary(JobId);
    Require(
            firstAfter.FieldCount == first.FieldCount
                    && firstAfter.WarningCount == first.WarningCount
                    && firstAfter.SourceCategoryCounts.OrderBy(entry => entry.Key).SequenceEqual(first.SourceCategoryCounts.OrderBy(entry => entry.Key))
                    && firstAfter.SidecarCount == first.SidecarCount
                    && firstAfter.TechnicalEvidenceCount == first.TechnicalEvidenceCount,
            "The first job's counts should not change when a later job extracts the same files.");
    RequireSummaryEqualsRecount(queries.GetExtractionSummary(rerunJobId), Recount(database.Path, new[] { changed.DiscoveredFileId }));
  }

  private static void SummaryQueriesReadNoEvidence()
  {
    using var root = CreateMediaRootWithSidecar();
    using var database = CreateDatabase();
    var items = SeedMedia(database.Path, root.Path);
    Extract(database.Path, items);
    Execute(database.Path, "ANALYZE;");

    foreach (var (sql, table) in new[] { (MetadataEvidenceQueries.ExtractionSubtasksSql, "job_subtasks"), (SubtaskCounts.ReadSql, "subtask_counts") })
    {
      var plan = QueryPlan(database.Path, sql);
      Require(!plan.Contains("file_evidence", StringComparison.Ordinal), $"The summary query should not read file_evidence. Plan: {plan}");
      Require(plan.Contains($"SEARCH {table}", StringComparison.Ordinal) && !plan.Contains("SCAN", StringComparison.Ordinal), $"The summary query should search {table} by key without a scan. Plan: {plan}");
    }
  }

  /// <summary>Three images, one video and an XMP sidecar file for the first image.</summary>
  private static TemporaryDirectory CreateMediaRootWithSidecar()
  {
    var root = CreateMediaRoot();
    File.WriteAllText(Path.Combine(root.Path, "IMG_0001.JPG.xmp"), "<x:xmpmeta xmlns:x='adobe:ns:meta/'/>");
    return root;
  }

  /// <summary>Seeds the media files of the root; the sidecar file is not an item.</summary>
  private static IReadOnlyList<PipelineWorkItem> SeedMedia(string databasePath, string root) =>
          SeedDiscoveredFiles(
                  databasePath,
                  root,
                  Directory.EnumerateFiles(root).Where(path => !path.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray());

  private static void Extract(string databasePath, IReadOnlyList<PipelineWorkItem> items)
  {
    var results = RunBatch(CreateExecutor(databasePath, SidecarAwareTools), databasePath, items);
    Require(results.All(result => result.Result.Success), $"Extraction should complete every item: {string.Join(" | ", results.Select(result => result.Result.ErrorMessage))}");
  }

  private static MetadataToolAdapterSet SidecarAwareTools(ExternalToolSlotSource slotSource) => new(
          new FakeImageAdapter(filePaths => filePaths.Select(filePath => filePath.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) ? XmpSidecarJson(filePath) : ExiftoolJsonFor(filePath)).ToArray()),
          FakeTools(slotSource).VideoAdapter);

  private static void RequireSummaryEqualsRecount(RawMetadataExtractionSummary summary, IReadOnlyList<SubtaskCount> recount)
  {
    long Total(string counter) => recount.Where(count => count.Counter == counter).Sum(count => count.Total);
    Dictionary<string, int> Distribution(string counter) => recount.Where(count => count.Counter == counter).ToDictionary(count => count.Label, count => (int)count.Total, StringComparer.Ordinal);
    Require(summary.FieldCount == Total(ExtractionCounters.FieldCategory), $"The field count should equal the recounted candidates: {summary.FieldCount} vs {Total(ExtractionCounters.FieldCategory)}.");
    Require(summary.SourceCategoryCounts.OrderBy(entry => entry.Key, StringComparer.Ordinal).SequenceEqual(Distribution(ExtractionCounters.FieldCategory).OrderBy(entry => entry.Key, StringComparer.Ordinal)), "The category counts should equal the recount.");
    Require(summary.WarningCount == Total(ExtractionCounters.Warnings), "The warning count should equal the recount.");
    Require(summary.TechnicalProfileRecordCount == Total(ExtractionCounters.TechnicalProfileFiles) && summary.TechnicalEvidenceCount == Total(ExtractionCounters.TechnicalProperties), "The technical profile counts should equal the recount.");
    Require(summary.SidecarCount == Total(ExtractionCounters.SidecarType) && summary.SidecarTypeCounts.OrderBy(entry => entry.Key, StringComparer.Ordinal).SequenceEqual(Distribution(ExtractionCounters.SidecarType).OrderBy(entry => entry.Key, StringComparer.Ordinal)), "The sidecar counts should equal the recount.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static bool IsBareName(string value) => value.Length > 0 && value.IndexOfAny(['/', '\\']) < 0;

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

  private static string QueryPlan(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    command.Parameters.AddWithValue("$jobId", JobId);
    command.Parameters.AddWithValue("$stageId", "metadata_extraction");
    command.Parameters.AddWithValue("$subtaskId", SubtaskId);
    using var reader = command.ExecuteReader();
    var details = new List<string>();
    while (reader.Read())
    {
      details.Add(reader.GetString(3));
    }

    return string.Join("\n", details);
  }

  private static string FileCopyOf(string databasePath, PipelineWorkItem item) =>
          Scalar<string>(databasePath, $"SELECT file_copy_id FROM discovered_files WHERE id = '{item.DiscoveredFileId}';");
}
