using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What a check did to a revision.</summary>
public enum RevisionCheckResult
{
  /// <summary>The revision is not pending: an active first revision, or one another check settled.</summary>
  NotPending,

  /// <summary>This check passed; the revision waits for the other check.</summary>
  Passed,

  /// <summary>This check passed after the other one: the revision is now active.</summary>
  Activated,

  /// <summary>The revision failed a check; the file copy keeps its active revision.</summary>
  Damaged,

  /// <summary>The content equals the active revision's; the revision was removed.</summary>
  Discarded,

  /// <summary>
  /// A different photo: the file copy was closed as replaced, and the revision became the first
  /// revision of a new file copy at the same path in a new minnex item.
  /// </summary>
  Replaced,
}

/// <param name="ThumbnailFiles">Tier files of revisions this change removed; delete them once the write committed.</param>
public sealed record RevisionCheckOutcome(RevisionCheckResult Result, IReadOnlyList<string> ThumbnailFiles)
{
  public static RevisionCheckOutcome Of(RevisionCheckResult result) => new(result, Array.Empty<string>());
}

/// <summary>
/// The byte checks, picture checks and activation of pending revisions. A pending
/// revision becomes active only when both checks passed, in the write of whichever finished last;
/// until then nothing uses it. Every method runs on the caller's command inside the engine write
/// transaction, and re-reads the revision state, so a check that finds the revision already
/// settled completes without effect.
/// </summary>
public static class RevisionChecks
{
  /// <summary>Formats whose last bytes are always structure, so a zero-filled end means an interrupted write.</summary>
  public static readonly IReadOnlySet<string> TrailingStructureFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
  {
    "jpg", "jpeg", "jpe", "png", "gif", "webp", "heic", "heif",
  };

  /// <summary>More zero bytes than this at the end of such a file make its revision damaged.</summary>
  public const long TrailingZeroLimit = 64 * 1024;

