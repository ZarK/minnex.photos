// The library's model work runs in this process and shares the graphics adapter with every other Minnex app through a
// lease of Minnex.Node. Live and interactive work of other apps goes first: when Node asks for the device back, the work
// stops at the end of its step, gives the lease back, and asks again.

using Minnex.Node.Client;

namespace Minnex.Photos.Sidecar;

/// <summary>What the keeper needs of a lease: the calls of Node, or a stand-in in a test.</summary>
internal interface IGpuLeases
{
  /// <summary>Asks for the device; null while Node cannot be reached, and the work then runs without a lease.</summary>
  Task<GpuLeaseState?> AskAsync(CancellationToken cancellationToken);

  Task<GpuLeaseState> RenewAsync(string id, CancellationToken cancellationToken);

  Task<GpuLeaseState> ReadAsync(string id, CancellationToken cancellationToken);

  Task ReleaseAsync(string id, CancellationToken cancellationToken);
}

/// <summary>A lease as the keeper reads it: <c>waiting</c>, <c>granted</c>, <c>yielding</c> or <c>ended</c>.</summary>
internal sealed record GpuLeaseState(string Id, string State);

/// <summary>Holds the lease while model work is there to run, and holds the work back while the device is not ours.</summary>
internal sealed class GpuLease
{
  /// <summary>Node ends a lease without a renew after 30 seconds; the keeper renews every 10.</summary>
  private static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(10);

  private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(2);

  /// <summary>Work that stops for a moment keeps the lease, so that a run of small batches does not ask again each time.</summary>
  private static readonly TimeSpan KeepAfterWork = TimeSpan.FromSeconds(15);

  private readonly IGpuLeases leases;
  private readonly Func<bool> hasWork;
  private readonly Func<IDisposable> holdWork;
  private readonly Action<string> log;
  private GpuLeaseState? current;
  private IDisposable? held;
  private DateTimeOffset renewedAt;
  private DateTimeOffset lastWork = DateTimeOffset.MinValue;
  private string? lastProblem;

  /// <param name="leases">The calls of Node.</param>
  /// <param name="hasWork">Whether model work is there to run.</param>
  /// <param name="holdWork">Stops new model work at the end of its step until the result is disposed.</param>
  /// <param name="log">Says why the work waits.</param>
  public GpuLease(IGpuLeases leases, Func<bool> hasWork, Func<IDisposable> holdWork, Action<string> log)
  {
    this.leases = leases;
    this.hasWork = hasWork;
    this.holdWork = holdWork;
    this.log = log;
  }

  /// <summary>Whether the model work is held back now.</summary>
  public bool WorkHeld => held is not null;

