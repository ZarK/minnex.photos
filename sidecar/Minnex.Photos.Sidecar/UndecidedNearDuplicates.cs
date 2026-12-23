using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The new files whose near-duplicate decision an import that can still make it has yet to make, and the minnex items
/// that are no more than such files. Until its decision a new file is no photo of the library: another file of its
/// picture does not count it as the photo to join, and the Library keeps it out of sight. A partial index holds the
/// decision step's work item of each file by the file, so a lookup reads only the files asked about, however many wait.
/// It holds the work items whatever their state: the engine's writes of a work item's state never touch it.
/// </summary>
internal static class UndecidedNearDuplicates
{
  /// <summary>The states of a job that can still make decisions; a job that ended makes none.</summary>
  public const string UnfinishedJobStates = "('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling')";

  /// <summary>
  /// The near-duplicate step's work items still to do: the partial index's condition, which a lookup repeats to read
  /// through it, and the states of work not done yet.
  /// </summary>
  private static readonly string ToDo = $"i.subtask_id GLOB '*_{CopyStageContracts.JoinNearDuplicatesStageId.Value}' AND i.state IN ('ready', 'queued', 'active')";

  /// <summary>
  /// The copy-detection step's work items still to do: the partial index's condition, which a lookup repeats to read
  /// through it, and the states of work not done yet.
  /// </summary>
  private static readonly string CopyToDo = $"i.subtask_id GLOB '*_{CopyStageContracts.DetectDuplicatesStageId.Value}' AND i.state IN ('ready', 'queued', 'active')";

  public static LibrarySchemaPart SchemaPart { get; } = new("undecided_near_duplicates", new[]
  {
    $"""
    -- The near-duplicate decision of each file, by the file it is for.
    CREATE INDEX IF NOT EXISTS idx_items_near_decision ON job_subtask_items(discovered_file_id)
    WHERE subtask_id GLOB '*_{CopyStageContracts.JoinNearDuplicatesStageId.Value}';
    """,
    $"""
    -- The copy-detection decision of each file, by the file it is for.
    CREATE INDEX IF NOT EXISTS idx_items_copy_decision ON job_subtask_items(discovered_file_id)
    WHERE subtask_id GLOB '*_{CopyStageContracts.DetectDuplicatesStageId.Value}';
    """,
  });

  /// <summary>Whether the near-duplicate decision of the discovered file <c>d</c> is still to make.</summary>
  private static readonly string Waits = $"""
      EXISTS (SELECT 1 FROM job_subtask_items AS i WHERE i.discovered_file_id = d.id AND {ToDo})
      """;

  /// <summary>Whether the copy-detection decision of the discovered file <c>d</c> is still to make.</summary>
  private static readonly string WaitsForCopyCheck = $"""
      EXISTS (SELECT 1 FROM job_subtask_items AS i WHERE i.discovered_file_id = d.id AND {CopyToDo})
      """;

  /// <summary>Whether the file copy <c>c</c> is a new file of an unfinished job.</summary>
  private const string NewInUnfinishedJob = $"""
      EXISTS (SELECT 1 FROM discovered_files AS n CROSS JOIN jobs AS k ON k.id = n.job_id
              WHERE n.file_copy_id = c.id AND n.outcome = 'new' AND k.state IN {UnfinishedJobStates})
      """;

  /// <summary>
  /// The minnex items among these that are not decided photos yet: the file each shows is a new file of an unfinished
  /// import still waiting for its near-duplicate decision, and every file of it is new in an unfinished import. A photo
  /// the library had before, or one decided since, is not among them. Runs on the caller's command and transaction.
  /// </summary>
  public static HashSet<string> Items(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(command);
    var undecided = new HashSet<string>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return undecided;
    }

    command.Parameters.Clear();
    command.CommandText = $"""
        SELECT m.id
        FROM json_each($items) AS wanted
        CROSS JOIN minnex_items AS m ON m.id = wanted.value
        WHERE EXISTS (SELECT 1 FROM discovered_files AS d CROSS JOIN jobs AS j ON j.id = d.job_id
                      WHERE d.file_copy_id = m.canonical_file_copy_id AND d.outcome = 'new' AND j.state IN {UnfinishedJobStates} AND {Waits})
          AND NOT EXISTS (SELECT 1 FROM file_copies AS c WHERE c.minnex_item_id = m.id AND NOT {NewInUnfinishedJob});
        """;
    command.Parameters.AddWithValue("$items", JsonSerializer.Serialize(minnexItemIds));
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        undecided.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    return undecided;
  }

  /// <summary>
  /// The SQL for <see cref="Revisions"/>: revisions whose file waits for near-duplicate or copy-detection decision in
  /// an unfinished job.
  /// </summary>
  internal static readonly string RevisionsQuerySql = $"""
      SELECT DISTINCT d.revision_id
      FROM json_each($revisions) AS wanted
      CROSS JOIN discovered_files AS d ON d.revision_id = wanted.value
      CROSS JOIN jobs AS j ON j.id = d.job_id
      WHERE j.state IN {UnfinishedJobStates} AND ({Waits} OR {WaitsForCopyCheck});
      """;

  /// <summary>The revisions among these whose file waits for its near-duplicate or copy-detection decision in an unfinished job.</summary>
  public static HashSet<string> Revisions(SqliteConnection connection, IReadOnlyCollection<string> revisionIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    // From the revisions asked about out: started from the unfinished jobs, the read would go through all their files.
    command.CommandText = RevisionsQuerySql;
    command.Parameters.AddWithValue("$revisions", JsonSerializer.Serialize(revisionIds));
    var waiting = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      waiting.Add(reader.GetString(0));
    }

    return waiting;
  }
}
