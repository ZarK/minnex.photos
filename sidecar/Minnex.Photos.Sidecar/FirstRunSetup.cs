using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Minnex.Node.Client;
using Tjalve.Minnex.Storage;

namespace Minnex.Photos.Sidecar;

/// <summary>Live status of one pack from Minnex.Node for first-run setup and Settings -&gt; AI &amp; models.</summary>
public sealed record ManagedPackInfo(
    string Id,
    string State,
    string? Folder,
    long BytesDone,
    long BytesTotal,
    long CatalogBytes,
    string? LicenseSpdx,
    string? Problem,
    string? Phase = null,
    long ResumedAt = 0,
    DateTimeOffset? StartedAt = null);

/// <summary>Result of listing packs from Minnex.Node.</summary>
public sealed record ManagedPackListing(
    bool Reachable,
    string NodeState,
    string? Problem,
    IReadOnlyList<ManagedPackInfo> Packs);

/// <summary>Result of a single pack action (install, cancel, remove).</summary>
public sealed record PackActionOutcome(bool Ok, string State, string? Error = null);

/// <summary>Result of checking or moving the pack storage location.</summary>
public sealed record PackStoreLocation(string Path, long Bytes, string? MoveTarget = null);

/// <summary>Abstraction over Minnex.Node pack management for production and deterministic testing.</summary>
public interface IPackManager
{
  Task<ManagedPackListing> ListPacksAsync(CancellationToken cancellationToken);
  Task<PackActionOutcome> InstallPackAsync(string packId, CancellationToken cancellationToken);
  Task<PackActionOutcome> CancelInstallAsync(string packId, CancellationToken cancellationToken);
  Task<PackActionOutcome> RemovePackAsync(string packId, CancellationToken cancellationToken);
  Task<PackStoreLocation?> GetPackLocationAsync(CancellationToken cancellationToken);
  Task<PackStoreLocation?> GetPackLocationAsync(ManagedPackListing listing, CancellationToken cancellationToken) =>
      GetPackLocationAsync(cancellationToken);
  Task<PackActionOutcome> MovePackLocationAsync(string targetPath, CancellationToken cancellationToken);
}

/// <summary>Production pack manager backed by <see cref="NodeLink"/> and <see cref="NodeApi"/>.</summary>
internal sealed class NodePackManager : IPackManager
{
  private readonly bool useNode;
  private readonly LibraryHome libraryHome;
  private readonly Func<CancellationToken, Task<ServiceLauncher.Probe>> probeNode;
  private readonly Func<CancellationToken, Task<NodeApi?>> connectNode;
  private readonly Func<string?> nodeProblem;
  private readonly Action<string> onNodeLost;
  private readonly ConcurrentDictionary<string, CancellationTokenSource> activeInstalls = new(StringComparer.Ordinal);

  public NodePackManager(NodeLink nodeLink, bool useNode, LibraryHome libraryHome)
      : this(
          useNode,
          libraryHome,
          ct => ServiceLauncher.ProbeAsync(Minnex.Node.Client.MinnexFolders.For("node").Apps, "node", TimeSpan.FromSeconds(2), ct),
          nodeLink.ConnectAsync,
          () => nodeLink.Problem,
          nodeLink.Lost)
  {
  }

  internal NodePackManager(
      bool useNode,
      LibraryHome libraryHome,
      Func<CancellationToken, Task<ServiceLauncher.Probe>> probeNode,
      Func<CancellationToken, Task<NodeApi?>> connectNode,
      Func<string?> nodeProblem,
      Action<string>? onNodeLost = null)
  {
    this.useNode = useNode;
    this.libraryHome = libraryHome;
    this.probeNode = probeNode;
    this.connectNode = connectNode;
    this.nodeProblem = nodeProblem;
    this.onNodeLost = onNodeLost ?? (_ => { });
  }

