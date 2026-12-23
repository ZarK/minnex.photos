using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The file one work item is about, as the per-file stages read it: the job's discovered file, its
/// file copy and revision, and the minnex item. The path is built from the file copy's current
/// relative path under its source folder's location on this host, so a file copy moved since the
/// scan is read where it is now.
/// </summary>
/// <param name="DiscoveredFileId">Empty for a work item seeded by path or minnex item instead of discovered by a scan.</param>
/// <param name="DiscoveredFilePath">The file's absolute path on this host; empty when its source folder has no location here.</param>
/// <param name="EvidencePath">The path the name and folder parsers read, the same on every host (<see cref="PathKeys.EvidencePath"/>).</param>
/// <param name="RevisionState">Null when the revision was discarded.</param>
public sealed record DiscoveredFileRow(
    string DiscoveredFileId,
    string JobId,
    string? JobSourceFolderId,
    string FileCopyId,
    string RevisionId,
    string MinnexItemId,
    string Outcome,
    string DiscoveredFilePath,
    string RelativePath,
    string SourceFolderRoot,
    long FileSize,
    string FileModifiedDate,
    string FileFormat,
    string DiscoveredAt,
    string EvidencePath,
    string? RevisionState,
    string? ActiveRevisionId,
    string? RenameCandidateFileCopyId = null,
    string SourceFolderId = "",
    bool SourceFolderIgnoresCase = false,
    string SourceFolderRootName = "",
    IReadOnlyList<string>? SourceFolderParents = null);

/// <summary>One folder a job selected, the source folder it resolved to, and what the scan found there.</summary>
public sealed record JobSourceFolderRow(
    string JobSourceFolderId,
    string JobId,
    int Position,
    string SourceFolderId,
    string SourceFolderName,
    string RelativeRoot,
    string SelectedPath,
    string ScanState,
    int Checked,
    int Unchanged,
    int New,
    int Changed,
    int Moved,
    int Missing,
    int FoundAgain,
    string CreatedAt);

/// <summary>
/// Reads the discovered files and source folders of import jobs, and loads the file of each work
/// item for the per-file stages.
/// </summary>
public sealed class ImportDiscoveryRepository
{
  private const string FileColumns = """
      d.id, d.job_id, d.job_source_folder_id, c.id, d.revision_id, c.minnex_item_id, d.outcome,
      c.relative_path, l.root_path, COALESCE(r.size, d.file_size), r.modified_time, d.file_modified_date,
      c.file_format, d.discovered_at, s.root_name, s.parent_folder_names, r.state, c.active_revision_id,
      d.rename_candidate_file_copy_id, c.source_folder_id, s.ignores_case
      """;

  private const string FileJoins = """
      LEFT JOIN file_copy_revisions AS r ON r.id = d.revision_id
      JOIN file_copies AS c ON c.id = COALESCE(r.file_copy_id, d.file_copy_id)
      JOIN source_folders AS s ON s.id = c.source_folder_id
      LEFT JOIN source_folder_locations AS l ON l.source_folder_id = c.source_folder_id AND l.host_id = $hostId
      """;

  private readonly string databasePath;

  public ImportDiscoveryRepository(string databasePath, Func<DateTimeOffset>? utcNow = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    _ = utcNow;
  }

