using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Studio;

/// <summary>The states of a job of Photos on Minnex Studio.</summary>
internal static class StudioJobState
{
  /// <summary>Made by Photos, not yet running on Studio: the picture is made ready and sent.</summary>
  public const string Queued = "queued";

  /// <summary>Running on Studio.</summary>
  public const string Running = "running";

  /// <summary>Studio is done and its result is being kept as a version.</summary>
  public const string Saving = "saving";

  /// <summary>
  /// A result waits for the user's word: a preview (kept by making it again at full quality, or let go), or the full
  /// quality result of a preview (kept as a version, or let go with its preview).
  /// </summary>
  public const string Ready = "ready";

  /// <summary>The result is a version of the photo.</summary>
  public const string Kept = "kept";

  /// <summary>The result is held, and could not be saved as a version: the user can try saving again, or let it go.</summary>
  public const string Unsaved = "unsaved";

  public const string Failed = "failed";

  /// <summary>Studio did not hand the result over (its own check stopped it).</summary>
  public const string Withheld = "withheld";

  public const string Cancelled = "cancelled";

  /// <summary>Studio stopped or no longer knows the job: nothing was made.</summary>
  public const string Lost = "lost";

  /// <summary>The user did not keep the preview, or it waited too long.</summary>
  public const string Discarded = "discarded";

  public static readonly string[] Unfinished = { Queued, Running, Saving };

  /// <summary>The states in which a result is held in the derivatives folder and no version names it yet.</summary>
  public static readonly string[] Holding = { Ready, Saving, Unsaved };

  public static bool IsUnfinished(string state) => Unfinished.Contains(state, StringComparer.Ordinal);

  /// <summary>The states as a list for SQL.</summary>
  public static string Sql(IEnumerable<string> states) => string.Join(", ", states.Select(state => $"'{state}'"));
}

/// <summary>One job of Photos on Studio, as the library keeps it.</summary>
internal sealed record StudioJobRow(
    string Id,
    string MinnexItemId,
    string Tool,
    JsonObject Params,
    string Quality,
    string? From,
    string? PreviewOf,
    string State,
    string? StudioJobId,
    long? Seed,
    int? Percent,
    string? Step,
    string? Message,
    JsonObject? Recipe,
    string? ResultFile,
    string? ResultId,
    string? ResultFormat,
    int? ResultWidth,
    int? ResultHeight,
    long? ResultBytes,
    string? ResultSha256,
    string? DerivativeId,
    string? ChangeSetId,
    string CreatedAt,
    string UpdatedAt,
    JsonObject? Frame = null)
{
  /// <summary>Whether a result is held for the user's word: a preview, a final result of a preview, or one that could not be saved.</summary>
  public bool HoldsResult => ResultFile is not null && State is StudioJobState.Ready or StudioJobState.Unsaved;

  /// <summary>The job as the app shows it. A result that is not kept yet is read from <c>resultUrl</c>; <c>beforeUrl</c> is the picture it started from, when that is a version.</summary>
  public JsonObject ToJson() => new()
  {
    ["id"] = Id,
    ["minnexItemId"] = MinnexItemId,
    ["tool"] = Tool,
    ["title"] = StudioTools.Title(Tool),
    ["params"] = Params.DeepClone(),
    ["quality"] = Quality,
    ["from"] = From,
    ["previewOf"] = PreviewOf,
    ["beforeUrl"] = From is null ? null : $"/api/app/derivatives/{Uri.EscapeDataString(From)}/thumb",
    ["state"] = State,
    ["percent"] = Percent,
    ["step"] = Step,
    ["message"] = Message,
    ["derivativeId"] = DerivativeId,
    ["changeSetId"] = ChangeSetId,
    ["makesVideo"] = StudioTools.MakesVideo(Tool),
    ["generated"] = true,
    ["check"] = "not_checked",
    ["label"] = StudioTools.NotCheckedLabel,
    ["resultUrl"] = HoldsResult ? $"/api/app/studio/jobs/{Uri.EscapeDataString(Id)}/result" : null,
    ["width"] = ResultWidth,
    ["height"] = ResultHeight,
    ["createdAt"] = CreatedAt,
    ["updatedAt"] = UpdatedAt,
  };
}