  public async Task<ManagedPackListing> ListPacksAsync(CancellationToken cancellationToken)
  {
    if (!useNode)
    {
      return new ManagedPackListing(false, NodePacks.Off, "This run does not use Minnex Node.", Array.Empty<ManagedPackInfo>());
    }

    ServiceLauncher.Probe found;
    try
    {
      found = await probeNode(cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      return new ManagedPackListing(false, NodePacks.NotRunning, $"Minnex Node could not be looked for: {ex.Message}", Array.Empty<ManagedPackInfo>());
    }

    if (found.State is "unresponsive" or "draining")
    {
      return new ManagedPackListing(false, NodePacks.NotAnswering, "Minnex Node runs but does not answer.", Array.Empty<ManagedPackInfo>());
    }

    if (found is { State: "running", Endpoint: { } endpoint })
    {
      using var api = new NodeApi(endpoint, new NodeApiOptions { Timeout = TimeSpan.FromSeconds(5) });
      try
      {
        var listed = await api.ListPacksAsync(cancellationToken).ConfigureAwait(false);
        var packs = listed.Items.Select(ToManagedPack).ToArray();
        return new ManagedPackListing(true, NodePacks.Running, null, packs);
      }
      catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
      {
        return new ManagedPackListing(false, NodePacks.NotAnswering, "Minnex Node runs but does not answer.", Array.Empty<ManagedPackInfo>());
      }
    }

    var connected = await connectNode(cancellationToken).ConfigureAwait(false);
    if (connected is null)
    {
      return new ManagedPackListing(false, NodePacks.NotRunning, nodeProblem() ?? "Minnex Node is not running.", Array.Empty<ManagedPackInfo>());
    }

    try
    {
      var listed = await connected.ListPacksAsync(cancellationToken).ConfigureAwait(false);
      var packs = listed.Items.Select(ToManagedPack).ToArray();
      return new ManagedPackListing(true, NodePacks.Running, null, packs);
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
    {
      onNodeLost($"Minnex Node did not say where its packs are: {ex.Message}");
      return new ManagedPackListing(false, NodePacks.NotAnswering, "Minnex Node runs but does not answer.", Array.Empty<ManagedPackInfo>());
    }
  }

  public async Task<PackActionOutcome> InstallPackAsync(string packId, CancellationToken cancellationToken)
  {
    if (!useNode)
    {
      return new PackActionOutcome(false, "unavailable", "Minnex Node is disabled in this run.");
    }

    var connected = await connectNode(cancellationToken).ConfigureAwait(false);
    if (connected is null)
    {
      return new PackActionOutcome(false, "unavailable", nodeProblem() ?? "Minnex Node is not running.");
    }

    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    activeInstalls[packId] = linked;
    try
    {
      var pack = await connected.InstallPackAsync(packId, new InstallPackRequest(), linked.Token).ConfigureAwait(false);
      return pack.State switch
      {
        "installing" or "installed" => new PackActionOutcome(true, pack.State),
        "needs-acceptance" => new PackActionOutcome(false, pack.State, $"Pack '{packId}' requires license acceptance before installing."),
        _ => new PackActionOutcome(false, pack.State, $"Minnex Node did not start '{packId}' (state: {pack.State})."),
      };
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (OperationCanceledException) when (linked.IsCancellationRequested)
    {
      return new PackActionOutcome(false, "cancelled", "Pack install was cancelled.");
    }
    catch (OperationCanceledException)
    {
      return new PackActionOutcome(false, "timeout", $"Pack '{packId}' install request timed out.");
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException)
    {
      return new PackActionOutcome(false, "error", ex.Message);
    }
    finally
    {
      activeInstalls.TryRemove(packId, out _);
    }
  }

  public async Task<PackActionOutcome> CancelInstallAsync(string packId, CancellationToken cancellationToken)
  {
    if (activeInstalls.TryRemove(packId, out var cts))
    {
      try
      {
        await cts.CancelAsync().ConfigureAwait(false);
      }
      catch (ObjectDisposedException)
      {
      }
    }

    if (!useNode)
    {
      return new PackActionOutcome(false, "unavailable", "Minnex Node is disabled in this run.");
    }

    var connected = await connectNode(cancellationToken).ConfigureAwait(false);
    if (connected is null)
    {
      return new PackActionOutcome(false, "unavailable", nodeProblem() ?? "Minnex Node is not running.");
    }

    try
    {
      var pack = await connected.RemovePackAsync(packId, cancellationToken).ConfigureAwait(false);
      return new PackActionOutcome(true, pack.State);
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException)
    {
      return new PackActionOutcome(false, "error", ex.Message);
    }
  }

  public async Task<PackActionOutcome> RemovePackAsync(string packId, CancellationToken cancellationToken)
  {
    if (!useNode)
    {
      return new PackActionOutcome(false, "unavailable", "Minnex Node is disabled in this run.");
    }

    var connected = await connectNode(cancellationToken).ConfigureAwait(false);
    if (connected is null)
    {
      return new PackActionOutcome(false, "unavailable", nodeProblem() ?? "Minnex Node is not running.");
    }

    try
    {
      var pack = await connected.RemovePackAsync(packId, cancellationToken).ConfigureAwait(false);
      return new PackActionOutcome(true, pack.State);
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException)
    {
      return new PackActionOutcome(false, "error", ex.Message);
    }
  }

  public async Task<PackStoreLocation?> GetPackLocationAsync(CancellationToken cancellationToken)
  {
    if (!useNode)
    {
      return ReadFallbackPackLocation();
    }

    var listing = await ListPacksAsync(cancellationToken).ConfigureAwait(false);
    return await GetPackLocationAsync(listing, cancellationToken).ConfigureAwait(false);
  }

  public async Task<PackStoreLocation?> GetPackLocationAsync(ManagedPackListing listing, CancellationToken cancellationToken)
  {
    if (useNode && listing.Reachable)
    {
      var connected = await connectNode(cancellationToken).ConfigureAwait(false);
      if (connected is not null)
      {
        try
        {
          var loc = await connected.GetPackLocationAsync(cancellationToken).ConfigureAwait(false);
          var size = MinnexStorage.CountFolderSize(loc.Path);
          return new PackStoreLocation(loc.Path, size.Bytes, loc.Move?.To);
        }
        catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
          onNodeLost($"Minnex Node did not say where its packs are stored: {ex.Message}");
        }
      }
    }

    return ReadFallbackPackLocation();
  }

  private PackStoreLocation ReadFallbackPackLocation()
  {
    var fallback = libraryHome.Folders.Paths.Packs;
    var fallbackSize = MinnexStorage.CountFolderSize(fallback);
    return new PackStoreLocation(fallback, fallbackSize.Bytes, null);
  }

  public async Task<PackActionOutcome> MovePackLocationAsync(string targetPath, CancellationToken cancellationToken)
  {
    if (!useNode)
    {
      return new PackActionOutcome(true, "pending");
    }

    var connected = await connectNode(cancellationToken).ConfigureAwait(false);
    if (connected is null)
    {
      return new PackActionOutcome(true, "pending");
    }

    try
    {
      await connected.MovePacksAsync(new MovePacksRequest { Path = targetPath }, cancellationToken).ConfigureAwait(false);
      return new PackActionOutcome(true, "moving");
    }
    catch (Exception ex) when (ex is NodeApiException or HttpRequestException or IOException or TimeoutException)
    {
      return new PackActionOutcome(false, "error", ex.Message);
    }
  }

  internal static ManagedPackInfo ToManagedPack(Pack pack)
  {
    var latestBytes = pack.Versions.FirstOrDefault()?.Bytes ?? 0;
    var licenseSpdx = pack.License?["spdx"]?.GetValue<string>()
        ?? pack.License?["name"]?.GetValue<string>();
    var (state, problem, phase, resumedAt, startedAt) = ReadInstallFailure(pack.State, pack.Install);
    return new ManagedPackInfo(
        pack.Id,
        state,
        pack.Path,
        pack.Install?.BytesDone ?? 0,
        pack.Install?.BytesTotal ?? latestBytes,
        latestBytes,
        licenseSpdx,
        problem,
        phase,
        resumedAt,
        startedAt);
  }

  internal static (string State, string? Problem, string? Phase, long ResumedAt, DateTimeOffset? StartedAt) ReadInstallFailure(
      string rawState,
      PackInstall? install)
  {
    var phase = !string.IsNullOrWhiteSpace(install?.Phase) ? install.Phase : null;
    PackProgressError? typedError = install is { Error.HasValue: true } ? install.Error.Value : null;
    string? errorMessage = !string.IsNullOrWhiteSpace(typedError?.Message)
        ? typedError.Message
        : !string.IsNullOrWhiteSpace(typedError?.Code)
            ? typedError.Code
            : null;

    long resumedAt = 0;
    var extra = install?.Extra;
    if (extra is not null)
    {
      if (phase is null && extra.TryGetValue("phase", out var phaseEl) && phaseEl.ValueKind == JsonValueKind.String)
      {
        phase = phaseEl.GetString();
      }

      if (errorMessage is null && extra.TryGetValue("error", out var errEl))
      {
        if (errEl.ValueKind == JsonValueKind.String)
        {
          errorMessage = errEl.GetString();
        }
        else if (errEl.ValueKind == JsonValueKind.Object)
        {
          if (errEl.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String)
          {
            errorMessage = msgEl.GetString();
          }
          else if (errEl.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String)
          {
            errorMessage = codeEl.GetString();
          }
        }
      }

      if (extra.TryGetValue("resumedAt", out var resumedEl)
          && resumedEl.ValueKind == JsonValueKind.Number
          && resumedEl.TryGetInt64(out var parsedResumed))
      {
        resumedAt = Math.Max(0, parsedResumed);
      }
    }

    DateTimeOffset? startedAt = install is not null && install.StartedAt != default
        ? install.StartedAt
        : null;

    var hasInstallFailure = string.Equals(phase, "failed", StringComparison.OrdinalIgnoreCase)
        || typedError is not null
        || !string.IsNullOrWhiteSpace(errorMessage);
    var normalizedState = hasInstallFailure && !string.Equals(rawState, "installed", StringComparison.OrdinalIgnoreCase)
        ? "failed"
        : rawState;
    if (string.Equals(normalizedState, "failed", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(errorMessage))
    {
      errorMessage = "Download failed.";
    }

    return (normalizedState, errorMessage, phase, resumedAt, startedAt);
  }
}

/// <summary>Canonical catalog of the AI and map features and regional street/trail map packs.</summary>
public static class SetupFeatureCatalog
{
  public const string VisualSearch = "visual-search";
  public const string FacesPets = "faces-pets";
  public const string OfflineMaps = "offline-maps";
  public const string TextOcr = "text-ocr";
  public const string Food = "food";
  public const string Sensitivity = "sensitivity";

  public sealed record PackSpec(string Id, string Label, long EstimateBytes, string LicenseSpdx, string LicenseSummary)
  {
    public static PackSpec FromNodeCatalog(string id, string label, string? licenseSummary = null)
    {
      var manifest = ModelCatalog.Embedded(id);
      return new PackSpec(
          manifest.Id,
          label,
          manifest.TotalBytes,
          manifest.License.Spdx,
          licenseSummary ?? manifest.License.Attribution ?? manifest.Title);
    }
  }

  public sealed record RegionPackSpec(
      string Id,
      string Name,
      string Granularity,
      bool Primary,
      bool IncludedInFull,
      IReadOnlyList<PackSpec> Packs,
      string Kind = "map",
      bool IncludedInRecommended = false,
      string? RecommendedCountryCode = null)
  {
    public bool IsIncludedInRecommendedFor(string? userCountryCode) =>
        IncludedInRecommended
        || (RecommendedCountryCode is { } cc
            && !string.IsNullOrWhiteSpace(userCountryCode)
            && string.Equals(cc, userCountryCode.Trim(), StringComparison.OrdinalIgnoreCase));
  }

  public sealed record OptionalPackSpec(
      PackSpec Pack,
      string Description,
      bool IncludedInRecommended = false,
      bool IncludedInFull = false)
  {
    public string Id => Pack.Id;
    public string Label => Pack.Label;
    public long EstimateBytes => Pack.EstimateBytes;
    public string LicenseSpdx => Pack.LicenseSpdx;
    public string LicenseSummary => Pack.LicenseSummary;
  }

  public sealed record FeatureSpec(
      string Id,
      string Name,
      string Description,
      bool Recommended,
      bool Full,
      IReadOnlyList<PackSpec> Packs,
      IReadOnlyList<RegionPackSpec> Regions,
      IReadOnlyList<OptionalPackSpec>? OptionalPacks = null)
  {
    public IReadOnlyList<OptionalPackSpec> EffectiveOptionalPacks => OptionalPacks ?? Array.Empty<OptionalPackSpec>();
  }

  public static readonly IReadOnlyList<RegionPackSpec> MapRegions =
  [
    new RegionPackSpec(
        "norway-places",
        "Norway place names, addresses & trails",
        "Official Kartverket place names, street addresses, mountain peaks, cabins, fjords, and marked hiking trails.",
        Primary: true,
        IncludedInFull: true,
        [
          PackSpec.FromNodeCatalog("places-no-names", "Norway official place names (SSR)", "Kartverket Sentralt stadnamnregister (CC BY 4.0)"),
          PackSpec.FromNodeCatalog("places-no-addresses", "Norway street addresses", "Kartverket Matrikkelen address register (CC BY 4.0)"),
          PackSpec.FromNodeCatalog("places-no-trails", "Norway marked hiking trails", "Kartverket Tur- og friluftsruter (CC BY 4.0)"),
        ],
        Kind: "places",
        IncludedInRecommended: false,
        RecommendedCountryCode: "NO"),
    new RegionPackSpec(
        "nordics",
        "Nordics offline map (streets & trails)",
        "Zoom 0-15 street and trail vector maps across Norway, Sweden, Denmark, Finland, and Iceland.",
        Primary: true,
        IncludedInFull: true,
        [
          PackSpec.FromNodeCatalog("map-nordics-z15", "Nordics street & trail vector map", "OpenStreetMap contributors via Protomaps (ODbL-1.0)"),
        ],
        Kind: "map"),
    new RegionPackSpec(
        "nordics-terrain",
        "Nordics terrain & hill shading",
        "Zoom 0-12 terrain elevation and hill shading across Norway, Sweden, Denmark, Finland, and Iceland.",
        Primary: false,
        IncludedInFull: false,
        [
          PackSpec.FromNodeCatalog("map-terrain-nordics-z12", "Nordics terrain & hill shading", "Terrain from Mapterhorn (CC BY 4.0)"),
        ],
        Kind: "map"),
  ];

  public static readonly IReadOnlyList<FeatureSpec> Features =
  [
    new FeatureSpec(
        VisualSearch,
        "Visual search & tagging",
        "Search by objects and scenes, and detect visual duplicates.",
        Recommended: true,
        Full: true,
        [
          PackSpec.FromNodeCatalog("siglip2-base-patch16-224", "SigLIP 2 visual embeddings", "Google SigLIP 2 (Apache-2.0)"),
          PackSpec.FromNodeCatalog("image-tag-labels", "Photo tag vocabulary", "Open Images V7 & Recognize Anything tag lists (CC-BY-4.0 AND Apache-2.0)"),
          PackSpec.FromNodeCatalog("copynce-vits-224", "Visual copy descriptor", "CopyNCE visual descriptor (Apache-2.0)"),
        ],
        Array.Empty<RegionPackSpec>()),
    new FeatureSpec(
        FacesPets,
        "Face & pet recognition",
        "Group photos by person or pet, and pick sharp, open-eyed stack covers.",
        Recommended: true,
        Full: true,
        [
          PackSpec.FromNodeCatalog("yunet-2023mar", "YuNet face detector", "OpenCV Zoo YuNet (MIT)"),
          PackSpec.FromNodeCatalog("auraface-glintr100", "AuraFace embeddings", "AuraFace face embeddings (Apache-2.0)"),
          PackSpec.FromNodeCatalog("mediapipe-face-landmarker", "Face landmarker", "MediaPipe Face Landmarker (Apache-2.0)"),
          PackSpec.FromNodeCatalog(ModelCatalog.FaceAgeHeadId, "Face age & uncertainty head"),
          PackSpec.FromNodeCatalog("yolox-s-2022nov", "YOLOX pet detector", "YOLOX object detector (Apache-2.0)"),
          PackSpec.FromNodeCatalog("dinov2-small", "DINOv2 pet descriptor", "DINOv2 small vision model (Apache-2.0)"),
        ],
        Array.Empty<RegionPackSpec>(),
        [
          new OptionalPackSpec(
              PackSpec.FromNodeCatalog(ModelCatalog.FaceAgeVisionId, "High-precision face age"),
              "Sharper age estimates for babies, children, adults, and vintage scans.",
              IncludedInRecommended: true,
              IncludedInFull: true),
        ]),
    new FeatureSpec(
        OfflineMaps,
        "Offline maps & places",
        "Offline map rendering, photo place titles, and location search.",
        Recommended: true,
        Full: true,
        [
          PackSpec.FromNodeCatalog("map-world-z8", "World base (countries & regions)", "Protomaps world overview & OpenStreetMap contributors (ODbL-1.0)"),
          PackSpec.FromNodeCatalog("map-assets", "Map fonts & symbols", "Noto Sans & Mapzen map icons (OFL-1.1 AND MIT)"),
          PackSpec.FromNodeCatalog("places-regions", "Administrative regions & countries", "Natural Earth regions and countries (CC0-1.0)"),
          PackSpec.FromNodeCatalog("places-time-zones", "Time-zone outlines", "timezone-boundary-builder & OpenStreetMap contributors (ODbL-1.0)"),
        ],
        MapRegions),
    new FeatureSpec(
        TextOcr,
        "Text recognition (OCR)",
        "Search and copy text inside documents, signs, and screenshots.",
        Recommended: false,
        Full: true,
        [
          PackSpec.FromNodeCatalog("pp-ocrv6-small-det", "Text detector", "PP-OCRv6 detector (Apache-2.0)"),
          PackSpec.FromNodeCatalog("pp-ocrv6-medium-rec", "Text reader", "PP-OCRv6 recognizer (Apache-2.0)"),
          PackSpec.FromNodeCatalog("pp-lcnet-x1-0-textline-ori", "Text line orientation", "PP-LCNet orientation classifier (Apache-2.0)"),
        ],
        Array.Empty<RegionPackSpec>()),
    new FeatureSpec(
        Food,
        "Food recognition",
        "Detect meals and dishes in food photos.",
        Recommended: false,
        Full: true,
        [
          PackSpec.FromNodeCatalog("caloriek", "Meal & dish classifier", "CalorieK meal detector (MIT)"),
        ],
        Array.Empty<RegionPackSpec>()),
    new FeatureSpec(
        Sensitivity,
        "Sensitive photo detection",
        "Optional ViT classifier for higher-accuracy sensitive photo detection when enabled in Settings.",
        Recommended: false,
        Full: false,
        [
          PackSpec.FromNodeCatalog("vit-base-sensitivity-detector", "Sensitivity classifier", "ViT sensitivity model (Apache-2.0)"),
        ],
        Array.Empty<RegionPackSpec>()),
  ];

  public static IReadOnlyList<PackSpec> AllPacks { get; } = Features
      .SelectMany(feature => feature.Packs
          .Concat(feature.EffectiveOptionalPacks.Select(opt => opt.Pack))
          .Concat(feature.Regions.SelectMany(region => region.Packs)))
      .GroupBy(pack => pack.Id, StringComparer.Ordinal)
      .Select(group => group.First())
      .ToArray();

  public static IReadOnlyList<string> AllOptionalPackIds { get; } = Features
      .SelectMany(feature => feature.EffectiveOptionalPacks.Select(opt => opt.Id))
      .Distinct(StringComparer.Ordinal)
      .ToArray();

  public static IReadOnlyList<string> AllPackIds { get; } = AllPacks.Select(pack => pack.Id).ToArray();

  public static FeatureSpec? FindFeature(string id) =>
      Features.FirstOrDefault(feature => string.Equals(feature.Id, id, StringComparison.Ordinal));

  public static RegionPackSpec? FindRegion(string id) =>
      MapRegions.FirstOrDefault(region => string.Equals(region.Id, id, StringComparison.Ordinal));
}

/// <summary>Persisted first-run setup state stored in the Photos state folder.</summary>
public sealed record SetupPersistedState
{
  public bool Completed { get; init; }
  public string Mode { get; init; } = "local";
  public string Preset { get; init; } = "recommended";
  public IReadOnlyList<string> SelectedFeatures { get; init; } = [SetupFeatureCatalog.VisualSearch, SetupFeatureCatalog.FacesPets, SetupFeatureCatalog.OfflineMaps];
  public IReadOnlyList<string> SelectedRegions { get; init; } = Array.Empty<string>();
  public IReadOnlyList<string> SelectedOptionalPacks { get; init; } = Array.Empty<string>();
  public string? CustomLibraryPath { get; init; }
  public string? CustomModelStoragePath { get; init; }
  public string? CompletedAt { get; init; }
}

/// <summary>Coordinates first-run setup state, folder safety checks, and Settings -&gt; AI &amp; models pack management.</summary>
internal sealed class FirstRunSetupService
{
  private const string StateFileName = "setup-state.json";
  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
  };

  private readonly LibraryHome libraryHome;
  private readonly IPackManager packManager;
  private readonly Func<int> photoCount;
  private readonly SetupStatus setupStatus;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Action? onFaceAgeModelChanged;
  private readonly Action? onSensitivityModelChanged;
  private readonly Func<string, bool>? isPackRereading;
  private readonly Func<string?, string?> resolveUserCountry;
  private readonly object stateGate = new();
  private readonly object rateGate = new();
  private readonly object reconcileGate = new();
  private readonly SemaphoreSlim packMutationGate = new(1, 1);
  private readonly Dictionary<string, CancellationTokenSource> inFlightInstalls = new(StringComparer.Ordinal);
  private readonly Queue<(long TimestampMs, long BytesDone)> rateSamples = new();
  private string? lastRateTrackedKey;
  private long lastRateBytesDone;
  private long lastRateSampleMs = long.MinValue;
  private SetupPersistedState? cachedState;
  private bool autoReconcileTriggered;
  private Task? activeReconcileTask;
  private string? lastObservedFaceAgeTier;
  private int lastObservedSensitivityInstalled = -1;

  internal Task? ActiveReconcileTask
  {
    get
    {
      lock (reconcileGate)
      {
        return activeReconcileTask;
      }
    }
  }

  private static readonly IReadOnlyDictionary<string, SetupFeatureCatalog.PackSpec> CatalogById =
      SetupFeatureCatalog.AllPacks.ToDictionary(pack => pack.Id, StringComparer.Ordinal);

  private static readonly HashSet<string> KnownOptionalPackIds =
      SetupFeatureCatalog.Features
          .SelectMany(feature => feature.EffectiveOptionalPacks.Select(opt => opt.Id))
          .ToHashSet(StringComparer.Ordinal);

  private static readonly IReadOnlyList<SetupFeatureCatalog.PackSpec> CoreBasePacks =
      SetupFeatureCatalog.Features
          .Where(feature => feature.Id is SetupFeatureCatalog.VisualSearch or SetupFeatureCatalog.FacesPets or SetupFeatureCatalog.OfflineMaps)
          .SelectMany(feature => feature.Packs)
          .GroupBy(pack => pack.Id, StringComparer.Ordinal)
          .Select(group => group.First())
          .ToArray();

  public FirstRunSetupService(
      LibraryHome libraryHome,
      IPackManager packManager,
      Func<int> photoCount,
      SetupStatus setupStatus,
      Func<DateTimeOffset>? utcNow = null,
      Action? onFaceAgeModelChanged = null,
      Func<string, bool>? isPackRereading = null,
      Action? onSensitivityModelChanged = null,
      Func<string?, string?>? resolveUserCountry = null)
  {
    this.libraryHome = libraryHome;
    this.packManager = packManager;
    this.photoCount = photoCount;
    this.setupStatus = setupStatus;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.onFaceAgeModelChanged = onFaceAgeModelChanged;
    this.isPackRereading = isPackRereading;
    this.onSensitivityModelChanged = onSensitivityModelChanged;
    this.resolveUserCountry = resolveUserCountry
        ?? (acceptLanguage => CountryGazetteers.ResolveUserCountryCode(explicitHomeCountry: null, acceptLanguage: acceptLanguage));
  }

  /// <summary>
  /// <c>setup-state.json</c> lives in the library folder (<c>~/Minnex/Photos/setup-state.json</c>), so deleting the library
  /// folder resets first-run setup with it on every OS.
  /// </summary>
  internal string StateFilePath => Path.Combine(libraryHome.Folders.Data, StateFileName);

  private string LegacyStateFilePath => Path.Combine(libraryHome.Folders.Paths.State, StateFileName);

  private string? cachedStatePath;

  /// <summary>
  /// Moves a <c>setup-state.json</c> from the older State folder into the library folder when that library still holds
  /// its database; a legacy file next to a deleted (reset) library is removed so the reset stays clean.
  /// </summary>
  private void MigrateLegacyStateFile()
  {
    var legacy = LegacyStateFilePath;
    var current = StateFilePath;
    try
    {
      if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(current), HostPaths.Comparison) || !File.Exists(legacy))
      {
        return;
      }

      if (!File.Exists(current) && LibraryLocation.HasLibraryDatabase(libraryHome.Folders.Data))
      {
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        File.Move(legacy, current);
        return;
      }

      File.Delete(legacy);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
      Console.Error.WriteLine($"The old setup state file {legacy} could not be moved to {current} or removed: {ex.Message}");
    }
  }

