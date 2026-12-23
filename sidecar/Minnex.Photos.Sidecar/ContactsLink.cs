using Minnex.Node.Client;
using Minnex.User.Client;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Photos.Sidecar;

/// <summary>Minnex Contacts cannot be reached now: it is not installed, does not run, or does not answer.</summary>
internal sealed class ContactsAbsentException(string message) : Exception(message);

/// <summary>
/// The way to Minnex Contacts for the names, birthdays and cards Photos suggests from. Contacts is an app the user
/// starts, not a service Photos starts: it is used when its app record says it runs and it answers. A client is kept
/// while Contacts answers and its app record names the same process, and found again from the app record when not (it
/// may run on another port, with another token, after a restart). A client that is let go is closed once the last call
/// on it ends, so a call never loses its connection to another call's failure.
/// </summary>
internal sealed class ContactsLink : IDisposable
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

  private readonly string apps;
  private readonly object gate = new();
  private Held? held;
  private bool disposed;

  /// <summary>A client, the process of the app record it was opened from, and the calls on it now.</summary>
  private sealed class Held(ContactsApi api, int pid, string startedAt)
  {
    public ContactsApi Api { get; } = api;
    public int Pid { get; } = pid;
    public string StartedAt { get; } = startedAt;
    public int Calls { get; set; }
    public bool LetGo { get; set; }
  }

  /// <param name="apps">The apps folder; by default the one of this user.</param>
  public ContactsLink(string? apps = null)
  {
    this.apps = apps ?? Minnex.Node.Client.MinnexFolders.For(Hubs.Contacts).Apps;
  }

  public void Dispose()
  {
    lock (gate)
    {
      disposed = true;
      if (held is not null)
      {
        LetGo(held);
      }
    }
  }

  /// <summary>Whether Minnex Contacts is currently running and reachable on this computer.</summary>
  public async Task<bool> IsRunningAsync(CancellationToken cancellationToken)
  {
    Held? kept;
    lock (gate)
    {
      if (disposed)
      {
        return false;
      }

      kept = held;
    }

    if (kept is not null)
    {
      var running = Record()?.Running;
      if (running is not null && running.Pid == kept.Pid && running.StartedAt == kept.StartedAt && Alive(running.Pid))
      {
        return true;
      }
    }

    try
    {
      var found = await ServiceLauncher.ProbeAsync(apps, Hubs.Contacts, cancellationToken: cancellationToken).ConfigureAwait(false);
      return found.State == "running" && found.Endpoint?.Url is not null;
    }
    catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException or OperationCanceledException)
    {
      return false;
    }
  }

  /// <summary>
  /// Runs a call on Contacts. A call that cannot reach it ends as <see cref="ContactsAbsentException"/> with the reason.
  /// Contacts that refuses the token (it started again with another one) is found again from its app record, and the
  /// call is made once more.
  /// </summary>
  public async Task<T> CallAsync<T>(Func<ContactsApi, Task<T>> call, CancellationToken cancellationToken)
  {
    for (var attempt = 0; ; attempt++)
    {
      var client = await OpenAsync(cancellationToken).ConfigureAwait(false);
      try
      {
        return await call(client.Api).ConfigureAwait(false);
      }
      catch (HubApiException ex) when (ex.Status is 401 or 403)
      {
        Forget(client);
        if (attempt > 0)
        {
          throw new ContactsAbsentException($"Minnex Contacts does not take this engine's calls ({ex.Message}).");
        }
      }
      catch (Exception ex) when (ex is HttpRequestException or HubApiException { Status: 503 } || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
      {
        Forget(client);
        throw new ContactsAbsentException(ex is HubApiException ? ex.Message : $"Minnex Contacts does not answer ({ex.Message}).");
      }
      finally
      {
        Release(client);
      }
    }
  }

  /// <summary>The kept client while the app record names its process and that process lives; otherwise one opened from the record.</summary>
  private async Task<Held> OpenAsync(CancellationToken cancellationToken)
  {
    Held? kept;
    lock (gate)
    {
      if (disposed)
      {
        throw new ContactsAbsentException("Minnex Contacts is no longer used by this engine.");
      }

      kept = held;
    }

    if (kept is not null)
    {
      var running = Record()?.Running;
      if (running is not null && running.Pid == kept.Pid && running.StartedAt == kept.StartedAt && Alive(running.Pid) && Take(kept))
      {
        return kept;
      }

      Forget(kept);
    }

    ServiceLauncher.Probe found;
    try
    {
      found = await ServiceLauncher.ProbeAsync(apps, Hubs.Contacts, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
    {
      throw new ContactsAbsentException($"The app record of Minnex Contacts cannot be read ({ex.Message}).");
    }

    if (found.State != "running" || found.Record?.Running is not { } record)
    {
      throw new ContactsAbsentException($"Minnex Contacts does not run ({found.Reason ?? found.State}).");
    }

    if (found.Endpoint?.Url is null)
    {
      throw new ContactsAbsentException("Minnex Contacts listens on a pipe or socket; this engine reaches it by its loopback URL only.");
    }

    var opened = new Held(new ContactsApi(found.Endpoint, new HubApiOptions { Timeout = CallTimeout, Reconnect = ReconnectAsync }), record.Pid, record.StartedAt) { Calls = 1 };
    lock (gate)
    {
      if (!disposed && held is null)
      {
        held = opened;
        return opened;
      }
    }

    // Another call opened one first: this one serves the call alone and is closed after it.
    opened.LetGo = true;
    return opened;
  }

  /// <summary>The app record of Contacts; null when it is missing or cannot be read.</summary>
  private AppRecord? Record()
  {
    try
    {
      return ServiceLauncher.ReadAppRecord(apps, Hubs.Contacts);
    }
    catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static bool Alive(int pid)
  {
    try
    {
      using var process = System.Diagnostics.Process.GetProcessById(pid);
      return !process.HasExited;
    }
    catch (ArgumentException)
    {
      return false;
    }
    catch (InvalidOperationException)
    {
      return false;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      // A process of another user: it lives.
      return true;
    }
  }

  private async Task<NodeEndpoint> ReconnectAsync(CancellationToken cancellationToken)
  {
    ServiceLauncher.Probe found;
    try
    {
      found = await ServiceLauncher.ProbeAsync(apps, Hubs.Contacts, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
    {
      throw new HubApiException(503, "unavailable", $"The app record of Minnex Contacts cannot be read ({ex.Message}).");
    }

    return found.State == "running" && found.Endpoint?.Url is not null
        ? found.Endpoint
        : throw new HubApiException(503, "unavailable", $"Minnex Contacts does not run ({found.Reason ?? found.State}).");
  }

  /// <summary>One more call on a kept client; false when it was let go meanwhile.</summary>
  private bool Take(Held client)
  {
    lock (gate)
    {
      if (client.LetGo)
      {
        return false;
      }

      client.Calls++;
      return true;
    }
  }

  private void Release(Held client)
  {
    lock (gate)
    {
      client.Calls--;
      if (client.LetGo && client.Calls == 0)
      {
        client.Api.Dispose();
      }
    }
  }

  /// <summary>Stops handing out a client; it is closed when its last call ends.</summary>
  private void Forget(Held client)
  {
    lock (gate)
    {
      if (ReferenceEquals(held, client))
      {
        LetGo(client);
      }
    }
  }

  private void LetGo(Held client)
  {
    held = null;
    client.LetGo = true;
    if (client.Calls == 0)
    {
      client.Api.Dispose();
    }
  }
}