/// <summary>What a command that keeps a result of Studio as a version needs, read from the job that holds it.</summary>
internal interface IStudioResults
{
  /// <summary>
  /// The result of a job that is being kept, for the minnex item.
  /// </summary>
  /// <exception cref="IntentValidationException">There is no such result for that photo, or it is a version already.</exception>
  StudioJobRow Saving(string jobId, string minnexItemId);
}

/// <summary>
/// The jobs Photos runs on Minnex Studio, kept in the library so that a job outlives the page, and the engine's restart:
/// what was asked, where it is, and the result that waits for the user's word. Every change is a write turn of its own;
/// a change that moves a job from one state to another says which states it may come from, so two things that happen at
/// the same moment (a cancel and the end of the job) cannot both win.
/// </summary>
internal sealed class StudioJobStore : IStudioResults
{
  public const string Table = "studio_jobs";

  public static LibrarySchemaPart SchemaPart { get; } = new("studio", new[]
  {
    $"""
    -- The jobs of Photos on Minnex Studio: a job outlives the page and the engine's restart; a result that waits for the user's word is a file in the derivatives folder.
    CREATE TABLE IF NOT EXISTS {Table} (
            id TEXT PRIMARY KEY,
            minnex_item_id TEXT NOT NULL,
            tool TEXT NOT NULL,
            params TEXT NOT NULL CHECK (json_valid(params)),
            quality TEXT NOT NULL CHECK (quality IN ('preview', 'final')),
            from_version TEXT,
            preview_of TEXT,
            state TEXT NOT NULL,
            studio_job_id TEXT,
            seed INTEGER,
            percent INTEGER,
            step TEXT,
            message TEXT,
            recipe TEXT CHECK (recipe IS NULL OR json_valid(recipe)),
            result_file TEXT,
            result_id TEXT,
            result_format TEXT,
            result_width INTEGER,
            result_height INTEGER,
            result_bytes INTEGER,
            result_sha256 TEXT,
            derivative_id TEXT,
            change_set_id TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            -- The frame of the picture that was sent (its file, orientation and quarter turns), for the recipe of the version.
            frame TEXT CHECK (frame IS NULL OR json_valid(frame))
    );
    """,
    $"CREATE INDEX IF NOT EXISTS idx_studio_jobs_item ON {Table}(minnex_item_id);",
    $"CREATE INDEX IF NOT EXISTS idx_studio_jobs_state ON {Table}(state);",
  });

  private const string Columns = "id, minnex_item_id, tool, params, quality, from_version, preview_of, state, studio_job_id, seed, percent, step, message, recipe, "
      + "result_file, result_id, result_format, result_width, result_height, result_bytes, result_sha256, derivative_id, change_set_id, created_at, updated_at, frame";

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;

  public StudioJobStore(string databasePath, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  /// <summary>The files of the results that wait for the user's word, are being kept, or could not be saved yet: the sweep of the derivatives folder leaves them.</summary>
  public static IReadOnlyList<string> HeldFiles(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT result_file FROM {Table} WHERE result_file IS NOT NULL AND state IN ({StudioJobState.Sql(StudioJobState.Holding)});";
    var files = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      files.Add(reader.GetString(0));
    }

    return files;
  }