  public SetupPersistedState ReadState()
  {
    lock (stateGate)
    {
      var path = StateFilePath;
      if (cachedState is not null && string.Equals(cachedStatePath, path, StringComparison.Ordinal))
      {
        return cachedState;
      }

      cachedStatePath = path;
      MigrateLegacyStateFile();
      try
      {
        if (File.Exists(path))
        {
          var loaded = JsonSerializer.Deserialize<SetupPersistedState>(File.ReadAllText(path), JsonOptions);
          if (loaded is not null)
          {
            cachedState = loaded.SelectedOptionalPacks is null
                ? loaded with { SelectedOptionalPacks = Array.Empty<string>() }
                : loaded;
            return cachedState;
          }
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
      {
        Console.Error.WriteLine($"Setup state file {path} could not be read: {ex.Message}");
      }

      cachedState = new SetupPersistedState();
      return cachedState;
    }
  }

  private void WriteState(SetupPersistedState next)
  {
    lock (stateGate)
    {
      var path = StateFilePath;
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      var temp = $"{path}.tmp-{Environment.ProcessId}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
      File.WriteAllText(temp, JsonSerializer.Serialize(next, JsonOptions) + "\n");
      File.Move(temp, path, overwrite: true);
      cachedState = next;
      cachedStatePath = path;
    }
  }

  private SetupPersistedState MutateState(Func<SetupPersistedState, SetupPersistedState> update)
  {
    lock (stateGate)
    {
      var current = ReadState();
      var next = update(current);
      WriteState(next);
      return next;
    }
  }

  private async Task<PackActionOutcome> InstallPackTrackedAsync(string packId, CancellationToken cancellationToken)
  {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    lock (stateGate)
    {
      inFlightInstalls[packId] = linked;
    }

    try
    {
      return await packManager.InstallPackAsync(packId, linked.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
    {
      return new PackActionOutcome(false, "cancelled", "Pack install was cancelled.");
    }
    finally
    {
      lock (stateGate)
      {
        if (inFlightInstalls.TryGetValue(packId, out var current) && ReferenceEquals(current, linked))
        {
          inFlightInstalls.Remove(packId);
        }
      }
    }
  }

  private void CancelInFlightInstalls(IEnumerable<string> packIds)
  {
    List<CancellationTokenSource>? toCancel = null;
    lock (stateGate)
    {
      foreach (var id in packIds)
      {
        if (inFlightInstalls.TryGetValue(id, out var cts))
        {
          toCancel ??= new List<CancellationTokenSource>();
          toCancel.Add(cts);
        }
      }
    }

    if (toCancel is null)
    {
      return;
    }

    foreach (var cts in toCancel)
    {
      try
      {
        cts.Cancel();
      }
      catch (ObjectDisposedException)
      {
      }
    }
  }

  public async Task<object> GetOnboardingAsync(CancellationToken cancellationToken, string? acceptLanguage = null)
  {
    var persisted = ReadState();
    var listing = await packManager.ListPacksAsync(cancellationToken).ConfigureAwait(false);
    var packLookup = listing.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
    ObserveFaceAgePackTransition(packLookup);
    ObserveSensitivityPackTransition(packLookup);
    _ = TryQueueAutoReconcile(persisted, listing, packLookup);
    var packLocation = await packManager.GetPackLocationAsync(listing, cancellationToken).ConfigureAwait(false);

    var defaultLibraryPath = libraryHome.Folders.Data;
    var activeLibraryPath = persisted.CustomLibraryPath ?? defaultLibraryPath;
    var defaultModelPath = packLocation?.Path ?? libraryHome.Folders.Paths.Packs;
    var activeModelPath = persisted.CustomModelStoragePath ?? defaultModelPath;

    var libraryCheck = LocationCheckService.Evaluate("data", activeLibraryPath);
    var modelCheck = LocationCheckService.Evaluate("packs", activeModelPath);
    var userCountryCode = resolveUserCountry(acceptLanguage);

    var features = SetupFeatureCatalog.Features
        .Select(spec => BuildFeaturePayload(spec, packLookup, listing.Reachable, persisted.SelectedRegions, isPackRereading, userCountryCode))
        .ToArray();
    var coreInstalled = CoreBasePacks.Count > 0 && CoreBasePacks.All(pack =>
        packLookup.TryGetValue(pack.Id, out var live) && string.Equals(live.State, "installed", StringComparison.OrdinalIgnoreCase));
    var downloads = BuildDownloadSummary(persisted, listing, packLookup);

    var photos = Math.Max(0, photoCount());
    var effectiveCompleted = persisted.Completed || photos > 0;

    return new
    {
      completed = effectiveCompleted,
      persistedCompleted = persisted.Completed,
      photoCount = photos,
      mode = persisted.Mode,
      preset = persisted.Preset,
      selectedFeatures = persisted.SelectedFeatures,
      selectedRegions = persisted.SelectedRegions,
      selectedOptionalPacks = persisted.SelectedOptionalPacks,
      coreModelsInstalled = coreInstalled,
      node = new
      {
        reachable = listing.Reachable,
        state = listing.NodeState,
        problem = listing.Problem,
      },
      libraryLocation = new
      {
        path = activeLibraryPath,
        defaultPath = defaultLibraryPath,
        isCustom = persisted.CustomLibraryPath is not null,
        warning = libraryCheck.HasWarning ? libraryCheck : null,
      },
      modelStorage = new
      {
        path = activeModelPath,
        defaultPath = defaultModelPath,
        bytes = packLocation?.Bytes ?? 0,
        isCustom = persisted.CustomModelStoragePath is not null,
        warning = modelCheck.HasWarning ? modelCheck : null,
      },
      features,
      downloads,
    };
  }

  /// <summary>Lightweight pack download summary (single ListPacksAsync IPC call, zero folder size walk).</summary>
  public async Task<object> GetDownloadSummaryAsync(CancellationToken cancellationToken)
  {
    var persisted = ReadState();
    var listing = await packManager.ListPacksAsync(cancellationToken).ConfigureAwait(false);
    var packLookup = listing.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
    ObserveFaceAgePackTransition(packLookup);
    ObserveSensitivityPackTransition(packLookup);
    _ = TryQueueAutoReconcile(persisted, listing, packLookup);
    return BuildDownloadSummary(persisted, listing, packLookup);
  }

  private void ObserveFaceAgePackTransition(IReadOnlyDictionary<string, ManagedPackInfo> packLookup)
  {
    if (onFaceAgeModelChanged is null)
    {
      return;
    }

    var visionInstalled = packLookup.TryGetValue(ModelCatalog.FaceAgeVisionId, out var vision)
        && string.Equals(vision.State, "installed", StringComparison.OrdinalIgnoreCase);
    var headInstalled = packLookup.TryGetValue(ModelCatalog.FaceAgeHeadId, out var head)
        && string.Equals(head.State, "installed", StringComparison.OrdinalIgnoreCase);
    var activeTier = visionInstalled ? "vision" : headInstalled ? "head" : "fallback";
    var prev = Interlocked.Exchange(ref lastObservedFaceAgeTier, activeTier);
    if (prev is not null && !string.Equals(prev, activeTier, StringComparison.Ordinal))
    {
      if (!NotifyFaceAgeModelChanged())
      {
        Interlocked.CompareExchange(ref lastObservedFaceAgeTier, prev, activeTier);
      }
    }
  }

  private bool NotifyFaceAgeModelChanged()
  {
    if (onFaceAgeModelChanged is null)
    {
      return true;
    }

    try
    {
      onFaceAgeModelChanged();
      return true;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"Face age model refresh failed: {ex.Message}");
      return false;
    }
  }

  private void ObserveSensitivityPackTransition(IReadOnlyDictionary<string, ManagedPackInfo> packLookup)
  {
    if (onSensitivityModelChanged is null)
    {
      return;
    }

    var installed = packLookup.TryGetValue(ModelCatalog.SensitivityDetectorId, out var pack)
        && string.Equals(pack.State, "installed", StringComparison.OrdinalIgnoreCase)
        ? 1
        : 0;
    var prev = Interlocked.Exchange(ref lastObservedSensitivityInstalled, installed);
    if (prev == 0 && installed == 1)
    {
      try
      {
        onSensitivityModelChanged();
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Sensitivity detector refresh failed: {ex.Message}");
      }
    }
  }

  /// <summary>
  /// Checks completed local setup features for newly added catalog packs (when the user already has at least one pack
  /// of that feature installed) and starts installing the missing non-gated pack(s) once per sidecar session.
  /// </summary>
  public async Task ReconcileSelectedFeaturePacksAsync(CancellationToken cancellationToken)
  {
    try
    {
      var persisted = ReadState();
      if (!persisted.Completed || !string.Equals(persisted.Mode, "local", StringComparison.OrdinalIgnoreCase))
      {
        return;
      }

      var listing = await packManager.ListPacksAsync(cancellationToken).ConfigureAwait(false);
      if (!listing.Reachable)
      {
        return;
      }

      var packLookup = listing.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
      ObserveFaceAgePackTransition(packLookup);
    ObserveSensitivityPackTransition(packLookup);
      var task = TryQueueAutoReconcile(persisted, listing, packLookup, cancellationToken);
      if (task is not null)
      {
        await task.ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"Auto-reconcile selected feature packs failed: {ex.Message}");
    }
  }

  private Task? TryQueueAutoReconcile(
      SetupPersistedState persisted,
      ManagedPackListing listing,
      IReadOnlyDictionary<string, ManagedPackInfo> packLookup,
      CancellationToken cancellationToken = default)
  {
    if (!listing.Reachable
        || !persisted.Completed
        || !string.Equals(persisted.Mode, "local", StringComparison.OrdinalIgnoreCase))
    {
      return null;
    }

    IReadOnlyList<string> missingPackIds;
    lock (reconcileGate)
    {
      if (autoReconcileTriggered)
      {
        return activeReconcileTask;
      }

      autoReconcileTriggered = true;
      missingPackIds = FindMissingSelectedFeaturePacks(persisted, packLookup);
      if (missingPackIds.Count == 0)
      {
        return null;
      }

      activeReconcileTask = Task.Run(() => RunAutoReconcileAsync(cancellationToken), CancellationToken.None);
      return activeReconcileTask;
    }
  }

  private async Task RunAutoReconcileAsync(CancellationToken cancellationToken)
  {
    try
    {
      await packMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
      try
      {
        var persisted = ReadState();
        if (!persisted.Completed || !string.Equals(persisted.Mode, "local", StringComparison.OrdinalIgnoreCase))
        {
          return;
        }

        var listing = await packManager.ListPacksAsync(cancellationToken).ConfigureAwait(false);
        if (!listing.Reachable)
        {
          return;
        }

        var packLookup = listing.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
        var packIds = FindMissingSelectedFeaturePacks(persisted, packLookup);
        if (packIds.Count == 0)
        {
          return;
        }

        var anyStarted = false;
        var anyFaceAgeInstalled = false;
        foreach (var packId in packIds)
        {
          if (cancellationToken.IsCancellationRequested)
          {
            break;
          }

          try
          {
            var outcome = await InstallPackTrackedAsync(packId, cancellationToken).ConfigureAwait(false);
            if (outcome.Ok && outcome.State is "installing" or "installed")
            {
              anyStarted = true;
              if (string.Equals(outcome.State, "installed", StringComparison.OrdinalIgnoreCase)
                  && ContainsFaceAgePack([packId]))
              {
                anyFaceAgeInstalled = true;
              }
            }
          }
          catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
          {
            break;
          }
          catch (Exception ex)
          {
            Console.Error.WriteLine($"Auto-reconcile pack '{packId}' failed: {ex.Message}");
          }
        }

        if (anyStarted)
        {
          setupStatus.Forget();
          if (ContainsFaceAgePack(packIds))
          {
            if (anyFaceAgeInstalled)
            {
              NotifyFaceAgeModelChanged();
            }

            var updatedListing = await packManager.ListPacksAsync(cancellationToken).ConfigureAwait(false);
            if (updatedListing.Reachable)
            {
              var updatedLookup = updatedListing.Packs.ToDictionary(pack => pack.Id, StringComparer.Ordinal);
              ObserveFaceAgePackTransition(updatedLookup);
              ObserveSensitivityPackTransition(updatedLookup);
            }
          }
        }
      }
      finally
      {
        packMutationGate.Release();
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"Auto-reconcile selected feature packs failed: {ex.Message}");
    }
  }

  internal static IReadOnlyList<string> FindMissingSelectedFeaturePacks(
      SetupPersistedState persisted,
      IReadOnlyDictionary<string, ManagedPackInfo> packLookup)
  {
    if (!persisted.Completed || !string.Equals(persisted.Mode, "local", StringComparison.OrdinalIgnoreCase))
    {
      return Array.Empty<string>();
    }

    var missing = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);

    void CollectIfPartial(IReadOnlyList<string> packIds)
    {
      var installedCount = 0;
      var candidates = new List<string>();
      foreach (var packId in packIds)
      {
        var state = packLookup.TryGetValue(packId, out var live) ? live.State : "not-installed";
        if (string.Equals(state, "installed", StringComparison.OrdinalIgnoreCase))
        {
          installedCount++;
        }
        else if (string.Equals(state, "not-installed", StringComparison.OrdinalIgnoreCase))
        {
          candidates.Add(packId);
        }
      }

      if (installedCount > 0 && installedCount < packIds.Count)
      {
        foreach (var id in candidates)
        {
          if (seen.Add(id))
          {
            missing.Add(id);
          }
        }
      }
    }

    var selectedOptional = persisted.SelectedOptionalPacks is { Count: > 0 }
        ? new HashSet<string>(persisted.SelectedOptionalPacks, StringComparer.Ordinal)
        : null;

    foreach (var featureId in persisted.SelectedFeatures)
    {
      var spec = SetupFeatureCatalog.FindFeature(featureId);
      if (spec is null)
      {
        continue;
      }

      var featurePackIds = spec.Packs.Select(pack => pack.Id).ToList();
      if (selectedOptional is not null && spec.EffectiveOptionalPacks.Count > 0)
      {
        foreach (var opt in spec.EffectiveOptionalPacks)
        {
          if (selectedOptional.Contains(opt.Id))
          {
            featurePackIds.Add(opt.Id);
          }
        }
      }

      CollectIfPartial(featurePackIds);

      if (featureId == SetupFeatureCatalog.OfflineMaps && persisted.SelectedRegions is { Count: > 0 })
      {
        foreach (var regionId in persisted.SelectedRegions)
        {
          if (SetupFeatureCatalog.FindRegion(regionId) is { } region)
          {
            CollectIfPartial(region.Packs.Select(pack => pack.Id).ToArray());
          }
        }
      }
    }

    return missing;
  }

  private sealed record ActivePackSummary(
      string Id,
      string Label,
      string Phase,
      long BytesDone,
      long BytesTotal,
      int Percent);

  private sealed record FailedPackSummary(
      string Id,
      string Label,
      string Error);

  private object BuildDownloadSummary(
      SetupPersistedState persisted,
      ManagedPackListing listing,
      IReadOnlyDictionary<string, ManagedPackInfo> packLookup)
  {
    var coreInstalled = 0;
    var coreInstalling = 0;
    var coreFailed = 0;
    foreach (var packSpec in CoreBasePacks)
    {
      packLookup.TryGetValue(packSpec.Id, out var live);
      var state = live?.State ?? "not-installed";
      if (state == "installed")
      {
        coreInstalled++;
      }
      else if (state == "installing")
      {
        coreInstalling++;
      }
      else if (state is "failed" or "error" or "broken" or "refused")
      {
        coreFailed++;
      }
    }

    var coreState = coreInstalled == CoreBasePacks.Count && CoreBasePacks.Count > 0 ? "ready"
        : coreInstalling > 0 ? "downloading"
        : coreFailed > 0 ? "failed"
        : "not-installed";

    var trackedIds = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    if (persisted.Completed)
    {
      foreach (var id in ResolvePackIds(persisted.SelectedFeatures, persisted.SelectedRegions, persisted.SelectedOptionalPacks))
      {
        if (seen.Add(id)) trackedIds.Add(id);
      }
    }

    foreach (var pack in listing.Packs)
    {
      if (pack.State is "installing" or "failed" or "error" && seen.Add(pack.Id))
      {
        trackedIds.Add(pack.Id);
      }
    }

    var packsTotal = 0;
    var packsDone = 0;
    var packsInstalling = 0;
    var packsFailed = 0;
    long bytesDone = 0;
    long bytesTotal = 0;
    var activePacks = new List<ActivePackSummary>();
    var activeLivePairs = new List<(ActivePackSummary Summary, ManagedPackInfo Live)>();
    var failedPacks = new List<FailedPackSummary>();

    foreach (var id in trackedIds)
    {
      packLookup.TryGetValue(id, out var live);
      CatalogById.TryGetValue(id, out var spec);
      var label = spec?.Label ?? id;
      var packTotal = EffectivePackTotalBytes(live, spec?.EstimateBytes ?? 0);
      var state = live?.State ?? "not-installed";
      var packDone = EffectivePackBytesDone(state, live, packTotal);

      packsTotal++;
      bytesTotal += packTotal;
      bytesDone += packDone;

      if (state == "installed")
      {
        packsDone++;
      }
      else if (state == "installing")
      {
        packsInstalling++;
        var phase = !string.IsNullOrWhiteSpace(live?.Phase) ? live.Phase : "downloading";
        var packPct = packTotal > 0
            ? (int)Math.Clamp(Math.Round((double)packDone / packTotal * 100.0), 0, 100)
            : 0;
        var summary = new ActivePackSummary(id, label, phase, packDone, packTotal, packPct);
        activePacks.Add(summary);
        if (live is not null)
        {
          activeLivePairs.Add((summary, live));
        }
      }
      else if (state is "failed" or "error")
      {
        packsFailed++;
        var error = !string.IsNullOrWhiteSpace(live?.Problem) ? live.Problem : "Download failed.";
        failedPacks.Add(new FailedPackSummary(id, label, error));
      }
    }

    var overallState = packsInstalling > 0 ? "downloading"
        : packsFailed > 0 ? "failed"
        : "idle";
    var percent = bytesTotal > 0
        ? (int)Math.Clamp(Math.Round((double)bytesDone / bytesTotal * 100.0), 0, 100)
        : (packsTotal > 0 && packsDone == packsTotal ? 100 : 0);

    var (bytesPerSecond, etaSeconds) = ComputeTransferMetrics(trackedIds, bytesDone, bytesTotal, activePacks, activeLivePairs);

    return new
    {
      node = new
      {
        reachable = listing.Reachable,
        state = listing.NodeState,
        problem = listing.Problem,
      },
      state = overallState,
      coreState,
      packsTotal,
      packsDone,
      packsInstalling,
      packsFailed,
      bytesDone,
      bytesTotal,
      percent,
      bytesPerSecond,
      etaSeconds,
      activePacks = activePacks.Select(pack => new
      {
        id = pack.Id,
        label = pack.Label,
        phase = pack.Phase,
        bytesDone = pack.BytesDone,
        bytesTotal = pack.BytesTotal,
        percent = pack.Percent,
      }).ToArray(),
      failedPacks = failedPacks.Select(pack => new
      {
        id = pack.Id,
        label = pack.Label,
        error = pack.Error,
      }).ToArray(),
    };
  }

  private static bool IsFinishingPhase(string? phase) =>
      string.Equals(phase, "verifying", StringComparison.OrdinalIgnoreCase)
      || string.Equals(phase, "activating", StringComparison.OrdinalIgnoreCase);

  private (long? BytesPerSecond, int? EtaSeconds) ComputeTransferMetrics(
      IReadOnlyList<string> trackedIds,
      long bytesDone,
      long bytesTotal,
      IReadOnlyList<ActivePackSummary> activePacks,
      IReadOnlyList<(ActivePackSummary Summary, ManagedPackInfo Live)> activeLivePairs)
  {
    const long WindowMs = 12_000;
    const double MinElapsedSeconds = 2.0;

    lock (rateGate)
    {
      if (activePacks.Count == 0)
      {
        rateSamples.Clear();
        lastRateTrackedKey = null;
        lastRateBytesDone = 0;
        lastRateSampleMs = long.MinValue;
        return (null, null);
      }

      var now = utcNow();
      var nowMs = now.ToUnixTimeMilliseconds();
      var trackedKey = string.Join(",", trackedIds);
      if (!string.Equals(lastRateTrackedKey, trackedKey, StringComparison.Ordinal) || bytesDone < lastRateBytesDone)
      {
        rateSamples.Clear();
        lastRateSampleMs = long.MinValue;
      }

      lastRateTrackedKey = trackedKey;
      lastRateBytesDone = bytesDone;

      while (rateSamples.Count > 1 && nowMs - rateSamples.Peek().TimestampMs > WindowMs)
      {
        rateSamples.Dequeue();
      }

      if (rateSamples.Count == 0 || nowMs > lastRateSampleMs)
      {
        rateSamples.Enqueue((nowMs, bytesDone));
        lastRateSampleMs = nowMs;
      }

      var allFinishing = activePacks.All(pack => IsFinishingPhase(pack.Phase));
      if (allFinishing)
      {
        return (null, null);
      }

      long? bytesPerSecond = null;
      var oldest = rateSamples.Peek();
      var windowSeconds = (nowMs - oldest.TimestampMs) / 1000.0;
      var windowDelta = bytesDone - oldest.BytesDone;
      if (windowSeconds >= MinElapsedSeconds && windowDelta > 0)
      {
        bytesPerSecond = (long)Math.Round(windowDelta / windowSeconds);
      }
      else
      {
        double fallbackRate = 0;
        foreach (var (summary, live) in activeLivePairs)
        {
          if (IsFinishingPhase(summary.Phase) || live.StartedAt is not { } startedAt)
          {
            continue;
          }

          var elapsedSeconds = (now - startedAt).TotalSeconds;
          var progressed = Math.Max(0, summary.BytesDone - Math.Max(0, live.ResumedAt));
          if (elapsedSeconds >= MinElapsedSeconds && progressed > 0)
          {
            fallbackRate += progressed / elapsedSeconds;
          }
        }

        if (fallbackRate > 0)
        {
          bytesPerSecond = (long)Math.Round(fallbackRate);
        }
      }

      if (bytesPerSecond is not > 0)
      {
        return (null, null);
      }

      var remainingBytes = Math.Max(0, bytesTotal - bytesDone);
      if (remainingBytes == 0)
      {
        return (bytesPerSecond, null);
      }

      var etaSeconds = (int)Math.Clamp(Math.Ceiling((double)remainingBytes / bytesPerSecond.Value), 1, 86400 * 7);
      return (bytesPerSecond, etaSeconds);
    }
  }

  public async Task<object> UpdateLocationAsync(string key, string? path, CancellationToken cancellationToken)
  {
    var normalizedKey = string.Equals(key, "packs", StringComparison.Ordinal) ? "packs" : "data";
    string? normalized = null;
    if (path is not null)
    {
      if (!LocationCheckService.TryValidateCandidatePath(path, out var validated, out var error))
      {
        throw new ArgumentException(error);
      }

      normalized = validated;
    }

    var moveState = "saved";
    if (normalizedKey == "packs")
    {
      var target = normalized ?? libraryHome.Folders.Paths.Packs;
      var moveOutcome = await packManager.MovePackLocationAsync(target, cancellationToken).ConfigureAwait(false);
      if (!moveOutcome.Ok)
      {
        throw new InvalidOperationException(moveOutcome.Error ?? "Model storage folder could not be moved.");
      }

      moveState = moveOutcome.State;
    }

    MutateState(current => normalizedKey == "data"
        ? current with { CustomLibraryPath = normalized }
        : current with { CustomModelStoragePath = normalized });

    var effectivePath = normalized ?? (normalizedKey == "data" ? libraryHome.Folders.Data : libraryHome.Folders.Paths.Packs);
    var check = LocationCheckService.Evaluate(normalizedKey, effectivePath);
    return new
    {
      key = normalizedKey,
      path = effectivePath,
      isCustom = normalized is not null,
      moveState,
      warning = check.HasWarning ? check : null,
    };
  }

  public async Task<object> CompleteSetupAsync(CompleteSetupRequest request, CancellationToken cancellationToken)
  {
    var mode = string.Equals(request.Mode, "remote", StringComparison.OrdinalIgnoreCase) ? "remote" : "local";
    var preset = request.Preset is "minimal" or "recommended" or "full" or "custom" ? request.Preset : "recommended";
    var selectedFeatures = (request.Features ?? Array.Empty<string>())
        .Where(id => SetupFeatureCatalog.FindFeature(id) is not null)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    string[] selectedRegions;
    if (request.Regions is not null)
    {
      selectedRegions = request.Regions
          .Where(id => SetupFeatureCatalog.FindRegion(id) is not null)
          .Distinct(StringComparer.Ordinal)
          .ToArray();
    }
    else if (selectedFeatures.Contains(SetupFeatureCatalog.OfflineMaps, StringComparer.Ordinal))
    {
      var userCountryCode = resolveUserCountry(null);
      selectedRegions = SetupFeatureCatalog.MapRegions
          .Where(region => preset == "full"
              ? region.IncludedInFull
              : preset == "recommended" && region.IsIncludedInRecommendedFor(userCountryCode))
          .Select(region => region.Id)
          .ToArray();
    }
    else
    {
      selectedRegions = Array.Empty<string>();
    }

    string[] selectedOptionalPacks;
    if (preset == "minimal")
    {
      selectedFeatures = Array.Empty<string>();
      selectedRegions = Array.Empty<string>();
      selectedOptionalPacks = Array.Empty<string>();
    }
    else if (request.OptionalPacks is not null)
    {
      var allowedBySelectedFeatures = selectedFeatures
          .Select(SetupFeatureCatalog.FindFeature)
          .Where(spec => spec is not null)
          .SelectMany(spec => spec!.EffectiveOptionalPacks.Select(opt => opt.Id))
          .ToHashSet(StringComparer.Ordinal);
      selectedOptionalPacks = request.OptionalPacks
          .Where(id => allowedBySelectedFeatures.Contains(id))
          .Distinct(StringComparer.Ordinal)
          .ToArray();
    }
    else
    {
      selectedOptionalPacks = selectedFeatures
          .Select(SetupFeatureCatalog.FindFeature)
          .Where(spec => spec is not null)
          .SelectMany(spec => spec!.EffectiveOptionalPacks)
          .Where(opt => preset == "full" ? opt.IncludedInFull : opt.IncludedInRecommended)
          .Select(opt => opt.Id)
          .Distinct(StringComparer.Ordinal)
          .ToArray();
    }

    PackBatchInstallReport batch;
    await packMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      MutateState(current => current with
      {
        Completed = true,
        Mode = mode,
        Preset = preset,
        SelectedFeatures = selectedFeatures,
        SelectedRegions = selectedRegions,
        SelectedOptionalPacks = selectedOptionalPacks,
        CompletedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
      });

      if (mode == "local" && selectedFeatures.Length > 0)
      {
        var packIds = ResolvePackIds(selectedFeatures, selectedRegions, selectedOptionalPacks);
        batch = await StartPackBatchAsync(packIds, cancellationToken).ConfigureAwait(false);
        setupStatus.Forget();
        if (ContainsFaceAgePack(packIds) && batch.StartedPacks.Count > 0)
        {
          Interlocked.CompareExchange(ref lastObservedFaceAgeTier, "fallback", null);
          NotifyFaceAgeModelChanged();
        }
      }
      else
      {
        batch = PackBatchInstallReport.None;
      }
    }
    finally
    {
      packMutationGate.Release();
    }

    return new
    {
      completed = true,
      mode,
      preset,
      selectedFeatures,
      selectedRegions,
      selectedOptionalPacks,
      status = batch.Status,
      startedPacks = batch.StartedPacks,
      failedPacks = batch.FailedPacks,
      warning = batch.Warning,
      downloadError = batch.Warning ?? batch.FailureMessage,
    };
  }

  public async Task<(int StatusCode, object Body)> InstallFeatureAsync(
      string featureId,
      IReadOnlyList<string>? regions,
      CancellationToken cancellationToken,
      IReadOnlyList<string>? optionalPacks = null)
  {
    var spec = SetupFeatureCatalog.FindFeature(featureId);
    if (spec is null)
    {
      return (StatusCodes.Status404NotFound, new { error = new { code = "unknown_feature", message = $"Unknown feature '{featureId}'." } });
    }

    var packIds = optionalPacks is { Count: > 0 }
        ? ResolveOptionalFeaturePackIds(spec, optionalPacks)
        : ResolvePackIds([featureId], regions ?? Array.Empty<string>());
    PackBatchInstallReport batch;
    await packMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      batch = await StartPackBatchAsync(packIds, cancellationToken).ConfigureAwait(false);
      if (optionalPacks is { Count: > 0 } && batch.StartedPacks.Count > 0)
      {
        UpdateSelectedOptionalPacks(add: batch.StartedPacks, remove: Array.Empty<string>());
      }

      setupStatus.Forget();
      if (ContainsFaceAgePack(packIds) && batch.StartedPacks.Count > 0)
      {
        NotifyFaceAgeModelChanged();
      }
    }
    finally
    {
      packMutationGate.Release();
    }

    var onboarding = await GetOnboardingAsync(cancellationToken).ConfigureAwait(false);
    if (batch.Status == "partial")
    {
      return (
          StatusCodes.Status207MultiStatus,
          new
          {
            ok = false,
            status = batch.Status,
            featureId,
            startedPacks = batch.StartedPacks,
            failedPacks = batch.FailedPacks,
            warning = batch.Warning,
            error = new { code = "partial_pack_install", message = batch.Warning },
            results = batch.Results,
            onboarding,
          });
    }

    if (batch.Status == "failed")
    {
      var message = batch.FailureMessage ?? "Pack install could not start.";
      return (
          StatusCodes.Status503ServiceUnavailable,
          new
          {
            ok = false,
            status = batch.Status,
            featureId,
            startedPacks = batch.StartedPacks,
            failedPacks = batch.FailedPacks,
            warning = (string?)null,
            error = new { code = "pack_install_failed", message },
            results = batch.Results,
            onboarding,
          });
    }

    return (
        StatusCodes.Status200OK,
        new
        {
          ok = true,
          status = batch.Status,
          featureId,
          startedPacks = batch.StartedPacks,
          failedPacks = batch.FailedPacks,
          warning = (string?)null,
          results = batch.Results,
          onboarding,
        });
  }

