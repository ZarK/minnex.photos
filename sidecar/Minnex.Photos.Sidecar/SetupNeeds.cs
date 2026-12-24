// What the engine cannot do until a pack is installed, said so a page can show it: for the offline map and for the
// sensitivity check, which packs are missing, still arriving or damaged, and the command that installs them. The
// pages show these words and nothing else; the judging lives here once.

namespace Minnex.Photos.Sidecar;

/// <summary>One pack as Minnex Node lists it.</summary>
/// <param name="State">Node's state: not-installed, installing, installed, needs-acceptance or refused.</param>
/// <param name="Folder">The folder of the active version; null without one.</param>
public sealed record NodePack(string Id, string State, string? Folder, long BytesDone, long BytesTotal);

/// <summary>The packs Node lists; <see cref="Packs"/> is null while Node cannot say.</summary>
/// <param name="Node">How Minnex Node is: running, not-running, not-answering, or off (this run does not use it).</param>
public sealed record NodePacks(IReadOnlyList<NodePack>? Packs, string Node = NodePacks.Running)
{
  public const string Running = "running";
  public const string NotRunning = "not-running";
  public const string NotAnswering = "not-answering";
  public const string Off = "off";

  public static NodePacks Unreachable(string node) => new(null, node);

  /// <summary>Why Node cannot say, in plain words for a page; what went wrong in detail is only in the log.</summary>
  public string? Problem => Node switch
  {
    Running => null,
    NotAnswering => "Minnex Node runs but does not answer.",
    Off => "This run does not use Minnex Node.",
    _ => "Minnex Node is not running.",
  };
}

/// <summary>How far one pack is: ready, missing, installing, needs-acceptance, refused or broken.</summary>
public sealed record NeedPack(string Id, string State, long BytesDone, long BytesTotal, string? Problem);

/// <summary>
/// One thing the engine needs packs for. <see cref="Packs"/> are the packs it asks for now, none when it is ready;
/// <see cref="State"/> is ready, missing, installing or broken (the worst of them), or unknown while Minnex Node cannot
/// say which packs it has; <see cref="Commands"/> install the ones that are missing or broken.
/// </summary>
public sealed record SetupNeed(string Id, string State, IReadOnlyList<NeedPack> Packs, IReadOnlyList<string> Commands);

public static class SetupNeeds
{
  public const string Map = "map";
  public const string Sensitivity = "sensitivity";
  public const string Places = "places";

  public const string WorldMap = "map-world-z8";
  public const string DetailMap = "map-nordics-z15";
  public const string MapAssets = "map-assets";
  public const string PlaceAddresses = "places-no-addresses";
  public const string PlaceNames = "places-no-names";

  public const string Ready = "ready";
  public const string Missing = "missing";
  public const string Installing = "installing";
  public const string Broken = "broken";
  public const string Unknown = "unknown";

  public static string InstallCommand(string packId) => $"minnex-node packs install {packId}";

  /// <summary>What a model's files in the pack store are: ready, missing or broken, with the reason.</summary>
  public static (string State, string? Reason) ModelFiles(Minnex.Node.Runtime.ModelRegistry models, string id)
  {
    var status = models.Status(id);
    return status.State switch
    {
      Minnex.Node.Runtime.ModelInstallState.NotInstalled => (Missing, status.Reason),
      Minnex.Node.Runtime.ModelInstallState.Failed => (Broken, status.Reason),
      _ => (Ready, null),
    };
  }

