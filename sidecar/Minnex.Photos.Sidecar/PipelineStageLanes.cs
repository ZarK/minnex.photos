// Stage executor kinds the pipeline engine runs, and the per-item lane that serves the simple ones.
//
// Contract rules for every executor kind in this file:
// 1. In the pipeline path an executor never opens a write connection. Its writes are the batch
//    commit, the item Write, or the Emit commit.
// 2. Those writes run inside the engine write transaction on the writer thread. They use only the
//    given command, are idempotent (upsert or replace), and do no slow work (no decoding, no
//    process I/O).
// 3. Items without a result are released to ready.
// 4. Throwing OperationCanceledException after the token was cancelled releases every unfinished
//    item. Any other exception fails the unfinished items of the batch.
// 5. Warning messages are stable. Paths go into details.
// 6. Transient tool processes (magick, ffmpeg, ffprobe, exiftool) acquire the shared tool
//    gate at the spawn site. Acquisitions never nest.

namespace Minnex.Photos.Sidecar;

using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

/// <summary>
/// Lane shape a stage declares. <see cref="BatchSize"/> is the most items a lane claims at once: a
/// batch stage claims that many, and a per-item stage (items execute one at a time) starts at one
/// and claims more only while the engine writer takes longer per cycle than its items do.
/// <see cref="MaxLanes"/> is the stage's useful maximum (for example one exiftool process per
/// lane). The job's itemWorkers and the governors clamp the real lane count.
/// </summary>
public sealed record StageLaneProfile(int BatchSize, int MaxLanes)
{
  /// <summary>One item per batch, no stage limit on lanes.</summary>
  public static StageLaneProfile PerItem { get; } = new(1, int.MaxValue);
}

/// <summary>One claimed item of a subtask, as a lane sees it.</summary>
public sealed record PipelineWorkItem(
    string ItemId,
    int ItemIndex,
    string? FilePath,
    string? DiscoveredFileId,
    string? MinnexItemId);

/// <summary>What a lane knows about the subtask it serves.</summary>
/// <param name="ReportIoSample">Reports bytes read and the time spent reading them to the resource governor.</param>
/// <param name="CpuPermits">The engine's CPU budget, for parallel work inside a batch; null outside the engine.</param>
/// <param name="Priority">
/// The step's priority in its job's order (the job's resolved DAG, which carries the library's step order or the
/// job's own); a stage asks the model lane with it. Null outside the engine: the stage's standard priority.
/// </param>
public sealed record StageLaneContext(
    string DatabasePath,
    string JobId,
    string SubtaskId,
    StageId StageId,
    PipelineExecutionClass ExecutionClass,
    JsonElement JobParams,
    int LaneIndex,
    Action<long, TimeSpan> ReportIoSample,
    IStageCpuPermits? CpuPermits = null,
    int? Priority = null);

/// <summary>
/// CPU permits a lane borrows from the engine's budget for parallel work inside one batch, beyond
/// the one it holds: a sweep that compares many pairs uses the cores the other lanes leave idle.
/// A permit is taken only when no lane waits for one, and returned after each short chunk of work,
/// so borrowing never makes another lane wait long.
/// </summary>
public interface IStageCpuPermits
{
  /// <summary>Takes up to <paramref name="count"/> permits that no waiting lane wants, without waiting; returns how many it took.</summary>
  int TryTake(int count);

  /// <summary>Returns permits taken with <see cref="TryTake"/>.</summary>
  void Return(int count);
}

/// <param name="AfterCommit">
/// Runs on the writer thread after the engine write transaction that persisted this result
/// committed, and never when it rolled back. It does quick file-system cleanup only; the writer
/// reports and ignores its exceptions.
/// </param>
public sealed record StageItemResult(string ItemId, StageExecutionResult Result, Action? AfterCommit = null);

/// <summary>
/// Persists the domain writes of one batch and returns the final per-item results. It runs inside
/// the engine write transaction on the writer thread, uses only the given command, is idempotent and
/// does no slow work (contract rules 1 and 2). Items without a result are released to ready.
/// </summary>
public delegate IReadOnlyList<StageItemResult> StageBatchCommit(SqliteCommand command);

/// <summary>
/// A stage that runs claimed items in batches on lanes. Use it when a stage needs lane-owned
/// resources (a stay-open tool process, a rules cache) or batched reads; otherwise derive from
/// <see cref="ItemStageExecutor"/>.
/// </summary>
public interface IBatchStageExecutor : IPipelineStageExecutor
{
  StageLaneProfile LaneProfile { get; }