  public async Task<(int StatusCode, object Body)> CancelFeatureAsync(
      string featureId,
      IReadOnlyList<string>? regions,
      CancellationToken cancellationToken,
      IReadOnlyList<string>? optionalPacks = null)
  {
    var spec = SetupFeatureCatalog.FindFeature(featureId);
    if (spec is null)
    {
      return (StatusCodes.Status404NotFound, new { error = new { code = "unknown_feature", message = $"Unknown feature '{featureId}'." } });
    }

    var packIds = optionalPacks is { Count: > 0 }
        ? ResolveOptionalFeaturePackIds(spec, optionalPacks)
        : ResolveAllFeaturePackIds(spec, regions);
    var results = new List<object>();
    var anyFailed = false;
    string? firstError = null;
    CancelInFlightInstalls(packIds);
    await packMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      var cancelledOptionalPacks = new List<string>();
      foreach (var packId in packIds)
      {
        cancellationToken.ThrowIfCancellationRequested();
        PackActionOutcome outcome;
        try
        {
          outcome = await packManager.CancelInstallAsync(packId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          outcome = new PackActionOutcome(false, "error", ex.Message);
        }

        results.Add(new { id = packId, ok = outcome.Ok, state = outcome.State, error = outcome.Error });
        if (outcome.Ok)
        {
          cancelledOptionalPacks.Add(packId);
        }
        else
        {
          anyFailed = true;
          firstError ??= outcome.Error ?? "Download could not be cancelled.";
        }
      }

      if (cancelledOptionalPacks.Count > 0)
      {
        UpdateSelectedOptionalPacks(add: Array.Empty<string>(), remove: cancelledOptionalPacks);
      }

      setupStatus.Forget();
    }
    finally
    {
      packMutationGate.Release();
    }
    var onboarding = await GetOnboardingAsync(cancellationToken).ConfigureAwait(false);
    if (anyFailed)
    {
      var message = firstError ?? "Download could not be cancelled.";
      return (StatusCodes.Status503ServiceUnavailable, new { ok = false, featureId, error = new { code = "pack_cancel_failed", message }, results, onboarding });
    }

    return (StatusCodes.Status200OK, new { ok = true, featureId, results, onboarding });
  }

