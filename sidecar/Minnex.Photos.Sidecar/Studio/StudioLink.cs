using Minnex.Node.Client;
using Minnex.User.Client;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Photos.Sidecar.Studio;

/// <summary>Why Minnex Studio cannot be used now.</summary>
public enum StudioAbsence
{
  /// <summary>There is no app record: Studio is not installed.</summary>
  NotInstalled,

  /// <summary>The app record says Studio is stopped, or it is stale.</summary>
  NotRunning,

  /// <summary>Studio runs and does not answer.</summary>
  Unreachable,

  /// <summary>Studio does not take the token of its own token file, also after the record was read again.</summary>
  Refused,

  /// <summary>The app record names an address that is not on this computer: Photos refuses it.</summary>
  Outside,

  /// <summary>Studio answers with something Photos cannot read.</summary>
  Unreadable,
}

/// <summary>Minnex Studio cannot be reached now. The message is for people; what went wrong in detail is in the log.</summary>
public sealed class StudioAbsentException(StudioAbsence absence, string message) : Exception(message)
{
  public StudioAbsence Absence { get; } = absence;
}

/// <summary>
/// The way to Minnex Studio. Studio is an app the user starts, not one Photos starts (contracts/studio-photos.md): it is
/// used when its app record says it runs and it answers. A client is kept while Studio answers and its app record names
/// the same process (its pid and the time it started), and found again from the app record when not: Studio that started
/// again runs on another port with another token, and no call goes to a process the record no longer names. A token that
/// is refused is read again from the record once. A client that is let go is closed once the last call on it ends, so a
/// call never loses its connection to another call's failure.
/// </summary>
public sealed class StudioLink : IDisposable
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

  private readonly string apps;
  private readonly TimeSpan? probeTimeout;
  private readonly object gate = new();
  private Held? held;
  private bool disposed;

  /// <summary>A client, the process of the app record it was opened from, and the calls on it now.</summary>
  private sealed class Held(StudioApi api, int pid, string startedAt)
  {
    public StudioApi Api { get; } = api;
    public int Pid { get; } = pid;
    public string StartedAt { get; } = startedAt;
    public int Calls { get; set; }
    public bool LetGo { get; set; }
  }

  /// <param name="apps">The apps folder; by default the one of this user.</param>
  /// <param name="probeTimeout">How long Studio has to answer its health check; by default the launcher's.</param>
  public StudioLink(string? apps = null, TimeSpan? probeTimeout = null)
  {
    this.apps = apps ?? Minnex.Node.Client.MinnexFolders.For(StudioApi.App).Apps;
    this.probeTimeout = probeTimeout;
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

  /// <summary>
  /// Runs a call on Studio. A call that cannot reach it ends as <see cref="StudioAbsentException"/>. Studio that refuses
  /// the token is found again from its app record and the call is made once more; any other refusal of Studio is the
  /// caller's (<see cref="HubApiException"/>).
  /// </summary>
  public async Task<T> CallAsync<T>(Func<StudioApi, Task<T>> call, CancellationToken cancellationToken)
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
          Console.Error.WriteLine($"Minnex Studio refused the token twice: {ex.Message}");
          throw new StudioAbsentException(StudioAbsence.Refused, StudioTools.AbsentWords(StudioAbsence.Refused).Message);
        }
      }
      catch (Exception ex) when (ex is HttpRequestException or HubApiException { Status: 503, Code: not "tool_unavailable" } || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
      {
        Forget(client);
        Console.Error.WriteLine($"Minnex Studio does not answer: {ex.Message}");
        throw await WhyAbsentAsync(cancellationToken).ConfigureAwait(false);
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
        throw new StudioAbsentException(StudioAbsence.NotRunning, "Minnex Studio is no longer used by this engine.");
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

    var found = await ProbeAsync(cancellationToken).ConfigureAwait(false);
    if (found.State != "running" || found.Endpoint?.Url is null || found.Record?.Running is not { } record)
    {
      throw Absent(found);
    }

    if (!found.Endpoint.Url.IsLoopback)
    {
      throw Outside(found.Endpoint.Url.Host);
    }

    var opened = new Held(new StudioApi(found.Endpoint, new HubApiOptions { Timeout = CallTimeout }), record.Pid, record.StartedAt) { Calls = 1 };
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

  /// <summary>The probe of the app record; a record that cannot be read, or names an address off this computer, is why Studio is absent.</summary>
  private async Task<ServiceLauncher.Probe> ProbeAsync(CancellationToken cancellationToken)
  {
    try
    {
      return await ServiceLauncher.ProbeAsync(apps, StudioApi.App, probeTimeout, cancellationToken).ConfigureAwait(false);
    }
    catch (SurfaceException ex) when (ex.Field == "running.url")
    {
      throw Outside(ex.Message);
    }
    catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"The app record of Minnex Studio cannot be read: {ex.Message}");
      throw new StudioAbsentException(StudioAbsence.NotRunning, StudioTools.AbsentWords(StudioAbsence.NotRunning).Message);
    }
  }

  private static StudioAbsentException Outside(string why)
  {
    Console.Error.WriteLine($"The app record of Minnex Studio names an address that is not on this computer: {why}");
    return new StudioAbsentException(StudioAbsence.Outside, StudioTools.AbsentWords(StudioAbsence.Outside).Message);
  }

  /// <summary>Why Studio does not answer, by its app record: gone, stopped, outside this computer, or running and silent.</summary>
  private async Task<StudioAbsentException> WhyAbsentAsync(CancellationToken cancellationToken)
  {
    try
    {
      var found = await ProbeAsync(cancellationToken).ConfigureAwait(false);
      return found.State == "running"
          ? new StudioAbsentException(StudioAbsence.Unreachable, StudioTools.AbsentWords(StudioAbsence.Unreachable).Message)
          : Absent(found);
    }
    catch (StudioAbsentException ex) when (ex.Absence == StudioAbsence.Outside)
    {
      return ex;
    }
    catch (StudioAbsentException)
    {
      return new StudioAbsentException(StudioAbsence.Unreachable, StudioTools.AbsentWords(StudioAbsence.Unreachable).Message);
    }
  }

  /// <summary>Why a probe found no running Studio.</summary>
  private static StudioAbsentException Absent(ServiceLauncher.Probe found)
  {
    var absence = found.Record is null ? StudioAbsence.NotInstalled : found.State == "unresponsive" ? StudioAbsence.Unreachable : StudioAbsence.NotRunning;
    if (found.Reason is not null && absence == StudioAbsence.Unreachable)
    {
      Console.Error.WriteLine($"Minnex Studio is not used: {found.Reason}");
    }

    return new StudioAbsentException(absence, StudioTools.AbsentWords(absence).Message);
  }

  /// <summary>The app record of Studio; null when it is missing or cannot be read.</summary>
  private AppRecord? Record()
  {
    try
    {
      return ServiceLauncher.ReadAppRecord(apps, StudioApi.App);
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
