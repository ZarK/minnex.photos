using System.Collections.Concurrent;
using System.Text;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static GeodataTestSupport;
using static StoryTestSupport;

/// <summary>
/// Verifies the extensible country gazetteer registry, Oslo metro exemption &amp; 3-cell heuristic,
/// Norwegian locale/home-country resolution, session tracking and async completion watching in
/// <see cref="CountryGazetteerSync"/>, and integration with <see cref="DetailedMaps"/> even when a regional
/// street map already covers every tile.
/// </summary>
internal static class CountryGazetteersTests
{
  private static readonly GeoPoint OsloCenter = new(59.9139, 10.7522);
  private static readonly GeoPoint Jotunheimen = new(61.6365, 8.3125);
  private static readonly GeoPoint Lofoten = new(68.2342, 14.5683);
  private static readonly GeoPoint Bergen = new(60.3913, 5.3221);
  private static readonly GeoPoint Edinburgh = new(55.9533, -3.1883);

  public static async Task RunAsync()
  {
    EvaluateEligibleCountriesEnforcesHomeCountryOsloBoxAndThreeCellHeuristic();
    LocaleAndHomeCountryResolutionHandlesNorwegianTagsAndUnsetDatabase();
    await CountryGazetteerSyncRespectsNetworkGuardDeduplicatesTracksSessionFailuresAndRefreshesOnCompletionAsync();
    await DetailedMapsAutomaticTriggersGazetteersEvenWhenNordicsStreetMapCoversAllCellsAndRenamesPlacesAsync();
    Console.WriteLine("Country gazetteer tests passed.");
  }

  private static AdminRegions CreateFixtureAdminRegions() =>
      AdminRegions.Load(Encoding.UTF8.GetBytes(RegionsGeoJson(
          ("GBR-SCT", "Scotland", "GB", "United Kingdom", 54.6, -8.0, 60.9, -0.7),
          ("NOR-ALL", "Norway", "NO", "Norway", 58.0, 4.5, 71.5, 31.5))));