  public async Task<(int StatusCode, object Body)> RemoveFeatureAsync(
      string featureId,
      IReadOnlyList<string>? regions,
      CancellationToken cancellationToken,
      IReadOnlyList<string>? optionalPacks = null)
  {
    var spec = SetupFeatureCatalog.FindFeature(featureId);
    if (spec is null)
    {
      return (StatusCodes.Status404NotFound, new { error = new { code = "unknown_feature", message = $"Unknown feature '{featureId}'." } });
    }

    var packIds = optionalPacks is { Count: > 0 }
        ? ResolveOptionalFeaturePackIds(spec, optionalPacks)
        : ResolveAllFeaturePackIds(spec, regions);
    var results = new List<object>();
    var anyFailed = false;
    string? firstError = null;
    CancelInFlightInstalls(packIds);
    await packMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      var removedPacks = new List<string>();
      foreach (var packId in packIds)
      {
        cancellationToken.ThrowIfCancellationRequested();
        PackActionOutcome outcome;
        try
        {
          outcome = await packManager.RemovePackAsync(packId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          outcome = new PackActionOutcome(false, "error", ex.Message);
        }

        results.Add(new { id = packId, ok = outcome.Ok, state = outcome.State, error = outcome.Error });
        if (outcome.Ok)
        {
          removedPacks.Add(packId);
        }
        else
        {
          anyFailed = true;
          firstError ??= outcome.Error ?? "Pack could not be removed.";
        }
      }

      if (removedPacks.Count > 0)
      {
        UpdateSelectedOptionalPacks(add: Array.Empty<string>(), remove: removedPacks);
      }

      setupStatus.Forget();
      if (ContainsFaceAgePack(packIds))
      {
        NotifyFaceAgeModelChanged();
      }
    }
    finally
    {
      packMutationGate.Release();
    }

    var onboarding = await GetOnboardingAsync(cancellationToken).ConfigureAwait(false);
    if (anyFailed)
    {
      var message = firstError ?? "Pack could not be removed.";
      return (StatusCodes.Status503ServiceUnavailable, new { ok = false, featureId, error = new { code = "pack_remove_failed", message }, results, onboarding });
    }

    return (StatusCodes.Status200OK, new { ok = true, featureId, preservedCatalogData = true, results, onboarding });
  }

