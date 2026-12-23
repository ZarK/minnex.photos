using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Detect Stacks: camera bursts around the minnex items of the work items, with the cover of each
/// stack (<see cref="StackSweep"/>). A pass reads outside the write; the commit replaces the stacks it
/// found again and publishes the items whose stack or cover changed.
/// </summary>
internal sealed class DetectStacksStageExecutor : IBatchStageExecutor
{
  /// <summary>The dimensions whose values stacks feed.</summary>
  public static readonly IReadOnlyList<string> Dimensions = new[] { "detail" };

  private static readonly StageLaneProfile Profile = new(2048, 1);
  private readonly string databasePath;
  private readonly IItemReadings? readings;
  private readonly ILibraryChangeSink? changes;
  private readonly ImportDiscoveryRepository discovery;
  private readonly Func<DateTimeOffset> clock;

  public DetectStacksStageExecutor(string databasePath, IItemReadings? readings = null, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.readings = readings;
    this.changes = changes;
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discovery = new ImportDiscoveryRepository(databasePath);
  }

  public StageId StageId => CopyStageContracts.DetectStacksStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new StacksLane(this, context.JobId, CopyStageSupport.ChangeCauseOf(databasePath, context.JobId));
  }

  private sealed class StacksLane : IStageLane
  {
    private readonly DetectStacksStageExecutor executor;
    private readonly string jobId;
    private readonly LibraryChangeCause cause;

    public StacksLane(DetectStacksStageExecutor executor, string jobId, LibraryChangeCause cause)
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
      StackSweepResult sweep;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        itemOf = CopyStageSupport.MinnexItemsOf(connection, executor.discovery, jobId, items);
        sweep = StackSweep.Run(connection, CopyStageSupport.ActiveItems(connection, itemOf.Values), executor.readings, cancellationToken);
      }

      return command =>
      {
        if (StackSweep.Write(command, sweep, MinnexItems.FormatTimestamp(executor.clock()), executor.readings) is not { } changed)
        {
          // An item changed since the sweep read it: no result, so the items run again.
          return Array.Empty<StageItemResult>();
        }

        var stackOf = sweep.Stacks.SelectMany(stack => stack.Members.Select(member => (member, stack.StackId))).ToDictionary(entry => entry.member, entry => entry.StackId, StringComparer.Ordinal);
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
                [CopyStageContracts.StackIdField.Value] = stackOf.TryGetValue(minnexItemId, out var stackId) ? StackIds.Text(stackId) : "none",
              },
              MinnexItemId: minnexItemId)));
        }

        if (changed.Count > 0 && executor.changes is { } sink && results.Count > 0)
        {
          results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, () => sink.Publish(new LibraryChange(changed, cause, Dimensions))) };
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }
}
