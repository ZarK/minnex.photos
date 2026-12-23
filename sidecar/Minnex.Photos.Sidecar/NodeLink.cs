// The engine's link to Minnex.Node, the one service on this computer that runs models and keeps packs. The engine starts
// Node when it needs it and states what it uses at its own start. Node is never a condition for the library: without it
// the engine runs, and what needs Node waits and says why.

using System.Text.Json.Nodes;
using Minnex.Node.Client;

namespace Minnex.Photos.Sidecar;

/// <summary>The connection to Minnex.Node; every call reaches Node through <see cref="ConnectAsync"/>.</summary>
internal sealed class NodeLink : IDisposable
{
  public const string AppId = LibraryLocation.AppId;

  /// <summary>The function of the library's own model work, which runs in this process.</summary>
  public const string LibraryAnalysis = "library-analysis";

  /// <summary>The function of reading meals, which Node runs.</summary>
  public const string FoodReading = "food-reading";

  /// <summary>After Node could not be reached, how long the engine goes on without asking again.</summary>
  private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(60);

  private readonly SemaphoreSlim gate = new(1, 1);
  private NodeApi? node;

  /// <summary>When Node is looked for again after a failed try, in UTC ticks; 0 at once.</summary>
  private long tryAgainAt;

  /// <summary>Why Node cannot be used now; null when it can.</summary>
  public string? Problem { get; private set; } = "Minnex Node has not been reached yet.";

  /// <summary>What this app states to Node at each start.</summary>
  public static Registration Registration() => new()
  {
    App = AppId,
    Version = EngineLaunch.Version,
    Functions = new[]
    {
      new FunctionDeclaration
      {
        Name = LibraryAnalysis,
        Capabilities = new[] { "library.analyze" },
        Lane = "background",
        RunsIn = "app",
        Required = true,
        Packs = new[]
        {
          "siglip2-base-patch16-224", "vit-base-sensitivity-detector", "yunet-2023mar", "auraface-glintr100", "mediapipe-face-landmarker",
          "minnex-face-age-head-v2", "minnex-face-age-vision-v2",
          "yolox-s-2022nov", "dinov2-small", "copynce-vits-224",
          "pp-ocrv6-small-det", "pp-ocrv6-medium-rec", "pp-lcnet-x1-0-textline-ori",
        },
      },
      new FunctionDeclaration
      {
        Name = FoodReading,
        Capabilities = new[] { "food.recognize" },
        Lane = "background",
        RunsIn = "node",
        Required = false,
        Packs = new[] { "siglip2-base-patch16-224", "gemma-4-31b-it", "caloriek" },
      },
    },
  };

  /// <summary>How long a look at the packs waits for Node to answer.</summary>
  private static readonly TimeSpan LookTimeout = TimeSpan.FromSeconds(5);

  private static NodePack[] PacksOf(ListPacksResponse listed) =>
      listed.Items.Select(pack => new NodePack(pack.Id, pack.State, pack.Path, pack.Install?.BytesDone ?? 0, pack.Install?.BytesTotal ?? 0)).ToArray();

  /// <summary>
  /// The folders of the packs with an active version, by pack id, a pack being installed again among them; null while
  /// Node cannot say. It starts Node when it does not run, as every piece of work that needs Node does.
  /// </summary>
  public IReadOnlyDictionary<string, string>? InstalledPacks()
  {
    try
    {
      var connected = ConnectAsync(CancellationToken.None).GetAwaiter().GetResult();
      return connected is null
          ? null
          : PacksOf(connected.ListPacksAsync().GetAwaiter().GetResult()).Where(pack => pack.Folder is not null).ToDictionary(pack => pack.Id, pack => pack.Folder!, StringComparer.Ordinal);
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      Lost($"Minnex Node did not say where its packs are: {ex.Message}");
      Console.WriteLine(Problem);
      return null;
    }
  }