  private void UpdateSelectedOptionalPacks(IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove)
  {
    lock (stateGate)
    {
      var current = ReadState();
      if (!current.Completed || !string.Equals(current.Mode, "local", StringComparison.OrdinalIgnoreCase))
      {
        return;
      }

      var updated = new List<string>(current.SelectedOptionalPacks ?? Array.Empty<string>());
      var changed = false;

      if (remove.Count > 0)
      {
        foreach (var id in remove)
        {
          if (!KnownOptionalPackIds.Contains(id))
          {
            continue;
          }

          if (updated.RemoveAll(existing => string.Equals(existing, id, StringComparison.Ordinal)) > 0)
          {
            changed = true;
          }
        }
      }

      foreach (var id in add)
      {
        if (!KnownOptionalPackIds.Contains(id))
        {
          continue;
        }

        if (!updated.Contains(id, StringComparer.Ordinal))
        {
          updated.Add(id);
          changed = true;
        }
      }

      if (changed)
      {
        WriteState(current with { SelectedOptionalPacks = updated.ToArray() });
      }
    }
  }

  private sealed record FailedPackInstall(string Id, string State, string? Error);

  private sealed record PackInstallAttempt(string Id, bool Ok, string State, string? Error);

  private sealed record PackBatchInstallReport(
      string Status,
      IReadOnlyList<string> StartedPacks,
      IReadOnlyList<FailedPackInstall> FailedPacks,
      IReadOnlyList<PackInstallAttempt> Results,
      string? Warning,
      string? FailureMessage)
  {
    public static readonly PackBatchInstallReport None = new(
        "none",
        Array.Empty<string>(),
        Array.Empty<FailedPackInstall>(),
        Array.Empty<PackInstallAttempt>(),
        null,
        null);
  }

