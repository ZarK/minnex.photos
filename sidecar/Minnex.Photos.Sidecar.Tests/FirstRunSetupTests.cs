using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Minnex.Node.Client;
using Minnex.Node.Runtime;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Tjalve.Minnex.Storage;

/// <summary>
/// Verifies first-run setup onboarding state with live Minnex.Node pack sizes, canonical Minnex.Node pack catalog
/// alignment, per-pack install failure isolation, cloud-synced/network/removable folder warnings, traversal negative
/// cases, Minimal (0 MB) completion, cancellation propagation, and Settings -&gt; AI &amp; models pack lifecycle transitions.
/// </summary>
internal static class FirstRunSetupTests
{
  public static async Task RunAsync()
  {
    EveryCatalogPackIdMatchesEmbeddedMinnexNodeManifests();
    await FreshProfileDefaultsToRecommendedWithLiveNodeBytesAndZeroDownloadsBeforeConfirmation();
    LocationWarningsDetectCloudClientsNetworkSharesAndRejectTraversalNegativeCases();
    await MinimalCompletionPersistsCompletedStateWithZeroDownloads();
    await SetupStateLivesInTheLibraryFolderAndResetsWithIt();
    await PartialPackInstallFailuresIsolateRejectedAndThrowingPacksWithoutAbortingValidDownloads();
    await HttpEndpointsServeValidCatalogAndIsolatePartialFeatureInstallFailures();
    await CancellationDuringPackBatchPropagatesImmediatelyAndStopsRemainingInstalls();
    await FeatureInstallCancelRemoveUpdatesNodePackStateTruthfullyAndFailsLoudlyWhenNodeOffline();
    await UpdateLocationWarnsOnCloudPathAndClearsWarningOnResetToDefault();
    await NodePackManagerAutoStartsStoppedNodeAndReturnsNotRunningWhenStartFailsAsync();
    await FailedPackStateAggregationSurfacesFailureAndErrorInsteadOfDownloadingAsync();
    PmTilesLiveBytesTotalExceedingCatalogBytesDoesNotClampEarlyAndActiveRegionsReflectInOfflineMaps();
    await OnboardingSingleProbesAndDownloadsEndpointReportsDownloadingFailedAndIdleAsync();
    await AutoReconcilesNewlyAddedPackOnSelectedFeatureOncePerSessionAndReportsPartialRemainingBytesAsync();
    await RecommendedPresetIncludesFaceAgeVisionAndOptionalPackLifecycleTriggersStaleRefreshAsync();
    await DecoupledNorwayPlacesIncludedInRecommendedOnlyForNorwayUsersAndIndependentFromNordicsMapAsync();
    Console.WriteLine("First-run setup tests passed.");
  }

  private static JsonElement ToJson(object value) =>
      JsonDocument.Parse(JsonSerializer.Serialize(value, JsonSerializerOptions.Web)).RootElement;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class FakePackManager : IPackManager
  {
    public bool Reachable { get; set; } = true;
    public bool FailActions { get; set; }
    public string PackStorePath { get; set; }
    public ConcurrentDictionary<string, ManagedPackInfo> Packs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, PackActionOutcome> CustomInstallOutcomes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Exception> ThrowingInstalls { get; } = new(StringComparer.Ordinal);
    public Action<string, int>? OnInstallAttempt { get; set; }
    public Func<string, CancellationToken, Task>? BeforeInstallAsync { get; set; }
    public Func<string, CancellationToken, Task>? BeforeRemoveAsync { get; set; }
    public List<string> InstalledCalls { get; } = new();
    public List<string> CancelledCalls { get; } = new();
    public List<string> RemovedCalls { get; } = new();
    public List<string> MovedPaths { get; } = new();
    public int ListPacksCalls { get; private set; }
    public int GetPackLocationCalls { get; private set; }

    public FakePackManager(string packStorePath)
    {
      PackStorePath = packStorePath;
    }

    public Task<ManagedPackListing> ListPacksAsync(CancellationToken cancellationToken)
    {
      ListPacksCalls++;
      return Task.FromResult(new ManagedPackListing(
          Reachable,
          Reachable ? NodePacks.Running : NodePacks.NotRunning,
          Reachable ? null : "Minnex Node is not running.",
          Reachable ? Packs.Values.ToArray() : Array.Empty<ManagedPackInfo>()));
    }

    public async Task<PackActionOutcome> InstallPackAsync(string packId, CancellationToken cancellationToken)
    {
      InstalledCalls.Add(packId);
      OnInstallAttempt?.Invoke(packId, InstalledCalls.Count);
      if (BeforeInstallAsync is { } hook)
      {
        await hook(packId, cancellationToken).ConfigureAwait(false);
      }

      cancellationToken.ThrowIfCancellationRequested();

      if (ThrowingInstalls.TryGetValue(packId, out var thrown))
      {
        throw thrown;
      }

      if (CustomInstallOutcomes.TryGetValue(packId, out var customOutcome))
      {
        return customOutcome;
      }

      if (FailActions || !Reachable)
      {
        return new PackActionOutcome(false, "unavailable", "Minnex Node is not running.");
      }

      var existing = Packs.TryGetValue(packId, out var current) ? current : null;
      var total = existing?.CatalogBytes > 0 ? existing.CatalogBytes : 120_000_000L;
      Packs[packId] = new ManagedPackInfo(packId, "installing", null, total / 2, total, total, existing?.LicenseSpdx ?? "Apache-2.0", null);
      return new PackActionOutcome(true, "installing");
    }

    public Task<PackActionOutcome> CancelInstallAsync(string packId, CancellationToken cancellationToken)
    {
      CancelledCalls.Add(packId);
      if (FailActions || !Reachable)
      {
        return Task.FromResult(new PackActionOutcome(false, "unavailable", "Minnex Node is not running."));
      }

      if (Packs.TryGetValue(packId, out var current))
      {
        Packs[packId] = current with { State = "not-installed", BytesDone = 0, Folder = null };
      }

      return Task.FromResult(new PackActionOutcome(true, "not-installed"));
    }

    public async Task<PackActionOutcome> RemovePackAsync(string packId, CancellationToken cancellationToken)
    {
      RemovedCalls.Add(packId);
      if (BeforeRemoveAsync is { } hook)
      {
        await hook(packId, cancellationToken).ConfigureAwait(false);
      }

      if (FailActions || !Reachable)
      {
        return new PackActionOutcome(false, "unavailable", "Minnex Node is not running.");
      }

      if (Packs.TryGetValue(packId, out var current))
      {
        Packs[packId] = current with { State = "not-installed", BytesDone = 0, Folder = null };
      }

      return new PackActionOutcome(true, "not-installed");
    }

    public Task<PackStoreLocation?> GetPackLocationAsync(CancellationToken cancellationToken)
    {
      GetPackLocationCalls++;
      return Task.FromResult<PackStoreLocation?>(new PackStoreLocation(PackStorePath, 42_000_000L, null));
    }

    public Task<PackStoreLocation?> GetPackLocationAsync(ManagedPackListing listing, CancellationToken cancellationToken) =>
        GetPackLocationAsync(cancellationToken);

    public Task<PackActionOutcome> MovePackLocationAsync(string targetPath, CancellationToken cancellationToken)
    {
      MovedPaths.Add(targetPath);
      if (FailActions)
      {
        return Task.FromResult(new PackActionOutcome(false, "error", "Minnex Node refused the move."));
      }

      PackStorePath = targetPath;
      return Task.FromResult(new PackActionOutcome(true, "moving"));
    }
  }

  private sealed class Fixture : IDisposable
  {
    public string ScratchRoot { get; } = Path.Combine(Path.GetTempPath(), $"minnex-firstrun-{Guid.NewGuid():N}");
    public FirstRunSetupService Service { get; }
    public FakePackManager Packs { get; }
    public LibraryHome Home { get; }
    public SetupStatus Status { get; }

    public DateTimeOffset Now { get; set; } = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public Fixture(int photoCount = 0, Func<string?, string?>? resolveUserCountry = null)
    {
      var data = Path.Combine(ScratchRoot, "Minnex", "Photos");
      var cache = Path.Combine(ScratchRoot, "Local", "Photos", "Cache");
      var logs = Path.Combine(ScratchRoot, "Local", "Photos", "Logs");
      var state = Path.Combine(ScratchRoot, "Local", "Photos", "State");
      var packs = Path.Combine(ScratchRoot, "Local", "Packs");
      var apps = Path.Combine(ScratchRoot, "Local", "Apps");
      var archive = Path.Combine(ScratchRoot, "Minnex", "Archive");
      Directory.CreateDirectory(data);
      Directory.CreateDirectory(state);
      Directory.CreateDirectory(packs);

      var minnexPaths = new MinnexPaths(data, cache, logs, state, packs, apps, archive);
      var folders = new LibraryFolders(minnexPaths, DataSource.MinnexHome);
      Home = LibraryHome.Start(folders, databasePath: null);
      Packs = new FakePackManager(packs);
      var geodata = new GeodataService(new GeodataOptions(() => new GeodataFolders(), Path.Combine(ScratchRoot, "geodata-index")));
      var models = new ModelRegistry(packs);
      Status = new SetupStatus(
          _ => Task.FromResult(NodePacks.Unreachable(NodePacks.Off)),
          _ => Task.CompletedTask,
          geodata,
          models,
          Path.Combine(data, "minnex.photos.sqlite"),
          () => photoCount);
      Service = new FirstRunSetupService(
          Home,
          Packs,
          () => photoCount,
          Status,
          () => Now,
          resolveUserCountry: resolveUserCountry ?? (acceptLang => CountryGazetteers.ResolveUserCountryCode(null, acceptLang, "en-US", "US")));
    }