  /// <summary>Opens one lane with its own resources. The engine disposes it when the lane ends.</summary>
  IStageLane OpenLane(StageLaneContext context);
}

/// <summary>
/// A stage whose first batch would wait for something slow to open, such as a model session. The
/// engine calls <see cref="Prepare"/> on a pool thread when a job that runs the stage starts, so it
/// is open by the time the stage's first items are ready. Prepare must not throw and must not write.
/// </summary>
public interface IPreparedStageExecutor
{
  void Prepare();
}

/// <summary>One lane of a batch stage. Dispose ends the tool processes the lane owns.</summary>
public interface IStageLane : IDisposable
{
  /// <summary>
  /// Runs on the lane thread, outside any write transaction. It may read the database on
  /// short-lived read connections and must not open a write connection (rule 1). It may stop
  /// between items on cancellation (rule 4). The returned commit holds the batch's writes.
  /// </summary>
  StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken);
}

public static class StageBatch
{
  /// <summary>A commit without domain writes that returns the given results.</summary>
  public static StageBatchCommit Results(IReadOnlyList<StageItemResult> results)
  {
    ArgumentNullException.ThrowIfNull(results);
    return _ => results;
  }
}

/// <summary>
/// The result of one item and its optional domain write. <see cref="Write"/> runs inside the engine
/// write transaction with the given command, is idempotent and does no slow work (rules 1 and 2).
/// A write that throws fails only its own item. <see cref="AfterCommit"/> runs once the write
/// committed, for cleanup that must not happen before, such as deleting files the write stopped
/// naming.
/// </summary>
public sealed record ItemOutcome(StageExecutionResult Result, Action<SqliteCommand>? Write = null, Action? AfterCommit = null);

/// <summary>
/// The simple way to write a stage: one item at a time, with an optional group-committed write.
/// The engine gives it lanes, leases, cancellation and result persistence.
/// </summary>
public abstract class ItemStageExecutor : IBatchStageExecutor
{
  public abstract StageId StageId { get; }

  public virtual StageLaneProfile LaneProfile => StageLaneProfile.PerItem;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new ItemLane((item, cancellationToken) => ExecuteItem(item, context, cancellationToken));
  }

  /// <summary>
  /// Runs one item on the lane thread, outside any write transaction. Return the result and, when
  /// the stage writes library data, a <see cref="ItemOutcome.Write"/>. Throw
  /// <see cref="OperationCanceledException"/> only after the token was cancelled (rule 4).
  /// </summary>
  protected internal abstract ItemOutcome ExecuteItem(
      PipelineWorkItem item,
      StageLaneContext context,
      CancellationToken cancellationToken);
}

/// <summary>Generator stage. It creates the job's source items.</summary>
public interface IItemSourceExecutor : IPipelineStageExecutor
{
  /// <summary>
  /// Walks the job's sources and emits items through the sink. It never opens a write
  /// connection (rule 1); its writes are the Emit commits.
  /// </summary>
  void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken);
}

public sealed record ItemSourceContext(
    string DatabasePath,
    string JobId,
    string SubtaskId,
    StageId StageId,
    JsonElement JobParams);

public sealed record EmittedItem(
    string? FilePath,
    string? DiscoveredFileId,
    string? MinnexItemId = null,
    IReadOnlyDictionary<string, string>? OutputFields = null);

public interface IItemSink
{
  /// <summary>
  /// Blocks until committed. <paramref name="commit"/> runs inside the engine write transaction
  /// (rules 1 and 2), writes the domain rows and returns ONLY new items
  /// (INSERT .. ON CONFLICT DO NOTHING RETURNING). Throws <see cref="OperationCanceledException"/>
  /// when the engine has stopped this generator (pause, cancel, shutdown); a later run re-walks.
  /// </summary>
  void Emit(Func<SqliteCommand, IReadOnlyList<EmittedItem>> commit);

  /// <summary>
  /// Records a warning with a stable message (rule 5). Warnings are aggregated per (type, message)
  /// and flushed with the next Emit or when Generate returns.
  /// </summary>
  void Warn(StageExecutionWarning warning, object? details = null);
}

