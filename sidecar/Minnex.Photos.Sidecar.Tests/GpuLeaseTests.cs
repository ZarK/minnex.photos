using Minnex.Photos.Sidecar;

/// <summary>The lease of the graphics adapter: asked for when there is work, given back without it, and the work yields.</summary>
internal static class GpuLeaseTests
{
  private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow;

  public static async Task RunAsync()
  {
    await NoWorkAsksForNothingAsync();
    await WorkRunsUnderTheLeaseAndRenewsItAsync();
    await WaitingHoldsTheWorkUntilGrantedAsync();
    await YieldingStopsTheWorkAndAsksAnewAsync();
    await WithoutNodeTheWorkRunsAsync();
    await AHungNodeNeverStopsTheWorkAsync();
    Console.WriteLine("GPU lease tests passed.");
  }

  private static async Task NoWorkAsksForNothingAsync()
  {
    var (keeper, node, _) = Make(() => false);
    await keeper.StepAsync(Start, CancellationToken.None);
    Require(node.Asked == 0 && !keeper.WorkHeld, "Without work no lease is asked for.");
  }

  private static async Task WorkRunsUnderTheLeaseAndRenewsItAsync()
  {
    var work = true;
    var (keeper, node, _) = Make(() => work);
    await keeper.StepAsync(Start, CancellationToken.None);
    Require(node.Asked == 1 && !keeper.WorkHeld, "Work asks for the lease, and runs when it is granted.");
    await keeper.StepAsync(Start.AddSeconds(2), CancellationToken.None);
    Require(node.Renewed == 0, "A lease is not renewed at each look.");
    await keeper.StepAsync(Start.AddSeconds(10), CancellationToken.None);
    Require(node.Renewed == 1, "A lease is renewed every 10 seconds.");
    work = false;
    await keeper.StepAsync(Start.AddSeconds(12), CancellationToken.None);
    Require(node.Released == 0, "A short pause in the work keeps the lease.");
    await keeper.StepAsync(Start.AddSeconds(30), CancellationToken.None);
    Require(node.Released == 1, "A lease without work goes back.");
  }

  private static async Task WaitingHoldsTheWorkUntilGrantedAsync()
  {
    var (keeper, node, holds) = Make(() => true);
    node.Next = "waiting";
    await keeper.StepAsync(Start, CancellationToken.None);
    Require(keeper.WorkHeld && holds.Count == 1, "While the lease waits the work is held.");
    node.Next = "granted";
    await keeper.StepAsync(Start.AddSeconds(2), CancellationToken.None);
    Require(!keeper.WorkHeld && holds.Count == 0, "A granted lease frees the work.");
  }

  private static async Task YieldingStopsTheWorkAndAsksAnewAsync()
  {
    var (keeper, node, _) = Make(() => true);
    await keeper.StepAsync(Start, CancellationToken.None);
    node.Next = "yielding";
    await keeper.StepAsync(Start.AddSeconds(2), CancellationToken.None);
    Require(keeper.WorkHeld && node.Released == 0, "Node asks for the device back: the next look stops the work.");
    await keeper.StepAsync(Start.AddSeconds(4), CancellationToken.None);
    Require(keeper.WorkHeld && node.Released == 1, "The look after gives the lease back, when the batch has ended and within the 5 seconds.");
    node.Next = "granted";
    await keeper.StepAsync(Start.AddSeconds(6), CancellationToken.None);
    Require(node.Asked == 2 && !keeper.WorkHeld, "It then asks anew, and runs when it is granted.");
  }

  private static async Task WithoutNodeTheWorkRunsAsync()
  {
    var (keeper, node, _) = Make(() => true);
    node.Reachable = false;
    await keeper.StepAsync(Start, CancellationToken.None);
    Require(!keeper.WorkHeld, "Without Node nothing holds the work.");
  }

  private static async Task AHungNodeNeverStopsTheWorkAsync()
  {
    var (keeper, node, holds) = Make(() => true);
    node.Next = "waiting";
    await keeper.StepAsync(Start, CancellationToken.None);
    Require(keeper.WorkHeld, "The lease waits, so the work is held.");
    node.Throw = new TaskCanceledException("Node did not answer.");
    using var stop = new CancellationTokenSource();
    var running = keeper.RunAsync(stop.Token);
    await TestWait.UntilAsync(() => !keeper.WorkHeld && holds.Count == 0, "A Node that hangs frees the work.");
    Require(holds.Count == 0 && !keeper.WorkHeld && !running.IsCompleted, "A Node that hangs frees the work, and the keeper goes on.");
    stop.Cancel();
    await running;
  }

  private static (GpuLease Keeper, FakeLeases Node, List<IDisposable> Holds) Make(Func<bool> work)
  {
    var node = new FakeLeases();
    var holds = new List<IDisposable>();
    IDisposable Hold()
    {
      Hold? hold = null;
      hold = new Hold(() => holds.Remove(hold!));
      holds.Add(hold);
      return hold;
    }

    return (new GpuLease(node, work, Hold, _ => { }), node, holds);
  }

  private sealed class Hold(Action release) : IDisposable
  {
    public void Dispose() => release();
  }

  private sealed class FakeLeases : IGpuLeases
  {
    public int Asked { get; private set; }

    public int Renewed { get; private set; }

    public int Released { get; private set; }

    public string Next { get; set; } = "granted";

    public bool Reachable { get; set; } = true;

    public Exception? Throw { get; set; }

    public Task<GpuLeaseState?> AskAsync(CancellationToken cancellationToken)
    {
      Asked++;
      return Task.FromResult(Reachable ? new GpuLeaseState($"lease_{Asked}", Next) : null);
    }

    public Task<GpuLeaseState> RenewAsync(string id, CancellationToken cancellationToken)
    {
      Renewed++;
      return Task.FromResult(new GpuLeaseState(id, Next));
    }

    public Task<GpuLeaseState> ReadAsync(string id, CancellationToken cancellationToken) =>
        Throw is { } problem ? Task.FromException<GpuLeaseState>(problem) : Task.FromResult(new GpuLeaseState(id, Next));

    public Task ReleaseAsync(string id, CancellationToken cancellationToken)
    {
      Released++;
      return Task.CompletedTask;
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
