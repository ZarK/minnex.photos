namespace Minnex.Photos.Sidecar;

/// <summary>
/// Parallel work inside one sweep batch on the engine's CPU budget: the lane runs on the permit it
/// holds and borrows the permits no other lane waits for, one short chunk at a time, so an import
/// lane that wants its permit back waits one chunk at most. Outside the engine (no budget) it uses
/// every core.
/// </summary>
internal static class SweepParallel
{
  /// <summary>Items per chunk: a few hundred milliseconds of pair work on one core.</summary>
  public const int ChunkSize = 64;

  public static void For(IStageCpuPermits? permits, int count, Action<int> body, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(body);
    for (var start = 0; start < count; start += ChunkSize)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var end = Math.Min(count, start + ChunkSize);
      var borrowed = permits?.TryTake(Math.Max(0, Environment.ProcessorCount - 1)) ?? 0;
      try
      {
        var degree = permits is null ? Environment.ProcessorCount : 1 + borrowed;
        Parallel.For(start, end, new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = cancellationToken }, body);
      }
      finally
      {
        permits?.Return(borrowed);
      }
    }
  }
}
