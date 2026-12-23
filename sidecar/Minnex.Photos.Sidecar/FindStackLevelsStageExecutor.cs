using System.Collections.Concurrent;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Find Stack Levels: the stacks above bursts around the minnex items of the work items, with the cover of each stack
/// at each level (<see cref="StackLevelSweep"/>). A pass reads outside the write; the commit replaces the rows of the
/// run it grouped again and publishes the items whose stack or cover changed. A lane remembers what each item held
/// when a pass of its job grouped it, so a job over many items of one run (a whole library) groups that run once.
/// </summary>
internal sealed class FindStackLevelsStageExecutor : IBatchStageExecutor
{
  private static readonly StageLaneProfile Profile = new(2048, 1);
  private readonly string databasePath;
  private readonly IItemReadings? readings;
  private readonly ILibraryChangeSink? changes;
  private readonly ImportDiscoveryRepository discovery;
  private readonly Func<DateTimeOffset> clock;

  public FindStackLevelsStageExecutor(string databasePath, IItemReadings? readings = null, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.readings = readings;
    this.changes = changes;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
  }

  public StageId StageId => CopyStageContracts.FindStackLevelsStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new LevelsLane(this, context.JobId, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId));
  }

  private sealed class LevelsLane : IStageLane
  {
    private readonly FindStackLevelsStageExecutor executor;
    private readonly string jobId;
    private readonly LibraryChangeCause cause;
    private readonly ConcurrentDictionary<string, string> grouped = new(StringComparer.Ordinal);

    public LevelsLane(FindStackLevelsStageExecutor executor, string jobId, LibraryChangeCause cause)
    {
      this.executor = executor;
      this.jobId = jobId;
      this.cause = cause;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      IReadOnlyDictionary<string, string> itemOf;
      StackLevelSweepResult sweep;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        itemOf = CopyStageSupport.MinnexItemsOf(connection, executor.discovery, jobId, items);
        sweep = StackLevelSweep.Run(connection, itemOf.Values.Distinct(StringComparer.Ordinal).ToArray(), executor.readings, grouped, cancellationToken);
      }

      return command =>
      {
        if (StackLevelSweep.Write(command, sweep, MinnexItems.FormatTimestamp(executor.clock())) is not { } changed)
        {
          // An item changed since the sweep read it: no result, so the items run again.
          return Array.Empty<StageItemResult>();
        }

        foreach (var (id, version) in sweep.Versions)
        {
          grouped[id] = version;
        }

        var results = new List<StageItemResult>(items.Count);
        foreach (var item in items)
        {
          if (!itemOf.TryGetValue(item.ItemId, out var minnexItemId))
          {
            results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(false, ErrorMessage: CopyStageSupport.NoMinnexItemMessage)));
            continue;
          }

          results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(
              Success: true,
              OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
              {
                [CopyStageContracts.StackLevelsField.Value] = sweep.Rows.TryGetValue(minnexItemId, out var row) && row.Scene != 0
                    ? StackLevels.Text(StackLevel.Scenes, row.Scene)
                    : "none",
              },
              MinnexItemId: minnexItemId)));
        }

        if (changed.Count > 0 && executor.changes is { } sink && results.Count > 0)
        {
          results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, () => sink.Publish(new LibraryChange(changed, cause, DetectStacksStageExecutor.Dimensions))) };
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }
}