/// <summary>
/// Runs a batch one item at a time for an <see cref="ItemStageExecutor"/> or a plain
/// <see cref="IStageExecutor"/>, or up to a given number of items at once for a stage whose items
/// mostly wait on another resource (the model lane). A cancellation stops the batch between items;
/// an exception fails only the item that threw. The commit runs each item's write in item order,
/// each in its own savepoint, so a write that throws fails only its item.
/// </summary>
internal sealed class ItemLane : IStageLane
{
  private const string ItemSavepoint = "item_write";

  private readonly Func<PipelineWorkItem, CancellationToken, ItemOutcome> executeItem;
  private readonly int itemsInFlight;

  /// <param name="itemsInFlight">How many items of a batch run at once; the item function must then be thread-safe.</param>
  internal ItemLane(Func<PipelineWorkItem, CancellationToken, ItemOutcome> executeItem, int itemsInFlight = 1)
  {
    ArgumentOutOfRangeException.ThrowIfLessThan(itemsInFlight, 1);
    this.executeItem = executeItem;
    this.itemsInFlight = itemsInFlight;
  }

  /// <summary>A lane over a plain per-item executor. Its results carry no domain write.</summary>
  public static ItemLane ForStageExecutor(IStageExecutor executor, StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(executor);
    ArgumentNullException.ThrowIfNull(context);
    return new ItemLane((item, cancellationToken) => new ItemOutcome(executor.Execute(new StageExecutionContext(
        item.ItemId,
        context.SubtaskId,
        context.JobId,
        item.FilePath,
        item.MinnexItemId,
        context.JobParams,
        cancellationToken))));
  }

  public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(items);
    var outcomes = new List<(string ItemId, ItemOutcome Outcome)>(items.Count);
    if (itemsInFlight > 1 && items.Count > 1)
    {
      // Items that did not run before a cancellation have no outcome and go back to ready.
      var ran = new ItemOutcome?[items.Count];
      Parallel.For(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = itemsInFlight }, (index, state) =>
      {
        if (!cancellationToken.IsCancellationRequested)
        {
          ran[index] = Run(items[index], cancellationToken);
        }
      });
      for (var index = 0; index < items.Count; index++)
      {
        if (ran[index] is { } outcome)
        {
          outcomes.Add((items[index].ItemId, outcome));
        }
      }
    }
    else
    {
      foreach (var item in items)
      {
        if (cancellationToken.IsCancellationRequested || Run(item, cancellationToken) is not { } outcome)
        {
          break;
        }

        outcomes.Add((item.ItemId, outcome));
      }
    }

    return command =>
    {
      var results = new List<StageItemResult>(outcomes.Count);
      foreach (var (itemId, outcome) in outcomes)
      {
        results.Add(outcome.Write is null
            ? new StageItemResult(itemId, outcome.Result, outcome.AfterCommit)
            : Write(command, itemId, outcome));
      }

      return results;
    };
  }

  /// <summary>The outcome of one item: its failure when it throws, none when it stopped for a cancellation.</summary>
  private ItemOutcome? Run(PipelineWorkItem item, CancellationToken cancellationToken)
  {
    try
    {
      return executeItem(item, cancellationToken);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      return null;
    }
    catch (Exception ex)
    {
      // A model that is not loaded leaves the photo waiting, not failed.
      return new ItemOutcome(AiResults.FromException(ex));
    }
  }

  /// <summary>
  /// Runs one item's write in a savepoint. A failure of the write rolls back only that item's
  /// rows and fails the item; a failure of the database itself still aborts the whole group.
  /// </summary>
  private static StageItemResult Write(SqliteCommand command, string itemId, ItemOutcome outcome)
  {
    var transaction = command.Transaction
        ?? throw new InvalidOperationException("Item writes run inside the engine write transaction.");
    transaction.Save(ItemSavepoint);
    try
    {
      outcome.Write!(command);
      transaction.Release(ItemSavepoint);
      return new StageItemResult(itemId, outcome.Result, outcome.AfterCommit);
    }
    catch (Exception ex) when (!PipelineEngineWriter.IsInfrastructure(ex))
    {
      transaction.Rollback(ItemSavepoint);
      transaction.Release(ItemSavepoint);
      return new StageItemResult(itemId, new StageExecutionResult(
          Success: false,
          ErrorMessage: $"Result persistence failed: {ex.Message}",
          ErrorStack: ex.StackTrace));
    }
  }

  public void Dispose()
  {
  }
}
