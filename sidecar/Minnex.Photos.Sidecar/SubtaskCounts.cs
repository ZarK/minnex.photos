using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One counter of a subtask; <see cref="Label"/> is empty for a counter without a distribution.</summary>
public sealed record SubtaskCount(string Counter, string Label, long Total);

/// <summary>
/// Counters that a stage adds in the same transaction as the item writes they count, so they never
/// drift from the work. The job summaries read them instead of aggregating stored rows.
/// </summary>
public static class SubtaskCounts
{
  /// <summary>Every counter of one subtask; it reads the primary key.</summary>
  internal const string ReadSql = """
          SELECT counter, label, total
          FROM subtask_counts
          WHERE subtask_id = $subtaskId
          ORDER BY counter, label;
          """;

  /// <summary>
  /// Adds each non-zero delta to its counter on the caller's command and transaction. A delegate
  /// that the writer applies again after a rollback adds the same deltas once more; the rollback
  /// removed the first addition.
  /// </summary>
  public static void Add(SqliteCommand command, string subtaskId, IEnumerable<SubtaskCount> deltas)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(subtaskId);
    ArgumentNullException.ThrowIfNull(deltas);
    command.Parameters.Clear();
    command.CommandText = """
            INSERT INTO subtask_counts (subtask_id, counter, label, total)
            VALUES ($subtaskId, $counter, $label, $total)
            ON CONFLICT(subtask_id, counter, label) DO UPDATE SET total = total + excluded.total;
            """;
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    var counter = command.Parameters.Add("$counter", SqliteType.Text);
    var label = command.Parameters.Add("$label", SqliteType.Text);
    var total = command.Parameters.Add("$total", SqliteType.Integer);
    foreach (var delta in deltas)
    {
      if (delta.Total == 0)
      {
        continue;
      }

      counter.Value = delta.Counter;
      label.Value = delta.Label;
      total.Value = delta.Total;
      command.ExecuteNonQuery();
    }
  }

  /// <summary>Every counter of a subtask, ordered by counter and label.</summary>
  public static IReadOnlyList<SubtaskCount> Read(SqliteConnection connection, string subtaskId, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(subtaskId);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = ReadSql;
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    var counts = new List<SubtaskCount>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      counts.Add(new SubtaskCount(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
    }

    return counts;
  }
}
