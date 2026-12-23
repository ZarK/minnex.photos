using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What one batch of scan decisions is written for: the job, its source folder row and the Discover Files subtask.</summary>
public sealed record ScanWriteContext(
    string JobId,
    string JobSourceFolderId,
    string SubtaskId,
    string RootPath,
    string Now);

/// <summary>
/// Writes scan decisions inside the engine write transaction: new file copies
/// with their minnex items and first revisions, pending revisions of changed files, moves with path
/// history, found and missing states, history events, the discovered files of the job and its
/// counters. It returns one work item per new, changed or moved file, and per unchanged file whose last import
/// left work undone. Every write is guarded, so a decision that another scan made obsolete meanwhile writes nothing.
/// </summary>
public static class LibraryScanWriter
{
  /// <summary>
  /// Writes a batch of decisions in order and returns the work items to emit. The minnex items whose
  /// records the batch changed are added to <paramref name="changedMinnexItemIds"/> when given.
  /// </summary>
  /// <param name="pathChangedMinnexItemIds">
  /// When given, receives the minnex item of every decision about a known file copy whose observed path differs from the
  /// stored one, in its source folder or its letter case, whether or not the decision writes: their file name and folder
  /// are chosen again from the paths.
  /// </param>
  public static IReadOnlyList<EmittedItem> Apply(SqliteCommand command, ScanWriteContext context, IReadOnlyList<ScanDecision> decisions, ScanTally tally, ISet<string>? changedMinnexItemIds = null, ISet<string>? pathChangedMinnexItemIds = null)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(context);
    ArgumentNullException.ThrowIfNull(decisions);
    var emitted = new List<EmittedItem>();
    var refresh = new HashSet<string>(StringComparer.Ordinal);
    foreach (var decision in decisions)
    {
      if (pathChangedMinnexItemIds is not null
          && decision is { Copy: { } copy, Observation: { } observation }
          && PathDiffers(command, copy.Id, decision.SourceFolderId, observation.RelativePath))
      {
        pathChangedMinnexItemIds.Add(copy.MinnexItemId);
      }

      var item = decision.Outcome switch
      {
        ScanOutcome.New => WriteNew(command, context, decision),
        ScanOutcome.Unchanged => WriteUnchanged(command, context, decision),
        ScanOutcome.FoundAgain => WriteFoundAgain(command, context, decision, refresh),
        ScanOutcome.Changed => WriteChanged(command, context, decision, refresh),
        ScanOutcome.RetryPending => WriteRetryPending(command, context, decision, refresh),
        ScanOutcome.Moved or ScanOutcome.MovedChanged => WriteMoved(command, context, decision, refresh),
        ScanOutcome.Missing => WriteMissing(command, context, decision, refresh),
        ScanOutcome.NotMedia => WriteNotMedia(command, context, decision),
        ScanOutcome.NotMediaGone => ForgetNotMedia(command, decision),
        ScanOutcome.CatalogueFound => WriteCatalogueFound(command, decision),
        ScanOutcome.CatalogueGone => WriteCatalogueGone(command, decision),
        _ => null,
      };
      if (item is not null)
      {
        emitted.Add(item);
      }
    }

    foreach (var minnexItemId in refresh)
    {
      MinnexItems.Refresh(command, minnexItemId, context.Now);
    }

    if (changedMinnexItemIds is not null)
    {
      changedMinnexItemIds.UnionWith(refresh);
      foreach (var item in emitted)
      {
        if (item.MinnexItemId is { } minnexItemId)
        {
          changedMinnexItemIds.Add(minnexItemId);
        }
      }
    }