  private static void EvaluateEligibleCountriesEnforcesHomeCountryOsloBoxAndThreeCellHeuristic()
  {
    var adminRegions = CreateFixtureAdminRegions();

    // Registry sanity: Norway maps cleanly to the 3 Kartverket packs with Oslo metro box & 3-cell bypass.
    var noSpec = CountryGazetteers.FindByCountryCode("NO");
    Check(noSpec is not null, "NO gazetteer spec must be registered.");
    Check(noSpec!.PackIds.SequenceEqual(["places-no-names", "places-no-addresses", "places-no-trails"]),
        $"NO pack IDs mismatch: [{string.Join(", ", noSpec.PackIds)}]");
    Check(noSpec.UrbanOnlyExemptionBox == new GeoBox(59.82, 10.60, 60.02, 10.90), "Oslo metro exemption box must match [59.82, 60.02] x [10.60, 10.90].");
    Equal(noSpec.MinCellsToBypassUrbanExemption, 3, "Oslo exemption bypass threshold must be 3 distinct MapCells.");

    // Empty / invalid / non-Norwegian coordinates produce zero matches.
    Equal(CountryGazetteers.EvaluateEligibleCountries([], adminRegions, "NO").Count, 0, "Empty photo list must return no eligible countries.");
    Equal(CountryGazetteers.EvaluateEligibleCountries([new GeoPoint(0, 0), new GeoPoint(double.NaN, 10.75)], adminRegions, "NO").Count, 0,
        "Null Island and NaN coordinates must be ignored.");
    Equal(CountryGazetteers.EvaluateEligibleCountries([Edinburgh], adminRegions, "NO").Count, 0,
        "Home country NO with zero Norwegian photos must not trigger NO gazetteer.");

    // Rule 1: Home country NO with >= 1 photo in Norway (even inside central Oslo) qualifies.
    var homeOslo = CountryGazetteers.EvaluateEligibleCountries([OsloCenter], adminRegions, "NO");
    Check(homeOslo.Select(s => s.CountryCode).SequenceEqual(["NO"]), "Home country NO with 1 Oslo photo must qualify.");

    // Visitor (non-NO or null home country) with photos only inside central Oslo (< 3 cells) does NOT qualify.
    var osloWeekend = new[]
    {
      new GeoPoint(59.9139, 10.7522), // Oslo Sentrum
      new GeoPoint(59.9270, 10.7008), // Vigeland Park
      new GeoPoint(59.9075, 10.7531), // Opera House
      new GeoPoint(59.9067, 10.7370), // Akershus Fortress
      new GeoPoint(59.9050, 10.6840), // Bygdoy
    };
    var osloWeekendCells = osloWeekend.Select(p => MapCell.Of(p.Latitude, p.Longitude)).Distinct().Count();
    Check(osloWeekendCells < 3, $"Test fixture Oslo weekend photos should span < 3 cells, got {osloWeekendCells}.");
    Equal(CountryGazetteers.EvaluateEligibleCountries(osloWeekend, adminRegions, "US").Count, 0,
        "US tourist with photos only in central Oslo (< 3 cells) must not trigger 349 MB Kartverket download.");
    Equal(CountryGazetteers.EvaluateEligibleCountries(osloWeekend, adminRegions, null).Count, 0,
        "Visitor with unset home country and Oslo-only photos (< 3 cells) must not trigger Kartverket.");

    // Inclusive boundary points inside Oslo box stay exempt individually.
    foreach (var boundaryPoint in new[]
    {
      new GeoPoint(59.82, 10.75),
      new GeoPoint(60.02, 10.75),
      new GeoPoint(59.91, 10.60),
      new GeoPoint(59.91, 10.90),
    })
    {
      Equal(CountryGazetteers.EvaluateEligibleCountries([boundaryPoint], adminRegions, "US").Count, 0,
          $"Boundary point {boundaryPoint} inside inclusive Oslo box must remain exempt for visitors.");
    }

    // Rule 2: Any Norwegian photo strictly outside Oslo box qualifies visitors immediately.
    foreach (var outsidePoint in new[]
    {
      new GeoPoint(59.819, 10.75),
      new GeoPoint(60.021, 10.75),
      new GeoPoint(59.91, 10.599),
      new GeoPoint(59.91, 10.901),
      Jotunheimen,
      Lofoten,
      Bergen,
    })
    {
      var eligible = CountryGazetteers.EvaluateEligibleCountries([OsloCenter, outsidePoint], adminRegions, "US");
      Check(eligible.Select(s => s.CountryCode).SequenceEqual(["NO"]),
          $"Visitor photo at {outsidePoint} outside Oslo metro box must qualify NO.");
    }

    // Rule 3: >= 3 distinct Norwegian MapCells qualifies even when every photo lies inside Oslo box.
    var twoOsloCells = new[]
    {
      new GeoPoint(59.85, 10.65), // cell (299, 53)
      new GeoPoint(59.95, 10.65), // cell (300, 53)
    };
    Equal(twoOsloCells.Select(p => MapCell.Of(p.Latitude, p.Longitude)).Distinct().Count(), 2, "Expected 2 distinct MapCells.");
    Equal(CountryGazetteers.EvaluateEligibleCountries(twoOsloCells, adminRegions, "DE").Count, 0,
        "2 distinct Norwegian MapCells inside Oslo box must not bypass exemption.");

    var threeOsloCells = new[]
    {
      new GeoPoint(59.85, 10.65), // cell (299, 53)
      new GeoPoint(59.85, 10.85), // cell (299, 54)
      new GeoPoint(59.95, 10.65), // cell (300, 53)
    };
    Equal(threeOsloCells.Select(p => MapCell.Of(p.Latitude, p.Longitude)).Distinct().Count(), 3, "Expected 3 distinct MapCells.");
    var threeCellResult = CountryGazetteers.EvaluateEligibleCountries(threeOsloCells, adminRegions, "DE");
    Check(threeCellResult.Select(s => s.CountryCode).SequenceEqual(["NO"]),
        "Photos spanning >= 3 distinct Norwegian MapCells must trigger NO gazetteer even inside Oslo box.");
  }