  public void Insert(StudioJobRow row)
  {
    Write(command =>
    {
      command.CommandText = $"""
          INSERT INTO {Table} (id, minnex_item_id, tool, params, quality, from_version, preview_of, state, seed, created_at, updated_at)
          VALUES ($id, $item, $tool, $params, $quality, $from, $previewOf, $state, $seed, $now, $now);
          """;
      command.Parameters.AddWithValue("$id", row.Id);
      command.Parameters.AddWithValue("$item", row.MinnexItemId);
      command.Parameters.AddWithValue("$tool", row.Tool);
      command.Parameters.AddWithValue("$params", row.Params.ToJsonString());
      command.Parameters.AddWithValue("$quality", row.Quality);
      command.Parameters.AddWithValue("$from", (object?)row.From ?? DBNull.Value);
      command.Parameters.AddWithValue("$previewOf", (object?)row.PreviewOf ?? DBNull.Value);
      command.Parameters.AddWithValue("$state", row.State);
      command.Parameters.AddWithValue("$seed", (object?)row.Seed ?? DBNull.Value);
      command.Parameters.AddWithValue("$now", Stamp());
      command.ExecuteNonQuery();
    });
  }

  public StudioJobRow? Get(string id)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT {Columns} FROM {Table} WHERE id = $id;";
    command.Parameters.AddWithValue("$id", id);
    return Read(command).FirstOrDefault();
  }

  /// <summary>The jobs of a photo that are not over, or that wait for the user's word, or ended in the last day, newest first.</summary>
  public IReadOnlyList<StudioJobRow> ListOf(string minnexItemId, TimeSpan recent)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    if (MinnexItems.ResolveId(connection, minnexItemId) is not { } itemId)
    {
      return Array.Empty<StudioJobRow>();
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT {Columns} FROM {Table}
        WHERE minnex_item_id = $item AND state NOT IN ('{StudioJobState.Kept}', '{StudioJobState.Discarded}') AND (state IN ({StudioJobState.Sql(StudioJobState.Unfinished.Concat(StudioJobState.Holding))}) OR updated_at > $since)
        ORDER BY created_at DESC, id DESC;
        """;
    command.Parameters.AddWithValue("$item", itemId);
    command.Parameters.AddWithValue("$since", Stamp(utcNow() - recent));
    return Read(command);
  }

  /// <summary>The jobs that were not over when the engine stopped, oldest first.</summary>
  public IReadOnlyList<StudioJobRow> Unfinished()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT {Columns} FROM {Table} WHERE state IN ('{StudioJobState.Queued}', '{StudioJobState.Running}', '{StudioJobState.Saving}') ORDER BY created_at, id;";
    return Read(command);
  }

  /// <summary>
  /// An unfinished job of the same request: the photo, tool, settings (written in one order, so equal settings are equal
  /// text), quality, base, seed and the preview it keeps. It is the repeat of a request that is on its way.
  /// </summary>
  public StudioJobRow? FindRepeat(string minnexItemId, string tool, JsonObject parameters, string quality, string? from, long? seed, string? previewOf)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT {Columns} FROM {Table}
        WHERE minnex_item_id = $item AND tool = $tool AND quality = $quality AND params = $params AND COALESCE(from_version, '') = $from
          AND COALESCE(seed, -1) = $seed AND COALESCE(preview_of, '') = $previewOf
          AND state IN ({StudioJobState.Sql(StudioJobState.Unfinished)})
        ORDER BY created_at LIMIT 1;
        """;
    command.Parameters.AddWithValue("$item", minnexItemId);
    command.Parameters.AddWithValue("$tool", tool);
    command.Parameters.AddWithValue("$quality", quality);
    command.Parameters.AddWithValue("$params", parameters.ToJsonString());
    command.Parameters.AddWithValue("$from", from ?? string.Empty);
    command.Parameters.AddWithValue("$seed", seed ?? -1);
    command.Parameters.AddWithValue("$previewOf", previewOf ?? string.Empty);
    return Read(command).FirstOrDefault();
  }

  /// <summary>The full-quality job of a preview that has not ended without a result: on its way, waiting for a word, or not saved yet.</summary>
  public StudioJobRow? FinalOf(string previewId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT {Columns} FROM {Table} WHERE preview_of = $preview AND state IN ({StudioJobState.Sql(StudioJobState.Unfinished.Concat(StudioJobState.Holding))}) ORDER BY created_at DESC LIMIT 1;";
    command.Parameters.AddWithValue("$preview", previewId);
    return Read(command).FirstOrDefault();
  }

  /// <summary>The jobs whose result is held while their photo is no longer shown as it is (hidden, blurred, left out or gone): their results go.</summary>
  public IReadOnlyList<StudioJobRow> HeldForVeiledPhotos()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT {Columns} FROM {Table} AS held
        WHERE held.result_file IS NOT NULL AND held.state IN ('{StudioJobState.Ready}', '{StudioJobState.Unsaved}') AND NOT {ShownItems.Clear("held.minnex_item_id")};
        """;
    return Read(command);
  }

  public int CountUnfinished()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT COUNT(*) FROM {Table} WHERE state IN ({StudioJobState.Sql(StudioJobState.Unfinished)});";
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>Studio took the job: its id, and the frame of the picture it was given.</summary>
  public bool Submitted(string id, string studioJobId, JsonObject? frame) =>
      Change(id, new[] { StudioJobState.Queued }, StudioJobState.Running, ("studio_job_id", studioJobId), ("frame", frame?.ToJsonString()), ("percent", 0), ("step", null));

  public bool Progress(string id, int? percent, string? step) =>
      Change(id, new[] { StudioJobState.Running }, StudioJobState.Running, ("percent", percent), ("step", step));

  /// <summary>The job waits for Studio, which does not answer now (or asked to wait): the words say so, and the job stays as it is.</summary>
  public bool Waiting(string id, string? step) =>
      Change(id, new[] { StudioJobState.Queued, StudioJobState.Running }, null, ("step", step));

  /// <summary>The result is in the derivatives folder: it waits for the user (a preview, or a final result of one), or a final result is kept at once.</summary>
  public bool Held(string id, string state, HeldPicture held, JsonObject recipe, long? seed) =>
      Change(id, new[] { StudioJobState.Queued, StudioJobState.Running }, state,
          ("result_file", held.File), ("result_id", held.Id), ("result_format", held.Format), ("result_width", held.Width), ("result_height", held.Height),
          ("result_bytes", held.Bytes), ("result_sha256", held.Sha256), ("recipe", recipe.ToJsonString()), ("seed", seed), ("percent", 100), ("step", null), ("message", null));

  /// <summary>The user kept a result that waited, or tries saving one again: it is being kept.</summary>
  public bool ToSaving(string id) =>
      Change(id, new[] { StudioJobState.Ready, StudioJobState.Unsaved }, StudioJobState.Saving, ("message", null));

  /// <summary>The result is a version.</summary>
  public bool Kept(string id, string derivativeId, string? changeSetId) =>
      Change(id, new[] { StudioJobState.Saving }, StudioJobState.Kept, ("derivative_id", derivativeId), ("change_set_id", changeSetId), ("message", null));

  /// <summary>The result could not be saved: it stays held, with the words of why, for the user to try again.</summary>
  public bool Unsaved(string id, string message) =>
      Change(id, new[] { StudioJobState.Saving }, StudioJobState.Unsaved, ("message", message));

  /// <summary>The job ended without a result, or its result is not wanted.</summary>
  public bool End(string id, string[] from, string state, string? message) =>
      Change(id, from, state, ("message", message), ("step", null), ("result_file", null), ("result_id", null));

  /// <summary>The file a derivative row names, if one does: the result of a job was recorded as a version.</summary>
  public string? DerivativeOfFile(string file)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT id FROM {DerivativeStore.Table} WHERE file_path = $file AND state = 'active';";
    command.Parameters.AddWithValue("$file", file);
    return command.ExecuteScalar() as string;
  }

  /// <summary>
  /// Lets go of results that waited too long for a word, and takes the rows of jobs that ended long ago away, with the
  /// result a row still held (one that could not be saved is held as long as its row is there). Returns the files that go.
  /// </summary>
  public IReadOnlyList<string> Expire(TimeSpan heldFor, TimeSpan keepRowsFor)
  {
    var expired = new List<(string Id, string File)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"SELECT id, result_file FROM {Table} WHERE state = '{StudioJobState.Ready}' AND result_file IS NOT NULL AND updated_at < $before;";
      command.Parameters.AddWithValue("$before", Stamp(utcNow() - heldFor));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        expired.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    var files = expired.Where(entry => End(entry.Id, new[] { StudioJobState.Ready }, StudioJobState.Discarded, null)).Select(entry => entry.File).ToList();
    Write(command =>
    {
      command.CommandText = $"DELETE FROM {Table} WHERE state NOT IN ({StudioJobState.Sql(StudioJobState.Unfinished.Append(StudioJobState.Ready))}) AND updated_at < $before RETURNING result_file, state;";
      command.Parameters.AddWithValue("$before", Stamp(utcNow() - keepRowsFor));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        // The file of a kept result is its version's.
        if (!reader.IsDBNull(0) && reader.GetString(1) != StudioJobState.Kept)
        {
          files.Add(reader.GetString(0));
        }
      }
    });
    return files;
  }

  /// <inheritdoc />
  public StudioJobRow Saving(string jobId, string minnexItemId)
  {
    var row = Get(jobId);
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var jobItem = row is null ? null : MinnexItems.ResolveId(connection, row.MinnexItemId);
    if (row is null || row.State != StudioJobState.Saving || row.ResultFile is null || jobItem is null || jobItem != MinnexItems.ResolveId(connection, minnexItemId))
    {
      throw new IntentValidationException("payload.job", "There is no result of Minnex Studio to keep for this photo.");
    }

    return DerivativeOfFile(row.ResultFile) is null ? row : throw new IntentValidationException("payload.job", "This result is a version already.");
  }

  /// <summary>
  /// Moves a job from one of the states in <paramref name="from"/> to <paramref name="to"/> with the columns given, in
  /// one write turn; false when the job was in another state (something else decided first).
  /// </summary>
  private bool Change(string id, string[] from, string? to, params (string Column, object? Value)[] columns)
  {
    var changed = false;
    Write(command =>
    {
      var sets = string.Join(", ", columns.Select((entry, index) => $"{entry.Column} = $c{index}"));
      var states = string.Join(", ", from.Select((_, index) => $"$s{index}"));
      command.CommandText = $"UPDATE {Table} SET state = COALESCE($to, state), {(sets.Length > 0 ? sets + ", " : string.Empty)}updated_at = $now WHERE id = $id AND state IN ({states});";
      command.Parameters.AddWithValue("$to", (object?)to ?? DBNull.Value);
      command.Parameters.AddWithValue("$now", Stamp());
      command.Parameters.AddWithValue("$id", id);
      for (var index = 0; index < columns.Length; index++)
      {
        command.Parameters.AddWithValue($"$c{index}", columns[index].Value ?? DBNull.Value);
      }

      for (var index = 0; index < from.Length; index++)
      {
        command.Parameters.AddWithValue($"$s{index}", from[index]);
      }

      changed = command.ExecuteNonQuery() > 0;
    });
    return changed;
  }

  private void Write(Action<SqliteCommand> write)
  {
    using var connection = PipelineSqlite.OpenInteractiveWriter(databasePath);
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      write(command);
      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }

    PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
  }

  private string Stamp() => Stamp(utcNow());

  private static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  private static List<StudioJobRow> Read(SqliteCommand command)
  {
    var rows = new List<StudioJobRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
      int? Int(int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
      long? Long(int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
      rows.Add(new StudioJobRow(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          (JsonObject)JsonNode.Parse(reader.GetString(3))!,
          reader.GetString(4),
          Text(5),
          Text(6),
          reader.GetString(7),
          Text(8),
          Long(9),
          Int(10),
          Text(11),
          Text(12),
          Text(13) is { } recipe ? (JsonObject)JsonNode.Parse(recipe)! : null,
          Text(14),
          Text(15),
          Text(16),
          Int(17),
          Int(18),
          Long(19),
          Text(20),
          Text(21),
          Text(22),
          reader.GetString(23),
          reader.GetString(24),
          Text(25) is { } frame ? (JsonObject)JsonNode.Parse(frame)! : null));
    }

    return rows;
  }
}