    AddCounts(command, context, tally);
    command.Parameters.Clear();
    return emitted;
  }

  /// <summary>Adds what a scan counted since its last write to the subtask's and the job source folder's counters.</summary>
  public static void AddCounts(SqliteCommand command, ScanWriteContext context, ScanTally delta)
  {
    ArgumentNullException.ThrowIfNull(command);
    SubtaskCounts.Add(command, context.SubtaskId, delta.ToCounts());
    AddJobSourceFolderCounts(command, context.JobSourceFolderId, delta);
  }

  /// <summary>Records the rename candidates of rule 6b on the new file copies' discovered files.</summary>
  public static void RecordRenameCandidates(SqliteCommand command, string jobId, IReadOnlyList<(string NewFileCopyId, string MissingFileCopyId)> candidates)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE discovered_files
        SET rename_candidate_file_copy_id = $missingFileCopyId
        WHERE job_id = $jobId AND file_copy_id = $newFileCopyId AND outcome = 'new';
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    var created = command.Parameters.Add("$newFileCopyId", SqliteType.Text);
    var missing = command.Parameters.Add("$missingFileCopyId", SqliteType.Text);
    foreach (var (newFileCopyId, missingFileCopyId) in candidates)
    {
      created.Value = newFileCopyId;
      missing.Value = missingFileCopyId;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>
  /// Whether a file copy is stored at another source folder or relative path than the one observed; the comparison is
  /// binary, so a change of letter case counts. A replaced file copy never differs.
  /// </summary>
  private static bool PathDiffers(SqliteCommand command, string fileCopyId, string sourceFolderId, string relativePath)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT EXISTS (SELECT 1 FROM file_copies WHERE id = $id AND state <> 'replaced'
            AND (source_folder_id <> $sourceFolderId OR relative_path <> $relativePath));
        """;
    command.Parameters.AddWithValue("$id", fileCopyId);
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$relativePath", relativePath);
    var differs = command.ExecuteScalar() is long flag && flag == 1;
    command.Parameters.Clear();
    return differs;
  }

  private static EmittedItem? WriteNew(SqliteCommand command, ScanWriteContext context, ScanDecision decision)
  {
    var observation = decision.Observation!;
    if (PresentCopyAt(command, decision.SourceFolderId, observation.FolderKey, observation.NameKey) is not null)
    {
      // Another scan found this file first.
      return null;
    }

    var fileCopyId = decision.NewFileCopyId!;
    var minnexItemId = decision.NewMinnexItemId!;
    var revisionId = decision.NewRevisionId!;
    MinnexItems.Insert(command, minnexItemId, fileCopyId, revisionId, PathKeys.Split(observation.RelativePath).Name, context.Now);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO file_copies (
            id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, availability,
            size, modified_time, fs_volume_id, fs_file_id, active_revision_id, first_seen_at, state_changed_at)
        VALUES (
            $id, $sourceFolderId, $relativePath, $folderKey, $nameKey, $fileFormat, $minnexItemId, 'present', $availability,
            $size, $modifiedTime, $volumeId, $fileId, $revisionId, $now, $now);
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, created_time, fs_file_id, observed_at)
        VALUES ($revisionId, $id, 1, 'active', $size, $modifiedTime, $createdTime, $fileId, $now);
        INSERT INTO file_copy_paths (file_copy_id, seq, source_folder_id, relative_path, first_seen_at)
        VALUES ($id, 1, $sourceFolderId, $relativePath, $now);
        """;
    command.Parameters.AddWithValue("$id", fileCopyId);
    command.Parameters.AddWithValue("$sourceFolderId", decision.SourceFolderId);
    command.Parameters.AddWithValue("$relativePath", observation.RelativePath);
    command.Parameters.AddWithValue("$folderKey", observation.FolderKey);
    command.Parameters.AddWithValue("$nameKey", observation.NameKey);
    command.Parameters.AddWithValue("$fileFormat", observation.FileFormat);
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.Parameters.AddWithValue("$availability", observation.CloudOnly ? "cloud_only" : "local");
    command.Parameters.AddWithValue("$size", observation.Size);
    command.Parameters.AddWithValue("$modifiedTime", observation.ModifiedTicks);
    command.Parameters.AddWithValue("$createdTime", (object?)observation.CreatedTicks ?? DBNull.Value);
    command.Parameters.AddWithValue("$volumeId", (object?)observation.VolumeId ?? DBNull.Value);
    command.Parameters.AddWithValue("$fileId", (object?)observation.FileId ?? DBNull.Value);
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$now", context.Now);
    command.ExecuteNonQuery();
    CompanionStamps.Write(command, fileCopyId, observation.CompanionStamp);
    return AddDiscoveredFile(command, context, decision.SourceFolderId, fileCopyId, revisionId, minnexItemId, "new", observation);
  }

  private static EmittedItem? WriteUnchanged(SqliteCommand command, ScanWriteContext context, ScanDecision decision)
  {
    var copy = decision.Copy!;
    var observation = decision.Observation!;

    // A new file id, a case-only rename or a new cloud availability; the scan writes nothing else for an unchanged file.
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE file_copies
        SET fs_file_id = COALESCE($fileId, fs_file_id),
            fs_volume_id = COALESCE($volumeId, fs_volume_id),
            relative_path = $relativePath,
            availability = $availability
        WHERE id = $id AND state = 'present';
        UPDATE file_copy_paths SET relative_path = $relativePath
        WHERE file_copy_id = $id AND left_at IS NULL AND relative_path <> $relativePath;
        """;
    BindFacts(command, copy.Id, observation);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    CompanionStamps.Write(command, copy.Id, observation.CompanionStamp);
    if (decision.CompanionChanged)
    {
      CopyFileFactsStore.ClearSwept(command, copy.Id);
    }

    // A file whose last import left a step blocked or failed, or beside which a file the metadata reader takes values from was
    // added, changed or removed, runs again with its active revision.
    return decision.Unfinished && copy.ActiveRevisionId is { } revisionId
        ? AddDiscoveredFile(command, context, decision.SourceFolderId, copy.Id, revisionId, copy.MinnexItemId, "unfinished", observation)
        : null;
  }

  private static EmittedItem? WriteFoundAgain(SqliteCommand command, ScanWriteContext context, ScanDecision decision, HashSet<string> refresh)
  {
    var copy = decision.Copy!;
    var observation = decision.Observation!;
    if (!SetPresent(command, copy.Id, observation, context.Now))
    {
      return null;
    }

    MinnexItems.AddEvent(command, copy.MinnexItemId, copy.Id, MinnexItemEventKinds.FoundAgain, new { relativePath = observation.RelativePath }, context.Now);
    refresh.Add(copy.MinnexItemId);
    CompanionStamps.Write(command, copy.Id, observation.CompanionStamp);
    if (decision.CompanionChanged)
    {
      CopyFileFactsStore.ClearSwept(command, copy.Id);
    }

    // A file beside the photo was added, changed or removed while it was gone: it runs again with its active revision.
    return decision.Unfinished && copy.ActiveRevisionId is { } revisionId
        ? AddDiscoveredFile(command, context, decision.SourceFolderId, copy.Id, revisionId, copy.MinnexItemId, "unfinished", observation)
        : null;
  }

  private static EmittedItem? WriteChanged(SqliteCommand command, ScanWriteContext context, ScanDecision decision, HashSet<string> refresh)
  {
    var copy = decision.Copy!;
    var observation = decision.Observation!;
    if (!SetPresent(command, copy.Id, observation, context.Now))
    {
      return null;
    }

    var revisionId = InsertPendingRevision(command, copy.Id, decision.NewRevisionId!, observation, context.Now);
    SetFileFormat(command, copy.Id, observation.FileFormat);
    CompanionStamps.Write(command, copy.Id, observation.CompanionStamp);
    MinnexItems.AddEvent(command, copy.MinnexItemId, copy.Id, MinnexItemEventKinds.Changed, new { revisionId, relativePath = observation.RelativePath, size = observation.Size }, context.Now);
    if (decision.FoundAgain)
    {
      MinnexItems.AddEvent(command, copy.MinnexItemId, copy.Id, MinnexItemEventKinds.FoundAgain, new { relativePath = observation.RelativePath }, context.Now);
      refresh.Add(copy.MinnexItemId);
    }

    return AddDiscoveredFile(command, context, decision.SourceFolderId, copy.Id, revisionId, copy.MinnexItemId, "changed", observation);
  }

  private static EmittedItem? WriteRetryPending(SqliteCommand command, ScanWriteContext context, ScanDecision decision, HashSet<string> refresh)
  {
    var copy = decision.Copy!;
    var observation = decision.Observation!;
    if (decision.FoundAgain)
    {
      if (!SetPresent(command, copy.Id, observation, context.Now))
      {
        return null;
      }

      MinnexItems.AddEvent(command, copy.MinnexItemId, copy.Id, MinnexItemEventKinds.FoundAgain, new { relativePath = observation.RelativePath }, context.Now);
      refresh.Add(copy.MinnexItemId);
    }

    CompanionStamps.Write(command, copy.Id, observation.CompanionStamp);
    if (decision.CompanionChanged)
    {
      CopyFileFactsStore.ClearSwept(command, copy.Id);
    }

    // A file beside the photo was added, changed or removed: the pending revision is read again, also where it was read.
    return AddDiscoveredFile(command, context, decision.SourceFolderId, copy.Id, copy.PendingRevisionId!, copy.MinnexItemId, decision.Unfinished ? "unfinished" : "changed", observation);
  }

  private static EmittedItem? WriteMoved(SqliteCommand command, ScanWriteContext context, ScanDecision decision, HashSet<string> refresh)
  {
    var copy = decision.Copy!;
    var observation = decision.Observation!;
    var from = ReadPath(command, copy.Id);
    if (from is null)
    {
      return null;
    }

    if (decision.DisplacedCopyId is { } displaced)
    {
      // The present file copy at the path leaves it; it becomes missing unless this scan finds it elsewhere.
      command.Parameters.Clear();
      command.CommandText = "UPDATE file_copies SET state = 'missing', state_changed_at = $now WHERE id = $id AND state = 'present';";
      command.Parameters.AddWithValue("$id", displaced);
      command.Parameters.AddWithValue("$now", context.Now);
      command.ExecuteNonQuery();
    }

    var holder = PresentCopyAt(command, decision.SourceFolderId, observation.FolderKey, observation.NameKey);
    if (holder is not null && holder != copy.Id)
    {
      return null;
    }

    command.Parameters.Clear();
    command.CommandText = """
        UPDATE file_copy_paths SET left_at = $now WHERE file_copy_id = $id AND left_at IS NULL;
        INSERT INTO file_copy_paths (file_copy_id, seq, source_folder_id, relative_path, first_seen_at)
        VALUES ($id, (SELECT COALESCE(MAX(seq), 0) + 1 FROM file_copy_paths WHERE file_copy_id = $id), $sourceFolderId, $relativePath, $now);
        UPDATE file_copies
        SET source_folder_id = $sourceFolderId,
            relative_path = $relativePath,
            folder_key = $folderKey,
            name_key = $nameKey,
            state_changed_at = CASE WHEN state = 'present' THEN state_changed_at ELSE $now END,
            state = 'present',
            size = $size,
            modified_time = $modifiedTime,
            fs_file_id = COALESCE($fileId, fs_file_id),
            fs_volume_id = COALESCE($volumeId, fs_volume_id),
            availability = $availability
        WHERE id = $id;
        """;
    BindFacts(command, copy.Id, observation);
    command.Parameters.AddWithValue("$sourceFolderId", decision.SourceFolderId);
    command.Parameters.AddWithValue("$folderKey", observation.FolderKey);
    command.Parameters.AddWithValue("$nameKey", observation.NameKey);
    command.Parameters.AddWithValue("$size", observation.Size);
    command.Parameters.AddWithValue("$modifiedTime", observation.ModifiedTicks);
    command.Parameters.AddWithValue("$now", context.Now);
    command.ExecuteNonQuery();
    CompanionStamps.Write(command, copy.Id, observation.CompanionStamp);
    if (decision.CompanionChanged)
    {
      CopyFileFactsStore.ClearSwept(command, copy.Id);
    }

    MinnexItems.AddEvent(command, copy.MinnexItemId, copy.Id, MinnexItemEventKinds.Moved, new
    {
      from = new { sourceFolderId = from.Value.SourceFolderId, relativePath = from.Value.RelativePath },
      to = new { sourceFolderId = decision.SourceFolderId, relativePath = observation.RelativePath },
      foundAgain = decision.FoundAgain,
    }, context.Now);
    refresh.Add(copy.MinnexItemId);

    if (decision.Outcome == ScanOutcome.MovedChanged)
    {
      var pending = InsertPendingRevision(command, copy.Id, decision.NewRevisionId!, observation, context.Now);
      SetFileFormat(command, copy.Id, observation.FileFormat);
      MinnexItems.AddEvent(command, copy.MinnexItemId, copy.Id, MinnexItemEventKinds.Changed, new { revisionId = pending, relativePath = observation.RelativePath, size = observation.Size }, context.Now);
      return AddDiscoveredFile(command, context, decision.SourceFolderId, copy.Id, pending, copy.MinnexItemId, "moved_changed", observation);
    }

    // A photo whose files beside it at the new place differ from those at the old place runs again, so they are read.
    var revision = copy.PendingRevisionId ?? copy.ActiveRevisionId;
    return revision is null
        ? null
        : AddDiscoveredFile(command, context, decision.SourceFolderId, copy.Id, revision, copy.MinnexItemId, decision.Unfinished ? "unfinished" : "moved", observation);
  }

  private static EmittedItem? WriteMissing(SqliteCommand command, ScanWriteContext context, ScanDecision decision, HashSet<string> refresh)
  {
    var copy = decision.Copy!;
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE file_copies SET state = 'missing', state_changed_at = $now
        WHERE id = $id AND state = 'present';
        """;
    command.Parameters.AddWithValue("$id", copy.Id);
    command.Parameters.AddWithValue("$now", context.Now);
    command.ExecuteNonQuery();
    MinnexItems.AddEvent(command, copy.MinnexItemId, copy.Id, MinnexItemEventKinds.Missing, new { relativePath = copy.RelativePath }, context.Now);
    refresh.Add(copy.MinnexItemId);
    return null;
  }

  /// <summary>
  /// Records a new file with a media extension whose first bytes hold no photo or video, so the next scan reads it again
  /// only when its size or time changed. Nothing is written when a file copy is present at its path.
  /// </summary>
  private static EmittedItem? WriteNotMedia(SqliteCommand command, ScanWriteContext context, ScanDecision decision)
  {
    var observation = decision.Observation!;
    if (PresentCopyAt(command, decision.SourceFolderId, observation.FolderKey, observation.NameKey) is not null)
    {
      return null;
    }

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO not_media_files (source_folder_id, folder_key, name_key, relative_path, size, modified_time, checked_at, reason)
        VALUES ($sourceFolderId, $folderKey, $nameKey, $relativePath, $size, $modifiedTime, $now, $reason)
        ON CONFLICT (source_folder_id, folder_key, name_key) DO UPDATE SET
            relative_path = excluded.relative_path,
            size = excluded.size,
            modified_time = excluded.modified_time,
            checked_at = excluded.checked_at,
            reason = excluded.reason;
        """;
    command.Parameters.AddWithValue("$sourceFolderId", decision.SourceFolderId);
    command.Parameters.AddWithValue("$folderKey", observation.FolderKey);
    command.Parameters.AddWithValue("$nameKey", observation.NameKey);
    command.Parameters.AddWithValue("$relativePath", observation.RelativePath);
    command.Parameters.AddWithValue("$size", observation.Size);
    command.Parameters.AddWithValue("$modifiedTime", observation.ModifiedTicks);
    command.Parameters.AddWithValue("$now", context.Now);
    command.Parameters.AddWithValue("$reason", decision.NotMediaReason ?? string.Empty);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    return null;
  }

  /// <summary>Forgets a recorded file that holds no photo or video: it is gone, or it changed and is read again.</summary>
  private static EmittedItem? ForgetNotMedia(SqliteCommand command, ScanDecision decision)
  {
    var row = decision.NotMedia!;
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM not_media_files WHERE source_folder_id = $sourceFolderId AND folder_key = $folderKey AND name_key = $nameKey;";
    command.Parameters.AddWithValue("$sourceFolderId", decision.SourceFolderId);
    command.Parameters.AddWithValue("$folderKey", row.FolderKey);
    command.Parameters.AddWithValue("$nameKey", row.NameKey);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    return null;
  }

  /// <summary>Stores the format a changed file's content gives.</summary>
  private static void SetFileFormat(SqliteCommand command, string fileCopyId, string fileFormat)
  {
    command.Parameters.Clear();
    command.CommandText = "UPDATE file_copies SET file_format = $fileFormat WHERE id = $id AND file_format <> $fileFormat;";
    command.Parameters.AddWithValue("$id", fileCopyId);
    command.Parameters.AddWithValue("$fileFormat", fileFormat);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// Adds the next revision of a file copy as pending. Earlier pending revisions whose checks never
  /// finished are removed with the outputs already written for them; they were never used.
  /// </summary>
  private static string InsertPendingRevision(SqliteCommand command, string fileCopyId, string revisionId, ScanObservation observation, string now)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT id FROM file_copy_revisions WHERE file_copy_id = $fileCopyId AND state = 'pending';";
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    var earlier = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        earlier.Add(reader.GetString(0));
      }
    }

    foreach (var pending in earlier)
    {
      RevisionOutputs.Delete(command, pending);
    }

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, created_time, fs_file_id, observed_at)
        VALUES ($id, $fileCopyId, (SELECT COALESCE(MAX(seq), 0) + 1 FROM file_copy_revisions WHERE file_copy_id = $fileCopyId), 'pending',
                $size, $modifiedTime, $createdTime, $fileId, $now);
        """;
    command.Parameters.AddWithValue("$id", revisionId);
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$size", observation.Size);
    command.Parameters.AddWithValue("$modifiedTime", observation.ModifiedTicks);
    command.Parameters.AddWithValue("$createdTime", (object?)observation.CreatedTicks ?? DBNull.Value);
    command.Parameters.AddWithValue("$fileId", (object?)observation.FileId ?? DBNull.Value);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    return revisionId;
  }

  /// <summary>Makes a file copy present with the observed facts. False when it no longer exists.</summary>
  private static bool SetPresent(SqliteCommand command, string fileCopyId, ScanObservation observation, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE file_copies
        SET state_changed_at = CASE WHEN state = 'present' THEN state_changed_at ELSE $now END,
            state = 'present',
            size = $size,
            modified_time = $modifiedTime,
            relative_path = $relativePath,
            fs_file_id = COALESCE($fileId, fs_file_id),
            fs_volume_id = COALESCE($volumeId, fs_volume_id),
            availability = $availability
        WHERE id = $id AND state <> 'replaced';
        """;
    BindFacts(command, fileCopyId, observation);
    command.Parameters.AddWithValue("$size", observation.Size);
    command.Parameters.AddWithValue("$modifiedTime", observation.ModifiedTicks);
    command.Parameters.AddWithValue("$now", now);
    var updated = command.ExecuteNonQuery() == 1;
    command.Parameters.Clear();
    return updated;
  }

  private static void BindFacts(SqliteCommand command, string fileCopyId, ScanObservation observation)
  {
    command.Parameters.AddWithValue("$id", fileCopyId);
    command.Parameters.AddWithValue("$fileId", (object?)observation.FileId ?? DBNull.Value);
    command.Parameters.AddWithValue("$volumeId", (object?)observation.VolumeId ?? DBNull.Value);
    command.Parameters.AddWithValue("$relativePath", observation.RelativePath);
    command.Parameters.AddWithValue("$availability", observation.CloudOnly ? "cloud_only" : "local");
  }

  private static string? PresentCopyAt(SqliteCommand command, string sourceFolderId, string folderKey, string nameKey)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT id FROM file_copies
        WHERE source_folder_id = $sourceFolderId AND folder_key = $folderKey AND name_key = $nameKey AND state = 'present';
        """;
    command.Parameters.AddWithValue("$sourceFolderId", sourceFolderId);
    command.Parameters.AddWithValue("$folderKey", folderKey);
    command.Parameters.AddWithValue("$nameKey", nameKey);
    var id = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    return id;
  }

  private static (string SourceFolderId, string RelativePath)? ReadPath(SqliteCommand command, string fileCopyId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT source_folder_id, relative_path FROM file_copies WHERE id = $id AND state <> 'replaced';";
    command.Parameters.AddWithValue("$id", fileCopyId);
    using var reader = command.ExecuteReader();
    var path = reader.Read() ? (reader.GetString(0), reader.GetString(1)) : ((string, string)?)null;
    reader.Close();
    command.Parameters.Clear();
    return path;
  }

  /// <summary>
  /// Records the discovered file of one outcome and returns its work item. A file copy that this
  /// job already has a discovered file for (a file renamed during the scan and seen twice) keeps
  /// its first one, which the work item reads with the file copy's current path.
  /// </summary>
  private static EmittedItem? AddDiscoveredFile(
      SqliteCommand command,
      ScanWriteContext context,
      string sourceFolderId,
      string fileCopyId,
      string revisionId,
      string minnexItemId,
      string outcome,
      ScanObservation observation)
  {
    var discoveredFileId = $"discovered_file_{Guid.NewGuid():N}";
    var modifiedDate = FileTimes.Format(observation.ModifiedTicks);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO discovered_files (
            id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
        VALUES ($id, $jobId, $jobSourceFolderId, $fileCopyId, $revisionId, $outcome, $relativePath, $fileSize, $fileModifiedDate, $fileFormat, $now)
        ON CONFLICT (job_id, file_copy_id) DO NOTHING
        RETURNING id;
        """;
    command.Parameters.AddWithValue("$id", discoveredFileId);
    command.Parameters.AddWithValue("$jobId", context.JobId);
    command.Parameters.AddWithValue("$jobSourceFolderId", context.JobSourceFolderId);
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$outcome", outcome);
    command.Parameters.AddWithValue("$relativePath", observation.RelativePath);
    command.Parameters.AddWithValue("$fileSize", observation.Size);
    command.Parameters.AddWithValue("$fileModifiedDate", modifiedDate);
    command.Parameters.AddWithValue("$fileFormat", observation.FileFormat);
    command.Parameters.AddWithValue("$now", context.Now);
    var inserted = command.ExecuteScalar() is string;
    command.Parameters.Clear();
    if (!inserted)
    {
      return null;
    }

    return new EmittedItem(observation.AbsolutePath, discoveredFileId, minnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [PipelineReferenceStages.DiscoveredFilePathField.Value] = observation.AbsolutePath,
      [PipelineReferenceStages.FileSizeField.Value] = observation.Size.ToString(CultureInfo.InvariantCulture),
      [PipelineReferenceStages.FileModifiedDateField.Value] = modifiedDate,
      [PipelineReferenceStages.FileFormatField.Value] = observation.FileFormat,
      [PipelineReferenceStages.SourceFolderIdField.Value] = sourceFolderId,
      [PipelineReferenceStages.RelativePathField.Value] = observation.RelativePath,
      [PipelineReferenceStages.FileCopyIdField.Value] = fileCopyId,
      [PipelineReferenceStages.RevisionIdField.Value] = revisionId,
      [PipelineReferenceStages.MinnexItemIdField.Value] = minnexItemId,
    });
  }

  private static void AddJobSourceFolderCounts(SqliteCommand command, string jobSourceFolderId, ScanTally tally)
  {
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE job_source_folders
        SET checked = checked + $checked,
            unchanged = unchanged + $unchanged,
            new_files = new_files + $new,
            changed = changed + $changed,
            moved = moved + $moved,
            missing = missing + $missing,
            found_again = found_again + $foundAgain
        WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$id", jobSourceFolderId);
    command.Parameters.AddWithValue("$checked", tally.Checked);
    command.Parameters.AddWithValue("$unchanged", tally.Unchanged);
    command.Parameters.AddWithValue("$new", tally.New);
    command.Parameters.AddWithValue("$changed", tally.Changed);
    command.Parameters.AddWithValue("$moved", tally.Moved);
    command.Parameters.AddWithValue("$missing", tally.Missing);
    command.Parameters.AddWithValue("$foundAgain", tally.FoundAgain);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  private static EmittedItem? WriteCatalogueFound(SqliteCommand command, ScanDecision decision)
  {
    if (decision.CatalogueRelativePath is not null && !string.IsNullOrEmpty(decision.CatalogueKind))
    {
      Catalogues.Upsert(command, decision.SourceFolderId, decision.CatalogueRelativePath, decision.CatalogueKind);
    }

    return null;
  }

  private static EmittedItem? WriteCatalogueGone(SqliteCommand command, ScanDecision decision)
  {
    if (decision.CatalogueRelativePath is not null)
    {
      Catalogues.Delete(command, decision.SourceFolderId, decision.CatalogueRelativePath);
    }

    return null;
  }

  internal sealed record CatalogueOutsideTarget(
      string SourceFolderId,
      string RelativePath,
      string FolderName,
      string Kind,
      IReadOnlyList<string> OutsidePaths,
      bool StampChanged = false,
      bool RecoverWarnings = false);

  internal static string BuildCatalogueCatchUpSql(bool hasCandidateNames, bool includeExistingCatalogues)
  {
    const string ActiveExtractionSubquery = """
        EXISTS (
            SELECT 1
            FROM discovered_files AS df
            JOIN job_subtask_items AS i ON i.discovered_file_id = df.id AND i.job_id = df.job_id
            JOIN job_subtasks AS st ON st.id = i.subtask_id AND st.stage_id = 'metadata_extraction'
            WHERE df.job_id = $jobId
              AND df.file_copy_id = c.id
              AND (i.state IN ('active', 'completed') OR i.started_at IS NOT NULL)
        )
        """;

    if (hasCandidateNames && !includeExistingCatalogues)
    {
      return $"""
          SELECT c.id, c.source_folder_id, c.relative_path, c.active_revision_id, c.minnex_item_id,
                 c.size, c.modified_time, c.file_format, l.root_path, s.ignores_case,
                 e.revision_id IS NOT NULL,
                 CASE WHEN e.revision_id IS NOT NULL THEN json_extract(e.doc, '$.catalogues') ELSE NULL END,
                 {ActiveExtractionSubquery}
          FROM file_copies AS c
          JOIN source_folders AS s ON s.id = c.source_folder_id AND s.retired_into_id IS NULL
          JOIN source_folder_locations AS l ON l.source_folder_id = c.source_folder_id AND l.host_id = $hostId
          LEFT JOIN file_evidence AS e ON e.revision_id = c.active_revision_id
          WHERE c.state = 'present'
            AND c.active_revision_id IS NOT NULL
            AND c.name_key IN (SELECT value FROM json_each($candidateNames))
            AND (
                (s.ignores_case = 1 AND c.name_key IN (SELECT value FROM json_each($upperNames)))
                OR (s.ignores_case = 0 AND c.name_key IN (SELECT value FROM json_each($exactNames)))
            )
          ORDER BY c.id;
          """;
    }

    if (!hasCandidateNames && includeExistingCatalogues)
    {
      return $"""
          SELECT c.id, c.source_folder_id, c.relative_path, c.active_revision_id, c.minnex_item_id,
                 c.size, c.modified_time, c.file_format, l.root_path, s.ignores_case,
                 1,
                 json_extract(e.doc, '$.catalogues'),
                 {ActiveExtractionSubquery}
          FROM file_evidence AS e
          CROSS JOIN file_copies AS c ON c.active_revision_id = e.revision_id
          JOIN source_folders AS s ON s.id = c.source_folder_id AND s.retired_into_id IS NULL
          JOIN source_folder_locations AS l ON l.source_folder_id = c.source_folder_id AND l.host_id = $hostId
          WHERE json_array_length(e.doc, '$.catalogues') > 0
            AND c.state = 'present'
            AND c.active_revision_id IS NOT NULL
          ORDER BY c.id;
          """;
    }

    return $"""
        WITH matched_copies(id) AS (
            SELECT c.id
            FROM file_copies AS c
            JOIN source_folders AS s ON s.id = c.source_folder_id AND s.retired_into_id IS NULL
            WHERE c.state = 'present'
              AND c.active_revision_id IS NOT NULL
              AND c.name_key IN (SELECT value FROM json_each($candidateNames))
              AND (
                  (s.ignores_case = 1 AND c.name_key IN (SELECT value FROM json_each($upperNames)))
                  OR (s.ignores_case = 0 AND c.name_key IN (SELECT value FROM json_each($exactNames)))
              )
            UNION
            SELECT c.id
            FROM file_evidence AS e
            CROSS JOIN file_copies AS c ON c.active_revision_id = e.revision_id
            WHERE json_array_length(e.doc, '$.catalogues') > 0
              AND c.state = 'present'
              AND c.active_revision_id IS NOT NULL
        )
        SELECT c.id, c.source_folder_id, c.relative_path, c.active_revision_id, c.minnex_item_id,
               c.size, c.modified_time, c.file_format, l.root_path, s.ignores_case,
               e.revision_id IS NOT NULL,
               CASE WHEN e.revision_id IS NOT NULL THEN json_extract(e.doc, '$.catalogues') ELSE NULL END,
               {ActiveExtractionSubquery}
        FROM matched_copies AS m
        JOIN file_copies AS c ON c.id = m.id
        JOIN source_folders AS s ON s.id = c.source_folder_id AND s.retired_into_id IS NULL
        JOIN source_folder_locations AS l ON l.source_folder_id = c.source_folder_id AND l.host_id = $hostId
        LEFT JOIN file_evidence AS e ON e.revision_id = c.active_revision_id
        ORDER BY c.id;
        """;
  }

  /// <summary>
  /// For referenced originals outside listed catalogues whose active revision was extracted without a record of that
  /// catalogue, whose catalogue changed since the last scan, whose prior unreadable warning can now be recovered, or
  /// that are still awaiting extraction from an earlier batch before the catalogue committed, emits one more Extract
  /// Metadata and Resolve Metadata work item in the same job.
  /// </summary>
  internal static IReadOnlyList<EmittedItem> EmitCatalogueCatchUp(
      SqliteCommand command,
      ScanWriteContext context,
      IReadOnlyList<CatalogueOutsideTarget> targets)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(context);
    if (targets.Count == 0)
    {
      return Array.Empty<EmittedItem>();
    }

    var upperNames = new HashSet<string>(StringComparer.Ordinal);
    var exactNames = new HashSet<string>(StringComparer.Ordinal);
    var candidateNames = new HashSet<string>(StringComparer.Ordinal);
    foreach (var target in targets)
    {
      foreach (var outsidePath in target.OutsidePaths)
      {
        if (!CatalogueReaders.TryNormalizeSafePath(outsidePath, out var normalized))
        {
          continue;
        }

        var (_, fileName) = PathKeys.Split(normalized);
        if (fileName.Length == 0)
        {
          continue;
        }

        var upper = PathKeys.Key(fileName, ignoresCase: true);
        var exact = PathKeys.Key(fileName, ignoresCase: false);
        upperNames.Add(upper);
        exactNames.Add(exact);
        candidateNames.Add(upper);
        candidateNames.Add(exact);
      }
    }

    var hasCandidateNames = candidateNames.Count > 0;
    var includeExistingCatalogues = targets.Any(target => target.StampChanged || target.RecoverWarnings);
    if (!hasCandidateNames && !includeExistingCatalogues)
    {
      return Array.Empty<EmittedItem>();
    }

    var candidates = new List<(
        string FileCopyId,
        string SourceFolderId,
        string RelativePath,
        string RevisionId,
        string MinnexItemId,
        long Size,
        long ModifiedTicks,
        string FileFormat,
        string RootPath,
        bool IgnoresCase,
        bool HasEvidence,
        string? CataloguesJson,
        bool HasActiveExtraction)>();

    command.Parameters.Clear();
    command.CommandText = BuildCatalogueCatchUpSql(hasCandidateNames, includeExistingCatalogues);
    command.Parameters.AddWithValue("$hostId", LibraryHost.Id);
    command.Parameters.AddWithValue("$jobId", context.JobId);
    if (hasCandidateNames)
    {
      command.Parameters.AddWithValue("$candidateNames", JsonSerializer.Serialize(candidateNames));
      command.Parameters.AddWithValue("$upperNames", JsonSerializer.Serialize(upperNames));
      command.Parameters.AddWithValue("$exactNames", JsonSerializer.Serialize(exactNames));
    }

    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        candidates.Add((
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetInt64(9) != 0,
            reader.GetInt64(10) != 0,
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.GetInt64(12) != 0));
      }
    }

    var emitted = new List<EmittedItem>();
    foreach (var candidate in candidates)
    {
      var needsCatchUp = false;
      foreach (var target in targets)
      {
        var sameSourceFolder = string.Equals(target.SourceFolderId, candidate.SourceFolderId, StringComparison.Ordinal);
        var (hasRead, hasWarning) = ReadCatalogueStatus(candidate.CataloguesJson, target.FolderName, target.Kind);
        if (sameSourceFolder && IsInsideCatalogue(target.RelativePath, candidate.RelativePath, candidate.IgnoresCase))
        {
          if (!target.StampChanged && target.RecoverWarnings && hasWarning && (candidate.HasEvidence || candidate.HasActiveExtraction))
          {
            needsCatchUp = true;
            break;
          }

          continue;
        }

        var matched = false;
        foreach (var outsidePath in target.OutsidePaths)
        {
          if (CatalogueReaders.MatchesOutsidePath(target.RelativePath, outsidePath, candidate.RelativePath, candidate.IgnoresCase, sameSourceFolder))
          {
            matched = true;
            break;
          }
        }

        if (target.StampChanged)
        {
          if ((matched || hasRead || hasWarning) && (candidate.HasEvidence || candidate.HasActiveExtraction))
          {
            needsCatchUp = true;
            break;
          }

          continue;
        }

        if (target.RecoverWarnings && hasWarning && (candidate.HasEvidence || candidate.HasActiveExtraction))
        {
          needsCatchUp = true;
          break;
        }

        if (!matched)
        {
          continue;
        }

        var alreadyExtractedWithoutCatalogue = candidate.HasEvidence && !hasRead;
        var extractionInFlightWithoutEvidence = !candidate.HasEvidence && candidate.HasActiveExtraction;
        if (alreadyExtractedWithoutCatalogue || extractionInFlightWithoutEvidence)
        {
          needsCatchUp = true;
          break;
        }
      }

      if (!needsCatchUp)
      {
        continue;
      }

      var absolutePath = PathKeys.ToAbsolute(candidate.RootPath, candidate.RelativePath);
      var modifiedDate = FileTimes.Format(candidate.ModifiedTicks);
      var discoveredFileId = UpsertUnfinishedDiscoveredFile(
          command,
          context,
          candidate.FileCopyId,
          candidate.RevisionId,
          candidate.RelativePath,
          candidate.Size,
          modifiedDate,
          candidate.FileFormat);
      emitted.Add(new EmittedItem(absolutePath, discoveredFileId, candidate.MinnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [PipelineReferenceStages.DiscoveredFilePathField.Value] = absolutePath,
        [PipelineReferenceStages.FileSizeField.Value] = candidate.Size.ToString(CultureInfo.InvariantCulture),
        [PipelineReferenceStages.FileModifiedDateField.Value] = modifiedDate,
        [PipelineReferenceStages.FileFormatField.Value] = candidate.FileFormat,
        [PipelineReferenceStages.SourceFolderIdField.Value] = candidate.SourceFolderId,
        [PipelineReferenceStages.RelativePathField.Value] = candidate.RelativePath,
        [PipelineReferenceStages.FileCopyIdField.Value] = candidate.FileCopyId,
        [PipelineReferenceStages.RevisionIdField.Value] = candidate.RevisionId,
        [PipelineReferenceStages.MinnexItemIdField.Value] = candidate.MinnexItemId,
      }));
    }

    command.Parameters.Clear();
    return emitted;
  }

  private static bool IsInsideCatalogue(string catalogueRelativePath, string fileRelativePath, bool ignoresCase)
  {
    if (catalogueRelativePath.Length == 0)
    {
      return true;
    }

    var prefixKey = PathKeys.Key(catalogueRelativePath, ignoresCase) + "/";
    return PathKeys.Key(fileRelativePath, ignoresCase).StartsWith(prefixKey, StringComparison.Ordinal);
  }

  private static (bool HasRead, bool HasWarning) ReadCatalogueStatus(string? cataloguesJson, string folderName, string kind)
  {
    if (string.IsNullOrWhiteSpace(cataloguesJson))
    {
      return (false, false);
    }

    try
    {
      using var doc = JsonDocument.Parse(cataloguesJson);
      if (doc.RootElement.ValueKind != JsonValueKind.Array)
      {
        return (false, false);
      }

      var hasRead = false;
      var hasWarning = false;
      foreach (var item in doc.RootElement.EnumerateArray())
      {
        if (item.ValueKind != JsonValueKind.Object)
        {
          continue;
        }

        var itemKind = item.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        var itemName = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        if (!string.Equals(itemKind, kind, StringComparison.Ordinal)
            || !string.Equals(itemName, folderName, StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }

        var status = item.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        if (string.Equals(status, "read", StringComparison.Ordinal))
        {
          hasRead = true;
        }
        else if (string.Equals(status, "warning", StringComparison.Ordinal))
        {
          hasWarning = true;
        }
      }

      return (hasRead, hasWarning);
    }
    catch (JsonException)
    {
      return (false, false);
    }
  }

  private static string UpsertUnfinishedDiscoveredFile(
      SqliteCommand command,
      ScanWriteContext context,
      string fileCopyId,
      string revisionId,
      string relativePath,
      long size,
      string modifiedDate,
      string fileFormat)
  {
    var newId = $"discovered_file_{Guid.NewGuid():N}";
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO discovered_files (
            id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
        VALUES ($id, $jobId, $jobSourceFolderId, $fileCopyId, $revisionId, 'unfinished', $relativePath, $fileSize, $fileModifiedDate, $fileFormat, $now)
        ON CONFLICT (job_id, file_copy_id) DO UPDATE SET
            outcome = 'unfinished',
            revision_id = excluded.revision_id
        RETURNING id;
        """;
    command.Parameters.AddWithValue("$id", newId);
    command.Parameters.AddWithValue("$jobId", context.JobId);
    command.Parameters.AddWithValue("$jobSourceFolderId", context.JobSourceFolderId);
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$relativePath", relativePath);
    command.Parameters.AddWithValue("$fileSize", size);
    command.Parameters.AddWithValue("$fileModifiedDate", modifiedDate);
    command.Parameters.AddWithValue("$fileFormat", fileFormat);
    command.Parameters.AddWithValue("$now", context.Now);
    var id = (string)command.ExecuteScalar()!;
    command.Parameters.Clear();
    return id;
  }
}
