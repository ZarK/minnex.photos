using System.Diagnostics;

/// <summary>
/// Shared safety-net waits for sidecar tests: polls until an event, counter or state holds,
/// and throws with the caller's message on timeout instead of returning silently.
/// </summary>
internal static class TestWait
{
  public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

  /// <summary>Whether tight latency budgets are enforced (opt-in via <c>MINNEX_SIDECAR_TEST_FILTER=api-performance</c>).</summary>
  public static bool EnforceLatencyBudgets =>
      string.Equals(Environment.GetEnvironmentVariable("MINNEX_SIDECAR_TEST_FILTER"), "api-performance", StringComparison.Ordinal);

  public static void Until(Func<bool> condition, string message, TimeSpan? timeout = null, int pollMilliseconds = 10)
  {
    var limit = timeout ?? Limit;
    var watch = Stopwatch.StartNew();
    while (!condition())
    {
      if (watch.Elapsed >= limit)
      {
        throw new InvalidOperationException($"{message} (waited {watch.Elapsed.TotalSeconds:0.0} s).");
      }

      Thread.Sleep(pollMilliseconds);
    }
  }

  public static async Task UntilAsync(Func<bool> condition, string message, TimeSpan? timeout = null, int pollMilliseconds = 10)
  {
    var limit = timeout ?? Limit;
    var watch = Stopwatch.StartNew();
    while (!condition())
    {
      if (watch.Elapsed >= limit)
      {
        throw new InvalidOperationException($"{message} (waited {watch.Elapsed.TotalSeconds:0.0} s).");
      }

      await Task.Delay(pollMilliseconds).ConfigureAwait(false);
    }
  }

  public static async Task UntilAsync(Func<Task<bool>> condition, string message, TimeSpan? timeout = null, int pollMilliseconds = 10)
  {
    var limit = timeout ?? Limit;
    var watch = Stopwatch.StartNew();
    while (!await condition().ConfigureAwait(false))
    {
      if (watch.Elapsed >= limit)
      {
        throw new InvalidOperationException($"{message} (waited {watch.Elapsed.TotalSeconds:0.0} s).");
      }

      await Task.Delay(pollMilliseconds).ConfigureAwait(false);
    }
  }
}