  /// <summary>
  /// The offline map: a map archive (the world or the detailed map) and the fonts and sprites to draw it with. The
  /// map shows once one archive and the assets are ready; the other archive then only adds detail.
  /// </summary>
  /// <param name="problemOf">What is wrong with an installed pack's files, null when they are fine.</param>
  public static SetupNeed ForMap(NodePacks listing, Func<string, string, string?> problemOf)
  {
    if (listing.Packs is null)
    {
      return UnknownNeed(Map);
    }

    var packs = new[] { WorldMap, DetailMap, MapAssets }.Select(id => Judge(id, listing, problemOf)).ToArray();
    var archives = packs.Where(pack => pack.Id != MapAssets).ToArray();
    var assets = packs.Single(pack => pack.Id == MapAssets);
    var drawn = archives.Any(pack => pack.State == Ready) && assets.State == Ready;
    // With one archive ready the other is not asked for: it only adds detail.
    NeedPack[] wanted = drawn ? [] : packs.Where(pack => pack.State != Ready && (pack.Id == MapAssets || !archives.Any(other => other.State == Ready))).ToArray();
    return Of(Map, wanted, drawn);
  }

  /// <summary>The registers that searching for a place and naming a position read.</summary>
  public static SetupNeed ForPlaces(NodePacks listing, Func<string, string, string?> problemOf)
  {
    if (listing.Packs is null)
    {
      return UnknownNeed(Places);
    }

    var packs = new[] { PlaceNames, PlaceAddresses }.Select(id => Judge(id, listing, problemOf)).ToArray();
    return Of(Places, packs.Where(pack => pack.State != Ready).ToArray(), packs.All(pack => pack.State == Ready));
  }

  /// <summary>The sensitivity check: the classifier that reads each photo and the detector that scores it.</summary>
  /// <param name="modelStates">What a model's files in the pack store are: ready, missing or broken, with the reason.</param>
  public static SetupNeed ForSensitivity(NodePacks listing, Func<string, (string State, string? Reason)> modelStates)
  {
    var packs = new[] { Minnex.Node.Runtime.ModelCatalog.SiglipBaseId, Minnex.Node.Runtime.ModelCatalog.SensitivityDetectorId }.Select(id =>
    {
      var (state, reason) = modelStates(id);
      var node = listing.Packs?.FirstOrDefault(pack => pack.Id == id);
      return state switch
      {
        Ready => new NeedPack(id, Ready, 0, 0, null),
        Broken => new NeedPack(id, Broken, 0, 0, reason),
        _ when node is { State: "installing" } => new NeedPack(id, Installing, node.BytesDone, node.BytesTotal, null),
        _ when node is { State: "needs-acceptance" or "refused" } => new NeedPack(id, node.State, 0, 0, null),
        _ => new NeedPack(id, Missing, 0, 0, reason),
      };
    }).ToArray();
    return Of(Sensitivity, packs.Where(pack => pack.State != Ready).ToArray(), packs.All(pack => pack.State == Ready));
  }

  /// <summary>A need that is satisfied (or not enabled) and asks for no packs.</summary>
  public static SetupNeed ReadyNeed(string id) => new(id, Ready, [], []);

  /// <summary>A need judged from Node's packs while Node cannot say which it has: no pack is said to be missing.</summary>
  private static SetupNeed UnknownNeed(string id) => new(id, Unknown, [], []);

  private static SetupNeed Of(string id, NeedPack[] wanted, bool ready) => new(
      id,
      ready ? Ready : wanted.Any(pack => pack.State == Broken) ? Broken : wanted.All(pack => pack.State == Installing) ? Installing : Missing,
      wanted,
      wanted.Where(pack => pack.State is Missing or Broken).Select(pack => InstallCommand(pack.Id)).ToArray());

  private static NeedPack Judge(string id, NodePacks listing, Func<string, string, string?> problemOf)
  {
    var node = listing.Packs?.FirstOrDefault(pack => pack.Id == id);
    if (node is null)
    {
      return new NeedPack(id, Missing, 0, 0, null);
    }

    if (node.Folder is not null)
    {
      return problemOf(id, node.Folder) is { } problem ? new NeedPack(id, Broken, 0, 0, problem) : new NeedPack(id, Ready, 0, 0, null);
    }

    return node.State switch
    {
      "installing" => new NeedPack(id, Installing, node.BytesDone, node.BytesTotal, null),
      "needs-acceptance" or "refused" => new NeedPack(id, node.State, 0, 0, null),
      _ => new NeedPack(id, Missing, 0, 0, null),
    };
  }
}