    public void Dispose()
    {
      try
      {
        if (Directory.Exists(ScratchRoot))
        {
          Directory.Delete(ScratchRoot, recursive: true);
        }
      }
      catch (IOException)
      {
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
  }

  private static void EveryCatalogPackIdMatchesEmbeddedMinnexNodeManifests()
  {
    var canonicalNodePacks = new HashSet<string>(ModelCatalog.EmbeddedPackIds, StringComparer.Ordinal);
    var expectedSetupPackIds = new[]
    {
      "siglip2-base-patch16-224",
      "image-tag-labels",
      "vit-base-sensitivity-detector",
      "copynce-vits-224",
      "yunet-2023mar",
      "auraface-glintr100",
      "mediapipe-face-landmarker",
      "minnex-face-age-head-v2",
      "yolox-s-2022nov",
      "dinov2-small",
      "minnex-face-age-vision-v2",
      "map-world-z8",
      "map-assets",
      "map-nordics-z15",
      "map-terrain-nordics-z12",
      "places-no-names",
      "places-no-addresses",
      "places-no-trails",
      "places-regions",
      "places-time-zones",
      "pp-ocrv6-small-det",
      "pp-ocrv6-medium-rec",
      "pp-lcnet-x1-0-textline-ori",
      "caloriek",
    };

    Require(!SetupFeatureCatalog.AllPackIds.Contains("map-norway-z15", StringComparer.Ordinal), "Non-existent map-norway-z15 must be removed from SetupFeatureCatalog");
    Require(!SetupFeatureCatalog.AllPackIds.Contains("map-europe-z15", StringComparer.Ordinal), "Non-existent map-europe-z15 must be removed from SetupFeatureCatalog");
    Require(!SetupFeatureCatalog.AllPackIds.Contains("gemma-4-31b-it", StringComparer.Ordinal), "Non-pack model-server id gemma-4-31b-it must not appear in SetupFeatureCatalog");
    Require(SetupFeatureCatalog.FindRegion("europe") is null, "Obsolete europe region entry must be removed from MapRegions");

    foreach (var pack in SetupFeatureCatalog.AllPacks)
    {
      Require(canonicalNodePacks.Contains(pack.Id), $"SetupFeatureCatalog pack '{pack.Id}' is missing from Minnex.Node embedded pack catalog");
      var manifest = ModelCatalog.Embedded(pack.Id);
      Require(pack.EstimateBytes == manifest.TotalBytes && pack.EstimateBytes > 0, $"Pack '{pack.Id}' estimate bytes must match embedded Minnex.Node manifest");
      Require(pack.LicenseSpdx == manifest.License.Spdx, $"Pack '{pack.Id}' SPDX license must match embedded Minnex.Node manifest");
    }

    Require(
        new HashSet<string>(SetupFeatureCatalog.AllPackIds, StringComparer.Ordinal).SetEquals(expectedSetupPackIds),
        $"SetupFeatureCatalog pack set mismatch: [{string.Join(", ", SetupFeatureCatalog.AllPackIds)}]");
  }

  private static async Task FreshProfileDefaultsToRecommendedWithLiveNodeBytesAndZeroDownloadsBeforeConfirmation()
  {
    using var fx = new Fixture(photoCount: 0);
    fx.Packs.Packs["siglip2-base-patch16-224"] = new ManagedPackInfo("siglip2-base-patch16-224", "not-installed", null, 0, 0, 388_000_000L, "Apache-2.0", null);
    fx.Packs.Packs["map-world-z8"] = new ManagedPackInfo("map-world-z8", "not-installed", null, 0, 0, 212_000_000L, "ODbL-1.0", null);

    var json = ToJson(await fx.Service.GetOnboardingAsync(CancellationToken.None));

    Require(!json.GetProperty("completed").GetBoolean(), "Fresh profile must start with completed=false");
    Require(json.GetProperty("preset").GetString() == "recommended", "Fresh profile must default to recommended preset");
    Require(!json.GetProperty("coreModelsInstalled").GetBoolean(), "Fresh profile must report coreModelsInstalled=false");
    Require(fx.Packs.InstalledCalls.Count == 0, "Onboarding read must trigger zero downloads");

    var features = json.GetProperty("features").EnumerateArray().ToArray();
    Require(features.Length == 6, $"Expected 6 features (including optional sensitivity), got {features.Length}");
    Require(!features.Any(f => (f.GetProperty("name").GetString() ?? "").Contains("Video", StringComparison.OrdinalIgnoreCase)), "Must not expose Video & RAW metadata tools toggle");

    var sensitivity = features.Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.Sensitivity);
    Require(!sensitivity.GetProperty("recommended").GetBoolean() && !sensitivity.GetProperty("full").GetBoolean(),
        "Optional sensitivity classifier must not be in Recommended or Full presets.");

    var expectedVisualBytes = 388_000_000L
        + ModelCatalog.Embedded("image-tag-labels").TotalBytes
        + ModelCatalog.Embedded("copynce-vits-224").TotalBytes;
    var visual = features.Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.VisualSearch);
    Require(visual.GetProperty("fromNodeCatalog").GetBoolean(), "Visual search must report fromNodeCatalog=true when Minnex.Node returns pack sizes");
    Require(visual.GetProperty("sizeBytes").GetInt64() == expectedVisualBytes, "Visual search must sum live Minnex.Node byte total plus embedded manifest estimates (without sensitivity detector)");

