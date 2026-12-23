using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What each resolved revision whose name starts with a six-digit number tells about file-name
/// times (<see cref="FileNameTimes"/>, <see cref="CameraQuirks"/>). A revision with a camera time
/// says whether its leading number equals that time: the evidence that proves a camera writes its
/// capture time there. A revision without a camera time, in a day folder, whose leading number
/// reads as a time, waits for that proof, for a series in its folder or for its folder group's
/// verdict (<see cref="PathTimes"/>), and records whether its resolution used the time. When the
/// proof or the series changes, the waiting revisions whose resolution no longer follows are
/// resolved again.
/// </summary>
public static class FileNameTimeStore
{
  public const string Table = "file_name_times";

  public static LibrarySchemaPart SchemaPart { get; } = new("file_name_times", new[]
  {
    """
    -- The file-name time evidence of one revision whose name starts with a six-digit number (resolve_metadata).
    CREATE TABLE IF NOT EXISTS file_name_times (
            revision_id TEXT PRIMARY KEY REFERENCES file_copy_revisions(id),
            source_folder_id TEXT NOT NULL,
            folder_key TEXT NOT NULL,
            camera_key TEXT,                                      -- make|model in lower case; null without a model
            camera_agrees INTEGER CHECK (camera_agrees IS NULL OR camera_agrees IN (0, 1)), -- Null without a camera time
            name_time_used INTEGER NOT NULL CHECK (name_time_used IN (0, 1)),
            quirks_version INTEGER NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_file_name_times_camera ON file_name_times(camera_key, camera_agrees, name_time_used);",
    "CREATE INDEX IF NOT EXISTS idx_file_name_times_folder ON file_name_times(source_folder_id, folder_key, name_time_used) WHERE camera_agrees IS NULL;",
    "CREATE INDEX IF NOT EXISTS idx_file_name_times_version ON file_name_times(quirks_version);",
  }, RevisionTables: new[] { Table });

  /// <summary>
  /// The file-name time evidence of one resolved revision, or null when it has none: the path
  /// reading found no six-digit leading number (the name has a date of its own, or is an id or a
  /// counter), or the revision has no camera time and its leading number cannot give it one (no time
  /// of day, or no day folder to join).
  /// </summary>
  /// <param name="pathTime">What the file's path said, as the resolution read it; null reads the path without checks.</param>
  /// <param name="cameraKey">The camera of the revision's own evidence, the key the resolution read its proof under.</param>
  /// <param name="nameTimeUsed">Whether the resolution's candidates took the leading number as the time.</param>
  public static FileNameTimeRow? RowOf(DiscoveredFileRow file, PathTimeReading? pathTime, string? cameraKey, FileCaptureTime captureTime, bool nameTimeUsed)
  {
    ArgumentNullException.ThrowIfNull(file);
    ArgumentNullException.ThrowIfNull(captureTime);
    var reading = pathTime ?? PathTimes.Unchecked(file.EvidencePath);
    if (reading.Token is not { } leading)
    {
      return null;
    }

    FileNameTimes.FileNameTime? nameTime = leading.Time is { } leadingTime ? new FileNameTimes.FileNameTime(leadingTime, leading.Text) : null;
    if (captureTime.IsCameraMoment && !captureTime.IsUtc && captureTime.Local is { Length: >= 19 } local
        && TimeSpan.TryParseExact(local.AsSpan(11, 8), @"hh\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture, out var cameraTime))
    {
      return new FileNameTimeRow(file.RevisionId, file.FileCopyId, cameraKey, nameTime is { } time && CameraQuirks.NameTimeAgrees(cameraTime, time.Time), nameTimeUsed);
    }

    if (captureTime.IsCameraMoment || nameTime is null || reading.Folder is not { IsDay: true, DirectlyAbove: true })
    {
      return null;
    }

    return new FileNameTimeRow(file.RevisionId, file.FileCopyId, cameraKey, null, nameTimeUsed);
  }

  /// <summary>Writes a revision's row, or removes it when <paramref name="row"/> is null, inside the caller's write transaction.</summary>
  public static void Write(SqliteCommand command, string revisionId, FileNameTimeRow? row)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(revisionId);
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$revisionId", revisionId);
    if (row is null)
    {
      command.CommandText = "DELETE FROM file_name_times WHERE revision_id = $revisionId;";
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      return;
    }

    command.CommandText = """
        INSERT INTO file_name_times (revision_id, source_folder_id, folder_key, camera_key, camera_agrees, name_time_used, quirks_version)
        SELECT $revisionId, c.source_folder_id, c.folder_key, $cameraKey, $agrees, $used, $version
        FROM file_copies AS c WHERE c.id = $fileCopyId
        ON CONFLICT(revision_id) DO UPDATE SET
            source_folder_id = excluded.source_folder_id,
            folder_key = excluded.folder_key,
            camera_key = excluded.camera_key,
            camera_agrees = excluded.camera_agrees,
            name_time_used = excluded.name_time_used,
            quirks_version = excluded.quirks_version;
        """;
    command.Parameters.AddWithValue("$fileCopyId", row.FileCopyId);
    command.Parameters.AddWithValue("$cameraKey", (object?)row.CameraKey ?? DBNull.Value);
    command.Parameters.AddWithValue("$agrees", row.CameraAgrees is { } agrees ? (agrees ? 1 : 0) : DBNull.Value);
    command.Parameters.AddWithValue("$used", row.NameTimeUsed ? 1 : 0);
    command.Parameters.AddWithValue("$version", CameraQuirks.Version);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// True when the camera's files prove it writes its capture time as the leading number of its
  /// file names (<see cref="CameraQuirks.NameTimeProven"/>).
  /// </summary>
  public static bool Proven(SqliteConnection connection, string cameraKey)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    return Proven(command, cameraKey);
  }

  /// <summary>
  /// The minnex items with a present copy that waits for a file-name time and whose resolution no
  /// longer follows the evidence: of the waiting revisions in the given folders and of the given
  /// cameras, those whose use of the time differs from what <paramref name="trusts"/> decides now
  /// (the folder's series, the folder group's verdict and the camera's proof). Read inside the
  /// caller's transaction, after its rows were written.
  /// </summary>
  public static IReadOnlyList<string> Outdated(
      SqliteCommand command,
      IEnumerable<(string SourceFolderId, string FolderKey)> folders,
      IEnumerable<string> cameraKeys,
      Func<WaitingRow, bool> trusts)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(folders);
    ArgumentNullException.ThrowIfNull(cameraKeys);
    ArgumentNullException.ThrowIfNull(trusts);
    var outdated = new HashSet<string>(StringComparer.Ordinal);
    var decided = new Dictionary<string, bool>(StringComparer.Ordinal);
    void Check(IEnumerable<WaitingRow> rows)
    {
      foreach (var row in rows)
      {
        if (!decided.TryGetValue(row.RevisionId, out var trusted))
        {
          trusted = trusts(row);
          decided[row.RevisionId] = trusted;
        }

        if (trusted != row.NameTimeUsed)
        {
          outdated.Add(row.MinnexItemId);
        }
      }
    }

    foreach (var folder in folders.Distinct())
    {
      Check(Waiting(command, "t.source_folder_id = $folder AND t.folder_key = $folderKey", ("$folder", folder.SourceFolderId), ("$folderKey", folder.FolderKey)));
    }

    foreach (var cameraKey in cameraKeys.Distinct(StringComparer.Ordinal))
    {
      Check(Waiting(command, "t.camera_key = $cameraKey", ("$cameraKey", cameraKey)));
    }

    return outdated.OrderBy(id => id, StringComparer.Ordinal).ToArray();
  }

  /// <summary>
  /// The minnex items with a present copy, or a shown revision, whose file-name time evidence another
  /// quirks version wrote, or whose capture time came from a file-name time without any evidence
  /// row: that revision's resolution follows older rules. The shown revision counts for an item
  /// whose copies are all missing.
  /// </summary>
  public static IReadOnlyList<string> OfOtherVersions(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        WITH stale(revision_id) AS (
            SELECT revision_id FROM file_name_times WHERE quirks_version < $version
            UNION ALL
            SELECT revision_id FROM file_name_times WHERE quirks_version > $version
            UNION ALL
            SELECT k.revision_id
            FROM file_copy_capture_times AS k INDEXED BY idx_capture_times_path_source
            WHERE k.source IN ('file_name', 'folder')
              AND k.source_key LIKE '%{FolderDateParser.FilenameTimeSuffix}%'
              AND NOT EXISTS (SELECT 1 FROM file_name_times AS t WHERE t.revision_id = k.revision_id)
        )
        SELECT c.minnex_item_id
        FROM stale AS s
        CROSS JOIN file_copies AS c ON c.active_revision_id = s.revision_id AND c.active_revision_id IS NOT NULL AND c.state = 'present'
        UNION
        SELECT m.id
        FROM stale AS s
        CROSS JOIN minnex_items AS m ON m.shown_revision_id = s.revision_id AND m.state = 'active' AND m.shown_revision_id IS NOT NULL
        UNION
        SELECT m.id
        FROM stale AS s
        CROSS JOIN file_copies AS c ON c.active_revision_id = s.revision_id AND c.active_revision_id IS NOT NULL
        CROSS JOIN minnex_items AS m ON m.id = c.minnex_item_id
        WHERE m.shown_revision_id IS NULL AND m.canonical_file_copy_id = c.id
        ORDER BY 1;
        """;
    command.Parameters.AddWithValue("$version", CameraQuirks.Version);
    using var reader = command.ExecuteReader();
    var items = new List<string>();
    while (reader.Read())
    {
      items.Add(reader.GetString(0));
    }

    return items;
  }

  /// <summary>True when the camera's files prove it writes its capture time as the leading number, read with the caller's command.</summary>
  internal static bool Proven(SqliteCommand command, string cameraKey)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COALESCE(SUM(camera_agrees), 0), COUNT(camera_agrees) FROM file_name_times WHERE camera_key = $cameraKey AND camera_agrees IS NOT NULL;";
    command.Parameters.AddWithValue("$cameraKey", cameraKey);
    using var reader = command.ExecuteReader();
    reader.Read();
    var proven = CameraQuirks.NameTimeProven(reader.GetInt64(0), reader.GetInt64(1));
    command.Parameters.Clear();
    return proven;
  }