  /// <summary>The folders a job selected, in selection order, with the source folders they resolved to.</summary>
  public IReadOnlyList<JobSourceFolderRow> ListJobSourceFolders(string jobId)
  {
    ValidateNonBlank(jobId, nameof(jobId));
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction();
    EnsureJobExists(connection, transaction, jobId);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            SELECT j.id, j.job_id, j.position, j.source_folder_id, s.name, j.relative_root, j.selected_path, j.scan_state,
                   j.checked, j.unchanged, j.new_files, j.changed, j.moved, j.missing, j.found_again, j.created_at
            FROM job_source_folders AS j
            JOIN source_folders AS s ON s.id = j.source_folder_id
            WHERE j.job_id = $jobId
            ORDER BY j.position;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    var rows = new List<JobSourceFolderRow>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add(new JobSourceFolderRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetInt32(8),
            reader.GetInt32(9),
            reader.GetInt32(10),
            reader.GetInt32(11),
            reader.GetInt32(12),
            reader.GetInt32(13),
            reader.GetInt32(14),
            reader.GetString(15)));
      }
    }

    transaction.Commit();
    return rows;
  }

  /// <summary>Every discovered file of a job, in relative path order.</summary>
  public IReadOnlyList<DiscoveredFileRow> ListDiscoveredFiles(string jobId)
  {
    ValidateNonBlank(jobId, nameof(jobId));
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction();
    EnsureJobExists(connection, transaction, jobId);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
            SELECT {FileColumns}
            FROM discovered_files AS d
            {FileJoins}
            WHERE d.job_id = $jobId
            ORDER BY d.relative_path, d.id;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$hostId", LibraryHost.Id);
    var rows = ReadFiles(command);
    transaction.Commit();
    return rows;
  }

  /// <summary>
  /// Loads the file of each work item of job <paramref name="jobId"/>, keyed by item id: by its
  /// discovered file with one query, else the present file copy at its path, else the canonical copy
  /// of its minnex item. Items without a match are left out.
  /// </summary>
  public IReadOnlyDictionary<string, DiscoveredFileRow> LoadDiscoveredFiles(SqliteConnection connection, string jobId, IReadOnlyList<PipelineWorkItem> items)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ValidateNonBlank(jobId, nameof(jobId));
    ArgumentNullException.ThrowIfNull(items);
    var filesByItemId = new Dictionary<string, DiscoveredFileRow>(StringComparer.Ordinal);
    if (items.Count == 0)
    {
      return filesByItemId;
    }

    var idItems = items.Where(item => item.DiscoveredFileId is not null).ToArray();
    if (idItems.Length > 0)
    {
      using var command = connection.CreateCommand();
      command.CommandText = $"""
            SELECT {FileColumns}
            FROM discovered_files AS d
            {FileJoins}
            WHERE d.id IN (SELECT value FROM json_each($ids));
            """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(idItems.Select(item => item.DiscoveredFileId).Distinct(StringComparer.Ordinal)));
      command.Parameters.AddWithValue("$hostId", LibraryHost.Id);
      var filesById = ReadFiles(command).ToDictionary(row => row.DiscoveredFileId, StringComparer.Ordinal);
      foreach (var item in idItems)
      {
        if (filesById.TryGetValue(item.DiscoveredFileId!, out var row))
        {
          filesByItemId[item.ItemId] = row;
        }
      }
    }

    foreach (var item in items.Where(item => item.DiscoveredFileId is null))
    {
      var row = item.FilePath is not null
          ? LoadByPath(connection, jobId, item.FilePath)
          : item.MinnexItemId is not null ? LoadByMinnexItem(connection, jobId, item.MinnexItemId) : null;
      if (row is not null)
      {
        filesByItemId[item.ItemId] = row;
      }
    }

    return filesByItemId;
  }

  /// <summary>Reads one discovered file by its id; null when no such file exists.</summary>
  public static DiscoveredFileRow? ReadDiscoveredFile(SqliteConnection connection, string discoveredFileId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ValidateNonBlank(discoveredFileId, nameof(discoveredFileId));
    using var command = connection.CreateCommand();
    command.CommandText = $"""
            SELECT {FileColumns}
            FROM discovered_files AS d
            {FileJoins}
            WHERE d.id = $id;
            """;
    command.Parameters.AddWithValue("$id", discoveredFileId);
    command.Parameters.AddWithValue("$hostId", LibraryHost.Id);
    return ReadFiles(command).FirstOrDefault();
  }

  /// <summary>
  /// The file of one revision of a file copy, outside any job: the revision's facts under the file
  /// copy's current path. Null when the revision does not exist.
  /// </summary>
  public static DiscoveredFileRow? ReadRevision(SqliteConnection connection, string revisionId, string jobId = "")
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT '', $jobId, NULL, c.id, r.id, c.minnex_item_id, 'new',
                   c.relative_path, l.root_path, r.size, r.modified_time, NULL,
                   c.file_format, r.observed_at, s.root_name, s.parent_folder_names, r.state, c.active_revision_id, NULL,
                   c.source_folder_id, s.ignores_case
            FROM file_copy_revisions AS r
            JOIN file_copies AS c ON c.id = r.file_copy_id
            JOIN source_folders AS s ON s.id = c.source_folder_id
            LEFT JOIN source_folder_locations AS l ON l.source_folder_id = c.source_folder_id AND l.host_id = $hostId
            WHERE r.id = $revisionId;
            """;
    command.Parameters.AddWithValue("$revisionId", revisionId);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$hostId", LibraryHost.Id);
    return ReadFiles(command).FirstOrDefault();
  }

  private static DiscoveredFileRow? LoadByPath(SqliteConnection connection, string jobId, string filePath)
  {
    var fullPath = Path.GetFullPath(filePath);
    foreach (var location in SourceFolders.ListLocations(connection, LibraryHost.Id).Values.OrderByDescending(location => location.RootPath.Length))
    {
      if (SourceFolders.RelativeTo(location.RootPath, fullPath) is not { Length: > 0 } relativePath
          || SourceFolders.Find(connection, location.SourceFolderId) is not { RetiredIntoId: null } folder)
      {
        continue;
      }

      var (folderKey, nameKey) = PathKeys.Keys(relativePath, folder.IgnoresCase);
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT active_revision_id FROM file_copies
          WHERE source_folder_id = $sourceFolderId AND folder_key = $folderKey AND name_key = $nameKey AND state = 'present';
          """;
      command.Parameters.AddWithValue("$sourceFolderId", folder.Id);
      command.Parameters.AddWithValue("$folderKey", folderKey);
      command.Parameters.AddWithValue("$nameKey", nameKey);
      return command.ExecuteScalar() is string revisionId ? ReadRevision(connection, revisionId, jobId) : null;
    }

    return null;
  }

  /// <summary>
  /// The other copies of the minnex items that work items seeded by minnex item name: for each such
  /// item, the active revision of every present file copy of its minnex item except the one it
  /// loaded (<see cref="LoadDiscoveredFiles"/>), under the copy's current path, keyed by the work
  /// item. Stages that derive something per revision derive it for these copies too, so a
  /// derivation of a minnex item reaches every copy in it, not only the one it shows.
  /// </summary>
  public static IReadOnlyList<(string ItemId, DiscoveredFileRow File)> ReadOtherCopies(
      SqliteConnection connection,
      string jobId,
      IReadOnlyList<PipelineWorkItem> items,
      IReadOnlyDictionary<string, DiscoveredFileRow> filesByItemId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(filesByItemId);
    var copies = new List<(string, DiscoveredFileRow)>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT active_revision_id FROM file_copies
        WHERE minnex_item_id = $minnexItemId AND state = 'present' AND active_revision_id IS NOT NULL AND active_revision_id <> $loaded
        ORDER BY id;
        """;
    var minnexItemParameter = command.Parameters.Add("$minnexItemId", SqliteType.Text);
    var loadedParameter = command.Parameters.Add("$loaded", SqliteType.Text);
    foreach (var item in items)
    {
      if (item.DiscoveredFileId is not null || item.FilePath is not null || !filesByItemId.TryGetValue(item.ItemId, out var loaded))
      {
        continue;
      }

      minnexItemParameter.Value = loaded.MinnexItemId;
      loadedParameter.Value = loaded.RevisionId;
      var revisionIds = new List<string>();
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          revisionIds.Add(reader.GetString(0));
        }
      }

      foreach (var revisionId in revisionIds)
      {
        if (ReadRevision(connection, revisionId, jobId) is { } copy)
        {
          copies.Add((item.ItemId, copy));
        }
      }
    }

    return copies;
  }

  private static DiscoveredFileRow? LoadByMinnexItem(SqliteConnection connection, string jobId, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COALESCE(m.shown_revision_id, c.active_revision_id)
        FROM minnex_items AS m
        JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
        WHERE m.id = $id;
        """;
    command.Parameters.AddWithValue("$id", MinnexItems.ResolveId(connection, minnexItemId) ?? minnexItemId);
    return command.ExecuteScalar() is string revisionId ? ReadRevision(connection, revisionId, jobId) : null;
  }

  private static IReadOnlyList<DiscoveredFileRow> ReadFiles(SqliteCommand command)
  {
    var rows = new List<DiscoveredFileRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var relativePath = reader.GetString(7);
      var root = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);
      var modifiedDate = !reader.IsDBNull(10) ? FileTimes.Format(reader.GetInt64(10)) : reader.IsDBNull(11) ? string.Empty : reader.GetString(11);
      var parentNames = JsonSerializer.Deserialize<string[]>(reader.GetString(15)) ?? Array.Empty<string>();
      rows.Add(new DiscoveredFileRow(
          reader.GetString(0),
          reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          reader.GetString(3),
          reader.GetString(4),
          reader.GetString(5),
          reader.GetString(6),
          root.Length == 0 ? string.Empty : PathKeys.ToAbsolute(root, relativePath),
          relativePath,
          root,
          reader.GetInt64(9),
          modifiedDate,
          reader.GetString(12),
          reader.GetString(13),
          PathKeys.EvidencePath(parentNames, reader.GetString(14), relativePath),
          reader.IsDBNull(16) ? null : reader.GetString(16),
          reader.IsDBNull(17) ? null : reader.GetString(17),
          reader.IsDBNull(18) ? null : reader.GetString(18),
          reader.GetString(19),
          reader.GetInt64(20) != 0,
          reader.GetString(14),
          parentNames));
    }

    return rows;
  }

  private static void EnsureJobExists(SqliteConnection connection, SqliteTransaction transaction, string jobId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT COUNT(*) FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "job_not_found", $"Job '{jobId}' was not found.");
    }
  }

  private static void ValidateNonBlank(string value, string name)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_import_discovery_value", $"{name} must be non-empty.");
    }
  }
}