  private async Task<PackBatchInstallReport> StartPackBatchAsync(IReadOnlyList<string> packIds, CancellationToken cancellationToken)
  {
    if (packIds.Count == 0)
    {
      return PackBatchInstallReport.None;
    }

    var startedPacks = new List<string>(packIds.Count);
    var failedPacks = new List<FailedPackInstall>();
    var results = new List<PackInstallAttempt>(packIds.Count);

    foreach (var packId in packIds)
    {
      cancellationToken.ThrowIfCancellationRequested();
      PackActionOutcome outcome;
      try
      {
        outcome = await InstallPackTrackedAsync(packId, cancellationToken).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        outcome = new PackActionOutcome(false, "error", ex.Message);
      }

      var started = outcome.Ok && outcome.State is "installing" or "installed";
      var failureReason = started
          ? null
          : outcome.Error ?? $"Minnex Node did not start '{packId}' (state: {outcome.State}).";

      results.Add(new PackInstallAttempt(packId, started, outcome.State, failureReason));
      if (started)
      {
        startedPacks.Add(packId);
      }
      else
      {
        failedPacks.Add(new FailedPackInstall(packId, outcome.State, failureReason));
      }
    }

    if (failedPacks.Count == 0)
    {
      return new PackBatchInstallReport("started", startedPacks, failedPacks, results, null, null);
    }

    var failedIds = string.Join(", ", failedPacks.Select(pack => pack.Id));
    var firstReason = SanitizePackReason(failedPacks[0]);

    if (startedPacks.Count > 0)
    {
      var warning = $"Started {startedPacks.Count} of {packIds.Count} pack downloads; could not start {failedIds} ({firstReason}).";
      return new PackBatchInstallReport("partial", startedPacks, failedPacks, results, warning, null);
    }

    var failureMessage = $"Could not start pack downloads for {failedIds} ({firstReason}).";
    return new PackBatchInstallReport("failed", startedPacks, failedPacks, results, null, failureMessage);
  }

  private static string SanitizePackReason(FailedPackInstall failed)
  {
    var raw = string.IsNullOrWhiteSpace(failed.Error) ? failed.State : failed.Error.Trim();
    return raw.TrimEnd('.');
  }

  private static IReadOnlyList<string> ResolvePackIds(
      IReadOnlyList<string> featureIds,
      IReadOnlyList<string> regionIds,
      IReadOnlyList<string>? optionalPackIds = null)
  {
    var ids = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var wantedOptional = optionalPackIds is { Count: > 0 }
        ? new HashSet<string>(optionalPackIds, StringComparer.Ordinal)
        : null;
    foreach (var featureId in featureIds)
    {
      var spec = SetupFeatureCatalog.FindFeature(featureId);
      if (spec is null) continue;
      foreach (var pack in spec.Packs)
      {
        if (seen.Add(pack.Id)) ids.Add(pack.Id);
      }

      if (wantedOptional is not null)
      {
        foreach (var opt in spec.EffectiveOptionalPacks)
        {
          if (wantedOptional.Contains(opt.Id) && seen.Add(opt.Id))
          {
            ids.Add(opt.Id);
          }
        }
      }

      if (featureId == SetupFeatureCatalog.OfflineMaps)
      {
        foreach (var regionId in regionIds)
        {
          var region = SetupFeatureCatalog.FindRegion(regionId);
          if (region is null) continue;
          foreach (var pack in region.Packs)
          {
            if (seen.Add(pack.Id)) ids.Add(pack.Id);
          }
        }
      }
    }

    return ids;
  }

  private static IReadOnlyList<string> ResolveAllFeaturePackIds(SetupFeatureCatalog.FeatureSpec spec, IReadOnlyList<string>? regions)
  {
    if (spec.Id == SetupFeatureCatalog.OfflineMaps && regions is { Count: > 0 })
    {
      var regionOnly = new List<string>();
      foreach (var regionId in regions)
      {
        if (SetupFeatureCatalog.FindRegion(regionId) is { } region)
        {
          regionOnly.AddRange(region.Packs.Select(pack => pack.Id));
        }
      }

      if (regionOnly.Count > 0)
      {
        return regionOnly.Distinct(StringComparer.Ordinal).ToArray();
      }
    }

    var all = spec.Packs.Select(pack => pack.Id).ToList();
    foreach (var optional in spec.EffectiveOptionalPacks)
    {
      all.Add(optional.Id);
    }

    foreach (var region in spec.Regions)
    {
      all.AddRange(region.Packs.Select(pack => pack.Id));
    }

    return all.Distinct(StringComparer.Ordinal).ToArray();
  }

  private static IReadOnlyList<string> ResolveOptionalFeaturePackIds(SetupFeatureCatalog.FeatureSpec spec, IReadOnlyList<string> requested)
  {
    var allowed = new HashSet<string>(spec.EffectiveOptionalPacks.Select(pack => pack.Id), StringComparer.Ordinal);
    return requested.Where(id => allowed.Contains(id)).Distinct(StringComparer.Ordinal).ToArray();
  }

  private static bool ContainsFaceAgePack(IReadOnlyList<string> packIds) =>
      packIds.Any(id => string.Equals(id, ModelCatalog.FaceAgeVisionId, StringComparison.Ordinal)
          || string.Equals(id, ModelCatalog.FaceAgeHeadId, StringComparison.Ordinal));

  internal sealed record FeaturePayload(
      string Id,
      string Name,
      string Description,
      bool Recommended,
      bool Full,
      string State,
      long SizeBytes,
      long BytesDone,
      long BytesTotal,
      int Percent,
      bool FromNodeCatalog,
      string? Error,
      IReadOnlyList<object> Packs,
      IReadOnlyList<object> Regions,
      long RemainingBytes = 0,
      int InstalledPackCount = 0,
      int TotalPackCount = 0,
      IReadOnlyList<object>? OptionalPacks = null);

