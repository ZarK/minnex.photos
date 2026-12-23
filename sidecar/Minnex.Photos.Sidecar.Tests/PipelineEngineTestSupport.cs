using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// Runs one stage executor without the engine, the way the engine writer runs it: batch commits
/// and emit commits execute inside one BEGIN IMMEDIATE transaction each, and the results'
/// after-commit actions run once it committed.
/// </summary>
internal static class PipelineEngineTestSupport
{
  public static IReadOnlyList<StageItemResult> RunLaneBatch(
      IBatchStageExecutor executor,
      string databasePath,
      string jobId,
      string subtaskId,
      StageId stageId,
      IReadOnlyList<PipelineWorkItem> items,
      JsonElement jobParams,
      CancellationToken token = default,
      int? priority = null)
  {
    var context = new StageLaneContext(
        databasePath,
        jobId,
        subtaskId,
        stageId,
        PipelineExecutionClass.StreamingItemWorker,
        jobParams,
        LaneIndex: 0,
        ReportIoSample: (_, _) => { },
        Priority: priority);
    using var lane = executor.OpenLane(context);
    var commit = lane.ExecuteBatch(items, token);

    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();
    foreach (var result in results)
    {
      result.AfterCommit?.Invoke();
    }

    return results;
  }

  public static GeneratorRun RunGenerator(
      IItemSourceExecutor executor,
      string databasePath,
      string jobId,
      string subtaskId,
      StageId stageId,
      JsonElement jobParams,
      CancellationToken token = default)
  {
    var sink = new CommittingItemSink(databasePath, token);
    executor.Generate(new ItemSourceContext(databasePath, jobId, subtaskId, stageId, jobParams), sink, token);
    return new GeneratorRun(sink.Items, sink.Warnings);
  }

  internal sealed record GeneratorWarning(StageExecutionWarning Warning, object? Details);

  internal sealed record GeneratorRun(IReadOnlyList<EmittedItem> Items, IReadOnlyList<GeneratorWarning> Warnings);

  private sealed class CommittingItemSink : IItemSink
  {
    private readonly string databasePath;
    private readonly CancellationToken token;

    public CommittingItemSink(string databasePath, CancellationToken token)
    {
      this.databasePath = databasePath;
      this.token = token;
    }

    public List<EmittedItem> Items { get; } = new();

    public List<GeneratorWarning> Warnings { get; } = new();

    public void Emit(Func<Microsoft.Data.Sqlite.SqliteCommand, IReadOnlyList<EmittedItem>> commit)
    {
      token.ThrowIfCancellationRequested();
      using var connection = PipelineSqlite.OpenReadWrite(databasePath);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var emitted = commit(command);
      transaction.Commit();
      Items.AddRange(emitted);
    }

    public void Warn(StageExecutionWarning warning, object? details = null) =>
        Warnings.Add(new GeneratorWarning(warning, details));
  }
}
