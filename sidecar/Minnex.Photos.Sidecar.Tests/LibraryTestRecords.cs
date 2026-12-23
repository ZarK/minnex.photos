using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Seeds library identity records the way a scan writes them, for tests of the stages and queries
/// that read them: a source folder with a location on this host, a minnex item, a present file copy
/// with its revision and path, and, for a job, the job's source folder and discovered file.
/// </summary>
internal static class LibraryTestRecords
{
  public const string SeededAt = "2026-01-01T00:00:00.000Z";

  public static readonly DateTimeOffset DefaultModified = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// Seeds one file found new by a scan and returns it as the per-file stages load it. The ids are
  /// <c>file_copy_{key}</c>, <c>file_copy_revision_{key}</c> (or <paramref name="revisionId"/>),
  /// <c>minnex_item_{key}</c> (or <paramref name="minnexItemId"/>) and, with a job,
  /// <c>discovered_file_{key}</c>. The job and its rows are created when missing.
  /// </summary>
  public static DiscoveredFileRow AddFile(
      string databasePath,
      string? jobId,
      string rootPath,
      string relativePath,
      string? key = null,
      long size = 42_000,
      DateTimeOffset? modified = null,
      string? fileFormat = null,
      string? revisionId = null,
      string? minnexItemId = null)
  {
    key ??= Guid.NewGuid().ToString("N");
    using var connection = OpenConnection(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var ids = Insert(command, jobId, rootPath, relativePath, key, size, modified ?? DefaultModified, fileFormat, revisionId, minnexItemId);
    transaction.Commit();
    return jobId is null
        ? ImportDiscoveryRepository.ReadRevision(connection, ids.RevisionId) ?? throw new InvalidOperationException($"Revision '{ids.RevisionId}' was not seeded.")
        : ImportDiscoveryRepository.ReadDiscoveredFile(connection, ids.DiscoveredFileId) ?? throw new InvalidOperationException($"Discovered file '{ids.DiscoveredFileId}' was not seeded.");
  }

  /// <summary>
  /// Seeds files found new by a job's scan on the caller's command, as a generator emits them, and
  /// returns the emitted items with the fields a scan gives them.
  /// </summary>
  public static IReadOnlyList<EmittedItem> AddFiles(SqliteCommand command, string jobId, string rootPath, IReadOnlyList<(string Key, string RelativePath, long Size)> files)
  {
    var emitted = new List<EmittedItem>(files.Count);
    foreach (var (key, relativePath, size) in files)
    {
      var ids = Insert(command, jobId, rootPath, relativePath, key, size, DefaultModified, null);
      var filePath = PathKeys.ToAbsolute(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)), relativePath.Replace('\\', '/'));
      emitted.Add(new EmittedItem(filePath, ids.DiscoveredFileId, ids.MinnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
      {
        ["discovered_file_path"] = filePath,
        ["file_size"] = size.ToString(CultureInfo.InvariantCulture),
        ["file_modified_date"] = FileTimes.Format(FileTimes.ToTicks(DefaultModified.UtcDateTime)),
        ["file_format"] = Path.GetExtension(relativePath).TrimStart('.').ToLowerInvariant(),
        ["source_folder_id"] = ids.SourceFolderId,
        ["relative_path"] = relativePath.Replace('\\', '/'),
        ["file_copy_id"] = ids.FileCopyId,
        ["revision_id"] = ids.RevisionId,
        ["minnex_item_id"] = ids.MinnexItemId,
      }));
    }