    var maps = features.Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.OfflineMaps);
    var regions = maps.GetProperty("regions").EnumerateArray().ToArray();
    var norwayPlaces = regions.Single(r => r.GetProperty("id").GetString() == "norway-places");
    var nordics = regions.Single(r => r.GetProperty("id").GetString() == "nordics");
    var nordicsTerrain = regions.Single(r => r.GetProperty("id").GetString() == "nordics-terrain");
    Require(norwayPlaces.GetProperty("kind").GetString() == "places", "norway-places must report kind='places'");
    Require(norwayPlaces.GetProperty("includedInFull").GetBoolean(), "norway-places must be includedInFull");
    Require(!norwayPlaces.GetProperty("includedInRecommended").GetBoolean(), "Non-Norway profile must keep norway-places out of Recommended");
    Require(nordics.GetProperty("kind").GetString() == "map", "nordics must report kind='map'");
    Require(nordics.GetProperty("includedInFull").GetBoolean(), "nordics offline map must be includedInFull");
    Require(!nordics.GetProperty("includedInRecommended").GetBoolean(), "9.18 GB nordics offline map must never be in Recommended");
    Require(nordicsTerrain.GetProperty("kind").GetString() == "map" && !nordicsTerrain.GetProperty("primary").GetBoolean(), "nordics-terrain must be a secondary map region");
  }

  private static void LocationWarningsDetectCloudClientsNetworkSharesAndRejectTraversalNegativeCases()
  {
    using var fx = new Fixture(photoCount: 0);
    foreach (var (path, expectedProvider) in new[]
    {
      ("/home/example/OneDrive/Minnex/Photos", "OneDrive"),
      ("/home/example/Dropbox/Minnex/Photos", "Dropbox"),
      ("/home/example/iCloud Drive/Minnex/Photos", "iCloud Drive"),
      ("/home/example/Google Drive/Minnex/Photos", "Google Drive"),
      ("/home/example/Proton Drive/Minnex/Photos", "Proton Drive"),
    })
    {
      var dataCheck = LocationCheckService.Evaluate("data", path);
      Require(dataCheck.HasWarning && dataCheck.Kind == "sync" && dataCheck.Provider == expectedProvider, $"Library location warning failed for {path}");
      Require(dataCheck.PrimaryActionLabel == "Use default local folder", $"Library primary action mismatch for {path}");

      var packsCheck = LocationCheckService.Evaluate("packs", path);
      Require(packsCheck.HasWarning && packsCheck.Kind == "sync" && packsCheck.PrimaryActionLabel == "Move to local storage", $"Model storage warning failed for {path}");
    }

    var nasCheck = LocationCheckService.Evaluate("data", "//nas.example/media/Photos");
    Require(nasCheck.HasWarning && nasCheck.Kind == "network", "Network share must trigger warning");

    var removableCheck = LocationCheckService.Evaluate("data", "/media/external-usb/Photos");
    Require(removableCheck.HasWarning && removableCheck.Kind == "removable", "Removable path must trigger warning");

    var safeLocal = LocationCheckService.Evaluate("data", Path.Combine(fx.ScratchRoot, "LocalSafe", "Photos"));
    Require(!safeLocal.HasWarning && safeLocal.Kind == "local", "Plain local scratch folder must not warn");

    // Negative cases: relative path, parent traversal, and null byte must be rejected.
    Require(!LocationCheckService.TryValidateCandidatePath("relative/photos", out _, out _), "Relative path must be rejected");
    Require(!LocationCheckService.TryValidateCandidatePath("/home/example/../escape", out _, out _), "Traversal path must be rejected");
    Require(!LocationCheckService.TryValidateCandidatePath("/home/example/\0bad", out _, out _), "Null-byte path must be rejected");
  }

  private static async Task MinimalCompletionPersistsCompletedStateWithZeroDownloads()
  {
    using var fx = new Fixture(photoCount: 0);
    var completeJson = ToJson(
        await fx.Service.CompleteSetupAsync(new CompleteSetupRequest("local", "minimal", Array.Empty<string>(), Array.Empty<string>()), CancellationToken.None));

    Require(completeJson.GetProperty("completed").GetBoolean(), "Minimal completion must persist completed=true");
    Require(completeJson.GetProperty("preset").GetString() == "minimal", "Minimal completion must record preset=minimal");
    Require(completeJson.GetProperty("status").GetString() == "none", "Minimal completion must report status=none");
    Require(fx.Packs.InstalledCalls.Count == 0, "Minimal (0 MB) must trigger zero downloads");

    var afterJson = ToJson(await fx.Service.GetOnboardingAsync(CancellationToken.None));
    Require(afterJson.GetProperty("completed").GetBoolean(), "Completed state must survive re-read");
    Require(!afterJson.GetProperty("coreModelsInstalled").GetBoolean(), "Minimal install must keep coreModelsInstalled=false");
  }

  private static async Task SetupStateLivesInTheLibraryFolderAndResetsWithIt()
  {
    // Completion writes setup-state.json inside ~/Minnex/Photos, never in the State folder.
    using (var fx = new Fixture(photoCount: 0))
    {
      var data = Path.Combine(fx.ScratchRoot, "Minnex", "Photos");
      var state = Path.Combine(fx.ScratchRoot, "Local", "Photos", "State");
      await fx.Service.CompleteSetupAsync(new CompleteSetupRequest("local", "minimal", Array.Empty<string>(), Array.Empty<string>()), CancellationToken.None);
      Require(fx.Service.StateFilePath == Path.Combine(data, "setup-state.json"), $"setup-state.json must live in the library folder; got {fx.Service.StateFilePath}.");
      Require(File.Exists(Path.Combine(data, "setup-state.json")), "Completing setup must write ~/Minnex/Photos/setup-state.json.");
      Require(!File.Exists(Path.Combine(state, "setup-state.json")), "Completing setup must not write setup-state.json in the State folder.");
    }

    // An existing library moves its legacy State/setup-state.json into the library folder.
    using (var fx = new Fixture(photoCount: 0))
    {
      var data = Path.Combine(fx.ScratchRoot, "Minnex", "Photos");
      var legacy = Path.Combine(fx.ScratchRoot, "Local", "Photos", "State", "setup-state.json");
      File.WriteAllText(Path.Combine(data, "minnex.photos.sqlite"), string.Empty);
      File.WriteAllText(legacy, "{\"completed\":true,\"preset\":\"minimal\"}");
      Require(fx.Service.ReadState().Completed, "A legacy setup state of an existing library must be kept.");
      Require(File.Exists(Path.Combine(data, "setup-state.json")) && !File.Exists(legacy), "The legacy setup state must move into the library folder.");
    }

    // A deleted (fresh) library ignores and removes a legacy State/setup-state.json: first-run setup starts clean.
    using (var fx = new Fixture(photoCount: 0))
    {
      var data = Path.Combine(fx.ScratchRoot, "Minnex", "Photos");
      var legacy = Path.Combine(fx.ScratchRoot, "Local", "Photos", "State", "setup-state.json");
      File.WriteAllText(legacy, "{\"completed\":true,\"preset\":\"minimal\"}");
      Require(!fx.Service.ReadState().Completed, "A fresh library must start first-run setup even when a legacy state file exists.");
      Require(!File.Exists(legacy) && !File.Exists(Path.Combine(data, "setup-state.json")), "The legacy state file of a reset library must be removed, not migrated.");
    }
  }

  private static async Task PartialPackInstallFailuresIsolateRejectedAndThrowingPacksWithoutAbortingValidDownloads()
  {
    var allFeatures = SetupFeatureCatalog.Features.Select(feature => feature.Id).ToArray();

    // Case 1: The very first pack in Full setup completion is rejected by Minnex.Node; all 20 remaining packs still start.
    using (var fx = new Fixture(photoCount: 0))
    {
      fx.Packs.CustomInstallOutcomes["siglip2-base-patch16-224"] = new PackActionOutcome(
          false,
          "error",
          "No pack siglip2-base-patch16-224 in the Node catalog or the store.");

      var result = ToJson(
          await fx.Service.CompleteSetupAsync(
              new CompleteSetupRequest("local", "full", allFeatures, ["norway-places", "nordics"]),
              CancellationToken.None));

      Require(result.GetProperty("completed").GetBoolean(), "Setup completion must persist even when one pack fails");
      Require(result.GetProperty("status").GetString() == "partial", "One failed pack among valid packs must report status=partial");

      var started = result.GetProperty("startedPacks").EnumerateArray().Select(item => item.GetString()!).ToArray();
      var failed = result.GetProperty("failedPacks").EnumerateArray().ToArray();
      Require(started.Length == 22, $"Expected 22 remaining packs to start, got {started.Length}");
      Require(!started.Contains("siglip2-base-patch16-224", StringComparer.Ordinal), "Rejected pack must not appear in startedPacks");
      Require(started.Contains("map-nordics-z15", StringComparer.Ordinal) && started.Contains("caloriek", StringComparer.Ordinal), "Remaining map and food packs must start");
      Require(failed.Length == 1 && failed[0].GetProperty("id").GetString() == "siglip2-base-patch16-224", "failedPacks must list only the rejected pack");

      var warning = result.GetProperty("warning").GetString() ?? "";
      Require(warning.Contains("siglip2-base-patch16-224", StringComparison.Ordinal), $"Partial warning must name rejected pack: {warning}");
      foreach (var validPackId in started)
      {
        Require(!warning.Contains(validPackId, StringComparison.Ordinal), $"Partial warning must not name started pack '{validPackId}': {warning}");
      }
    }

    // Case 2: Throwing NodeApiException on a map pack and returning non-started false-success state ("needs-acceptance") on another pack.
    using (var fx = new Fixture(photoCount: 0))
    {
      fx.Packs.ThrowingInstalls["map-nordics-z15"] = new NodeApiException(
          404,
          "not_found",
          "No pack map-nordics-z15 in the Node catalog or the store.");
      // Guard against false-success coercion: Ok=true with state="needs-acceptance" must not be counted as started.
      fx.Packs.CustomInstallOutcomes["places-no-trails"] = new PackActionOutcome(true, "needs-acceptance", null);

      var (statusCode, body) = await fx.Service.InstallFeatureAsync(SetupFeatureCatalog.OfflineMaps, ["norway-places", "nordics"], CancellationToken.None);
      var json = ToJson(body);

      Require(statusCode == StatusCodes.Status207MultiStatus, $"Partial feature install must return 207 Multi-Status, got {statusCode}");
      Require(!json.GetProperty("ok").GetBoolean(), "Partial feature install must not coerce ok to true");
      Require(json.GetProperty("status").GetString() == "partial", "Partial feature install must report status=partial");

      var started = json.GetProperty("startedPacks").EnumerateArray().Select(item => item.GetString()!).ToArray();
      var failedIds = json.GetProperty("failedPacks").EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
      Require(started.Length == 6, $"Expected 6 valid offline-maps + Norway packs to start, got {started.Length}");
      Require(failedIds.SequenceEqual(["places-no-trails", "map-nordics-z15"]), $"Expected both throwing and needs-acceptance packs in failedPacks, got [{string.Join(", ", failedIds)}]");

      var warning = json.GetProperty("warning").GetString() ?? "";
      Require(warning.Contains("map-nordics-z15", StringComparison.Ordinal) && warning.Contains("places-no-trails", StringComparison.Ordinal), $"Warning must name both failed packs: {warning}");
    }
  }

  private static async Task HttpEndpointsServeValidCatalogAndIsolatePartialFeatureInstallFailures()
  {
    using var fx = new Fixture(photoCount: 0);
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    await using var app = builder.Build();
    app.MapFirstRunSetupEndpoints(fx.Service);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

    var canonical = new HashSet<string>(ModelCatalog.EmbeddedPackIds, StringComparer.Ordinal);
    using var onboardingDoc = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/onboarding"));
    foreach (var feature in onboardingDoc.RootElement.GetProperty("features").EnumerateArray())
    {
      foreach (var pack in feature.GetProperty("packs").EnumerateArray())
      {
        var packId = pack.GetProperty("id").GetString()!;
        Require(canonical.Contains(packId), $"HTTP onboarding feature pack '{packId}' must exist in Minnex.Node catalog");
      }

      foreach (var region in feature.GetProperty("regions").EnumerateArray())
      {
        foreach (var pack in region.GetProperty("packs").EnumerateArray())
        {
          var packId = pack.GetProperty("id").GetString()!;
          Require(canonical.Contains(packId), $"HTTP onboarding regional pack '{packId}' must exist in Minnex.Node catalog");
        }
      }
    }

    fx.Packs.CustomInstallOutcomes["places-no-names"] = new PackActionOutcome(
        false,
        "error",
        "No pack places-no-names in the Node catalog or the store.");

    using var partialResp = await client.PostAsJsonAsync(
        "/api/app/setup/features/offline-maps/install",
        new { regions = new[] { "norway-places", "nordics" } });
    Require(partialResp.StatusCode == HttpStatusCode.MultiStatus, $"Expected HTTP 207 MultiStatus, got {(int)partialResp.StatusCode}");
    using var partialDoc = JsonDocument.Parse(await partialResp.Content.ReadAsStringAsync());
    var partialRoot = partialDoc.RootElement;
    Require(!partialRoot.GetProperty("ok").GetBoolean() && partialRoot.GetProperty("status").GetString() == "partial", "HTTP partial feature install must report ok=false, status=partial");
    Require(partialRoot.GetProperty("startedPacks").GetArrayLength() == 7, "HTTP partial feature install must start all 7 valid packs");
    Require(partialRoot.GetProperty("failedPacks").EnumerateArray().Single().GetProperty("id").GetString() == "places-no-names", "HTTP partial feature install must report places-no-names in failedPacks");
    Require((partialRoot.GetProperty("warning").GetString() ?? "").Contains("places-no-names", StringComparison.Ordinal), "HTTP partial warning must name places-no-names");

    fx.Packs.Reachable = false;
    using var failedResp = await client.PostAsJsonAsync("/api/app/setup/features/food/install", new { });
    Require(failedResp.StatusCode == HttpStatusCode.ServiceUnavailable, $"Expected HTTP 503 when zero packs start, got {(int)failedResp.StatusCode}");
    using var failedDoc = JsonDocument.Parse(await failedResp.Content.ReadAsStringAsync());
    var errorObj = failedDoc.RootElement.GetProperty("error");
    Require(errorObj.GetProperty("code").GetString() == "pack_install_failed", "HTTP 503 must return structured error.code");
    Require((errorObj.GetProperty("message").GetString() ?? "").Contains("caloriek", StringComparison.Ordinal), "HTTP 503 error.message must name failed pack");
  }

  private static async Task CancellationDuringPackBatchPropagatesImmediatelyAndStopsRemainingInstalls()
  {
    using var fx = new Fixture(photoCount: 0);
    using var cts = new CancellationTokenSource();
    fx.Packs.OnInstallAttempt = (_, count) =>
    {
      if (count == 2)
      {
        cts.Cancel();
      }
    };

    var threwCanceled = false;
    try
    {
      await fx.Service.CompleteSetupAsync(
          new CompleteSetupRequest(
              "local",
              "recommended",
              [SetupFeatureCatalog.VisualSearch, SetupFeatureCatalog.FacesPets, SetupFeatureCatalog.OfflineMaps],
              Array.Empty<string>()),
          cts.Token);
    }
    catch (OperationCanceledException)
    {
      threwCanceled = true;
    }

    Require(threwCanceled, "Aborting CancellationToken mid-batch must throw OperationCanceledException");
    Require(fx.Packs.InstalledCalls.Count == 2, $"Cancellation on 2nd pack must stop remaining installs immediately, got {fx.Packs.InstalledCalls.Count} attempts");
  }

  private static async Task FeatureInstallCancelRemoveUpdatesNodePackStateTruthfullyAndFailsLoudlyWhenNodeOffline()
  {
    using var fx = new Fixture(photoCount: 10);

    var (installStatus, _) = await fx.Service.InstallFeatureAsync(SetupFeatureCatalog.TextOcr, null, CancellationToken.None);
    Require(installStatus == 200, "Install feature should return 200 when Minnex.Node accepts it");
    Require(fx.Packs.InstalledCalls.Contains("pp-ocrv6-small-det"), "Install must forward OCR packs to Minnex.Node");

    var midJson = ToJson(await fx.Service.GetOnboardingAsync(CancellationToken.None));
    var ocrMid = midJson.GetProperty("features").EnumerateArray().Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.TextOcr);
    Require(ocrMid.GetProperty("state").GetString() == "installing" && ocrMid.GetProperty("percent").GetInt32() == 50, "Downloading feature must report truthful installing state and percent");

    var (cancelStatus, _) = await fx.Service.CancelFeatureAsync(SetupFeatureCatalog.TextOcr, null, CancellationToken.None);
    Require(cancelStatus == 200 && fx.Packs.CancelledCalls.Contains("pp-ocrv6-small-det"), "Cancel must abort download in Minnex.Node");

    foreach (var id in new[] { "pp-ocrv6-small-det", "pp-ocrv6-medium-rec", "pp-lcnet-x1-0-textline-ori" })
    {
      fx.Packs.Packs[id] = new ManagedPackInfo(id, "installed", "/packs/" + id, 10_000_000, 10_000_000, 10_000_000, "Apache-2.0", null);
    }

    var (removeStatus, removeBody) = await fx.Service.RemoveFeatureAsync(SetupFeatureCatalog.TextOcr, null, CancellationToken.None);
    Require(removeStatus == 200 && ToJson(removeBody).GetProperty("preservedCatalogData").GetBoolean(), "Remove must succeed and preserve catalog readings");

    // Negative case: when Minnex.Node is offline, install returns 503 and does not coerce to installed.
    fx.Packs.Reachable = false;
    var (offlineStatus, offlineBody) = await fx.Service.InstallFeatureAsync(SetupFeatureCatalog.Food, null, CancellationToken.None);
    Require(offlineStatus == 503 && !ToJson(offlineBody).GetProperty("ok").GetBoolean(), "Offline Minnex.Node must fail loudly with 503");

    // Negative case: unknown feature id returns 404.
    var (unknownStatus, _) = await fx.Service.InstallFeatureAsync("nonexistent-feature", null, CancellationToken.None);
    Require(unknownStatus == 404, "Unknown feature must return 404");
  }

  private static async Task UpdateLocationWarnsOnCloudPathAndClearsWarningOnResetToDefault()
  {
    using var fx = new Fixture(photoCount: 0);

    var cloudResult = ToJson(
        await fx.Service.UpdateLocationAsync("data", "/home/example/OneDrive/Photos", CancellationToken.None));
    Require(cloudResult.GetProperty("isCustom").GetBoolean() && cloudResult.GetProperty("warning").GetProperty("provider").GetString() == "OneDrive", "Cloud library path must warn");

    var resetResult = ToJson(
        await fx.Service.UpdateLocationAsync("data", null, CancellationToken.None));
    Require(!resetResult.GetProperty("isCustom").GetBoolean() && resetResult.GetProperty("warning").ValueKind == JsonValueKind.Null, "Resetting to default local folder must clear warning");

    var moveModels = ToJson(
        await fx.Service.UpdateLocationAsync("packs", "/home/example/Dropbox/Packs", CancellationToken.None));
    Require(moveModels.GetProperty("warning").GetProperty("provider").GetString() == "Dropbox" && fx.Packs.MovedPaths.Contains("/home/example/Dropbox/Packs"), "Model storage move must warn on Dropbox and forward move");

    // Negative case: when MovePackLocationAsync fails, UpdateLocationAsync must throw and NOT persist the rejected path.
    fx.Packs.FailActions = true;
    var failedMove = false;
    try
    {
      await fx.Service.UpdateLocationAsync("packs", "/home/example/Rejected/Packs", CancellationToken.None);
    }
    catch (InvalidOperationException)
    {
      failedMove = true;
    }

    Require(failedMove, "Failed model-storage move must throw instead of returning 200");
    Require(fx.Service.ReadState().CustomModelStoragePath == "/home/example/Dropbox/Packs", "Failed model-storage move must not overwrite persisted path");
  }

  private static async Task NodePackManagerAutoStartsStoppedNodeAndReturnsNotRunningWhenStartFailsAsync()
  {
    using var fx = new Fixture(photoCount: 0);
    var nodePackStore = Path.Combine(fx.ScratchRoot, "NodePacks");
    Directory.CreateDirectory(nodePackStore);

    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    await using var fakeNode = builder.Build();
    fakeNode.MapGet("/v1/packs", () => Results.Json(new
    {
      items = new[]
      {
        new
        {
          id = "siglip2-base-patch16-224",
          title = "SigLIP 2",
          kind = "model",
          state = "not-installed",
          active = (string?)null,
          versions = new[] { new { version = "1.0.0", digest = "sha256:0000", bytes = 388_000_000L, installed = false } },
          license = new { spdx = "Apache-2.0" },
          install = (object?)null,
          path = (string?)null,
          usedBy = Array.Empty<string>(),
        },
      },
    }));
    fakeNode.MapGet("/v1/packs/location", () => Results.Json(new
    {
      path = nodePackStore,
      move = (object?)null,
      warning = (object?)null,
    }));
    await fakeNode.StartAsync();

    var endpoint = NodeEndpoint.ForUrl(new Uri(fakeNode.Urls.First()), "test-token");
    var home = LibraryHome.Start(
        new LibraryFolders(
            new MinnexPaths(
                Path.Combine(fx.ScratchRoot, "Minnex", "Photos"),
                Path.Combine(fx.ScratchRoot, "Local", "Photos", "Cache"),
                Path.Combine(fx.ScratchRoot, "Local", "Photos", "Logs"),
                Path.Combine(fx.ScratchRoot, "Local", "Photos", "State"),
                Path.Combine(fx.ScratchRoot, "Local", "Packs"),
                Path.Combine(fx.ScratchRoot, "Local", "Apps"),
                Path.Combine(fx.ScratchRoot, "Minnex", "Archive")),
            DataSource.MinnexHome),
        databasePath: null);

    // 1. Stopped Node auto-starts via ConnectAsync, returns reachable=true with live packs, and GetPackLocationAsync reads Node's path.
    using var startedApi = new NodeApi(endpoint, new NodeApiOptions { Timeout = TimeSpan.FromSeconds(5) });
    var started = false;
    var connectCalls = 0;
    var autoStartManager = new NodePackManager(
        useNode: true,
        home,
        _ => Task.FromResult(started
            ? new ServiceLauncher.Probe("running", null, endpoint)
            : new ServiceLauncher.Probe("stopped", null)),
        _ =>
        {
          connectCalls++;
          started = true;
          return Task.FromResult<NodeApi?>(startedApi);
        },
        () => null);

    var listing = await autoStartManager.ListPacksAsync(CancellationToken.None);
    Require(listing.Reachable, "Stopped Node must auto-start and report reachable=true");
    Require(listing.NodeState == NodePacks.Running, $"Expected node state '{NodePacks.Running}', got '{listing.NodeState}'");
    Require(listing.Problem is null, $"Expected null problem after auto-start, got '{listing.Problem}'");
    Require(connectCalls == 1, $"Expected exactly 1 ConnectAsync call to start stopped Node, got {connectCalls}");
    Require(listing.Packs.Count == 1 && listing.Packs[0].Id == "siglip2-base-patch16-224" && listing.Packs[0].CatalogBytes == 388_000_000L,
        "Auto-started Node must return its pack catalog");

    var location = await autoStartManager.GetPackLocationAsync(CancellationToken.None);
    Require(location is not null && string.Equals(location.Path, nodePackStore, StringComparison.Ordinal),
        $"GetPackLocationAsync must return the started Node's pack store path '{nodePackStore}', got '{location?.Path}'");

    // 2. Stopped Node that cannot start returns NotRunning with the link's Problem (or default message).
    var failedConnectCalls = 0;
    var failingManager = new NodePackManager(
        useNode: true,
        home,
        _ => Task.FromResult(new ServiceLauncher.Probe("stopped", null)),
        _ =>
        {
          failedConnectCalls++;
          return Task.FromResult<NodeApi?>(null);
        },
        () => "Minnex Node is not installed.");

    var failedListing = await failingManager.ListPacksAsync(CancellationToken.None);
    Require(!failedListing.Reachable, "Unstartable Node must report reachable=false");
    Require(failedListing.NodeState == NodePacks.NotRunning, $"Expected '{NodePacks.NotRunning}', got '{failedListing.NodeState}'");
    Require(failedListing.Problem == "Minnex Node is not installed.", $"Expected link problem to surface, got '{failedListing.Problem}'");
    Require(failedListing.Packs.Count == 0, "Unstartable Node must return zero packs");
    Require(failedConnectCalls == 1, $"Expected 1 ConnectAsync attempt, got {failedConnectCalls}");

    var fallbackProblemManager = new NodePackManager(
        useNode: true,
        home,
        _ => Task.FromResult(new ServiceLauncher.Probe("stopped", null)),
        _ => Task.FromResult<NodeApi?>(null),
        () => null);
    var fallbackListing = await fallbackProblemManager.ListPacksAsync(CancellationToken.None);
    Require(!fallbackListing.Reachable && fallbackListing.NodeState == NodePacks.NotRunning && fallbackListing.Problem == "Minnex Node is not running.",
        "Null problem must fall back to default 'Minnex Node is not running.' message");

    // 3. Unresponsive or draining Node returns NotAnswering without trying to start another instance.
    foreach (var state in new[] { "unresponsive", "draining" })
    {
      var busyConnectCalls = 0;
      var busyManager = new NodePackManager(
          useNode: true,
          home,
          _ => Task.FromResult(new ServiceLauncher.Probe(state, null)),
          _ =>
          {
            busyConnectCalls++;
            return Task.FromResult<NodeApi?>(startedApi);
          },
          () => null);
      var busyListing = await busyManager.ListPacksAsync(CancellationToken.None);
      Require(!busyListing.Reachable && busyListing.NodeState == NodePacks.NotAnswering && busyConnectCalls == 0,
          $"Probe state '{state}' must return NotAnswering without calling ConnectAsync");
    }

    // 4. Already-running Node lists packs directly without calling ConnectAsync.
    var runningConnectCalls = 0;
    var runningManager = new NodePackManager(
        useNode: true,
        home,
        _ => Task.FromResult(new ServiceLauncher.Probe("running", null, endpoint)),
        _ =>
        {
          runningConnectCalls++;
          return Task.FromResult<NodeApi?>(startedApi);
        },
        () => null);
    var runningListing = await runningManager.ListPacksAsync(CancellationToken.None);
    Require(runningListing.Reachable && runningListing.NodeState == NodePacks.Running && runningListing.Packs.Count == 1 && runningConnectCalls == 0,
        "Already-running Node must list packs directly without calling ConnectAsync");
  }

  private static async Task FailedPackStateAggregationSurfacesFailureAndErrorInsteadOfDownloadingAsync()
  {
    // 1. Direct typed PackInstall.Phase = "failed" and PackInstall.Error on state="not-installed" (real NodeApi.g.cs shape).
    var startedAt = new DateTimeOffset(2026, 12, 20, 11, 55, 0, TimeSpan.Zero);
    using var resumedDoc = JsonDocument.Parse("""{"resumedAt":123456}""");
    var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
    {
      ["resumedAt"] = resumedDoc.RootElement.GetProperty("resumedAt").Clone(),
    };
    var failedInstall = new PackInstall
    {
      Version = "1.0.0",
      Phase = "failed",
      BytesDone = 400_000,
      BytesTotal = 1_000_000,
      StartedAt = startedAt,
      Error = new PackProgressError { Code = "http_404", Message = "Pack download returned HTTP 404." },
      Extra = extra,
    };

    var (normState, problem, phase, resumedAt, parsedStartedAt) = NodePackManager.ReadInstallFailure("not-installed", failedInstall);
    Require(normState == "failed", $"Expected state='not-installed' + phase='failed' to map to 'failed', got '{normState}'.");
    Require(problem == "Pack download returned HTTP 404.", $"Expected typed Error.Message, got '{problem}'.");
    Require(phase == "failed", $"Expected phase 'failed', got '{phase}'.");
    Require(resumedAt == 123456, $"Expected resumedAt 123456, got {resumedAt}.");
    Require(parsedStartedAt == startedAt, "Expected StartedAt to be surfaced.");

    // 2. End-to-end deserialization through NodeApi + NodePackManager.ToManagedPack over loopback HTTP.
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    await using var fakeNode = builder.Build();
    fakeNode.MapGet("/v1/packs", () => Results.Json(new
    {
      items = new[]
      {
        new
        {
          id = "copynce-vits-224",
          title = "CopyNCE",
          kind = "model",
          state = "not-installed",
          active = (string?)null,
          versions = new[] { new { version = "1.0.0", digest = "sha256:0000", bytes = 90_000_000L, installed = false } },
          license = new { spdx = "Apache-2.0" },
          install = new
          {
            version = "1.0.0",
            phase = "failed",
            bytesDone = 10_000_000L,
            bytesTotal = 90_000_000L,
            startedAt = "2026-12-20T11:55:00Z",
            resumedAt = 5_000_000L,
            error = new { code = "http_502", message = "Upstream mirror returned HTTP 502." },
          },
          path = (string?)null,
          usedBy = Array.Empty<string>(),
        },
      },
    }));
    await fakeNode.StartAsync();

    var endpoint = NodeEndpoint.ForUrl(new Uri(fakeNode.Urls.First()), "test-token");
    using var api = new NodeApi(endpoint, new NodeApiOptions { Timeout = TimeSpan.FromSeconds(5) });
    var listed = await api.ListPacksAsync(CancellationToken.None);
    var managed = NodePackManager.ToManagedPack(listed.Items.Single());
    Require(managed.State == "failed", $"ToManagedPack must map not-installed + typed failed install to 'failed', got '{managed.State}'.");
    Require(managed.Problem == "Upstream mirror returned HTTP 502.", $"ToManagedPack must read typed PackInstall.Error.Message, got '{managed.Problem}'.");
    Require(managed.Phase == "failed", $"ToManagedPack must surface Phase='failed', got '{managed.Phase}'.");
    Require(managed.ResumedAt == 5_000_000L, $"ToManagedPack must surface ResumedAt from Extra, got {managed.ResumedAt}.");
    Require(managed.StartedAt == startedAt, "ToManagedPack must surface typed StartedAt.");

    var visualSearch = SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.VisualSearch)!;
    var lookup = new Dictionary<string, ManagedPackInfo>(StringComparer.Ordinal)
    {
      ["siglip2-base-patch16-224"] = new("siglip2-base-patch16-224", "installed", "/packs/siglip2", 350_000_000, 350_000_000, 350_000_000, "Apache-2.0", null),
      ["vit-base-sensitivity-detector"] = new("vit-base-sensitivity-detector", "installing", null, 120_000_000, 160_000_000, 160_000_000, "Apache-2.0", null),
      ["copynce-vits-224"] = new("copynce-vits-224", "failed", null, 0, 90_000_000, 90_000_000, "Apache-2.0", "Pack download returned HTTP 404."),
    };

    var payload = FirstRunSetupService.BuildFeaturePayload(visualSearch, lookup, nodeReachable: true);
    Require(payload.State == "failed", $"Expected feature state 'failed' when a pack failed, got '{payload.State}'.");
    Require(payload.Error == "Pack download returned HTTP 404.", $"Expected feature error message, got '{payload.Error}'.");
  }

  private static void PmTilesLiveBytesTotalExceedingCatalogBytesDoesNotClampEarlyAndActiveRegionsReflectInOfflineMaps()
  {
    var offlineMaps = SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.OfflineMaps)!;
    var lookup = new Dictionary<string, ManagedPackInfo>(StringComparer.Ordinal)
    {
      ["map-world-z8"] = new("map-world-z8", "installed", "/packs/map-world-z8", 150_000_000, 150_000_000, 150_000_000, "ODbL-1.0", null),
      ["map-assets"] = new("map-assets", "installed", "/packs/map-assets", 12_000_000, 12_000_000, 12_000_000, "OFL-1.1", null),
      ["places-regions"] = new("places-regions", "installed", "/packs/places-regions", 23_000_000, 23_000_000, 23_000_000, "CC0-1.0", null),
      ["places-time-zones"] = new("places-time-zones", "installed", "/packs/places-time-zones", 25_000_000, 25_000_000, 25_000_000, "ODbL-1.0", null),
      // PMTiles recipe pack whose live BytesTotal (10.18 GB) exceeds static CatalogBytes (9.18 GB).
      ["map-nordics-z15"] = new("map-nordics-z15", "installing", null, 9_500_000_000L, 10_180_000_000L, 9_180_000_000L, "ODbL-1.0", null, Phase: "downloading"),
      ["places-no-names"] = new("places-no-names", "installed", "/packs/places-no-names", 140_000_000, 140_000_000, 140_000_000, "CC-BY-4.0", null),
      ["places-no-addresses"] = new("places-no-addresses", "installed", "/packs/places-no-addresses", 150_000_000, 150_000_000, 150_000_000, "CC-BY-4.0", null),
      ["places-no-trails"] = new("places-no-trails", "installed", "/packs/places-no-trails", 60_000_000, 60_000_000, 60_000_000, "CC-BY-4.0", null),
    };

    var payload = FirstRunSetupService.BuildFeaturePayload(offlineMaps, lookup, nodeReachable: true, selectedRegions: ["norway-places", "nordics"]);
    var json = ToJson(payload);

    Require(payload.State == "installing", $"offline-maps must report 'installing' while map-nordics-z15 downloads, got '{payload.State}'.");
    Require(payload.Percent < 100 && payload.Percent >= 90, $"offline-maps must not clamp to 100% before live BytesTotal finishes, got {payload.Percent}%.");
    Require(payload.BytesTotal > 10_180_000_000L, $"offline-maps bytesTotal must include live PMTiles total, got {payload.BytesTotal}.");

    var norwayPlaces = json.GetProperty("regions").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "norway-places");
    Require(norwayPlaces.GetProperty("state").GetString() == "installed", "Decoupled norway-places must report installed independently of map-nordics-z15.");
    Require(norwayPlaces.GetProperty("bytesTotal").GetInt64() == 350_000_000L, "norway-places bytesTotal must cover only the 3 Kartverket packs.");

    var nordics = json.GetProperty("regions").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "nordics");
    Require(nordics.GetProperty("state").GetString() == "installing", "Nordics region must report installing.");
    Require(nordics.GetProperty("bytesTotal").GetInt64() == 10_180_000_000L, "Nordics bytesTotal must use live 10.18 GB BytesTotal.");
    Require(nordics.GetProperty("bytesDone").GetInt64() == 9_500_000_000L, "Nordics bytesDone must not clamp to static 9.18 GB CatalogBytes.");
    Require(nordics.GetProperty("percent").GetInt32() == 93, $"Expected Nordics percent 93, got {nordics.GetProperty("percent").GetInt32()}.");

    // Selected region failure surfaces on offline-maps feature state.
    lookup["map-nordics-z15"] = lookup["map-nordics-z15"] with { State = "failed", Phase = "failed", Problem = "Disk full." };
    var failedPayload = FirstRunSetupService.BuildFeaturePayload(offlineMaps, lookup, nodeReachable: true, selectedRegions: ["norway-places", "nordics"]);
    Require(failedPayload.State == "failed", $"Selected region failure must surface as failed on offline-maps, got '{failedPayload.State}'.");
    Require(failedPayload.Error == "Disk full.", $"Expected selected region error 'Disk full.', got '{failedPayload.Error}'.");
  }

  private static async Task OnboardingSingleProbesAndDownloadsEndpointReportsDownloadingFailedAndIdleAsync()
  {
    using var fx = new Fixture(photoCount: 0);
    await fx.Service.CompleteSetupAsync(
        new CompleteSetupRequest(
            "local",
            "recommended",
            [SetupFeatureCatalog.VisualSearch, SetupFeatureCatalog.FacesPets, SetupFeatureCatalog.OfflineMaps],
            ["norway-places", "nordics"]),
        CancellationToken.None);

    // Seed all recommended + norway packs: 17 installed, 1 installing (map-nordics-z15).
    var installedPackIds = new[]
    {
      "siglip2-base-patch16-224",
      "image-tag-labels",
      "copynce-vits-224",
      "yunet-2023mar",
      "auraface-glintr100",
      "mediapipe-face-landmarker",
      "minnex-face-age-head-v2",
      "minnex-face-age-vision-v2",
      "yolox-s-2022nov",
      "dinov2-small",
      "map-world-z8",
      "map-assets",
      "places-regions",
      "places-time-zones",
      "places-no-names",
      "places-no-addresses",
      "places-no-trails",
    };
    foreach (var id in installedPackIds)
    {
      fx.Packs.Packs[id] = new ManagedPackInfo(id, "installed", "/packs/" + id, 100_000_000L, 100_000_000L, 100_000_000L, "Apache-2.0", null);
    }

    var start = fx.Now;
    fx.Packs.Packs["map-nordics-z15"] = new ManagedPackInfo(
        "map-nordics-z15",
        "installing",
        null,
        9_500_000_000L,
        10_180_000_000L,
        9_180_000_000L,
        "ODbL-1.0",
        null,
        Phase: "downloading",
        ResumedAt: 9_500_000_000L,
        StartedAt: start);

    // 1. GetOnboardingAsync must call ListPacksAsync ONCE and include downloads summary.
    var listCallsBefore = fx.Packs.ListPacksCalls;
    var onboardingJson = ToJson(await fx.Service.GetOnboardingAsync(CancellationToken.None));
    Require(fx.Packs.ListPacksCalls - listCallsBefore == 1, $"GetOnboardingAsync must call ListPacksAsync once, got {fx.Packs.ListPacksCalls - listCallsBefore}.");
    var embeddedDownloads = onboardingJson.GetProperty("downloads");
    Require(embeddedDownloads.GetProperty("state").GetString() == "downloading", "Onboarding must embed active downloads summary.");
    Require(embeddedDownloads.GetProperty("coreState").GetString() == "ready", "Core base packs are all installed so coreState must be ready.");
    Require(embeddedDownloads.GetProperty("packsTotal").GetInt32() == 18, $"Expected 18 tracked packs, got {embeddedDownloads.GetProperty("packsTotal").GetInt32()}.");
    Require(embeddedDownloads.GetProperty("packsDone").GetInt32() == 17, $"Expected 17 done packs, got {embeddedDownloads.GetProperty("packsDone").GetInt32()}.");
    Require(embeddedDownloads.GetProperty("etaSeconds").ValueKind == JsonValueKind.Null, "ETA must be null before 2 s have elapsed.");

    // 2. Host HTTP /api/app/setup/downloads: zero GetPackLocationAsync calls, computes sliding-window rate & ETA.
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    await using var app = builder.Build();
    app.MapFirstRunSetupEndpoints(fx.Service);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

    var locCallsBefore = fx.Packs.GetPackLocationCalls;
    fx.Now = start.AddSeconds(4);
    fx.Packs.Packs["map-nordics-z15"] = fx.Packs.Packs["map-nordics-z15"] with { BytesDone = 9_580_000_000L }; // +80 MB in 4 s = 20 MB/s, 600 MB left = 30 s
    using var downloadingDoc = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/downloads"));
    var dlRoot = downloadingDoc.RootElement;
    Require(fx.Packs.GetPackLocationCalls == locCallsBefore, "GET /api/app/setup/downloads must never call GetPackLocationAsync (no folder size walk).");
    Require(dlRoot.GetProperty("state").GetString() == "downloading", "Downloads endpoint must report downloading.");
    Require(dlRoot.GetProperty("bytesPerSecond").GetInt64() == 20_000_000L, $"Expected 20 MB/s sliding-window rate, got {dlRoot.GetProperty("bytesPerSecond").GetInt64()}.");
    Require(dlRoot.GetProperty("etaSeconds").GetInt32() == 30, $"Expected 30 s ETA, got {dlRoot.GetProperty("etaSeconds").GetInt32()}.");
    var activePack = dlRoot.GetProperty("activePacks").EnumerateArray().Single();
    Require(activePack.GetProperty("id").GetString() == "map-nordics-z15", "Active pack must be map-nordics-z15.");
    Require(activePack.GetProperty("bytesTotal").GetInt64() == 10_180_000_000L, "Active pack must expose live BytesTotal.");
    Require(activePack.GetProperty("percent").GetInt32() == 94, $"Expected 94%, got {activePack.GetProperty("percent").GetInt32()}.");

    // 3. Verifying phase returns etaSeconds=null.
    fx.Now = start.AddSeconds(6);
    fx.Packs.Packs["map-nordics-z15"] = fx.Packs.Packs["map-nordics-z15"] with { BytesDone = 10_180_000_000L, Phase = "verifying" };
    using var verifyingDoc = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/downloads"));
    Require(verifyingDoc.RootElement.GetProperty("state").GetString() == "downloading", "Verifying pack is still active.");
    Require(verifyingDoc.RootElement.GetProperty("etaSeconds").ValueKind == JsonValueKind.Null, "Verifying phase must return etaSeconds=null.");

    // 4. Failed state reports failedPacks and state=failed.
    fx.Packs.Packs["map-nordics-z15"] = fx.Packs.Packs["map-nordics-z15"] with { State = "failed", Phase = "failed", Problem = "SHA-256 mismatch." };
    using var failedDoc = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/downloads"));
    var failedRoot = failedDoc.RootElement;
    Require(failedRoot.GetProperty("state").GetString() == "failed", "Failed pack must report state=failed.");
    Require(failedRoot.GetProperty("packsFailed").GetInt32() == 1, "Failed pack count must be 1.");
    var failedPack = failedRoot.GetProperty("failedPacks").EnumerateArray().Single();
    Require(failedPack.GetProperty("id").GetString() == "map-nordics-z15" && failedPack.GetProperty("error").GetString() == "SHA-256 mismatch.",
        "failedPacks must surface id and error.");

    // 5. Idle state once all packs are installed.
    fx.Packs.Packs["map-nordics-z15"] = fx.Packs.Packs["map-nordics-z15"] with { State = "installed", Phase = null, Problem = null, Folder = "/packs/map-nordics-z15" };
    using var idleDoc = JsonDocument.Parse(await client.GetStringAsync("/api/app/setup/downloads"));
    var idleRoot = idleDoc.RootElement;
    Require(idleRoot.GetProperty("state").GetString() == "idle", "All installed packs must report state=idle.");
    Require(idleRoot.GetProperty("coreState").GetString() == "ready", "All core packs installed must report coreState=ready.");
    Require(idleRoot.GetProperty("packsDone").GetInt32() == 18 && idleRoot.GetProperty("packsTotal").GetInt32() == 18, "All 18 tracked packs must be done.");
    Require(idleRoot.GetProperty("etaSeconds").ValueKind == JsonValueKind.Null, "Idle state must return etaSeconds=null.");
  }

  private static async Task AutoReconcilesNewlyAddedPackOnSelectedFeatureOncePerSessionAndReportsPartialRemainingBytesAsync()
  {
    // 1. BuildFeaturePayload reports remaining bytes and partial pack counts when 2 of 3 visual-search packs are installed.
    var visualSpec = SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.VisualSearch)!;
    var tagLabelsBytes = ModelCatalog.Embedded("image-tag-labels").TotalBytes;
    var partialLookup = new Dictionary<string, ManagedPackInfo>(StringComparer.Ordinal)
    {
      ["siglip2-base-patch16-224"] = new("siglip2-base-patch16-224", "installed", "/packs/siglip2", 350_000_000, 350_000_000, 350_000_000, "Apache-2.0", null),
      ["copynce-vits-224"] = new("copynce-vits-224", "installed", "/packs/copynce", 90_000_000, 90_000_000, 90_000_000, "Apache-2.0", null),
      ["image-tag-labels"] = new("image-tag-labels", "not-installed", null, 0, tagLabelsBytes, tagLabelsBytes, "CC-BY-4.0 AND Apache-2.0", null),
    };
    var partialPayload = FirstRunSetupService.BuildFeaturePayload(visualSpec, partialLookup, nodeReachable: true);
    Require(partialPayload.State == "not-installed", $"Expected partial visual-search state 'not-installed', got '{partialPayload.State}'.");
    Require(partialPayload.InstalledPackCount == 2 && partialPayload.TotalPackCount == 3, $"Expected 2/3 installed packs, got {partialPayload.InstalledPackCount}/{partialPayload.TotalPackCount}.");
    Require(partialPayload.RemainingBytes == tagLabelsBytes && partialPayload.SizeBytes == tagLabelsBytes,
        $"Expected remainingBytes and display sizeBytes to equal image-tag-labels ({tagLabelsBytes}), got {partialPayload.RemainingBytes}/{partialPayload.SizeBytes}.");

    // 2. Upgraded user with completed setup and 3/4 visual-search packs installed: offline Node defers reconcile,
    // then once Node becomes reachable, GetOnboardingAsync automatically starts installing image-tag-labels ONCE per session.
    using (var fx = new Fixture(photoCount: 50))
    {
      File.WriteAllText(
          fx.Service.StateFilePath,
          JsonSerializer.Serialize(new
          {
            completed = true,
            mode = "local",
            preset = "recommended",
            selectedFeatures = new[] { SetupFeatureCatalog.VisualSearch, SetupFeatureCatalog.FacesPets },
            selectedRegions = Array.Empty<string>(),
          }));
      foreach (var (id, info) in partialLookup)
      {
        fx.Packs.Packs[id] = info;
      }

      // Node offline first: must not consume the once-per-session reconcile guard.
      fx.Packs.Reachable = false;
      _ = await fx.Service.GetOnboardingAsync(CancellationToken.None);
      Require(fx.Packs.InstalledCalls.Count == 0, "Offline Node must not trigger auto-reconcile.");

      // Node comes online: triggers background install for missing image-tag-labels only (not faces-pets which has 0 installed).
      fx.Packs.Reachable = true;
      _ = await fx.Service.GetOnboardingAsync(CancellationToken.None);
      if (fx.Service.ActiveReconcileTask is { } task)
      {
        await task;
      }

      Require(fx.Packs.InstalledCalls.SequenceEqual(["image-tag-labels"]),
          $"Expected auto-reconcile to install only image-tag-labels, got [{string.Join(", ", fx.Packs.InstalledCalls)}].");

      // Subsequent onboarding reads in the same session do not re-trigger auto-reconcile.
      fx.Packs.Packs["image-tag-labels"] = partialLookup["image-tag-labels"];
      _ = await fx.Service.GetOnboardingAsync(CancellationToken.None);
      if (fx.Service.ActiveReconcileTask is { } secondTask)
      {
        await secondTask;
      }

      Require(fx.Packs.InstalledCalls.Count == 1, $"Auto-reconcile must run at most once per session; got {fx.Packs.InstalledCalls.Count} calls.");
    }

    // 3. Negative case: failed, broken, or needs-acceptance packs are never auto-reconciled.
    using (var fx = new Fixture(photoCount: 50))
    {
      File.WriteAllText(
          fx.Service.StateFilePath,
          JsonSerializer.Serialize(new
          {
            completed = true,
            mode = "local",
            preset = "recommended",
            selectedFeatures = new[] { SetupFeatureCatalog.VisualSearch },
            selectedRegions = Array.Empty<string>(),
          }));
      foreach (var (id, info) in partialLookup)
      {
        fx.Packs.Packs[id] = info;
      }
      fx.Packs.Packs["image-tag-labels"] = partialLookup["image-tag-labels"] with { State = "needs-acceptance" };

      await fx.Service.ReconcileSelectedFeaturePacksAsync(CancellationToken.None);
      Require(fx.Packs.InstalledCalls.Count == 0, "License-gated or failed packs must not be auto-reconciled.");
    }
  }

  private static async Task RecommendedPresetIncludesFaceAgeVisionAndOptionalPackLifecycleTriggersStaleRefreshAsync()
  {
    using var fx = new Fixture(photoCount: 10);
    var modelChangedCalls = 0;
    var rereadingFlag = true;
    var service = new FirstRunSetupService(
        fx.Home,
        fx.Packs,
        () => 10,
        fx.Status,
        () => fx.Now,
        onFaceAgeModelChanged: () => modelChangedCalls++,
        isPackRereading: id => rereadingFlag && id == ModelCatalog.FaceAgeVisionId);

    // 1. Recommended preset includes both minnex-face-age-head-v2 and minnex-face-age-vision-v2 out of the box.
    var complete = ToJson(await service.CompleteSetupAsync(
        new CompleteSetupRequest("local", "recommended", [SetupFeatureCatalog.FacesPets], Array.Empty<string>()),
        CancellationToken.None));
    var started = complete.GetProperty("startedPacks").EnumerateArray().Select(e => e.GetString()!).ToArray();
    Require(started.Contains(ModelCatalog.FaceAgeHeadId, StringComparer.Ordinal), "Recommended faces-pets must install head-v2.");
    Require(started.Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal), "Recommended faces-pets must install vision-v2.");
    Require(modelChangedCalls >= 1, "Completing setup with face-age packs must trigger onFaceAgeModelChanged.");

    // 2. Onboarding exposes optionalPacks with rereading status and untouched FacesPets description.
    foreach (var pack in SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.FacesPets)!.Packs)
    {
      fx.Packs.Packs[pack.Id] = new ManagedPackInfo(pack.Id, "installed", "/packs/" + pack.Id, pack.EstimateBytes, pack.EstimateBytes, pack.EstimateBytes, pack.LicenseSpdx, null);
    }
    fx.Packs.Packs[ModelCatalog.FaceAgeVisionId] = new ManagedPackInfo(ModelCatalog.FaceAgeVisionId, "installed", "/packs/vision", 175_654_842, 175_654_842, 175_654_842, "CC-BY-NC-4.0", null);

    var onboarding = ToJson(await service.GetOnboardingAsync(CancellationToken.None));
    var facesFeature = onboarding.GetProperty("features").EnumerateArray().Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.FacesPets);
    Require(facesFeature.GetProperty("description").GetString() == "Group photos by person or pet, and pick sharp, open-eyed stack covers.",
        "FacesPets description must stay clean without parenthetical bloat.");
    var opt = facesFeature.GetProperty("optionalPacks").EnumerateArray().Single();
    Require(opt.GetProperty("id").GetString() == ModelCatalog.FaceAgeVisionId, "FacesPets must expose minnex-face-age-vision-v2 as optionalPack.");
    Require(opt.GetProperty("licenseSpdx").GetString() == "CC-BY-NC-4.0", "vision-v2 must report CC-BY-NC-4.0 licenseSpdx.");
    Require(opt.GetProperty("rereading").GetBoolean(), "Installed vision-v2 must surface rereading=true while stale faces remain.");
    Require(opt.GetProperty("includedInRecommended").GetBoolean(), "vision-v2 must report includedInRecommended=true.");

    // 3. Removing ONLY optionalPack removes vision-v2 without removing base FacesPets packs, and notifies stale refresh.
    var beforeRemove = modelChangedCalls;
    var (removeCode, _) = await service.RemoveFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    Require(removeCode == StatusCodes.Status200OK, $"Removing optional vision-v2 must succeed; got {removeCode}.");
    Require(fx.Packs.RemovedCalls.SequenceEqual([ModelCatalog.FaceAgeVisionId]), $"Removing optional pack must only remove vision-v2; got [{string.Join(", ", fx.Packs.RemovedCalls)}].");
    Require(modelChangedCalls > beforeRemove, "Removing vision-v2 must trigger onFaceAgeModelChanged.");
    Require(!(service.ReadState().SelectedOptionalPacks ?? Array.Empty<string>()).Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        "Removing optional vision-v2 must clear it from SelectedOptionalPacks so auto-reconcile does not reinstall it.");

    // 4. Head-only transition (fallback -> head-v2 installed) fires onFaceAgeModelChanged during download polling,
    // and transient callback failures retry on the next poll instead of latching lastObservedFaceAgeTier.
    using var fxHead = new Fixture(photoCount: 10);
    var headNotifyAttempts = 0;
    var headNotifySucceeded = 0;
    var headService = new FirstRunSetupService(
        fxHead.Home,
        fxHead.Packs,
        () => 10,
        fxHead.Status,
        () => fxHead.Now,
        onFaceAgeModelChanged: () =>
        {
          headNotifyAttempts++;
          if (headNotifyAttempts == 2)
          {
            throw new InvalidOperationException("Simulated transient SQLite busy error.");
          }

          headNotifySucceeded++;
        });
    await headService.CompleteSetupAsync(
        new CompleteSetupRequest("local", "custom", [SetupFeatureCatalog.FacesPets], Array.Empty<string>(), Array.Empty<string>()),
        CancellationToken.None);
    var afterStart = headNotifySucceeded;
    fxHead.Packs.Packs[ModelCatalog.FaceAgeHeadId] = new ManagedPackInfo(ModelCatalog.FaceAgeHeadId, "installed", "/packs/head", 2_856_734, 2_856_734, 2_856_734, "CC-BY-NC-4.0", null);
    _ = await headService.GetDownloadSummaryAsync(CancellationToken.None);
    Require(headNotifySucceeded == afterStart, "Simulated transient callback failure on attempt 2 must be caught without advancing tier.");
    _ = await headService.GetDownloadSummaryAsync(CancellationToken.None);
    Require(headNotifySucceeded > afterStart, "Next status poll must retry head-v2 transition notification after transient failure.");

    // 5. ReconcileSelectedFeaturePacksAsync reconciles missing head-v2 AND missing selected optional vision-v2.
    using var fxRecon = new Fixture(photoCount: 10);
    var reconNotifyCalls = 0;
    var reconService = new FirstRunSetupService(
        fxRecon.Home,
        fxRecon.Packs,
        () => 10,
        fxRecon.Status,
        () => fxRecon.Now,
        onFaceAgeModelChanged: () => reconNotifyCalls++);
    await reconService.CompleteSetupAsync(
        new CompleteSetupRequest("local", "recommended", [SetupFeatureCatalog.FacesPets], Array.Empty<string>()),
        CancellationToken.None);
    var reconRestart = new FirstRunSetupService(
        fxRecon.Home,
        fxRecon.Packs,
        () => 10,
        fxRecon.Status,
        () => fxRecon.Now,
        onFaceAgeModelChanged: () => reconNotifyCalls++);
    foreach (var pack in SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.FacesPets)!.Packs)
    {
      fxRecon.Packs.Packs[pack.Id] = new ManagedPackInfo(pack.Id, "installed", "/packs/" + pack.Id, pack.EstimateBytes, pack.EstimateBytes, pack.EstimateBytes, pack.LicenseSpdx, null);
    }
    fxRecon.Packs.Packs.TryRemove(ModelCatalog.FaceAgeVisionId, out _);
    var headMissingLookup = new Dictionary<string, ManagedPackInfo>(fxRecon.Packs.Packs, StringComparer.Ordinal);
    headMissingLookup.Remove(ModelCatalog.FaceAgeHeadId);
    var headAndVisionMissing = FirstRunSetupService.FindMissingSelectedFeaturePacks(reconRestart.ReadState(), headMissingLookup);
    Require(headAndVisionMissing.Contains(ModelCatalog.FaceAgeHeadId, StringComparer.Ordinal)
        && headAndVisionMissing.Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        $"FindMissingSelectedFeaturePacks must report both missing head-v2 and missing selected optional vision-v2; got [{string.Join(", ", headAndVisionMissing)}].");
    fxRecon.Packs.InstalledCalls.Clear();
    fxRecon.Packs.CustomInstallOutcomes[ModelCatalog.FaceAgeVisionId] = new PackActionOutcome(true, "installed");
    var beforeRecon = reconNotifyCalls;
    await reconRestart.ReconcileSelectedFeaturePacksAsync(CancellationToken.None);
    Require(fxRecon.Packs.InstalledCalls.Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        $"ReconcileSelectedFeaturePacksAsync must retry missing selected optional vision-v2; got [{string.Join(", ", fxRecon.Packs.InstalledCalls)}].");
    Require(reconNotifyCalls > beforeRecon, "ReconcileSelectedFeaturePacksAsync installing missing face-age pack must notify onFaceAgeModelChanged.");

    // 6. Missing selectedOptionalPacks in persisted setup-state.json fails closed (never auto-installs vision-v2).
    using var fxLegacy = new Fixture(photoCount: 10);
    File.WriteAllText(
        fxLegacy.Service.StateFilePath,
        """{"completed":true,"mode":"local","preset":"recommended","selectedFeatures":["faces-pets"],"selectedRegions":[]}""");
    foreach (var pack in SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.FacesPets)!.Packs)
    {
      fxLegacy.Packs.Packs[pack.Id] = new ManagedPackInfo(pack.Id, "installed", "/packs/" + pack.Id, pack.EstimateBytes, pack.EstimateBytes, pack.EstimateBytes, pack.LicenseSpdx, null);
    }
    var legacyMissing = FirstRunSetupService.FindMissingSelectedFeaturePacks(fxLegacy.Service.ReadState(), fxLegacy.Packs.Packs);
    Require(legacyMissing.Count == 0, $"Missing selectedOptionalPacks must fail closed and not auto-reconcile vision-v2; got [{string.Join(", ", legacyMissing)}].");

    // 7. Concurrent optional-pack install vs cancel serializes via packMutationGate:
    // (a) an in-flight install cancelled mid-flight neither selects nor leaves vision-v2 installing;
    // (b) an install that already started right before cancel enters is cancelled afterward, leaving neither state nor download active;
    // (c) a failed cancel never blocks a succeeding install from persisting SelectedOptionalPacks.
    using var fxRace = new Fixture(photoCount: 10);
    await fxRace.Service.CompleteSetupAsync(
        new CompleteSetupRequest("local", "custom", [SetupFeatureCatalog.FacesPets], Array.Empty<string>(), Array.Empty<string>()),
        CancellationToken.None);
    var installEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseInstall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fxRace.Packs.BeforeInstallAsync = async (packId, ct) =>
    {
      if (packId == ModelCatalog.FaceAgeVisionId)
      {
        installEntered.TrySetResult();
        await releaseInstall.Task.WaitAsync(ct).ConfigureAwait(false);
      }
    };
    var installTask = fxRace.Service.InstallFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    await installEntered.Task;
    var (cancelRaceCode, _) = await fxRace.Service.CancelFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    Require(cancelRaceCode == StatusCodes.Status200OK, $"Concurrent cancel must succeed; got {cancelRaceCode}.");
    releaseInstall.TrySetResult();
    var (installRaceCode, _) = await installTask;
    Require(installRaceCode == StatusCodes.Status503ServiceUnavailable, $"Cancelled in-flight install must not report success; got {installRaceCode}.");
    Require(!(fxRace.Service.ReadState().SelectedOptionalPacks ?? Array.Empty<string>()).Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        "Cancelled in-flight install must not add vision-v2 to SelectedOptionalPacks.");
    Require(!fxRace.Packs.Packs.TryGetValue(ModelCatalog.FaceAgeVisionId, out var cancelledPack) || cancelledPack.State is not ("installing" or "installed"),
        $"Cancelled in-flight install must not leave vision-v2 installing; got state '{(fxRace.Packs.Packs.TryGetValue(ModelCatalog.FaceAgeVisionId, out var p) ? p.State : "missing")}'.");

    // 7b. Even if an install finishes right before cancel acquires packMutationGate, cancel then stops the download and clears SelectedOptionalPacks.
    var finishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finishRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fxRace.Packs.BeforeInstallAsync = async (packId, _) =>
    {
      if (packId == ModelCatalog.FaceAgeVisionId)
      {
        finishEntered.TrySetResult();
        await finishRelease.Task.ConfigureAwait(false);
      }
    };
    var installTask2 = fxRace.Service.InstallFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    await finishEntered.Task;
    var cancelTask2 = fxRace.Service.CancelFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    finishRelease.TrySetResult();
    _ = await installTask2;
    var (cancelRaceCode2, _) = await cancelTask2;
    Require(cancelRaceCode2 == StatusCodes.Status200OK, $"Serialized cancel after install must succeed; got {cancelRaceCode2}.");
    Require(!(fxRace.Service.ReadState().SelectedOptionalPacks ?? Array.Empty<string>()).Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        "Serialized cancel after install must leave SelectedOptionalPacks without vision-v2.");
    Require(!fxRace.Packs.Packs.TryGetValue(ModelCatalog.FaceAgeVisionId, out var cancelledPack2) || cancelledPack2.State is not ("installing" or "installed"),
        $"Serialized cancel after install must not leave vision-v2 installing; got state '{(fxRace.Packs.Packs.TryGetValue(ModelCatalog.FaceAgeVisionId, out var p2) ? p2.State : "missing")}'.");

    // 7c. A failed cancel never clears vision-v2 from SelectedOptionalPacks when it is selected.
    fxRace.Packs.BeforeInstallAsync = null;
    var (reinstallCode, _) = await fxRace.Service.InstallFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    Require(reinstallCode == StatusCodes.Status200OK, $"Reinstall optional vision-v2 must succeed; got {reinstallCode}.");
    Require((fxRace.Service.ReadState().SelectedOptionalPacks ?? Array.Empty<string>()).Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        "Reinstall optional vision-v2 must persist it in SelectedOptionalPacks.");
    fxRace.Packs.FailActions = true;
    var (failedCancelCode, _) = await fxRace.Service.CancelFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    fxRace.Packs.FailActions = false;
    Require(failedCancelCode == StatusCodes.Status503ServiceUnavailable, $"Failed cancel must return 503; got {failedCancelCode}.");
    Require((fxRace.Service.ReadState().SelectedOptionalPacks ?? Array.Empty<string>()).Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        "Failed cancel must not drop vision-v2 from SelectedOptionalPacks.");

    // 8. Auto-reconcile queued while RemoveFeatureAsync is in-flight re-reads setup state under packMutationGate and does not reinstall vision-v2.
    using var fxReconRemove = new Fixture(photoCount: 10);
    await fxReconRemove.Service.CompleteSetupAsync(
        new CompleteSetupRequest("local", "recommended", [SetupFeatureCatalog.FacesPets], Array.Empty<string>()),
        CancellationToken.None);
    var reconSvc2 = new FirstRunSetupService(fxReconRemove.Home, fxReconRemove.Packs, () => 10, fxReconRemove.Status, () => fxReconRemove.Now);
    foreach (var pack in SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.FacesPets)!.Packs)
    {
      fxReconRemove.Packs.Packs[pack.Id] = new ManagedPackInfo(pack.Id, "installed", "/packs/" + pack.Id, pack.EstimateBytes, pack.EstimateBytes, pack.EstimateBytes, pack.LicenseSpdx, null);
    }
    fxReconRemove.Packs.Packs.TryRemove(ModelCatalog.FaceAgeVisionId, out _);
    fxReconRemove.Packs.InstalledCalls.Clear();
    var removeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseRemove = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fxReconRemove.Packs.BeforeRemoveAsync = async (packId, _) =>
    {
      if (packId == ModelCatalog.FaceAgeVisionId)
      {
        removeEntered.TrySetResult();
        await releaseRemove.Task.ConfigureAwait(false);
      }
    };
    var removeTask = reconSvc2.RemoveFeatureAsync(SetupFeatureCatalog.FacesPets, null, CancellationToken.None, [ModelCatalog.FaceAgeVisionId]);
    await removeEntered.Task;
    // Queue auto-reconcile while RemoveFeatureAsync still holds packMutationGate and SelectedOptionalPacks still contains vision-v2.
    _ = await reconSvc2.GetOnboardingAsync(CancellationToken.None);
    var queuedReconcile = reconSvc2.ActiveReconcileTask;
    Require(queuedReconcile is not null, "GetOnboardingAsync must queue auto-reconcile while vision-v2 is still selected and missing.");
    releaseRemove.TrySetResult();
    var (rmCode, _) = await removeTask;
    Require(rmCode == StatusCodes.Status200OK, $"Remove optional vision-v2 must succeed; got {rmCode}.");
    await queuedReconcile!;
    Require(!fxReconRemove.Packs.InstalledCalls.Contains(ModelCatalog.FaceAgeVisionId, StringComparer.Ordinal),
        "Queued auto-reconcile must re-read setup state under packMutationGate and skip reinstalling vision-v2 after user removal.");
  }

  private static async Task DecoupledNorwayPlacesIncludedInRecommendedOnlyForNorwayUsersAndIndependentFromNordicsMapAsync()
  {
    // 1. User in Norway (via homeCountry == "NO"): norway-places is includedInRecommended (349 MB),
    //    while 9.18 GB nordics offline map stays out of Recommended and stays selectable for Full.
    using (var fxNo = new Fixture(photoCount: 0, resolveUserCountry: _ => "NO"))
    {
      var json = ToJson(await fxNo.Service.GetOnboardingAsync(CancellationToken.None));
      var maps = json.GetProperty("features").EnumerateArray().Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.OfflineMaps);
      var regions = maps.GetProperty("regions").EnumerateArray().ToArray();

      var norwayPlaces = regions.Single(r => r.GetProperty("id").GetString() == "norway-places");
      var nordics = regions.Single(r => r.GetProperty("id").GetString() == "nordics");
      Require(norwayPlaces.GetProperty("includedInRecommended").GetBoolean(), "Norway user must have norway-places includedInRecommended=true.");
      Require(norwayPlaces.GetProperty("kind").GetString() == "places", "norway-places must have kind='places'.");
      Require(norwayPlaces.GetProperty("packs").EnumerateArray().Select(p => p.GetProperty("id").GetString()!).SequenceEqual(["places-no-names", "places-no-addresses", "places-no-trails"]),
          "norway-places must contain only the 3 Kartverket packs.");
      Require(!nordics.GetProperty("includedInRecommended").GetBoolean(), "Norway user Recommended must NOT include 9.18 GB map-nordics-z15.");
      Require(nordics.GetProperty("includedInFull").GetBoolean() && nordics.GetProperty("kind").GetString() == "map",
          "nordics must be an offline map region included in Full.");

      // Completing Recommended with regions=null for a Norway user installs norway-places without map-nordics-z15.
      var completed = ToJson(await fxNo.Service.CompleteSetupAsync(
          new CompleteSetupRequest("local", "recommended", [SetupFeatureCatalog.OfflineMaps], Regions: null),
          CancellationToken.None));
      var started = completed.GetProperty("startedPacks").EnumerateArray().Select(p => p.GetString()!).ToArray();
      Require(started.Contains("places-no-names", StringComparer.Ordinal)
          && started.Contains("places-no-addresses", StringComparer.Ordinal)
          && started.Contains("places-no-trails", StringComparer.Ordinal),
          "Norway Recommended completion must install all 3 Kartverket packs.");
      Require(!started.Contains("map-nordics-z15", StringComparer.Ordinal),
          "Norway Recommended completion must NOT pull in 9.18 GB map-nordics-z15.");
    }

    // 2. Request locale (Accept-Language: nb-NO vs en-US) toggles norway-places includedInRecommended cleanly.
    using (var fxLocale = new Fixture(photoCount: 0))
    {
      var noJson = ToJson(await fxLocale.Service.GetOnboardingAsync(CancellationToken.None, acceptLanguage: "nb-NO,nb;q=0.9,en-US;q=0.8"));
      var noRegion = noJson.GetProperty("features").EnumerateArray()
          .Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.OfflineMaps)
          .GetProperty("regions").EnumerateArray()
          .Single(r => r.GetProperty("id").GetString() == "norway-places");
      Require(noRegion.GetProperty("includedInRecommended").GetBoolean(), "nb-NO request locale must mark norway-places includedInRecommended=true.");

      var usJson = ToJson(await fxLocale.Service.GetOnboardingAsync(CancellationToken.None, acceptLanguage: "en-US,en;q=0.9"));
      var usRegion = usJson.GetProperty("features").EnumerateArray()
          .Single(f => f.GetProperty("id").GetString() == SetupFeatureCatalog.OfflineMaps)
          .GetProperty("regions").EnumerateArray()
          .Single(r => r.GetProperty("id").GetString() == "norway-places");
      Require(!usRegion.GetProperty("includedInRecommended").GetBoolean(), "en-US request locale must mark norway-places includedInRecommended=false.");
    }

    // 3. Independent install & removal of norway-places vs nordics.
    using (var fxInd = new Fixture(photoCount: 5))
    {
      var (installStatus, _) = await fxInd.Service.InstallFeatureAsync(SetupFeatureCatalog.OfflineMaps, ["norway-places"], CancellationToken.None);
      Require(installStatus == 200, "Installing norway-places alone must succeed.");
      Require(!fxInd.Packs.InstalledCalls.Contains("map-nordics-z15", StringComparer.Ordinal),
          "Installing norway-places must NOT install map-nordics-z15.");

      var (removePlacesStatus, _) = await fxInd.Service.RemoveFeatureAsync(SetupFeatureCatalog.OfflineMaps, ["norway-places"], CancellationToken.None);
      Require(removePlacesStatus == 200, "Removing norway-places must succeed.");
      Require(fxInd.Packs.RemovedCalls.SequenceEqual(["places-no-names", "places-no-addresses", "places-no-trails"]),
          $"Removing norway-places must remove only the 3 Kartverket packs; got [{string.Join(", ", fxInd.Packs.RemovedCalls)}].");

      fxInd.Packs.RemovedCalls.Clear();
      var (removeNordicsStatus, _) = await fxInd.Service.RemoveFeatureAsync(SetupFeatureCatalog.OfflineMaps, ["nordics"], CancellationToken.None);
      Require(removeNordicsStatus == 200, "Removing nordics must succeed.");
      Require(fxInd.Packs.RemovedCalls.SequenceEqual(["map-nordics-z15"]),
          $"Removing nordics must remove only map-nordics-z15; got [{string.Join(", ", fxInd.Packs.RemovedCalls)}].");
    }
  }
}