  /// <summary>Rows waiting for a file-name time that match the condition, of the active revisions of present copies, with the path their parsers read.</summary>
  private static List<WaitingRow> Waiting(SqliteCommand command, string condition, params (string Name, object Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = $"""
        SELECT m.id, t.revision_id, t.camera_key, t.source_folder_id, t.folder_key, t.name_time_used, c.relative_path, s.root_name, s.parent_folder_names
        FROM file_name_times AS t
        JOIN file_copy_revisions AS r ON r.id = t.revision_id
        JOIN file_copies AS c ON c.id = r.file_copy_id
        JOIN source_folders AS s ON s.id = c.source_folder_id
        JOIN minnex_items AS m ON m.id = c.minnex_item_id
        WHERE t.camera_agrees IS NULL AND {condition}
          AND c.active_revision_id = t.revision_id AND c.state = 'present';
        """;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    var rows = new List<WaitingRow>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var parents = System.Text.Json.JsonSerializer.Deserialize<string[]>(reader.GetString(8)) ?? Array.Empty<string>();
        rows.Add(new WaitingRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt64(5) == 1,
            PathKeys.EvidencePath(parents, reader.GetString(7), reader.GetString(6))));
      }
    }

    command.Parameters.Clear();
    return rows;
  }
}

/// <summary>A revision that waits for a file-name time: its minnex item, camera, folder, whether its resolution used the time, and its path.</summary>
public sealed record WaitingRow(string MinnexItemId, string RevisionId, string? CameraKey, string SourceFolderId, string FolderKey, bool NameTimeUsed, string EvidencePath);

/// <summary>
/// The file-name time evidence of one revision: its camera, whether its leading number equals its
/// camera time (null without a camera time), and whether its resolution used the leading number.
/// </summary>
public sealed record FileNameTimeRow(string RevisionId, string FileCopyId, string? CameraKey, bool? CameraAgrees, bool NameTimeUsed);
