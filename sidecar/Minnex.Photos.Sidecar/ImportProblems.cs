using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What went wrong with an import, for its sheet (<c>GET /api/app/imports/{jobId}/problems</c>): every file a step of
/// it could not handle, from every step and once per file, with the step's own message; the source folders that cannot
/// be reached now (a drive that is not connected); and how much room is left on the drive the library keeps its
/// previews on. Trying the failed files again is the job's rerun of its failed items (<c>POST /api/app/jobs/{jobId}/rerun</c>).
/// The files can be skipped (<c>POST</c> and <c>DELETE /api/app/imports/{jobId}/failures-skipped</c>): they stay listed in
/// the import's sheet and can be tried again, but no longer ask for a look.
/// </summary>
internal static class ImportProblems
{
  public static LibrarySchemaPart SchemaPart { get; } = new("import_problems", new[]
  {
    """
    -- The imports whose files that could not be opened the user let go: they no longer ask for a look.
    CREATE TABLE IF NOT EXISTS import_failures_skipped (
        job_id TEXT PRIMARY KEY REFERENCES jobs(id) ON DELETE CASCADE,
        skipped_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  });

  /// <summary>The steps that read the file itself: a failure of one of them is a file that could not be opened.</summary>
  private static readonly string[] FileReadingSteps = { "discovery", "fingerprint", "metadata_extraction", "generate_thumbnails" };

  /// <summary>The file-reading steps as the items of an SQL list.</summary>
  private static readonly string FileReadingList = string.Join(", ", FileReadingSteps.Select(step => $"'{step}'"));

  /// <summary>The most failed files one answer lists; the total is always counted.</summary>
  public const int MostFiles = 2_000;

  /// <summary>How many files of each step are looked for on disk; the sheet lists this many before "Show all".</summary>
  public const int ExistingChecked = 50;

  /// <summary>How long the looks for files on disk may take together: a drive that does not answer must not hold the sheet.</summary>
  private static readonly TimeSpan ExistsBudget = TimeSpan.FromSeconds(2);

  /// <summary>Less free room than this on the library's drive is worth saying.</summary>
  public const long LowRoomBytes = 5L * 1024 * 1024 * 1024;

  public static IEndpointRouteBuilder MapImportProblems(this IEndpointRouteBuilder app, string databasePath)
  {
    app.MapMethods("/api/app/imports/{jobId}/problems", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context, string jobId) =>
        Read(databasePath, jobId, context.RequestAborted) is { } problems
            ? Results.Json(problems)
            : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Import '{jobId}' was not found."));
    app.MapPost("/api/app/imports/{jobId}/failures-skipped", (HttpContext context, string jobId) => Skip(context, databasePath, jobId, true));
    app.MapDelete("/api/app/imports/{jobId}/failures-skipped", (HttpContext context, string jobId) => Skip(context, databasePath, jobId, false));
    // Opens the computer's file manager at a file of the import, or at the nearest folder of it that is still there.
    app.MapPost("/api/app/imports/{jobId}/show-in-folder", async (HttpContext context, string jobId) =>
    {
      using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
      var path = body.RootElement.TryGetProperty("path", out var value) ? value.GetString() : null;
      if (string.IsNullOrWhiteSpace(path) || !InSourceFolders(databasePath, jobId, path))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "VALIDATION_ERROR", "Only a file in the import's own folders can be shown.");
      }

      return ShowInFolder(Path.GetFullPath(path))
          ? Results.Json(new { shown = true })
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", "Neither the file nor a folder of it is there now.");
    });
    return app;
  }

  /// <summary>Whether the user skipped the import's files that could not be opened.</summary>
  public static bool FailuresSkipped(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT 1 FROM import_failures_skipped WHERE job_id = $job;";
    command.Parameters.AddWithValue("$job", jobId);
    return command.ExecuteScalar() is not null;
  }

  private static IResult Skip(HttpContext context, string databasePath, string jobId, bool skipped) =>
      SetSkipped(databasePath, jobId, skipped)
          ? Results.Json(new { jobId, failuresSkipped = skipped })
          : SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "NOT_FOUND", $"Import '{jobId}' was not found.");

  /// <summary>Skips the import's files that could not be opened, or lists them again; false for an unknown import.</summary>
  public static bool SetSkipped(string databasePath, string jobId, bool skipped)
  {
    using var connection = PipelineSqlite.OpenInteractiveWriter(databasePath);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "SELECT 1 FROM jobs WHERE id = $job AND type = 'import';";
      command.Parameters.AddWithValue("$job", jobId);
      if (command.ExecuteScalar() is null)
      {
        return false;
      }

      command.CommandText = skipped
          ? "INSERT INTO import_failures_skipped (job_id, skipped_at) VALUES ($job, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')) ON CONFLICT (job_id) DO NOTHING;"
          : "DELETE FROM import_failures_skipped WHERE job_id = $job;";
      command.ExecuteNonQuery();
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
    return true;
  }

  /// <summary>Whether a path lies in one of the folders an import was given.</summary>
  private static bool InSourceFolders(string databasePath, string jobId, string path)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT selected_path FROM job_source_folders WHERE job_id = $job;";
    command.Parameters.AddWithValue("$job", jobId);
    var full = Path.GetFullPath(path);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reader.GetString(0))) + Path.DirectorySeparatorChar;
      if (full.StartsWith(folder, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
      {
        return true;
      }
    }

    return false;
  }

  /// <summary>Opens the file manager with the file chosen, or at its nearest folder that exists; false when none does.</summary>
  private static bool ShowInFolder(string path)
  {
    var folder = File.Exists(path) ? null : Path.GetDirectoryName(path);
    while (folder is not null && !Directory.Exists(folder))
    {
      folder = Path.GetDirectoryName(folder);
    }

    if (folder is null && !File.Exists(path))
    {
      return false;
    }

    var start = OperatingSystem.IsWindows()
        // Explorer reads "/select," and the quoted path as one argument of its own making, not as a quoted whole.
        ? new System.Diagnostics.ProcessStartInfo("explorer.exe", folder is null ? $"/select,\"{path}\"" : $"\"{folder}\"")
        : OperatingSystem.IsMacOS()
            ? new System.Diagnostics.ProcessStartInfo("open") { ArgumentList = { folder is null ? "-R" : folder } }
            : new System.Diagnostics.ProcessStartInfo("xdg-open") { ArgumentList = { folder ?? Path.GetDirectoryName(path)! } };
    if (OperatingSystem.IsMacOS() && folder is null)
    {
      start.ArgumentList.Add(path);
    }

    start.UseShellExecute = false;
    try
    {
      using var process = System.Diagnostics.Process.Start(start);
      return true;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      // No file manager to open (a server without a desktop): nothing is shown.
      return false;
    }
  }

  public static JsonObject? Read(string databasePath, string jobId, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    string? parameters;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT job_params FROM jobs WHERE id = $job AND type IN ('import', 'rerun');";
      command.Parameters.AddWithValue("$job", jobId);
      parameters = command.ExecuteScalar() as string;
      if (parameters is null)
      {
        return null;
      }
    }

    cancellationToken.ThrowIfCancellationRequested();
    var missingFolders = MissingFolders(parameters, cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();
    var (total, files) = FailedFiles(connection, jobId, missingFolders.Select(folder => folder!["path"]!.GetValue<string>()).ToArray(), cancellationToken);
    cancellationToken.ThrowIfCancellationRequested();
    return new JsonObject
    {
      ["failed"] = new JsonObject { ["total"] = total, ["files"] = files },
      ["stepsFailed"] = StepsFailed(connection, jobId, cancellationToken),
      ["missingFolders"] = missingFolders,
      ["room"] = Room(databasePath),
    };
  }

  private static bool HasRerun(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM jobs WHERE source_job_id = $job AND type = 'rerun');";
    command.Parameters.AddWithValue("$job", jobId);
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
  }

  private const string NotRetriedClause = """
      AND NOT EXISTS (
          SELECT 1 FROM jobs AS r
          CROSS JOIN job_subtasks AS rs
          CROSS JOIN job_subtask_items AS ri
          WHERE r.source_job_id = i.job_id AND rs.job_id = r.id AND rs.stage_id = s.stage_id
            AND ri.subtask_id = rs.id AND ri.state = 'completed' AND ri.item_index = i.item_index)
      """;

  /// <summary>
  /// The files a step failed on, once per file (the first step that failed on it), newest step last. A file below a
  /// folder that cannot be reached is not there, and is not looked for.
  /// </summary>
  private static (long Total, JsonArray Files) FailedFiles(SqliteConnection connection, string jobId, IReadOnlyList<string> unreachable, CancellationToken cancellationToken)
  {
    var retryFilter = HasRerun(connection, jobId) ? NotRetriedClause : string.Empty;
    using var command = connection.CreateCommand();
    // A file found by discovery carries its path; a later step works on the photo, whose path comes from where its
    // file copy was found by this import.
    command.CommandText = $"""
        WITH failed AS (
            SELECT i.id, s.stage_id, i.error_message, i.completed_at, i.minnex_item_id,
                   COALESCE(i.file_path, (
                       SELECT CASE WHEN f.relative_root = '' THEN f.selected_path
                                   ELSE substr(f.selected_path, 1, length(f.selected_path) - length(f.relative_root) - 1) END
                              || '/' || p.relative_path
                       FROM file_copies AS c
                       JOIN file_copy_paths AS p ON p.file_copy_id = c.id AND p.left_at IS NULL
                       JOIN job_source_folders AS f ON f.source_folder_id = p.source_folder_id AND f.job_id = i.job_id
                       WHERE c.minnex_item_id = i.minnex_item_id
                       ORDER BY p.relative_path LIMIT 1)) AS path
            -- From the import's steps with failures, through the index of each step's items by state: a large import
            -- has hundreds of thousands of items and only a few failed ones.
            FROM job_subtasks AS s
            CROSS JOIN job_subtask_items AS i ON i.subtask_id = s.id AND i.state = 'failed'
            WHERE s.job_id = $job
              AND s.failed_items > 0
              -- Only the steps that read the file say it could not be opened. A step that reads a picture with a model, or
              -- puts photos together, fails for its own reason, and the sheet counts those under the step's name.
              AND s.stage_id IN ({FileReadingList})
              {retryFilter}),
        once AS (
            SELECT *, row_number() OVER (PARTITION BY COALESCE(path, minnex_item_id, id) ORDER BY completed_at, id) AS n FROM failed)
        SELECT stage_id, error_message, path, minnex_item_id, count(*) OVER () FROM once WHERE n = 1
        ORDER BY path LIMIT $most;
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$most", MostFiles);
    var rows = new List<(string Stage, string? Message, string? Path, string? MinnexItemId)>();
    long total = 0;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        total = reader.GetInt64(4);
        rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2).Replace('/', Path.DirectorySeparatorChar), reader.IsDBNull(3) ? null : reader.GetString(3)));
      }
    }

    // A file that is gone now says so, whatever the step said when it failed. Only the first files of each step are
    // looked for, which are the ones the sheet shows; the others stay unknown.
    var perStage = new Dictionary<string, int>(StringComparer.Ordinal);
    var toLookFor = new string?[rows.Count];
    var gone = new bool[rows.Count];
    for (var index = 0; index < rows.Count; index++)
    {
      var (stage, _, path, _) = rows[index];
      if (path is not null && unreachable.Any(folder => IsBelow(path, folder)))
      {
        gone[index] = true;
      }
      else if (path is not null && perStage.GetValueOrDefault(stage) < ExistingChecked)
      {
        perStage[stage] = perStage.GetValueOrDefault(stage) + 1;
        toLookFor[index] = path;
      }
    }

    var exist = Exist(toLookFor, cancellationToken);
    var files = new JsonArray();
    for (var index = 0; index < rows.Count; index++)
    {
      var (stage, message, path, minnexItemId) = rows[index];
      files.Add(new JsonObject
      {
        ["stage"] = stage,
        ["message"] = message,
        ["path"] = path,
        ["minnexItemId"] = minnexItemId,
        ["exists"] = gone[index] ? false : exist[index],
      });
    }

    return (total, files);
  }

  /// <summary>
  /// The items the other steps failed on, counted by step: <c>[{ stage, items, waiting }]</c>. These are failures of the
  /// step, not files that could not be opened. A step that fails every item shows here as one line. <c>waiting</c> counts
  /// the photos of the step that wait for the model runtime (<see cref="AiResults.ModelRuntimeWaitingReason"/>): they are
  /// not finished, and run again by themselves (<see cref="DeviceLossRetry"/>).
  /// </summary>
  internal static JsonArray StepsFailed(SqliteConnection connection, string jobId, CancellationToken cancellationToken = default)
  {
    var retryFilter = HasRerun(connection, jobId) ? NotRetriedClause : string.Empty;
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT stage_id, SUM(failed), SUM(waiting)
        FROM (
            SELECT s.stage_id AS stage_id, 1 AS failed, 0 AS waiting
            FROM job_subtasks AS s
            CROSS JOIN job_subtask_items AS i ON i.subtask_id = s.id AND i.state = 'failed'
            WHERE s.job_id = $job AND s.stage_id NOT IN ({FileReadingList}) AND s.failed_items > 0
              {retryFilter}
            UNION ALL
            SELECT s.stage_id AS stage_id, 0 AS failed, 1 AS waiting
            FROM job_subtasks AS s
            CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_blocked_reason
                ON i.subtask_id = s.id AND i.state = 'blocked' AND i.blocked_reason = $waiting
            WHERE s.job_id = $job AND s.stage_id NOT IN ({FileReadingList}) AND s.blocked_items > 0
              {retryFilter})
        GROUP BY stage_id
        ORDER BY stage_id;
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$waiting", AiResults.ModelRuntimeWaitingReason);
    var steps = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      steps.Add(new JsonObject { ["stage"] = reader.GetString(0), ["items"] = reader.GetInt64(1), ["waiting"] = reader.GetInt64(2) });
    }

    return steps;
  }

  /// <summary>Whether a path lies below a folder.</summary>
  private static bool IsBelow(string path, string folder) =>
      path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, HostPaths.Comparison);

  /// <summary>How many files are looked for at once: a drive that does not answer holds this many threads, not one per file.</summary>
  private const int LooksAtOnce = 8;

  /// <summary>
  /// Whether each of the paths is a file now (null for no path, and for one whose answer did not come in time), asked
  /// a few at a time so one slow drive costs the budget once, not once per file, and holds only a few threads. A look
  /// that was not begun when the budget ran out is not begun at all.
  /// </summary>
  private static bool?[] Exist(IReadOnlyList<string?> paths, CancellationToken cancellationToken)
  {
    // 0: no answer, 1: there, 2: not there; one byte each, so an answer that comes after the budget cannot tear.
    var answers = new byte[paths.Count];
    var next = -1;
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var workers = Enumerable.Range(0, Math.Min(LooksAtOnce, paths.Count)).Select(_ => Task.Run(() =>
    {
      while (!cancellationToken.IsCancellationRequested && clock.Elapsed < ExistsBudget && Interlocked.Increment(ref next) is var at && at < paths.Count)
      {
        if (paths[at] is { } path)
        {
          answers[at] = File.Exists(path) ? (byte)1 : (byte)2;
        }
      }
    })).ToArray();
    Task.WaitAll(workers, (int)ExistsBudget.TotalMilliseconds, cancellationToken);
    return answers.Select(answer => answer == 0 ? (bool?)null : answer == 1).ToArray();
  }

  /// <summary>The source folders that cannot be reached now, with the drive they are on and whether it is connected.</summary>
  private static JsonArray MissingFolders(string parameters, CancellationToken cancellationToken)
  {
    var missing = new JsonArray();
    using var document = JsonDocument.Parse(parameters);
    if (!document.RootElement.TryGetProperty(Stories.ImportStoryJobs.SourceFoldersParameter, out var folders) || folders.ValueKind != JsonValueKind.Array)
    {
      return missing;
    }

    foreach (var folder in folders.EnumerateArray().Select(entry => entry.GetString()).OfType<string>())
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (Directory.Exists(folder))
      {
        continue;
      }

      var root = Path.GetPathRoot(folder);
      var drive = Drive(root);
      missing.Add(new JsonObject
      {
        ["path"] = folder,
        ["drive"] = root,
        ["driveName"] = drive?.Name,
        ["driveConnected"] = drive?.Connected ?? false,
      });
    }

    return missing;
  }

  /// <summary>A drive's name and whether it is there: a drive that is not connected has no name to read.</summary>
  private static (string? Name, bool Connected)? Drive(string? root)
  {
    if (string.IsNullOrEmpty(root))
    {
      return null;
    }

    try
    {
      var drive = new DriveInfo(root);
      if (!drive.IsReady)
      {
        return (null, false);
      }

      return (string.IsNullOrWhiteSpace(drive.VolumeLabel) ? null : drive.VolumeLabel, true);
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
    {
      // A network share or a mount point is not a drive letter: whether its folder is there is all that is known.
      return (null, Directory.Exists(root));
    }
  }

  /// <summary>The free room on the drive the library is on, and whether it is low.</summary>
  private static JsonObject? Room(string databasePath)
  {
    try
    {
      var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(databasePath))!);
      if (!drive.IsReady)
      {
        return null;
      }

      return new JsonObject
      {
        ["drive"] = drive.Name,
        ["freeBytes"] = drive.AvailableFreeSpace,
        ["totalBytes"] = drive.TotalSize,
        ["low"] = drive.AvailableFreeSpace < LowRoomBytes,
      };
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }
}