  /// <summary>
  /// Every pack Node lists, with where it stands, read from the Node that runs now: it never starts Node. The app record
  /// is read anew each time, so a Node that started again on another address is found. Why Node cannot say goes to the
  /// log; the answer only tells whether Node runs.
  /// </summary>
  public async Task<NodePacks> ListPacksAsync(CancellationToken cancellationToken)
  {
    ServiceLauncher.Probe found;
    try
    {
      found = await ServiceLauncher.ProbeAsync(Minnex.Node.Client.MinnexFolders.For("node").Apps, "node", TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      Console.WriteLine($"Minnex Node could not be looked for: {ex.Message}");
      return NodePacks.Unreachable(NodePacks.NotRunning);
    }

    if (found.State is "unresponsive" or "draining")
    {
      return NodePacks.Unreachable(NodePacks.NotAnswering);
    }

    if (found is not { State: "running", Endpoint: { } endpoint })
    {
      return NodePacks.Unreachable(NodePacks.NotRunning);
    }

    using var looking = new NodeApi(endpoint, new NodeApiOptions { Timeout = LookTimeout });
    try
    {
      return new NodePacks(PacksOf(await looking.ListPacksAsync(cancellationToken).ConfigureAwait(false)));
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
    {
      Console.WriteLine($"Minnex Node did not say where its packs are: {ex.Message}");
      return NodePacks.Unreachable(NodePacks.NotAnswering);
    }
  }

  /// <summary>The endpoint of the Node that runs now, or null; unlike <see cref="ConnectAsync"/> it never starts Node.</summary>
  public async Task<NodeEndpoint?> ProbeEndpointAsync(CancellationToken cancellationToken)
  {
    if (Volatile.Read(ref node) is { } connected)
    {
      return connected.Endpoint;
    }

    try
    {
      var found = await ServiceLauncher.ProbeAsync(Minnex.Node.Client.MinnexFolders.For("node").Apps, "node", TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
      return found is { State: "running", Endpoint: { } endpoint } ? endpoint : null;
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      Console.WriteLine($"Minnex Node could not be looked for: {ex.Message}");
      return null;
    }
  }

  /// <summary>
  /// Looks for Node at once, by the launcher's rules (it starts Node when none runs), not after the wait that follows a
  /// failed try. A connection kept from before that no longer answers is dropped and made anew, so a Node that started
  /// again is found.
  /// </summary>
  public async Task StartAsync(CancellationToken cancellationToken)
  {
    Interlocked.Exchange(ref tryAgainAt, 0);
    if (await ConnectAsync(cancellationToken).ConfigureAwait(false) is not { } connected)
    {
      return;
    }

    try
    {
      await connected.ListPacksAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
    {
      Lost($"Minnex Node did not answer: {ex.Message}");
      Console.WriteLine(Problem);
      Interlocked.Exchange(ref tryAgainAt, 0);
      await ConnectAsync(cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>Starts Node when it does not run and registers the app. Null, with <see cref="Problem"/>, when Node cannot be reached.</summary>
  public async Task<NodeApi?> ConnectAsync(CancellationToken cancellationToken)
  {
    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      if (node is not null)
      {
        return node;
      }

      if (DateTime.UtcNow.Ticks < Interlocked.Read(ref tryAgainAt))
      {
        return null;
      }

      var connected = await NodeApi.EnsureNodeAsync(new LauncherOptions { Log = line => Console.WriteLine($"Minnex Node: {line}") }, cancellationToken).ConfigureAwait(false);
      try
      {
        var registered = await connected.RegisterAppAsync(Registration(), cancellationToken).ConfigureAwait(false);
        foreach (var function in registered.Functions)
        {
          Console.WriteLine($"Minnex Node: {function.Id} is {function.State}{(function.Reason is { } reason ? $": {reason}" : string.Empty)}");
        }
      }
      catch
      {
        connected.Dispose();
        throw;
      }

      node = connected;
      Problem = null;
      return node;
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
    {
      // Whatever goes wrong with the service, the library goes on without it, and tries again in a while.
      Interlocked.Exchange(ref tryAgainAt, (DateTime.UtcNow + RetryAfter).Ticks);
      if (ex.Message != Problem)
      {
        Console.WriteLine($"Minnex Node cannot be used now: {ex.Message}");
      }

      Problem = ex.Message;
      return null;
    }
    finally
    {
      gate.Release();
    }
  }

  /// <summary>Tells why a piece of work waits.</summary>
  public void Note(string problem) => Console.WriteLine(problem);

  /// <summary>Forgets the connection after a call failed, so the next call finds Node again.</summary>
  public void Lost(string problem)
  {
    Problem = problem;
    var old = Interlocked.Exchange(ref node, null);
    old?.Dispose();
  }

  public void Dispose()
  {
    node?.Dispose();
    gate.Dispose();
  }
}
