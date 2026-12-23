namespace Minnex.Photos.Sidecar;

using Minnex.Photos.Pipeline;

public interface IStageExecutorRegistry
{
  IPipelineStageExecutor? FindExecutor(StageId stageId);
}

public sealed class StageExecutorRegistry : IStageExecutorRegistry
{
  private readonly Dictionary<string, IPipelineStageExecutor> executorsByStageId;

  public StageExecutorRegistry(IEnumerable<IPipelineStageExecutor> executors)
  {
    executorsByStageId = executors.ToDictionary(e => e.StageId.Value, StringComparer.Ordinal);
  }

  public IPipelineStageExecutor? FindExecutor(StageId stageId) =>
      executorsByStageId.GetValueOrDefault(stageId.Value);
}
