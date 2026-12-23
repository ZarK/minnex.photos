using System.Collections.Concurrent;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// store_library_paths: the sweep that stores the previews of a library made before as paths relative to the library
/// folder (<see cref="LibraryFiles"/>), so the library opens from any folder. A preview stored by a full path into the
/// library folder is stored relative to it; one stored by a full path into another folder that this library holds at
/// the same place of its own thumbnail cache (a library copied or moved before it stored its paths so) is stored by
/// that place; any other keeps its full path and is reported. A pass reads up to <see cref="RowsPerPass"/> previews
/// stored by a full path, after the last one the pass before read, and writes each only while it still names the path
/// the pass read. A pass that leaves previews to read returns its item to the queue, so the engine runs the next pass.
/// The sweep ends with a pass over every preview that found none to store; it then records the version of
/// <see cref="LibraryPathRules"/> and reports the previews outside the library. A job stopped part-way keeps what its
/// passes wrote, and the next start asks for the sweep again.
/// </summary>
internal sealed class StoreLibraryPathsStageExecutor : IBatchStageExecutor
{
  /// <summary>The previews one pass reads; it bounds the pass's write.</summary>
  public const int RowsPerPass = 10_000;

  /// <summary>The previews outside the library a report names.</summary>
  private const int OutsideExamples = 5;

  private static readonly StageLaneProfile Profile = new(1, MaxLanes: 1);

  private readonly string databasePath;
  private readonly int rowsPerPass;
  private readonly ConcurrentDictionary<string, Sweep> sweeps = new(StringComparer.Ordinal);

  /// <param name="rowsPerPass">The previews one pass reads.</param>
  public StoreLibraryPathsStageExecutor(string databasePath, int rowsPerPass = RowsPerPass)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentOutOfRangeException.ThrowIfLessThan(rowsPerPass, 1);
    this.databasePath = databasePath;
    this.rowsPerPass = rowsPerPass;
  }

  public StageId StageId => LibraryPathStageContracts.StoreLibraryPathsStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new AiBatchLane((items, cancellationToken) => Pass(context.JobId, items, cancellationToken));
  }

  private StageBatchCommit Pass(string jobId, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    var sweep = sweeps.GetOrAdd(jobId, _ => new Sweep());
    var rewrites = new List<(long RowId, string From, string To)>();
    bool done;
    int pass;
    lock (sweep)
    {
      pass = sweep.Passes++;
      var rows = ReadFullPaths(sweep.AfterRowId);
      foreach (var row in rows)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (InLibrary(row) is { } stored)
        {
          rewrites.Add((row.RowId, row.FilePath, stored));
        }
        else
        {
          sweep.Outside++;
          if (sweep.Examples.Count < OutsideExamples)
          {
            sweep.Examples.Add(row.FilePath);
          }
        }
      }

      sweep.Rewrote |= rewrites.Count > 0;
      done = rows.Count < rowsPerPass && !sweep.Rewrote;
      if (rows.Count == rowsPerPass)
      {
        sweep.AfterRowId = rows[^1].RowId;
      }
      else if (!done)
      {
        // A pass over every preview that wrote some reads them all once more: a write the engine did not keep is
        // found again, and the previews left outside the library are counted from what remains.
        sweep.Restart();
      }
    }

    return command =>
    {
      command.Parameters.Clear();
      command.CommandText = "UPDATE thumbnail_artifacts SET file_path = $to WHERE rowid = $rowId AND file_path = $from;";
      var rowId = command.Parameters.Add("$rowId", SqliteType.Integer);
      var from = command.Parameters.Add("$from", SqliteType.Text);
      var to = command.Parameters.Add("$to", SqliteType.Text);
      var stored = 0;
      foreach (var rewrite in rewrites)
      {
        rowId.Value = rewrite.RowId;
        from.Value = rewrite.From;
        to.Value = rewrite.To;
        stored += command.ExecuteNonQuery();
      }

      sweep.Stored[pass] = stored;
      command.Parameters.Clear();
      if (!done)
      {
        return Array.Empty<StageItemResult>();
      }

      LibraryPathRules.Record(command);
      sweeps.TryRemove(jobId, out _);
      return items.Select(item => new StageItemResult(item.ItemId, Completed(item, sweep))).ToArray();
    };
  }

  /// <summary>
  /// The path the library stores for a preview stored by a full path: relative to the library folder when the file is
  /// in it, or the place of the library's own thumbnail cache where it holds the same preview; null for neither.
  /// </summary>
  private string? InLibrary(StoredPreview preview)
  {
    var libraryFolder = LibraryFiles.Folder(databasePath);
    if (Path.IsPathFullyQualified(preview.FilePath) && LibraryFiles.Stored(libraryFolder, preview.FilePath) is var stored && !LibraryFiles.IsFullPath(stored))
    {
      return stored;
    }

    var own = ThumbnailPaths.RelativeFile(preview.RevisionId, preview.SizeTier, preview.Format);
    return preview.FilePath.Replace('\\', '/').EndsWith('/' + own, HostPaths.Comparison) && File.Exists(LibraryFiles.FullPath(libraryFolder, own))
        ? own
        : null;
  }

  /// <summary>Up to <see cref="rowsPerPass"/> previews stored by a full path, after the given row, in row order.</summary>
  private List<StoredPreview> ReadFullPaths(long afterRowId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT rowid, file_path, revision_id, size_tier, format FROM thumbnail_artifacts
        WHERE rowid > $after AND {LibraryPathRules.FullPathSql}
        ORDER BY rowid LIMIT $limit;
        """;
    command.Parameters.AddWithValue("$after", afterRowId);
    command.Parameters.AddWithValue("$limit", rowsPerPass);
    var rows = new List<StoredPreview>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(new StoredPreview(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
    }

    return rows;
  }

  private static StageExecutionResult Completed(PipelineWorkItem item, Sweep sweep) => new(
      Success: true,
      OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [LibraryPathStageContracts.LibraryPathsField.Value] = sweep.Stored.Values.Sum().ToString(CultureInfo.InvariantCulture),
      },
      Warnings: sweep.Outside == 0
          ? null
          : new[]
          {
            new StageExecutionWarning(
                "previews_outside_library",
                "Previews stored outside the library folder keep their full paths.",
                new { count = sweep.Outside, paths = sweep.Examples.ToArray() }),
          },
      MinnexItemId: item.MinnexItemId);

  private sealed record StoredPreview(long RowId, string FilePath, string RevisionId, string SizeTier, string Format);

  /// <summary>Where a job's sweep is: the last preview read, whether its pass over every preview wrote any, and what it found.</summary>
  private sealed class Sweep
  {
    public int Passes { get; set; }

    public long AfterRowId { get; set; }

    public bool Rewrote { get; set; }

    public int Outside { get; set; }

    public List<string> Examples { get; } = new();

    /// <summary>The previews each pass wrote, set by its write: a write the engine runs again in a new transaction counts once.</summary>
    public ConcurrentDictionary<int, int> Stored { get; } = new();

    public void Restart()
    {
      AfterRowId = 0;
      Rewrote = false;
      Outside = 0;
      Examples.Clear();
    }
  }
}