  /// <summary>The state of a revision and of its file copy, read inside the write transaction.</summary>
  public static RevisionState? Read(SqliteCommand command, string revisionId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT r.state, r.file_copy_id, c.active_revision_id, c.minnex_item_id, r.bytes_checked_at, r.picture_checked_at, c.state
        FROM file_copy_revisions AS r
        JOIN file_copies AS c ON c.id = r.file_copy_id
        WHERE r.id = $id;
        """;
    command.Parameters.AddWithValue("$id", revisionId);
    using var reader = command.ExecuteReader();
    var state = reader.Read()
        ? new RevisionState(
            revisionId,
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            !reader.IsDBNull(4),
            !reader.IsDBNull(5),
            reader.GetString(6))
        : null;
    reader.Close();
    command.Parameters.Clear();
    return state;
  }

  /// <summary>
  /// The byte checks of Fingerprint for a pending revision: equal content to the
  /// active revision discards it; an empty file, a read that ended before the observed size or a
  /// zero-filled end of a structured format damages it; otherwise it passes. A read that an access
  /// error stopped is busy and never reaches these checks.
  /// </summary>
  /// <param name="partial">The read reached the end of the file before the size the scan observed.</param>
  public static RevisionCheckOutcome CheckBytes(
      SqliteCommand command,
      string revisionId,
      string fileFormat,
      long bytesHashed,
      bool partial,
      long trailingZeroBytes,
      string contentHashHex,
      string now)
  {
    var state = Read(command, revisionId);
    if (state is null || state.State != FileCopyRevisions.Pending || state.ActiveRevisionId is null)
    {
      return RevisionCheckOutcome.Of(RevisionCheckResult.NotPending);
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT content_hash_hex FROM fingerprints WHERE revision_id = $activeRevisionId AND hash_status = 'complete';";
    command.Parameters.AddWithValue("$activeRevisionId", state.ActiveRevisionId);
    var activeHash = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    if (!partial && activeHash is not null && string.Equals(activeHash, contentHashHex, StringComparison.Ordinal))
    {
      // Only the file times changed: the file copy keeps its facts from the scan, and no further work runs.
      return new RevisionCheckOutcome(RevisionCheckResult.Discarded, RevisionOutputs.Delete(command, revisionId));
    }

    var problem = bytesHashed == 0 ? "empty"
        : partial ? "partial"
        : trailingZeroBytes > TrailingZeroLimit && TrailingStructureFormats.Contains(fileFormat) ? "trailing_zeros"
        : null;
    if (problem is not null)
    {
      Damage(command, state, problem, now);
      return RevisionCheckOutcome.Of(RevisionCheckResult.Damaged);
    }

    return Pass(command, state, bytes: true, now);
  }

  /// <summary>
  /// The picture checks of Generate Thumbnails for a pending revision: a decode
  /// failure where the active revision decoded damages it, a different photo replaces the file
  /// copy, the same photo passes.
  /// </summary>
  public static RevisionCheckOutcome CheckPicture(SqliteCommand command, string revisionId, SamePhotoVerdict verdict, string now)
  {
    var state = Read(command, revisionId);
    if (state is null || state.State != FileCopyRevisions.Pending || state.ActiveRevisionId is null)
    {
      return RevisionCheckOutcome.Of(RevisionCheckResult.NotPending);
    }

    switch (verdict)
    {
      case SamePhotoVerdict.Undecodable:
        Damage(command, state, "undecodable", now);
        return RevisionCheckOutcome.Of(RevisionCheckResult.Damaged);
      case SamePhotoVerdict.DifferentPhoto:
        Replace(command, state, now);
        return RevisionCheckOutcome.Of(RevisionCheckResult.Replaced);
      default:
        return Pass(command, state, bytes: false, now);
    }
  }

  /// <summary>Counts a damaged or replaced revision on the subtask whose check decided it, for the job's overview.</summary>
  public static void CountOutcome(SqliteCommand command, string subtaskId, RevisionCheckResult result)
  {
    var counter = result switch
    {
      RevisionCheckResult.Damaged => "damaged",
      RevisionCheckResult.Replaced => "replaced",
      _ => null,
    };
    if (counter is not null)
    {
      SubtaskCounts.Add(command, subtaskId, new[] { new SubtaskCount(counter, string.Empty, 1) });
    }
  }

  private static RevisionCheckOutcome Pass(SqliteCommand command, RevisionState state, bool bytes, string now)
  {
    command.Parameters.Clear();
    command.CommandText = bytes
        ? "UPDATE file_copy_revisions SET bytes_checked_at = $now WHERE id = $id;"
        : "UPDATE file_copy_revisions SET picture_checked_at = $now WHERE id = $id;";
    command.Parameters.AddWithValue("$id", state.RevisionId);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    var otherDone = bytes ? state.PictureChecked : state.BytesChecked;
    return otherDone
        ? new RevisionCheckOutcome(RevisionCheckResult.Activated, Activate(command, state, now))
        : RevisionCheckOutcome.Of(RevisionCheckResult.Passed);
  }

  /// <summary>
  /// Makes a pending revision the active one: the earlier active revision is superseded, keeping
  /// its facts, evidence and hashes while its thumbnails and resolution go; the file copy's
  /// resolution becomes the one resolved for this revision; the minnex item shows it when the file
  /// copy is the one it shows.
  /// </summary>
  private static IReadOnlyList<string> Activate(SqliteCommand command, RevisionState state, string now)
  {
    var removedFiles = state.ActiveRevisionId is { } superseded ? RevisionOutputs.DeleteThumbnails(command, superseded) : Array.Empty<string>();
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE file_copy_revisions SET state = 'superseded' WHERE id = $previousId AND state = 'active';
        UPDATE file_copy_revisions SET state = 'active' WHERE id = $id;
        UPDATE file_copies SET active_revision_id = $id WHERE id = $fileCopyId;
        DELETE FROM file_copy_resolutions WHERE revision_id = $previousId;
        DELETE FROM file_copy_provenance WHERE revision_id = $previousId;
        UPDATE minnex_items SET shown_revision_id = $id WHERE id = $minnexItemId AND shown_revision_id IS $previousId;
        """;
    command.Parameters.AddWithValue("$id", state.RevisionId);
    command.Parameters.AddWithValue("$previousId", (object?)state.ActiveRevisionId ?? DBNull.Value);
    command.Parameters.AddWithValue("$fileCopyId", state.FileCopyId);
    command.Parameters.AddWithValue("$minnexItemId", state.MinnexItemId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    FileCopyResolutionStore.ApplyToMinnexItem(command, state.FileCopyId, state.RevisionId, now);
    MinnexItems.Refresh(command, state.MinnexItemId, now);
    return removedFiles;
  }

  private static void Damage(SqliteCommand command, RevisionState state, string problem, string now)
  {
    command.Parameters.Clear();
    command.CommandText = "UPDATE file_copy_revisions SET state = 'damaged', problem = $problem WHERE id = $id;";
    command.Parameters.AddWithValue("$id", state.RevisionId);
    command.Parameters.AddWithValue("$problem", problem);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    MinnexItems.AddEvent(command, state.MinnexItemId, state.FileCopyId, MinnexItemEventKinds.Damaged, new { revisionId = state.RevisionId, problem }, now);
    MinnexItems.Refresh(command, state.MinnexItemId, now);
  }

  /// <summary>
  /// Closes the file copy as replaced, keeping its active revision, user intent and minnex item,
  /// and makes the pending revision the first, active revision of a new file copy at the same path
  /// in a new minnex item.
  /// </summary>
  private static void Replace(SqliteCommand command, RevisionState state, string now)
  {
    var fileCopyId = $"file_copy_{Guid.NewGuid():N}";
    var minnexItemId = $"{MinnexItems.IdPrefix}{Guid.NewGuid():N}";
    command.Parameters.Clear();
    command.CommandText = "SELECT relative_path FROM file_copies WHERE id = $id;";
    command.Parameters.AddWithValue("$id", state.FileCopyId);
    var relativePath = (string)command.ExecuteScalar()!;
    command.Parameters.Clear();
    command.CommandText = "UPDATE file_copies SET state = 'replaced', state_changed_at = $now WHERE id = $id;";
    command.Parameters.AddWithValue("$id", state.FileCopyId);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();

    MinnexItems.Insert(command, minnexItemId, fileCopyId, state.RevisionId, PathKeys.Split(relativePath).Name, now);
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO file_copies (
            id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, availability,
            size, modified_time, fs_volume_id, fs_file_id, active_revision_id, first_seen_at, state_changed_at)
        SELECT $newId, c.source_folder_id, c.relative_path, c.folder_key, c.name_key, c.file_format, $minnexItemId, 'present', c.availability,
               r.size, r.modified_time, c.fs_volume_id, r.fs_file_id, r.id, $now, $now
        FROM file_copies AS c
        JOIN file_copy_revisions AS r ON r.id = $revisionId
        WHERE c.id = $oldId;
        UPDATE file_copy_revisions SET file_copy_id = $newId, seq = 1, state = 'active' WHERE id = $revisionId;
        INSERT INTO file_copy_paths (file_copy_id, seq, source_folder_id, relative_path, first_seen_at)
        SELECT $newId, 1, source_folder_id, relative_path, $now FROM file_copies WHERE id = $newId;
        """;
    command.Parameters.AddWithValue("$newId", fileCopyId);
    command.Parameters.AddWithValue("$oldId", state.FileCopyId);
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.Parameters.AddWithValue("$revisionId", state.RevisionId);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    MinnexItems.AddEvent(command, state.MinnexItemId, state.FileCopyId, MinnexItemEventKinds.Replaced, new { newFileCopyId = fileCopyId, newMinnexItemId = minnexItemId, revisionId = state.RevisionId }, now);
    FileCopyResolutionStore.ApplyToMinnexItem(command, fileCopyId, state.RevisionId, now);
    MinnexItems.Refresh(command, state.MinnexItemId, now);
    MinnexItems.Refresh(command, minnexItemId, now);
  }
}

/// <summary>A revision and its file copy as a check reads them.</summary>
public sealed record RevisionState(
    string RevisionId,
    string State,
    string FileCopyId,
    string? ActiveRevisionId,
    string MinnexItemId,
    bool BytesChecked,
    bool PictureChecked,
    string FileCopyState);

/// <summary>
/// The rows that belong to one revision, in every schema part: removed together when a revision
/// that was never used is discarded, and the tiers alone when a revision is superseded.
/// </summary>
public static class RevisionOutputs
{
  /// <summary>Removes a revision and every row that belongs to it. Returns the tier files its rows named.</summary>
  public static IReadOnlyList<string> Delete(SqliteCommand command, string revisionId)
  {
    var files = DeleteThumbnails(command, revisionId);
    foreach (var table in LibrarySchema.Parts.SelectMany(part => part.RevisionTables).Where(table => table != ThumbnailRepository.ArtifactsTable))
    {
      command.Parameters.Clear();
      command.CommandText = string.Create(CultureInfo.InvariantCulture, $"DELETE FROM {table} WHERE revision_id = $id;");
      command.Parameters.AddWithValue("$id", revisionId);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    command.CommandText = "DELETE FROM file_copy_revisions WHERE id = $id;";
    command.Parameters.AddWithValue("$id", revisionId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    return files;
  }

  /// <summary>Removes the thumbnail rows of a revision. Returns the full paths of the tier files they named.</summary>
  public static IReadOnlyList<string> DeleteThumbnails(SqliteCommand command, string revisionId)
  {
    var libraryFolder = LibraryFiles.Folder(command.Connection!);
    command.Parameters.Clear();
    command.CommandText = $"DELETE FROM {ThumbnailRepository.ArtifactsTable} WHERE revision_id = $id RETURNING file_path;";
    command.Parameters.AddWithValue("$id", revisionId);
    var files = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        files.Add(LibraryFiles.FullPath(libraryFolder, reader.GetString(0)));
      }
    }

    command.Parameters.Clear();
    return files;
  }
}
