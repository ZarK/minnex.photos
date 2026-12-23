using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The items an import has of each photo, and the items whose own steps in it ended. An import job numbers its items
/// of a photo as it makes them: the files its scan finds, or the photos it is seeded with, as a rerun is with the items
/// it goes on with. A photo whose files were merged has the items of each, under the id each had then. An item's own
/// steps ended once no row of it is open in the photo's own steps (<see cref="PipelineJobPlan.PhotoSubtaskIds"/>); the
/// engine numbers it in the write that closes the last of them, so the follow-ups held back for its photo
/// (<see cref="ImportFollowUpHolds"/>) are looked at again.
/// </summary>
internal static class ImportPhotoItems
{
  public static LibrarySchemaPart SchemaPart { get; } = new("import_photo_items", new[]
  {
    """
    -- The items an import job made of each photo, by the photo's id when it made them.
    CREATE TABLE IF NOT EXISTS job_photo_items (
        job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
        minnex_item_id TEXT NOT NULL,
        item_index INTEGER NOT NULL CHECK (item_index >= 0),
        PRIMARY KEY (job_id, minnex_item_id, item_index)
    ) WITHOUT ROWID;
    """,
    """
    -- The items of an import job whose own steps ended, numbered in the order they ended.
    CREATE TABLE IF NOT EXISTS job_items_done (
        job_id TEXT NOT NULL REFERENCES jobs(id) ON DELETE CASCADE,
        seq INTEGER NOT NULL CHECK (seq >= 1),
        item_index INTEGER NOT NULL CHECK (item_index >= 0),
        minnex_item_id TEXT NOT NULL,
        done_at TEXT NOT NULL,
        PRIMARY KEY (job_id, seq)
    ) WITHOUT ROWID;
    """,
    // Whether an item is done: its rows in the photo's own steps never open again in the job.
    "CREATE INDEX IF NOT EXISTS idx_job_items_done_item ON job_items_done(job_id, item_index);",
  });

  private const string DoneSql = """
      INSERT INTO job_items_done (job_id, seq, item_index, minnex_item_id, done_at)
      VALUES ($jobId, (SELECT COALESCE(MAX(seq), 0) + 1 FROM job_items_done WHERE job_id = $jobId), $itemIndex, $minnexItemId, $now);
      """;

  /// <summary>Numbers the items an import job made of each photo, with the command of the write that makes them.</summary>
  public static void Add(SqliteCommand command, string jobId, IEnumerable<(int ItemIndex, string MinnexItemId)> items)
  {
    command.Parameters.Clear();
    command.CommandText = "INSERT INTO job_photo_items (job_id, minnex_item_id, item_index) VALUES ($jobId, $minnexItemId, $itemIndex) ON CONFLICT DO NOTHING;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var minnexItemId = command.Parameters.Add("$minnexItemId", SqliteType.Text);
    var itemIndex = command.Parameters.Add("$itemIndex", SqliteType.Integer);
    foreach (var item in items)
    {
      minnexItemId.Value = item.MinnexItemId;
      itemIndex.Value = item.ItemIndex;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>Numbers an item of an import job whose own steps ended, inside the engine write that closed its last open row.</summary>
  public static void Done(PipelineWriteContext ctx, string jobId, int itemIndex, string minnexItemId)
  {
    var command = ctx.Command(DoneSql);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$itemIndex", itemIndex);
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.Parameters.AddWithValue("$now", ctx.Now);
    command.ExecuteNonQuery();
  }

  /// <summary>The items of a job whose own steps ended after <paramref name="seen"/>, in order, with the photo each named.</summary>
  public static List<(long Seq, string MinnexItemId)> DoneAfter(SqliteConnection connection, string jobId, long seen)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT seq, minnex_item_id FROM job_items_done WHERE job_id = $jobId AND seq > $seen ORDER BY seq;";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$seen", seen);
    var done = new List<(long, string)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      done.Add((reader.GetInt64(0), reader.GetString(1)));
    }

    return done;
  }

  /// <summary>The number of the last item of a job whose own steps ended; 0 for none.</summary>
  public static long LastDone(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM job_items_done WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }
}