    return emitted;
  }

  /// <summary>Seeds many files found new by one job in one transaction and returns their revision ids, in order.</summary>
  public static IReadOnlyList<string> SeedFiles(string databasePath, string jobId, string rootPath, IReadOnlyList<(string Key, string RelativePath, long Size)> files)
  {
    using var connection = OpenConnection(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var revisionIds = new List<string>(files.Count);
    foreach (var (key, relativePath, size) in files)
    {
      revisionIds.Add(Insert(command, jobId, rootPath, relativePath, key, size, DefaultModified, null).RevisionId);
    }

    transaction.Commit();
    return revisionIds;
  }

  private static SeededIds Insert(SqliteCommand command, string? jobId, string rootPath, string relativePath, string key, long size, DateTimeOffset modified, string? fileFormat, string? revisionId = null, string? minnexItemId = null)
  {
    relativePath = relativePath.Replace('\\', '/');
    var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
    var format = fileFormat ?? Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
    var ticks = FileTimes.ToTicks(modified.UtcDateTime);
    var ids = new SeededIds(
        string.Empty,
        $"file_copy_{key}",
        revisionId ?? $"{FileCopyRevisions.IdPrefix}{key}",
        minnexItemId ?? $"{MinnexItems.IdPrefix}{key}",
        $"discovered_file_{key}");
    var sourceFolderId = EnsureSourceFolder(command, rootPath);
    ids = ids with { SourceFolderId = sourceFolderId };
    var ignoresCase = Scalar(command, "SELECT ignores_case FROM source_folders WHERE id = $id;", ("$id", sourceFolderId)) is long flag && flag == 1;
    var (folderKey, nameKey) = PathKeys.Keys(relativePath, ignoresCase);

    Execute(
        command,
        """
        INSERT INTO minnex_items (id, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at)
        VALUES ($minnexItemId, $fileCopyId, $revisionId, $name, $now, $now);
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        VALUES ($fileCopyId, $sourceFolderId, $relativePath, $folderKey, $nameKey, $format, $minnexItemId, 'present', $size, $ticks, $revisionId, $now, $now);
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ($revisionId, $fileCopyId, 1, 'active', $size, $ticks, $now);
        INSERT INTO file_copy_paths (file_copy_id, seq, source_folder_id, relative_path, first_seen_at)
        VALUES ($fileCopyId, 1, $sourceFolderId, $relativePath, $now);
        """,
        ("$minnexItemId", ids.MinnexItemId),
        ("$fileCopyId", ids.FileCopyId),
        ("$revisionId", ids.RevisionId),
        ("$name", Path.GetFileNameWithoutExtension(name)),
        ("$sourceFolderId", sourceFolderId),
        ("$relativePath", relativePath),
        ("$folderKey", folderKey),
        ("$nameKey", nameKey),
        ("$format", format),
        ("$size", size),
        ("$ticks", ticks),
        ("$now", SeededAt));

    if (jobId is not null)
    {
      EnsureJob(command, jobId);
      var jobSourceFolderId = EnsureJobSourceFolder(command, jobId, sourceFolderId, rootPath);
      Execute(
          command,
          """
          INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
          VALUES ($id, $jobId, $jobSourceFolderId, $fileCopyId, $revisionId, 'new', $relativePath, $size, $modified, $format, $now);
          """,
          ("$id", ids.DiscoveredFileId),
          ("$jobId", jobId),
          ("$jobSourceFolderId", jobSourceFolderId),
          ("$fileCopyId", ids.FileCopyId),
          ("$revisionId", ids.RevisionId),
          ("$relativePath", relativePath),
          ("$size", size),
          ("$modified", FileTimes.Format(ticks)),
          ("$format", format),
          ("$now", SeededAt));
    }

    return ids;
  }

  /// <summary>
  /// Seeds a changed version of a file copy the way a scan records an edit in place: a pending
  /// revision after the active one, and, with a job, the job's discovered file with outcome changed.
  /// </summary>
  public static DiscoveredFileRow AddPendingRevision(string databasePath, string? jobId, string fileCopyId, string key, long size, DateTimeOffset modified)
  {
    var revisionId = $"{FileCopyRevisions.IdPrefix}{key}";
    var discoveredFileId = $"discovered_file_{key}";
    var ticks = FileTimes.ToTicks(modified.UtcDateTime);
    using var connection = OpenConnection(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    Execute(
        command,
        """
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ($revisionId, $fileCopyId, (SELECT MAX(seq) + 1 FROM file_copy_revisions WHERE file_copy_id = $fileCopyId), 'pending', $size, $ticks, $now);
        UPDATE file_copies SET size = $size, modified_time = $ticks WHERE id = $fileCopyId;
        """,
        ("$revisionId", revisionId),
        ("$fileCopyId", fileCopyId),
        ("$size", size),
        ("$ticks", ticks),
        ("$now", SeededAt));
    if (jobId is not null)
    {
      EnsureJob(command, jobId);
      var sourceFolderId = (string)Scalar(command, "SELECT source_folder_id FROM file_copies WHERE id = $id;", ("$id", fileCopyId))!;
      var rootPath = (string)Scalar(command, "SELECT root_path FROM source_folder_locations WHERE source_folder_id = $id AND host_id = $hostId;", ("$id", sourceFolderId), ("$hostId", LibraryHost.Id))!;
      var jobSourceFolderId = EnsureJobSourceFolder(command, jobId, sourceFolderId, rootPath);
      Execute(
          command,
          """
          INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
          SELECT $id, $jobId, $jobSourceFolderId, id, $revisionId, 'changed', relative_path, $size, $modified, file_format, $now
          FROM file_copies WHERE id = $fileCopyId;
          """,
          ("$id", discoveredFileId),
          ("$jobId", jobId),
          ("$jobSourceFolderId", jobSourceFolderId),
          ("$fileCopyId", fileCopyId),
          ("$revisionId", revisionId),
          ("$size", size),
          ("$modified", FileTimes.Format(ticks)),
          ("$now", SeededAt));
    }

    transaction.Commit();
    return jobId is null
        ? ImportDiscoveryRepository.ReadRevision(connection, revisionId)!
        : ImportDiscoveryRepository.ReadDiscoveredFile(connection, discoveredFileId)!;
  }

  /// <summary>An import job row with a subtask per stage id given, when missing.</summary>
  public static void EnsureJob(string databasePath, string jobId, params string[] stageIds)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    EnsureJob(command, jobId);
    foreach (var stageId in stageIds)
    {
      Execute(
          command,
          """
          INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, created_at)
          VALUES ($subtaskId, $jobId, $stageId, $stageId, $now);
          """,
          ("$subtaskId", SubtaskId(jobId, stageId)),
          ("$jobId", jobId),
          ("$stageId", stageId),
          ("$now", SeededAt));
    }
  }

  /// <summary>The subtask id <see cref="EnsureJob(string, string, string[])"/> gives a stage of a job.</summary>
  public static string SubtaskId(string jobId, string stageId) => $"subtask_{stageId}_{jobId}";

  private static void EnsureJob(SqliteCommand command, string jobId) => Execute(
      command,
      """
      INSERT OR IGNORE INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
      VALUES ($jobId, 'import', 'Library test job', 'running', '[]', '[]', '{"nodes":[],"edges":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', $now);
      """,
      ("$jobId", jobId),
      ("$now", SeededAt));

  private static string EnsureSourceFolder(SqliteCommand command, string rootPath)
  {
    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
    if (Scalar(command, "SELECT source_folder_id FROM source_folder_locations WHERE host_id = $hostId AND root_path = $root;", ("$hostId", LibraryHost.Id), ("$root", root)) is string existing)
    {
      return existing;
    }

    var sourceFolderId = $"source_folder_{Guid.NewGuid():N}";
    var name = Path.GetFileName(root);
    Execute(
        command,
        """
        INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, created_at)
        VALUES ($id, $name, $name, $ignoresCase, '[]', $now);
        INSERT INTO source_folder_locations (source_folder_id, host_id, root_path, file_system, id_reliability, last_connected_at)
        VALUES ($id, $hostId, $root, 'ntfs', 'strong', $now);
        """,
        ("$id", sourceFolderId),
        ("$name", name.Length == 0 ? root : name),
        ("$ignoresCase", OperatingSystem.IsLinux() ? 0 : 1),
        ("$hostId", LibraryHost.Id),
        ("$root", root),
        ("$now", SeededAt));
    return sourceFolderId;
  }

  private static string EnsureJobSourceFolder(SqliteCommand command, string jobId, string sourceFolderId, string rootPath)
  {
    if (Scalar(command, "SELECT id FROM job_source_folders WHERE job_id = $jobId AND source_folder_id = $sourceFolderId;", ("$jobId", jobId), ("$sourceFolderId", sourceFolderId)) is string existing)
    {
      return existing;
    }

    var id = $"job_source_folder_{Guid.NewGuid():N}";
    Execute(
        command,
        """
        INSERT INTO job_source_folders (id, job_id, position, source_folder_id, selected_path, scan_state, created_at)
        VALUES ($id, $jobId, (SELECT COUNT(*) FROM job_source_folders WHERE job_id = $jobId), $sourceFolderId, $selectedPath, 'scanned', $now);
        """,
        ("$id", id),
        ("$jobId", jobId),
        ("$sourceFolderId", sourceFolderId),
        ("$selectedPath", rootPath),
        ("$now", SeededAt));
    return id;
  }

  private static object? Scalar(SqliteCommand command, string sql, params (string Name, object Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    var result = command.ExecuteScalar();
    return result is DBNull ? null : result;
  }

  private static void Execute(SqliteCommand command, string sql, params (string Name, object Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    command.ExecuteNonQuery();
  }

  private sealed record SeededIds(string SourceFolderId, string FileCopyId, string RevisionId, string MinnexItemId, string DiscoveredFileId);

  private static SqliteConnection OpenConnection(string databasePath)
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWrite,
      Pooling = false,
      DefaultTimeout = 30,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = ON;";
    command.ExecuteNonQuery();
    return connection;
  }
}