  public async Task RunAsync(CancellationToken stopping)
  {
    try
    {
      while (!stopping.IsCancellationRequested)
      {
        try
        {
          await StepAsync(DateTimeOffset.UtcNow, stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
          // Whatever goes wrong, nothing stands in the way of the work: a hung Node must not stop the library.
          Forget($"The lease of the graphics adapter was lost: {ex.Message}");
        }

        await Task.Delay(LookEvery, stopping).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
    {
    }
    finally
    {
      held?.Dispose();
      held = null;
      if (current is { } lease)
      {
        await TryReleaseAsync(lease.Id).ConfigureAwait(false);
      }
    }
  }

  /// <summary>One look: asks, renews or gives the lease back, and holds or frees the work.</summary>
  public async Task StepAsync(DateTimeOffset now, CancellationToken cancellationToken)
  {
    if (hasWork())
    {
      lastWork = now;
    }

    var working = now - lastWork < KeepAfterWork;
    if (current is null)
    {
      if (!working)
      {
        Hold(false);
        return;
      }

      current = await leases.AskAsync(cancellationToken).ConfigureAwait(false);
      renewedAt = now;
      Apply();
      return;
    }

    if (current.State == "yielding")
    {
      // The look before held the work back, so the batch that ran has ended by now, in the time Node gave.
      var yielded = current;
      current = null;
      await leases.ReleaseAsync(yielded.Id, cancellationToken).ConfigureAwait(false);
      return;
    }

    if (!working)
    {
      var done = current;
      current = null;
      Hold(false);
      await leases.ReleaseAsync(done.Id, cancellationToken).ConfigureAwait(false);
      return;
    }

    // Node gives 5 seconds to yield, so its state is read at each look.
    if (now - renewedAt >= RenewEvery)
    {
      current = await leases.RenewAsync(current.Id, cancellationToken).ConfigureAwait(false);
      renewedAt = now;
    }
    else
    {
      current = await leases.ReadAsync(current.Id, cancellationToken).ConfigureAwait(false);
    }

    Apply();
  }

  private void Apply()
  {
    switch (current?.State)
    {
      case null or "granted":
        Hold(false);
        break;
      case "waiting":
        Hold(true);
        break;
      case "yielding":
        // The work that runs ends its step; the next look gives the lease back.
        Hold(true);
        break;
      default:
        Hold(false);
        current = null;
        break;
    }
  }

  private void Hold(bool hold)
  {
    if (hold && held is null)
    {
      held = holdWork();
      log("The model work waits: another app has the graphics adapter.");
    }
    else if (!hold && held is not null)
    {
      held.Dispose();
      held = null;
    }
  }

  private void Forget(string problem)
  {
    current = null;
    Hold(false);
    if (problem != lastProblem)
    {
      lastProblem = problem;
      log(problem);
    }
  }

  private async Task TryReleaseAsync(string id)
  {
    try
    {
      await leases.ReleaseAsync(id, CancellationToken.None).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or OperationCanceledException)
    {
      // A lease without a renew ends by itself.
    }
  }
}

/// <summary>The lease calls of Minnex.Node for the library's model work.</summary>
internal sealed class NodeGpuLeases : IGpuLeases
{
  /// <summary>What the library's models hold of the graphics adapter at the most.</summary>
  private const long MemoryBytes = 3_000_000_000;

  private readonly NodeLink link;

  public NodeGpuLeases(NodeLink link)
  {
    this.link = link;
  }

  public async Task<GpuLeaseState?> AskAsync(CancellationToken cancellationToken)
  {
    if (await link.ConnectAsync(cancellationToken).ConfigureAwait(false) is not { } node)
    {
      return null;
    }

    var lease = (await node.CreateLeaseAsync(new LeaseRequest
    {
      App = NodeLink.AppId,
      Function = $"{NodeLink.AppId}.{NodeLink.LibraryAnalysis}",
      Lane = "background",
      Device = "gpu",
      MemoryBytes = MemoryBytes,
    }, cancellationToken).ConfigureAwait(false)).Lease;
    return new GpuLeaseState(lease.Id, lease.State);
  }

  public async Task<GpuLeaseState> RenewAsync(string id, CancellationToken cancellationToken)
  {
    var node = await link.ConnectAsync(cancellationToken).ConfigureAwait(false) ?? throw new IOException(link.Problem);
    var lease = (await node.RenewLeaseAsync(id, cancellationToken).ConfigureAwait(false)).Lease;
    return new GpuLeaseState(lease.Id, lease.State);
  }

  public async Task<GpuLeaseState> ReadAsync(string id, CancellationToken cancellationToken)
  {
    var node = await link.ConnectAsync(cancellationToken).ConfigureAwait(false) ?? throw new IOException(link.Problem);
    var lease = (await node.GetLeaseAsync(id, cancellationToken).ConfigureAwait(false)).Lease;
    return new GpuLeaseState(lease.Id, lease.State);
  }

  public async Task ReleaseAsync(string id, CancellationToken cancellationToken)
  {
    if (await link.ConnectAsync(cancellationToken).ConfigureAwait(false) is { } node)
    {
      await node.ReleaseLeaseAsync(id, cancellationToken).ConfigureAwait(false);
    }
  }
}