  private static void LocaleAndHomeCountryResolutionHandlesNorwegianTagsAndUnsetDatabase()
  {
    foreach (var norwegian in new[] { "nb", "nn", "no", "nb-NO", "nn-NO", "no-NO", "en-NO", "nb_NO", "en_US@rg=nozzzz", "nb-NO,nb;q=0.9,en-US;q=0.8", "en-US,en;q=0.9,nb;q=0.5" })
    {
      Check(CountryGazetteers.IsNorwegianLocale(norwegian), $"Expected '{norwegian}' to be detected as Norwegian locale.");
    }

    foreach (var nonNorwegian in new[] { null, "", "C.UTF-8", "en-US", "en-GB", "de-DE", "sv-SE", "da-DK", "fr-FR", "en-US;q=1.0,nb-NO;q=0.0" })
    {
      Check(!CountryGazetteers.IsNorwegianLocale(nonNorwegian), $"Expected '{nonNorwegian}' NOT to be detected as Norwegian locale.");
    }

    Equal(CountryGazetteers.ResolveUserCountryCode("NO", "en-US", "en-US", "US"), "NO", "Explicit homeCountry NO must win.");
    Equal(CountryGazetteers.ResolveUserCountryCode("US", "nb-NO", "nb-NO", "NO"), "US", "Explicit non-NO homeCountry must override Norwegian locale.");
    Equal(CountryGazetteers.ResolveUserCountryCode(null, "nb-NO,nb;q=0.9,en;q=0.8", "en-US", "US"), "NO", "Request Norwegian Accept-Language must resolve to NO.");
    Equal(CountryGazetteers.ResolveUserCountryCode(null, "en-US", "nn-NO", "NO"), "NO", "OS Norwegian culture/region must resolve to NO.");
    Equal(CountryGazetteers.ResolveUserCountryCode(null, "en-US", "en-US", "US"), "US", "Non-Norwegian request + OS locale must resolve to US.");
    Equal(CountryGazetteers.ResolveUserCountryCode(null, null, "", null), null, "Invariant/unset locale must return null rather than defaulting to NO.");

    // Unset days.homeCountry in SQLite must return null (not IntentSettings' calendar fallback of "NO").
    using var library = new PlacesTestLibrary();
    Check(CountryGazetteers.ReadExplicitHomeCountry(library.Path) is null,
        "Fresh library without a days.homeCountry row must return null from ReadExplicitHomeCountry.");
    library.Run("settings.set", new { key = "days.homeCountry", value = "NO" }, surface: "settings");
    Equal(CountryGazetteers.ReadExplicitHomeCountry(library.Path), "NO", "Stored days.homeCountry='NO' must be read.");
    library.Run("settings.set", new { key = "days.homeCountry", value = "SE" }, surface: "settings");
    Equal(CountryGazetteers.ReadExplicitHomeCountry(library.Path), "SE", "Updated days.homeCountry='SE' must be read.");
  }