  internal static long EffectivePackTotalBytes(ManagedPackInfo? live, long fallbackEstimateBytes)
  {
    if (live is null)
    {
      return Math.Max(0, fallbackEstimateBytes);
    }

    if (string.Equals(live.State, "installing", StringComparison.OrdinalIgnoreCase) && live.BytesTotal > 0)
    {
      return Math.Max(live.BytesTotal, Math.Max(0, live.BytesDone));
    }

    if (live.BytesTotal > 0)
    {
      return live.BytesTotal;
    }

    if (live.CatalogBytes > 0)
    {
      return live.CatalogBytes;
    }

    return Math.Max(0, fallbackEstimateBytes);
  }

  internal static long EffectivePackBytesDone(string state, ManagedPackInfo? live, long packTotal)
  {
    if (string.Equals(state, "installed", StringComparison.OrdinalIgnoreCase))
    {
      return packTotal;
    }

    if (state is "installing" or "failed" or "error")
    {
      return Math.Min(packTotal, Math.Max(0, live?.BytesDone ?? 0));
    }

    return 0;
  }

  internal static FeaturePayload BuildFeaturePayload(
      SetupFeatureCatalog.FeatureSpec spec,
      IReadOnlyDictionary<string, ManagedPackInfo> packLookup,
      bool nodeReachable,
      IReadOnlyCollection<string>? selectedRegions = null,
      Func<string, bool>? isPackRereading = null,
      string? userCountryCode = null)
  {
    var packRows = new List<object>();
    long sizeBytes = 0;
    long missingBytes = 0;
    long bytesDone = 0;
    long bytesTotal = 0;
    var installedCount = 0;
    var installingCount = 0;
    var brokenCount = 0;
    var failedCount = 0;
    string? firstError = null;
    var fromNode = false;
    var accountedPackIds = new HashSet<string>(StringComparer.Ordinal);

    foreach (var packSpec in spec.Packs)
    {
      accountedPackIds.Add(packSpec.Id);
      packLookup.TryGetValue(packSpec.Id, out var live);
      var packSize = EffectivePackTotalBytes(live, packSpec.EstimateBytes);
      if (live is { CatalogBytes: > 0 } or { BytesTotal: > 0 })
      {
        fromNode = true;
      }

      var state = live?.State ?? "not-installed";
      var packDone = EffectivePackBytesDone(state, live, packSize);
      if (state == "installed")
      {
        installedCount++;
        bytesDone += packDone;
      }
      else
      {
        missingBytes += packSize;
        if (state == "installing")
        {
          installingCount++;
          bytesDone += packDone;
        }
        else if (state is "failed" or "error")
        {
          failedCount++;
          bytesDone += packDone;
          firstError ??= string.IsNullOrWhiteSpace(live?.Problem)
              ? $"Could not download {packSpec.Label}."
              : live.Problem;
        }
        else if (state is "broken" or "refused")
        {
          brokenCount++;
          firstError ??= string.IsNullOrWhiteSpace(live?.Problem)
              ? $"{packSpec.Label} needs repair."
              : live.Problem;
        }
      }

      sizeBytes += packSize;
      bytesTotal += packSize;
      packRows.Add(new
      {
        id = packSpec.Id,
        label = packSpec.Label,
        state,
        sizeBytes = packSize,
        bytesDone = packDone,
        bytesTotal = packSize,
        licenseSpdx = live?.LicenseSpdx ?? packSpec.LicenseSpdx,
        licenseSummary = packSpec.LicenseSummary,
        error = live?.Problem,
      });
    }

    var selectedRegionSet = selectedRegions is { Count: > 0 }
        ? new HashSet<string>(selectedRegions, StringComparer.Ordinal)
        : null;
    var regionRows = new List<object>();
    var anyRegionInstalling = false;
    var anySelectedRegionFailed = false;
    var anySelectedRegionBroken = false;
    string? activeRegionError = null;

    foreach (var region in spec.Regions)
    {
      long regSize = 0;
      long regDone = 0;
      var regInstalled = 0;
      var regInstalling = 0;
      var regBroken = 0;
      var regFailed = 0;
      string? regError = null;
      var regPacks = new List<object>();
      var regionPackStats = new List<(string Id, long PackSize, long PackDone)>();

      foreach (var packSpec in region.Packs)
      {
        packLookup.TryGetValue(packSpec.Id, out var live);
        var packSize = EffectivePackTotalBytes(live, packSpec.EstimateBytes);
        var state = live?.State ?? "not-installed";
        var packDone = EffectivePackBytesDone(state, live, packSize);
        if (state == "installed")
        {
          regInstalled++;
          regDone += packDone;
        }
        else if (state == "installing")
        {
          regInstalling++;
          regDone += packDone;
        }
        else if (state is "failed" or "error")
        {
          regFailed++;
          regDone += packDone;
          regError ??= string.IsNullOrWhiteSpace(live?.Problem)
              ? $"Could not download {packSpec.Label}."
              : live.Problem;
        }
        else if (state is "broken" or "refused")
        {
          regBroken++;
          regError ??= string.IsNullOrWhiteSpace(live?.Problem)
              ? $"{packSpec.Label} needs repair."
              : live.Problem;
        }

        regSize += packSize;
        regionPackStats.Add((packSpec.Id, packSize, packDone));
        regPacks.Add(new
        {
          id = packSpec.Id,
          label = packSpec.Label,
          state,
          sizeBytes = packSize,
          bytesDone = packDone,
          bytesTotal = packSize,
          licenseSpdx = live?.LicenseSpdx ?? packSpec.LicenseSpdx,
          licenseSummary = packSpec.LicenseSummary,
          error = live?.Problem,
        });
      }

      var regState = regFailed > 0 ? "failed"
          : regBroken > 0 ? "broken"
          : regInstalled == region.Packs.Count && region.Packs.Count > 0 ? "installed"
          : regInstalling > 0 ? "installing"
          : "not-installed";
      var regPct = regSize > 0 ? (int)Math.Clamp(Math.Round((double)regDone / regSize * 100.0), 0, 100) : 0;

      var isSelectedRegion = selectedRegionSet is not null && selectedRegionSet.Contains(region.Id);
      if (regInstalling > 0)
      {
        anyRegionInstalling = true;
        foreach (var (packId, packSize, packDone) in regionPackStats)
        {
          if (accountedPackIds.Add(packId))
          {
            bytesTotal += packSize;
            bytesDone += packDone;
          }
        }
      }

      if (isSelectedRegion && regFailed > 0)
      {
        anySelectedRegionFailed = true;
        activeRegionError ??= regError;
        foreach (var (packId, packSize, packDone) in regionPackStats)
        {
          if (accountedPackIds.Add(packId))
          {
            bytesTotal += packSize;
            bytesDone += packDone;
          }
        }
      }
      else if (isSelectedRegion && regBroken > 0)
      {
        anySelectedRegionBroken = true;
        activeRegionError ??= regError;
      }

      regionRows.Add(new
      {
        id = region.Id,
        name = region.Name,
        granularity = region.Granularity,
        kind = region.Kind,
        primary = region.Primary,
        includedInFull = region.IncludedInFull,
        includedInRecommended = region.IsIncludedInRecommendedFor(userCountryCode),
        state = regState,
        sizeBytes = regSize,
        bytesDone = regDone,
        bytesTotal = regSize,
        percent = regPct,
        error = regError,
        packs = regPacks,
      });
    }

    if (firstError is null && activeRegionError is not null)
    {
      firstError = activeRegionError;
    }

    var overallState = failedCount > 0 || anySelectedRegionFailed ? "failed"
        : brokenCount > 0 || anySelectedRegionBroken ? "broken"
        : installingCount > 0 || anyRegionInstalling ? "installing"
        : installedCount == spec.Packs.Count && spec.Packs.Count > 0 ? "installed"
        : !nodeReachable && packLookup.Count == 0 ? "not-installed"
        : "not-installed";
    var percent = bytesTotal > 0 ? (int)Math.Clamp(Math.Round((double)bytesDone / bytesTotal * 100.0), 0, 100) : 0;
    var isPartialNotInstalled = overallState == "not-installed"
        && installedCount > 0
        && installedCount < spec.Packs.Count;
    var displaySizeBytes = isPartialNotInstalled ? missingBytes : sizeBytes;

    var optionalRows = new List<object>();
    foreach (var optSpec in spec.EffectiveOptionalPacks)
    {
      packLookup.TryGetValue(optSpec.Id, out var live);
      var packSize = EffectivePackTotalBytes(live, optSpec.EstimateBytes);
      var state = live?.State ?? "not-installed";
      var packDone = EffectivePackBytesDone(state, live, packSize);
      var optPct = packSize > 0 ? (int)Math.Clamp(Math.Round((double)packDone / packSize * 100.0), 0, 100) : 0;
      var rereading = string.Equals(state, "installed", StringComparison.OrdinalIgnoreCase)
          && (isPackRereading?.Invoke(optSpec.Id) ?? false);
      optionalRows.Add(new
      {
        id = optSpec.Id,
        label = optSpec.Label,
        description = optSpec.Description,
        includedInRecommended = optSpec.IncludedInRecommended,
        includedInFull = optSpec.IncludedInFull,
        state,
        sizeBytes = packSize,
        bytesDone = packDone,
        bytesTotal = packSize,
        percent = optPct,
        licenseSpdx = live?.LicenseSpdx ?? optSpec.LicenseSpdx,
        licenseSummary = optSpec.LicenseSummary,
        error = live?.Problem,
        rereading,
      });
    }

    return new FeaturePayload(
        spec.Id,
        spec.Name,
        spec.Description,
        spec.Recommended,
        spec.Full,
        overallState,
        displaySizeBytes,
        bytesDone,
        bytesTotal,
        percent,
        fromNode,
        firstError,
        packRows,
        regionRows,
        RemainingBytes: missingBytes,
        InstalledPackCount: installedCount,
        TotalPackCount: spec.Packs.Count,
        OptionalPacks: optionalRows);
  }
}

public sealed record CheckLocationRequest(string? Key, string? Path);

public sealed record UpdateLocationRequest(string? Key, string? Path);

public sealed record CompleteSetupRequest(
    string? Mode,
    string? Preset,
    IReadOnlyList<string>? Features,
    IReadOnlyList<string>? Regions,
    IReadOnlyList<string>? OptionalPacks = null);

public sealed record FeatureActionRequest(
    IReadOnlyList<string>? Regions = null,
    IReadOnlyList<string>? OptionalPacks = null);
