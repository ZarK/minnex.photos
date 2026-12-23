using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One run of an export: the export job, or a job that runs its failed photos again.</summary>
internal sealed record ExportRun(string JobId, string State, string? CompletedAt);

/// <summary>
/// How exports stand (<c>GET /api/app/exports/{jobId}</c> and <c>GET /api/app/exports</c>): the counts of an export, the
/// photos its latest run could not write with the files of each, and the file copies of its photos the import could not
/// read, which it does not write. "Try these again" starts a run of the export job's failed photos; the report then
/// tells that run.
/// </summary>
internal sealed class ExportReports
{
  /// <summary>The most failed photos, and the most files not exported, one answer lists; the counts hold them all.</summary>
  private const int MostListed = 500;

  /// <summary>How many runs of runs are followed up to the export job.</summary>
  private const int MostRunSteps = 16;

  /// <summary>
  /// The present file copies of the export job's photos (<c>$job</c>) that the import could not read and the export has
  /// no file of, in the order of the photos: <c>minnex_item_id, id, relative_path</c>. A file copy written before the
  /// import found it damaged was exported, and is not one of them.
  /// </summary>
  private static readonly string NotExportedCopies = $"""
      SELECT c.minnex_item_id, c.id, c.relative_path
      FROM job_subtask_items AS i
      JOIN file_copies AS c ON c.minnex_item_id = i.minnex_item_id AND c.state = 'present'
      WHERE i.job_id = $job AND {ExportPlanner.DamagedCopy}
        AND NOT EXISTS (
            SELECT 1 FROM export_files AS f
            WHERE f.export_id = (SELECT json_extract(x.job_params, '$.export.exportId') FROM jobs AS x WHERE x.id = $job)
              AND f.file_copy_id = c.id)
      ORDER BY i.item_index, c.relative_path, c.id
      """;

  private readonly string databasePath;
  private readonly LibraryIdentityQueries identity;

  public ExportReports(string databasePath)
  {
    this.databasePath = databasePath;
    identity = new LibraryIdentityQueries(databasePath);
  }

  /// <summary>
  /// How an export stands, read by the id of its job or of a run of it: the export job's folder and counts, and the
  /// state, failed photos and end of its latest run, which is the one the report tells. Null for a job that is no export.
  /// </summary>
  public JsonObject? Read(string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction();
    if (ExportJobOf(connection, jobId) is not { } exportJobId || Summary(connection, exportJobId) is not { } summary)
    {
      return null;
    }

    var (answer, exportId, latest) = summary;
    answer["failed"] = Failed(connection, exportId, latest.JobId);
    answer["notExported"] = NotExported(connection, exportJobId);
    transaction.Commit();
    return answer;
  }

  /// <summary>The newest exports, newest first by when the export job was made, each as its latest run stands.</summary>
  public JsonArray Recent(int limit)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction();
    var jobIds = new List<string>(limit);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT j.id FROM jobs AS j
          JOIN exports AS e ON e.id = json_extract(j.job_params, '$.export.exportId')
          WHERE j.source_job_id IS NULL
          ORDER BY j.created_at DESC, j.id DESC
          LIMIT $limit;
          """;
      command.Parameters.AddWithValue("$limit", limit);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        jobIds.Add(reader.GetString(0));
      }
    }

    var exports = new JsonArray();
    foreach (var jobId in jobIds)
    {
      if (Summary(connection, jobId) is not { } summary)
      {
        continue;
      }

      var entry = summary.Answer;
      var counts = entry["counts"]!;
      exports.Add(new JsonObject
      {
        ["jobId"] = entry["jobId"]!.DeepClone(),
        ["runJobId"] = entry["runJobId"]!.DeepClone(),
        ["state"] = entry["state"]!.DeepClone(),
        ["targetFolder"] = entry["targetFolder"]!.DeepClone(),
        ["counts"] = new JsonObject
        {
          ["items"] = counts["items"]!.DeepClone(),
          ["files"] = counts["files"]!.DeepClone(),
          ["written"] = counts["written"]!.DeepClone(),
          ["failed"] = counts["failed"]!.DeepClone(),
          ["notWritten"] = counts["notWritten"]!.DeepClone(),
          ["notExported"] = counts["notExported"]!.DeepClone(),
        },
        ["createdAt"] = entry["createdAt"]!.DeepClone(),
        ["completedAt"] = entry["completedAt"]?.DeepClone(),
      });
    }

    transaction.Commit();
    return exports;
  }

  /// <summary>
  /// The runs of an export: the export job, then every job that runs its failed photos again (its <c>source_job_id</c>),
  /// by when they were made. The last one is the latest run.
  /// </summary>
  public static IReadOnlyList<ExportRun> RunsOf(SqliteConnection connection, string exportJobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, state, completed_at FROM (
            SELECT id, state, completed_at, 0 AS run, created_at FROM jobs WHERE id = $job
            UNION ALL
            SELECT id, state, completed_at, 1 AS run, created_at FROM jobs WHERE source_job_id = $job)
        ORDER BY run, created_at, id;
        """;
    command.Parameters.AddWithValue("$job", exportJobId);
    var runs = new List<ExportRun>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      runs.Add(new ExportRun(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
    }

    return runs;
  }