  private static async Task CountryGazetteerSyncRespectsNetworkGuardDeduplicatesTracksSessionFailuresAndRefreshesOnCompletionAsync()
  {
    var root = TempDirectory("gazetteer-sync");
    try
    {
      var regionsDir = Path.Combine(root, "regions");
      Directory.CreateDirectory(regionsDir);
      File.WriteAllText(Path.Combine(regionsDir, "ne_10m_admin_1_fixture.geojson"), RegionsGeoJson(
          ("NOR-ALL", "Norway", "NO", "Norway", 58.0, 4.5, 71.5, 31.5)));
      using var library = new PlacesTestLibrary(index => new GeodataOptions(() => new GeodataFolders(Regions: regionsDir), index));
      library.Name(library.AddItem("2025-07-10T12:00:00", Jotunheimen.Latitude, Jotunheimen.Longitude));

      // 1. Network disabled (MINNEX_DISABLE_NETWORK=1) -> zero calls to pack manager.
      var offlinePackMgr = new FakeGazetteerPackManager();
      var offlineRefreshes = 0;
      using (var disabledSync = new CountryGazetteerSync(
          library.Path,
          library.Geodata,
          offlinePackMgr,
          networkEnabled: false,
          readHomeCountry: () => "US",
          onPacksInstalled: _ => { Interlocked.Increment(ref offlineRefreshes); return Task.CompletedTask; }))
      {
        var res = await disabledSync.CheckAsync(CancellationToken.None);
        Equal(res.StartedPacks.Count, 0, "Network-disabled sync must start zero packs.");
        Equal(offlinePackMgr.InstallCalls.Count, 0, "Network-disabled sync must never call InstallPackAsync.");
        Equal(offlineRefreshes, 0, "Network-disabled sync must not invoke refresh.");
      }

      // 2. Async background installs: installs all 3 NO packs, waits until ALL 3 finish before refreshing ONCE,
      //    and never re-triggers already installed or installing packs.
      var packMgr = new FakeGazetteerPackManager();
      var refreshCalls = 0;
      var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using (var sync = new CountryGazetteerSync(
          library.Path,
          library.Geodata,
          packMgr,
          networkEnabled: true,
          readHomeCountry: () => "US",
          onPacksInstalled: _ =>
          {
            Interlocked.Increment(ref refreshCalls);
            refreshed.TrySetResult();
            return Task.CompletedTask;
          },
          pollInterval: TimeSpan.FromMilliseconds(15)))
      {
        var first = await sync.CheckAsync(CancellationToken.None);
        Check(first.StartedPacks.SequenceEqual(["places-no-names", "places-no-addresses", "places-no-trails"]),
            $"Expected all 3 Kartverket packs started; got [{string.Join(", ", first.StartedPacks)}].");
        Equal(refreshCalls, 0, "Must not refresh while packs are still installing.");

        // Second check while still installing must NOT re-trigger InstallPackAsync.
        var during = await sync.CheckAsync(CancellationToken.None);
        Equal(during.StartedPacks.Count, 0, "Already installing packs must not be re-triggered.");
        Equal(packMgr.InstallCalls.Count, 3, "InstallPackAsync must still have been called only once per pack.");

        // Transition 1 of 3 to installed -> still wait for remaining 2 before refreshing.
        packMgr.SetState("places-no-names", "installed", "/packs/places-no-names");
        await Task.Delay(50);
        Equal(refreshCalls, 0, "Must wait for the remaining packs of the same country before refreshing.");

        // Finish remaining 2 -> watcher invokes onPacksInstalled exactly ONCE.
        packMgr.SetState("places-no-addresses", "installed", "/packs/places-no-addresses");
        packMgr.SetState("places-no-trails", "installed", "/packs/places-no-trails");
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await sync.Watching.WaitAsync(TimeSpan.FromSeconds(5));
        Equal(refreshCalls, 1, "Completion of Norway gazetteer batch must invoke refresh exactly once.");

        // Subsequent check after installation must not install or refresh again.
        var after = await sync.CheckAsync(CancellationToken.None);
        Equal(after.StartedPacks.Count, 0, "Installed packs must never be re-triggered.");
        Equal(packMgr.InstallCalls.Count, 3, "No further InstallPackAsync calls after completion.");
        Equal(refreshCalls, 1, "No redundant refreshes after completion.");
      }

      // 3. Session failure memory + partial success refresh: failed/needs-acceptance pack is never re-triggered
      //    this session, while the packs that succeeded still trigger refresh once the batch settles.
      var partialMgr = new FakeGazetteerPackManager();
      partialMgr.CustomInstallOutcomes["places-no-trails"] = new PackActionOutcome(false, "needs-acceptance", "License acceptance required.");
      var partialRefreshes = 0;
      var partialRefreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      using (var partialSync = new CountryGazetteerSync(
          library.Path,
          library.Geodata,
          partialMgr,
          networkEnabled: true,
          readHomeCountry: () => "US",
          onPacksInstalled: _ =>
          {
            Interlocked.Increment(ref partialRefreshes);
            partialRefreshed.TrySetResult();
            return Task.CompletedTask;
          },
          pollInterval: TimeSpan.FromMilliseconds(15)))
      {
        var first = await partialSync.CheckAsync(CancellationToken.None);
        Check(first.StartedPacks.SequenceEqual(["places-no-names", "places-no-addresses"]), "Valid packs must start despite one rejected pack.");
        Check(first.FailedPacks.SequenceEqual(["places-no-trails"]), "Rejected pack must be reported in FailedPacks.");

        partialMgr.SetState("places-no-names", "installed", "/packs/places-no-names");
        partialMgr.SetState("places-no-addresses", "installed", "/packs/places-no-addresses");
        await partialRefreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await partialSync.Watching.WaitAsync(TimeSpan.FromSeconds(5));
        Equal(partialRefreshes, 1, "Partial batch where remaining packs succeeded must still refresh geodata once.");

        // Next check in the same session must NOT retry places-no-trails.
        var retryCheck = await partialSync.CheckAsync(CancellationToken.None);
        Equal(retryCheck.StartedPacks.Count, 0, "Previously failed pack must not be retried this session.");
        Equal(partialMgr.InstallCalls.Count(id => id == "places-no-trails"), 1, "places-no-trails must only be attempted once this session.");
      }
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static async Task DetailedMapsAutomaticTriggersGazetteersEvenWhenNordicsStreetMapCoversAllCellsAndRenamesPlacesAsync()
  {
    var root = TempDirectory("gazetteer-detailedmaps");
    try
    {
      var regionsDir = Path.Combine(root, "regions");
      var streetsDir = Path.Combine(root, "streets");
      var namesPackDir = Path.Combine(root, "pack-places-no-names");
      Directory.CreateDirectory(regionsDir);
      Directory.CreateDirectory(streetsDir);
      Directory.CreateDirectory(namesPackDir);

      File.WriteAllText(Path.Combine(regionsDir, "ne_10m_admin_1_fixture.geojson"), RegionsGeoJson(
          ("NOR-ALL", "Norway", "NO", "Norway", 58.0, 4.5, 71.5, 31.5)));
      // Street map covers Jotunheimen so DetailedMaps.FindWanted() returns ZERO unmapped cells!
      WriteSinglePointStreetMap(Path.Combine(streetsDir, "nordics-z15.pmtiles"), Jotunheimen.Latitude, Jotunheimen.Longitude);
      // Fixture Kartverket SSR GML pack installed on demand.
      File.WriteAllText(
          Path.Combine(namesPackDir, "Basisdata_0000_Norge_4258_Stedsnavn_GML.gml"),
          PlaceNamesGml([PlacePoint(1001, "fjell", "Galdhøpiggen", Jotunheimen.Latitude, Jotunheimen.Longitude, "3434", "Lom", "34", "Innlandet")]));

      var namesInstalled = false;
      using var library = new PlacesTestLibrary(index => new GeodataOptions(
          () => new GeodataFolders(
              Names: namesInstalled ? namesPackDir : null,
              Regions: regionsDir,
              Maps: [streetsDir]),
          index));

      var mountainPhoto = library.AddItem("2025-07-15T14:00:00", Jotunheimen.Latitude, Jotunheimen.Longitude);
      library.Name(mountainPhoto);

      var packMgr = new FakeGazetteerPackManager { ImmediateInstalled = true };
      var derivations = new EngineDerivationRequests(library.Path);
      var refreshedCount = 0;
      using var gazetteers = new CountryGazetteerSync(
          library.Path,
          library.Geodata,
          packMgr,
          networkEnabled: true,
          readHomeCountry: () => "US",
          onPacksInstalled: async _ =>
          {
            namesInstalled = true;
            library.Geodata.Refresh();
            await library.Geodata.Namer.ConfigureAwait(false);
            PlacesNamedAgain.Request(library.Path, library.Geodata, derivations);
            Interlocked.Increment(ref refreshedCount);
          });

      using var http = new HttpClient(new ThrowingHttpHandler());
      using var maps = new DetailedMaps(
          Path.Combine(root, "detailed-state"),
          library.Path,
          library.Geodata,
          http,
          gazetteers: gazetteers);

      // With Automatic=false, Status() checks areas (finds 0 unmapped because nordics-z15 covers Jotunheimen)
      // and must NOT trigger country gazetteer downloads.
      var offStatus = await SettleAsync(maps);
      Equal(offStatus.State, DetailedMaps.None, "Covered Norwegian cell should have no unmapped Protomaps offer.");
      Equal(packMgr.InstallCalls.Count, 0, "With Automatic=false, gazetteers must never be installed.");

      // Turn Automatic=true: even though FindWanted() returns 0 cells (no Protomaps HTTP requests!),
      // DetailedMaps must still evaluate country gazetteers against all library photo coordinates,
      // install places-no-*, refresh GeodataService, and request PlacesNamedAgain!
      maps.SetAutomatic(true);
      var autoStatus = await SettleAsync(maps);
      Equal(autoStatus.State, DetailedMaps.None, "Covered cell stays None with zero Protomaps downloads.");
      Check(packMgr.InstallCalls.SequenceEqual(["places-no-names", "places-no-addresses", "places-no-trails"]),
          $"Automatic detailed maps must install Norway gazetteer packs even when street map covers cell; got [{string.Join(", ", packMgr.InstallCalls)}].");
      Equal(refreshedCount, 1, "Gazetteer install must refresh GeodataService and request PlacesNamedAgain.");

      // Verify PlacesNamedAgain actually queued a place_names derivation for the mountain photo!
      var pending = library.Rows("SELECT derivation, reason FROM engine_requests;");
      Check(pending.Any(row => row.StartsWith(EngineDerivationRequests.PlaceNames + "|", StringComparison.Ordinal)),
          $"PlacesNamedAgain must queue a place_names re-naming request after Kartverket installs; got [{string.Join(", ", pending)}].");

      // Re-running NamePlaces now uses the refreshed Kartverket SSR register and names the mountain peak!
      library.Name(mountainPhoto);
      var featureName = library.Scalar<string?>("SELECT feature_name FROM item_places WHERE minnex_item_id = $id;", ("$id", mountainPhoto));
      Equal(featureName, "Galdhøpiggen", "Photo must be re-named with official Kartverket mountain peak name after gazetteer refresh.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static async Task<DetailedMapsStatus> SettleAsync(DetailedMaps maps)
  {
    var status = maps.Status();
    for (var round = 0; round < 10; round++)
    {
      var working = maps.Working;
      if (working.IsCompleted && status.State is not (DetailedMaps.Checking or DetailedMaps.Downloading))
      {
        break;
      }

      await working.WaitAsync(TimeSpan.FromSeconds(20));
      status = maps.Status();
    }

    return status;
  }

  private static void WriteSinglePointStreetMap(string path, double lat, double lon)
  {
    var cell = MapCell.Of(lat, lon);
    var tiles = new Dictionary<(int, int, int), byte[]>();
    foreach (var (pLat, pLon) in new[] { (lat, lon), (cell.Lat, cell.Lon) })
    {
      var (x, y) = PmTilesArchive.TileOf(pLat, pLon, MapLabels.LabelZoom);
      tiles[(MapLabels.LabelZoom, x, y)] = VectorTile(MapLabels.LabelZoom, x, y, ("places", [Point(1, lat, lon, ("name", "Lom"), ("kind", "locality"), ("kind_detail", "town"))]));
    }

    WritePmTiles(path, tiles, 0, 15, (4, 54.4, 31.7, 71.3));
  }

  private sealed class ThrowingHttpHandler : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new InvalidOperationException($"Unexpected HTTP request during covered-cell gazetteer test: {request.RequestUri}");
  }

  private sealed class FakeGazetteerPackManager : IPackManager
  {
    public bool Reachable { get; set; } = true;
    public bool ImmediateInstalled { get; set; }
    public ConcurrentDictionary<string, ManagedPackInfo> Packs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, PackActionOutcome> CustomInstallOutcomes { get; } = new(StringComparer.Ordinal);
    public List<string> InstallCalls { get; } = [];

    public void SetState(string packId, string state, string? folder = null)
    {
      Packs[packId] = new ManagedPackInfo(packId, state, folder, state == "installed" ? 100 : 50, 100, 100, "CC-BY-4.0", null);
    }

    public Task<ManagedPackListing> ListPacksAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new ManagedPackListing(
            Reachable,
            Reachable ? NodePacks.Running : NodePacks.NotRunning,
            Reachable ? null : "Minnex Node is not running.",
            Reachable ? Packs.Values.ToArray() : Array.Empty<ManagedPackInfo>()));

    public Task<PackActionOutcome> InstallPackAsync(string packId, CancellationToken cancellationToken)
    {
      InstallCalls.Add(packId);
      if (CustomInstallOutcomes.TryGetValue(packId, out var custom))
      {
        return Task.FromResult(custom);
      }

      if (!Reachable)
      {
        return Task.FromResult(new PackActionOutcome(false, "unavailable", "Minnex Node is not running."));
      }

      if (ImmediateInstalled)
      {
        SetState(packId, "installed", "/packs/" + packId);
        return Task.FromResult(new PackActionOutcome(true, "installed"));
      }

      SetState(packId, "installing");
      return Task.FromResult(new PackActionOutcome(true, "installing"));
    }

    public Task<PackActionOutcome> CancelInstallAsync(string packId, CancellationToken cancellationToken) =>
        Task.FromResult(new PackActionOutcome(true, "not-installed"));

    public Task<PackActionOutcome> RemovePackAsync(string packId, CancellationToken cancellationToken) =>
        Task.FromResult(new PackActionOutcome(true, "not-installed"));

    public Task<PackStoreLocation?> GetPackLocationAsync(CancellationToken cancellationToken) =>
        Task.FromResult<PackStoreLocation?>(new PackStoreLocation("/packs", 0));

    public Task<PackActionOutcome> MovePackLocationAsync(string targetPath, CancellationToken cancellationToken) =>
        Task.FromResult(new PackActionOutcome(true, "moving"));
  }
}