  /// <summary>
  /// The export job of a job: the job itself when it is one, else the job it runs again, followed up through the runs of
  /// runs. Null for a job that is no export.
  /// </summary>
  private static string? ExportJobOf(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT j.source_job_id, EXISTS (SELECT 1 FROM exports AS e WHERE e.id = json_extract(j.job_params, '$.export.exportId'))
        FROM jobs AS j WHERE j.id = $job;
        """;
    var parameter = command.Parameters.Add("$job", SqliteType.Text);
    var current = jobId;
    for (var step = 0; step < MostRunSteps; step++)
    {
      parameter.Value = current;
      using var reader = command.ExecuteReader();
      if (!reader.Read() || !reader.GetBoolean(1))
      {
        return null;
      }

      if (reader.IsDBNull(0))
      {
        return current;
      }

      current = reader.GetString(0);
    }

    return null;
  }

  /// <summary>
  /// The answer of an export job without its lists: the export's folder, settings and counts, and the state and end of
  /// its latest run, with the export id and that run. Null when the job is no export job.
  /// </summary>
  private static (JsonObject Answer, string ExportId, ExportRun Latest)? Summary(SqliteConnection connection, string exportJobId)
  {
    var runs = RunsOf(connection, exportJobId);
    if (runs.Count == 0)
    {
      return null;
    }

    var latest = runs[^1];
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT e.id, e.target_folder, e.settings, e.item_count, e.file_count, e.total_bytes, j.created_at,
               (SELECT COUNT(*) FROM export_files AS f WHERE f.export_id = e.id AND f.state = 'written'),
               (SELECT COUNT(*) FROM job_subtask_items AS i WHERE i.job_id = $run AND i.state = 'failed'),
               (SELECT COUNT(*) FROM export_files AS f
                WHERE f.export_id = e.id AND f.state = 'planned'
                  AND f.item_index IN (SELECT i.item_index FROM job_subtask_items AS i WHERE i.job_id = $run AND i.state = 'failed')),
               (SELECT COUNT(*) FROM ({NotExportedCopies}))
        FROM jobs AS j
        JOIN exports AS e ON e.id = json_extract(j.job_params, '$.export.exportId')
        WHERE j.id = $job;
        """;
    command.Parameters.AddWithValue("$job", exportJobId);
    command.Parameters.AddWithValue("$run", latest.JobId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var failed = reader.GetInt64(8);
    var exportId = reader.GetString(0);
    var answer = new JsonObject
    {
      ["jobId"] = exportJobId,
      ["runJobId"] = latest.JobId,
      ["exportId"] = exportId,
      ["state"] = latest.State,
      ["targetFolder"] = reader.GetString(1),
      ["settings"] = JsonNode.Parse(reader.GetString(2)),
      ["counts"] = new JsonObject
      {
        ["items"] = reader.GetInt64(3),
        ["files"] = reader.GetInt64(4),
        ["bytes"] = reader.GetInt64(5),
        ["written"] = reader.GetInt64(7),
        ["failed"] = failed,
        ["notWritten"] = reader.GetInt64(9),
        ["notExported"] = reader.GetInt64(10),
      },
      ["createdAt"] = reader.GetString(6),
      ["completedAt"] = latest.CompletedAt,
      ["canRetry"] = failed > 0 && latest.State is "completed" or "completed_with_errors" or "failed" or "cancelled",
    };
    return (answer, exportId, latest);
  }

  /// <summary>
  /// The failed photos of a run, by their number in the export: each with the run's message and the files of it that
  /// are not written yet.
  /// </summary>
  private static JsonArray Failed(SqliteConnection connection, string exportId, string runJobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT i.minnex_item_id, i.error_message,
               (SELECT json_group_array(json_object('folder', f.relative_folder, 'name', f.file_name))
                FROM (SELECT relative_folder, file_name FROM export_files
                      WHERE export_id = $export AND item_index = i.item_index AND state = 'planned' ORDER BY seq) AS f)
        FROM job_subtask_items AS i
        WHERE i.job_id = $run AND i.state = 'failed'
        ORDER BY i.item_index
        LIMIT $most;
        """;
    command.Parameters.AddWithValue("$export", exportId);
    command.Parameters.AddWithValue("$run", runJobId);
    command.Parameters.AddWithValue("$most", MostListed);
    var failed = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      failed.Add(new JsonObject
      {
        ["minnexItemId"] = reader.IsDBNull(0) ? null : reader.GetString(0),
        ["message"] = reader.IsDBNull(1) ? null : reader.GetString(1),
        ["files"] = JsonNode.Parse(reader.GetString(2)),
      });
    }

    return failed;
  }

  /// <summary>
  /// The file copies of the export's photos that the import could not read, which the export does not write
  /// (<see cref="ExportPlanner.DamagedCopy"/>): each with its photo and the path of its file, in the order of the photos.
  /// </summary>
  private JsonArray NotExported(SqliteConnection connection, string exportJobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"{NotExportedCopies} LIMIT $most;";
    command.Parameters.AddWithValue("$job", exportJobId);
    command.Parameters.AddWithValue("$most", MostListed);
    var copies = new List<(string MinnexItemId, string FileCopyId, string RelativePath)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        copies.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
      }
    }

    var notExported = new JsonArray();
    foreach (var (minnexItemId, fileCopyId, relativePath) in copies)
    {
      notExported.Add(new JsonObject
      {
        ["minnexItemId"] = minnexItemId,
        // The full path where the folder of the file is known on this computer; else its path in its folder.
        ["path"] = identity.FindFileCopyFile(fileCopyId).FilePath ?? relativePath,
      });
    }

    return notExported;
  }
}
