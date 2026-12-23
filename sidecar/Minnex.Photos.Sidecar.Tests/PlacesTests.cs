using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GeodataTestSupport;

/// <summary>
/// The place stages and queries: naming each minnex item's effective location, whose place it was
/// taken at, user places and places given by the user, inferred places from the moment an item was
/// taken, the Places and Whose place filters, the place part of the photo view, and map clusters.
/// </summary>
internal static class PlacesTests
{
  private static (double Lat, double Lon) Town => GeodataTests.Town;
  private static (double Lat, double Lon) Suburb => GeodataTests.Suburb;
  private static (double Lat, double Lon) Farmland => GeodataTests.Farmland;
  private static (double Lat, double Lon) Hillside => GeodataTests.Hillside;

  public static async Task RunAsync()
  {
    try
    {
      await RunTestsAsync();
    }
    finally
    {
      PlacesTestLibrary.DeleteFixtureWorld();
    }
  }

  private static async Task RunTestsAsync()
  {
    StageContractsJoinTheImportGraph();
    NamesEffectiveLocationsWithTheirHierarchy();
    KeepsAnUnchangedPlaceAndNamesAMovedOne();
    PlacesNamedByEarlierRulesOrFromOtherMapsAreToldApart();
    LeavesAnItemWhoseInputsChangedDuringTheBatch();
    NamesThroughMergedMinnexItems();
    UserPlacesAndPlacesGivenByTheUser();
    FindsWhosePlaceFromHomesAndWorkplaces();
    ResolvesWhosePlaceByMonthWithDynamicAdultNamingAndMePriority();
    HomeLabelTests.Run();
    InfersPlacesFromPhotosMinutesApart();
    StandInAndFileTimesInferOnlyFromCopies();
    SavedImagesKeepTheirPlaceAsContextOnly();
    APhotoWithGpsArrivingLaterPlacesItsNeighbours();
    InfersFromVisitsAndRoutesAndHonoursNotHere();
    AMovedPhotoLeavesThePhotosItPlaced();
    await PlaceFacetsFollowTheHierarchyAsync();
    DetailPartSaysWhereAndHow();
    MapIndexFollowsThePlaceStages();
    NamePlacesOpenLaneSurvivesGeodataReloadAndRetiredHandleDisposal();
    MapClusters();
    await PlaceRoutesAsync();
    Console.WriteLine("Places tests passed.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static string Stamp(int year, int month, int day, int hour, int minute, int second = 0) =>
      new DateTime(year, month, day, hour, minute, second).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

  private static void StageContractsJoinTheImportGraph()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var dag = new PipelineDagResolver(registry).Resolve(new PipelineDagResolutionRequest(new[]
    {
      PipelineReferenceStages.DiscoveryStageId,
      PipelineReferenceStages.MetadataExtractionStageId,
      PipelineReferenceStages.ResolveMetadataStageId,
      PipelineReferenceStages.NamePlacesStageId,
      PipelineReferenceStages.PlaceInTimeStageId,
    }));
    Require(dag.Edges.Any(edge => edge.FromStageId == PipelineReferenceStages.ResolveMetadataStageId && edge.ToStageId == PipelineReferenceStages.NamePlacesStageId), "Naming follows resolution per item.");
    Require(dag.Edges.Any(edge => edge.FromStageId == PipelineReferenceStages.NamePlacesStageId && edge.ToStageId == PipelineReferenceStages.PlaceInTimeStageId && edge.FieldName == PipelineReferenceStages.AtPlacesField), "Inference follows naming, so the GPS photos it reads are named.");
    var naming = registry.GetStage(PipelineReferenceStages.NamePlacesStageId);
    var inference = registry.GetStage(PipelineReferenceStages.PlaceInTimeStageId);
    Require(naming.ExecutionClass == PipelineExecutionClass.ProviderBound && inference.ExecutionClass == PipelineExecutionClass.ConvergenceSweep && inference.ScopePolicy == ScopePolicy.SelectedPlusNeighbors, "Naming is provider-bound over local data; inference is a sweep over the selected items and their neighbours.");
  }

  private static void NamesEffectiveLocationsWithTheirHierarchy()
  {
    using var library = new PlacesTestLibrary();
    var town = library.AddItem(Stamp(2021, 5, 17, 14, 3, 22), Town.Lat, Town.Lon);
    var none = library.AddItem(Stamp(2021, 5, 17, 14, 5));
    var sea = library.AddItem(Stamp(2021, 5, 17, 14, 6), 66.0, 2.0);
    var nullIsland = library.AddItem(Stamp(2021, 5, 17, 14, 7), 0, 0);
    var results = library.Name(town, none, sea, nullIsland);

    Require(results.Count == 4 && results.All(result => result.Result.Success), "Every item completes, with or without a location.");
    Require(results[0].Result.OutputFields!["place_id"] == "no:municipality:0301/local-area:03010101" && results[0].Result.OutputFields!["at_places"] == "0", "A named item gives its place and its whose-place count.");
    Require(!results[1].Result.OutputFields!.ContainsKey("place_id") && results[1].Result.OutputFields!["at_places"] == "0", "An item without a location completes without a place, so inference can follow it.");
    Require(!results[3].Result.OutputFields!.ContainsKey("place_id"), "0, 0 is not a position.");
    Require(
        library.Rows("SELECT place_source, own_position, context_only, place_id, address, place_how, derived_by, data_version IS NOT NULL FROM item_places WHERE minnex_item_id = $id;", ("$id", town))
            .SequenceEqual(["gps|1|0|no:municipality:0301/local-area:03010101|Storgata 5|local area|name_places|1"]),
        "A GPS item has its place, street address, rule and the geodata it was named from.");
    Require(
        library.Rows("SELECT id, level, kind, label, name, coalesce(parent_id, '-'), country, coalesce(country_code, '-') FROM places WHERE id IN ('country:NO', 'admin1:NOR-TEST', 'no:municipality:0301', 'no:municipality:0301/local-area:03010101') ORDER BY level, id;")
            .SequenceEqual([
              "country:NO|country|named|Norway|Norway|-|Norway|NO",
              "admin1:NOR-TEST|county|named|Testregion|Testregion|country:NO|Norway|NO",
              "no:municipality:0301/local-area:03010101|local|named|Sentrum|Sentrum, Oslo|no:municipality:0301|Norway|NO",
              "no:municipality:0301|town|named|Oslo|Oslo|admin1:NOR-TEST|Norway|NO",
            ]),
        $"The hierarchy is stored with ids from the source datasets: {string.Join("; ", library.Rows("SELECT id, level, name, parent_id FROM places ORDER BY id;"))}.");
    Require(library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", sea)) == "area:66.0,2.0"
            && library.Scalar<string>("SELECT level || '|' || kind || '|' || country FROM places WHERE id = 'area:66.0,2.0';") == "unnamed_area|unnamed_area|Unnamed areas",
        "A position nothing names is an unnamed area.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_places WHERE minnex_item_id IN ($a, $b);", ("$a", none), ("$b", nullIsland)) == 0, "Items without a position have no place row.");
    Require(
        library.Rows("SELECT label, total FROM subtask_counts WHERE subtask_id = 'subtask_name_places' AND counter = 'place_source' ORDER BY label;").SequenceEqual(["gps|2", "none|2"]),
        "The subtask counts items by where their location came from, and those without one.");
    Require(library.Changes.Items.Order().SequenceEqual(new[] { town, sea }.Order()) && library.Changes.Published.All(change => change.Cause == LibraryChangeCause.Import && change.Dimensions!.SequenceEqual(PlaceFacetSources.Dimensions)),
        "The items whose place changed are published after the commit, with the place dimensions.");
  }

  /// <summary>
  /// The places named by earlier naming rules and those named from other maps or place registers are named again, told
  /// apart, so the work of each says why: new rules for the one, new maps for the other.
  /// </summary>
  private static void PlacesNamedByEarlierRulesOrFromOtherMapsAreToldApart()
  {
    using var library = new PlacesTestLibrary();
    var current = library.AddItem(Stamp(2021, 5, 17, 14, 3), Town.Lat, Town.Lon);
    var earlierRules = library.AddItem(Stamp(2021, 5, 17, 14, 4), Suburb.Lat, Suburb.Lon);
    var otherMaps = library.AddItem(Stamp(2021, 5, 17, 14, 5), Farmland.Lat, Farmland.Lon);
    library.Name(current, earlierRules, otherMaps);
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT data_version) FROM item_places;") == 1, "The places are named from the geodata of now.");
    library.Execute("UPDATE item_places SET data_version = $version WHERE minnex_item_id = $id;", ("$version", PlaceDerivation.GeodataVersion(library.Geodata, PlaceNamer.RulesVersion - 1)), ("$id", earlierRules));
    library.Execute("UPDATE item_places SET data_version = 'maps_of_before' WHERE minnex_item_id = $id;", ("$id", otherMaps));
    using var connection = library.Open();
    var (byRules, fromGeodata) = PlaceDerivation.NamedByOtherVersions(connection, library.Geodata);
    Require(byRules.SequenceEqual(new[] { earlierRules }) && fromGeodata.SequenceEqual(new[] { otherMaps }), "A place named by earlier rules and one named from other maps are told apart.");

    // A request of this check that waited for a job keeps only the photos that are still named from other versions.
    var all = new[] { current, earlierRules, otherMaps };
    var maps = EngineReason.ForLibrary(EngineReason.MapDataTopic);
    var rules = EngineReason.ForRules(EngineDerivationRequests.PlaceNames, "place_naming", PlaceNamer.RulesVersion);
    Require(
        PlacesNamedAgain.StillNeeded(library.Path, library.Geodata, EngineDerivationRequests.PlaceNames, maps, all).SequenceEqual(new[] { earlierRules, otherMaps }),
        "A photo named from the geodata of now is not named again by a request for other maps.");
    Require(
        PlacesNamedAgain.StillNeeded(library.Path, library.Geodata, EngineDerivationRequests.PlaceNames, rules, new[] { current }).Count == 0,
        "A photo named by the rules of now is not named again by a request for other rules.");
    Require(
        PlacesNamedAgain.StillNeeded(library.Path, library.Geodata, EngineDerivationRequests.PlaceNames, EngineReason.ForImport("job_places", EngineDerivationRequests.PlaceNames), all).SequenceEqual(all)
            && PlacesNamedAgain.StillNeeded(library.Path, library.Geodata, EngineDerivationRequests.DaysAndTrips, maps, all).SequenceEqual(all),
        "A request for another reason or another derivation keeps every photo.");
  }

  private static void KeepsAnUnchangedPlaceAndNamesAMovedOne()
  {
    using var library = new PlacesTestLibrary();
    var item = library.AddItem(Stamp(2021, 5, 17, 14, 3), Farmland.Lat, Farmland.Lon);
    library.Name(item);
    var first = library.Scalar<string>("SELECT derived_at || '|' || place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", item));
    library.Changes.Clear();
    library.Name(item);
    Require(library.Scalar<string>("SELECT derived_at || '|' || place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", item)) == first && !library.Changes.Published.Any(), "An item whose inputs did not change keeps its row and publishes nothing.");

    library.Execute("UPDATE minnex_items SET latitude = $lat, longitude = $lon WHERE id = $id;", ("$lat", Hillside.Lat), ("$lon", Hillside.Lon), ("$id", item));
    library.Name(item);
    Require(library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", item)).EndsWith("/local-area:30010204", StringComparison.Ordinal) && library.Changes.Items.Contains(item), "A new position is named again.");

    // The derivation itself does not look up an unchanged position again.
    var records = PlaceRecords.Empty;
    var lookups = 0;
    var inputs = new PlaceItemInputs(item, 1, StoryCaptureTime.None, new GeoPoint(Town.Lat, Town.Lon), null, null, false, null, null, null, null, null);
    PlaceNaming? Name(double lat, double lon)
    {
      lookups++;
      return PlaceNamer.UnnamedArea(lat, lon);
    }

    var derived = PlaceDerivation.Derive(inputs, records, Name, "v1", PlaceDerivation.NamePlaces);
    var again = PlaceDerivation.Derive(inputs with { StoredInputs = derived.Row!.Inputs, StoredDataVersion = "v1" }, records, Name, "v1", PlaceDerivation.NamePlaces);
    Require(lookups == 1 && again.RowIsCurrent && again.Row is null, "The same inputs and geodata need no lookup.");
    PlaceDerivation.Derive(inputs with { StoredInputs = derived.Row!.Inputs, StoredDataVersion = "v0" }, records, Name, "v1", PlaceDerivation.NamePlaces);
    Require(lookups == 2, "New geodata names the position again.");
  }

  private static void LeavesAnItemWhoseInputsChangedDuringTheBatch()
  {
    using var library = new PlacesTestLibrary();
    var item = library.AddItem(Stamp(2021, 5, 17, 14, 3), Town.Lat, Town.Lon);
    using var lane = library.NamePlaces.OpenLane(new StageLaneContext(library.Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, PipelineExecutionClass.ProviderBound, default, 0, (_, _) => { }));
    var commit = lane.ExecuteBatch(PlacesTestLibrary.WorkItems([item]), CancellationToken.None);
    library.Run("setPlace", new { location = new { lat = Farmland.Lat, lon = Farmland.Lon } }, [item]);
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();
    Require(results.Count == 0 && library.Scalar<long>("SELECT COUNT(*) FROM item_places;") == 0, "An item whose place the user set during the batch gets no result and returns to be named again.");
  }

  private static void NamesThroughMergedMinnexItems()
  {
    using var library = new PlacesTestLibrary();
    var survivor = library.AddItem(Stamp(2021, 5, 17, 14, 3), Town.Lat, Town.Lon);
    library.Execute("INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ('minnex_item_retired', $id, '2026-01-01T00:00:00.000Z');", ("$id", survivor));
    var results = PipelineEngineTestSupport.RunLaneBatch(library.NamePlaces, library.Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, [new PipelineWorkItem("work_alias", 0, null, null, "minnex_item_retired")], default);
    Require(results.Single().Result.MinnexItemId == survivor && library.Scalar<long>("SELECT COUNT(*) FROM item_places WHERE minnex_item_id = $id;", ("$id", survivor)) == 1, "A work item of a merged minnex item names the minnex item it joined.");
  }

  private static void UserPlacesAndPlacesGivenByTheUser()
  {
    using var library = new PlacesTestLibrary();
    var nordby = North(Suburb.Lat, Suburb.Lon, 100);
    var cafe = library.Run("venues.add", new { name = "Café", kind = "cafe", location = new { lat = nordby.Lat, lon = nordby.Lon }, radius = 60, town = "Nordby" }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    var atCafe = library.AddItem(Stamp(2021, 5, 17, 14, 3), North(nordby.Lat, nordby.Lon, 20).Lat, nordby.Lon);
    var outside = library.AddItem(Stamp(2021, 5, 17, 14, 4), North(nordby.Lat, nordby.Lon, 90).Lat, nordby.Lon);
    var given = library.AddItem(Stamp(2021, 5, 17, 14, 5));
    var spot = library.AddItem(Stamp(2021, 5, 17, 14, 6));
    var addressed = library.AddItem(Stamp(2021, 5, 17, 14, 7), Farmland.Lat, Farmland.Lon);
    library.Run("setPlace", new { location = new { lat = Town.Lat, lon = Town.Lon } }, [given]);
    var spotId = library.Run("setPlace", new { location = new { lat = Town.Lat, lon = Town.Lon }, name = "Our spot" }, [spot]).Created["userPlaceId"]!.GetValue<string>();
    library.Run("setPlace", new { location = new { lat = Town.Lat, lon = Town.Lon }, address = "Kaia 1" }, [addressed]);
    library.Name(atCafe, outside, given, spot, addressed);

    Require(library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", atCafe)) == cafe, "A GPS photo within a user place's radius takes the user place.");
    Require(library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", outside)) == "no:municipality:3001/post-town:Nordby", "Beyond the radius the photo keeps its named place.");
    Require(
        library.Scalar<string>("SELECT level || '|' || kind || '|' || label || '|' || name || '|' || parent_id || '|' || country_code FROM places WHERE id = $id;", ("$id", cafe))
            == "user_place|venue|Café|Café, Nordby|no:municipality:3001|NO",
        "A user place is a place record named \"Name, Town\" under the town at its pin.");
    Require(
        library.Scalar<string>("SELECT place_source || '|' || place_id || '|' || coalesce(address, '-') || '|' || coalesce(feature_name, '-') FROM item_places WHERE minnex_item_id = $id;", ("$id", given))
            == "user|no:municipality:0301/local-area:03010101|-|-",
        "A place given by the user is named by the geocoder and keeps only the address saved with it.");
    Require(library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", spot)) == spotId
            && library.Scalar<string>("SELECT kind || '|' || name FROM places WHERE id = $id;", ("$id", spotId)) == "spot|Our spot, Oslo",
        "A spot the user named is the item's place, under the town at its position.");
    Require(library.Scalar<string>("SELECT place_source || '|' || address FROM item_places WHERE minnex_item_id = $id;", ("$id", addressed)) == "user|Kaia 1", "The user's place wins over the camera's GPS with the address the user gave.");

    // A place the user picked by its id, where no photo was named before, gets its record and the places above it.
    const string hillsidePlace = "no:municipality:3001/local-area:30010204";
    var picked = library.AddItem(Stamp(2021, 5, 17, 14, 8));
    library.Run("setPlace", new { location = new { lat = Hillside.Lat, lon = Hillside.Lon }, placeId = hillsidePlace }, [picked]);
    library.Name(picked);
    Require(
        library.Scalar<string>("SELECT place_id || '|' || coalesce(address, '-') || '|' || coalesce(feature_name, '-') FROM item_places WHERE minnex_item_id = $id;", ("$id", picked)) == $"{hillsidePlace}|-|-"
            && library.Scalar<string>("SELECT parent_id FROM places WHERE id = $id;", ("$id", hillsidePlace)) == "no:municipality:3001"
            && library.Scalar<long>("SELECT COUNT(*) FROM places WHERE id = 'no:municipality:3001';") == 1,
        "A place picked by its id keeps it, and naming its position writes the records it needs.");

    library.Run("clearPlace", targets: [addressed]);
    library.Name(addressed);
    Require(library.Scalar<string>("SELECT place_source || '|' || place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", addressed)) == "gps|no:municipality:3001/name:102", "Put back returns the GPS and its place.");
    library.Run("clearPlace", targets: [given]);
    library.Name(given);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_places WHERE minnex_item_id = $id;", ("$id", given)) == 0, "Without GPS, Put back leaves no place.");

    // FromUserPlace does not duplicate town when the user place name already contains it as a word/segment (case-insensitive),
    // while still appending town when only a compound prefix matches.
    var addrNamed = library.Run("venues.add", new { name = "Storgata 5, 0155 Oslo, Norway", kind = "other", location = new { lat = Town.Lat, lon = Town.Lon }, radius = 60, address = "Storgata 5, 0155 Oslo" }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    var commaTown = library.Run("venues.add", new { name = "Sentrum, Oslo", kind = "other", location = new { lat = Town.Lat, lon = Town.Lon }, radius = 60 }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    var compoundStreet = library.Run("venues.add", new { name = "Nordbyveien 12", kind = "other", location = new { lat = nordby.Lat, lon = nordby.Lon }, radius = 60, town = "Nordby" }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    var streetWithTown = library.Run("venues.add", new { name = "Nordbyveien 5, 1400 Nordby", kind = "other", location = new { lat = nordby.Lat, lon = nordby.Lon }, radius = 60, town = "Nordby" }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    var townNaming = new PlaceNaming("no:municipality:0301", "Oslo", null, "Oslo", "Oslo", "Norway", "NO", null, null, null, false, [new PlaceEntity("no:municipality:0301", PlaceLevels.Town, "Oslo", "country:NO", "NO", Town.Lat, Town.Lon)]);
    var nordbyNaming = new PlaceNaming("no:municipality:3001", "Fjellkommune", null, "Fjellkommune", "Testfylke", "Norway", "NO", null, null, null, false, [new PlaceEntity("no:municipality:3001", PlaceLevels.Town, "Fjellkommune", "country:NO", "NO", nordby.Lat, nordby.Lon)]);
    Require(PlaceRecordRow.FromUserPlace(new UserPlaceRecord(addrNamed, "Storgata 5, 0155 Oslo, Norway", "other", Town.Lat, Town.Lon, 60, "Storgata 5, 0155 Oslo", null, null), townNaming).Name == "Storgata 5, 0155 Oslo, Norway",
        "FromUserPlace must not append town when the full address already contains town as a word.");
    Require(PlaceRecordRow.FromUserPlace(new UserPlaceRecord(commaTown, "Sentrum, Oslo", "other", Town.Lat, Town.Lon, 60, null, null, null), townNaming).Name == "Sentrum, Oslo",
        "FromUserPlace must not append town when 'Local, Town' already ends with town.");
    Require(PlaceRecordRow.FromUserPlace(new UserPlaceRecord("u_lower", "oslo sentrum", "other", Town.Lat, Town.Lon, 60, null, null, null), townNaming).Name == "oslo sentrum",
        "FromUserPlace town check must be case-insensitive.");
    Require(PlaceRecordRow.FromUserPlace(new UserPlaceRecord(streetWithTown, "Nordbyveien 5, 1400 Nordby", "other", nordby.Lat, nordby.Lon, 60, null, "Nordby", null), nordbyNaming).Name == "Nordbyveien 5, 1400 Nordby",
        "FromUserPlace must scan past compound prefixes to detect a later whole-word town match.");
    Require(PlaceRecordRow.FromUserPlace(new UserPlaceRecord(compoundStreet, "Nordbyveien 12", "other", nordby.Lat, nordby.Lon, 60, null, "Nordby", null), nordbyNaming).Name == "Nordbyveien 12, Nordby",
        "FromUserPlace must still append town when town only appears as a prefix inside a compound street name.");
  }

  private static void FindsWhosePlaceFromHomesAndWorkplaces()
  {
    using var library = new PlacesTestLibrary();
    var anna = library.Person("Anna Berg");
    var ben = library.Person("Ben Dahl");
    var home = library.Run("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01", to = "2022-12", stays = new[] { new { personId = ben, from = "2020-01", to = "2022-12" } } }, [anna]).Created["homeId"]!.GetValue<string>();
    var work = library.Run("workplaces.add", new { name = "Gard AS", offices = new[] { new { location = new { lat = Farmland.Lat, lon = Farmland.Lon } } }, people = new[] { new { personId = anna, from = "2021-01" } } }).Created["workplaceId"]!.GetValue<string>();
    var site = library.Scalar<string>("SELECT id FROM workplace_sites WHERE workplace_id = $id;", ("$id", work));
    var atHome = library.AddItem(Stamp(2021, 5, 17, 14, 3), North(Town.Lat, Town.Lon, 50).Lat, Town.Lon);
    var before = library.AddItem(Stamp(2019, 5, 17, 14, 3), Town.Lat, Town.Lon);
    var undated = library.AddItem(null, Town.Lat, Town.Lon);
    var atWork = library.AddItem(Stamp(2021, 6, 1, 10, 0), Farmland.Lat, Farmland.Lon);
    var beforeStint = library.AddItem(Stamp(2020, 6, 1, 10, 0), Farmland.Lat, Farmland.Lon);
    var results = library.Name(atHome, before, undated, atWork, beforeStint);
    Require(library.Rows("SELECT minnex_item_id, target_kind, target_id, inferred FROM item_at_places ORDER BY minnex_item_id, seq;").SequenceEqual([$"{atHome}|home|{home}|0", $"{atWork}|workplace_site|{site}|0"]), "Items are at the home in its period and at the workplace in its people's stints.");
    Require(results[0].Result.OutputFields!["at_places"] == "1", "The stage gives the whose-place count.");

    using (var connection = library.Open())
    {
      var labels = WhosePlaceLabels.Load(connection);
      Require(labels[home].Label == "At Anna and Ben’s place" && labels[home].Period == "2020–2022" && labels[site].Label == "At Gard AS", $"Labels name the adults and the workplace: {labels[home].Label}, {labels[site].Label}.");
    }

    Require(WhosePlaceLabels.Period("2017-03", "2017-09") == "2017" && WhosePlaceLabels.Period("2017-03", null) == "2017–now" && WhosePlaceLabels.Period(null, "2005-12") == "?–2005", "A period within one year names the year once.");

    library.Run("people.setMe", targets: [anna], surface: "people_page");
    using (var connection = library.Open())
    {
      var labels = WhosePlaceLabels.Load(connection);
      Require(labels[home].Label == "At home" && labels[site].Label == "At work · Gard AS", "The user's own places are home and work.");
    }

    // A moved home: its old items leave it, the items within its new radius join it.
    var far = library.AddItem(Stamp(2021, 6, 1, 10, 0), Hillside.Lat, Hillside.Lon);
    library.Name(far);
    var moved = library.Run("homes.update", new { location = new { lat = Farmland.Lat, lon = Farmland.Lon } }, [home]);
    using (var connection = library.Open())
    {
      var scope = PlaceChangeScope.Of(connection, moved.ChangeSetId!)!.MinnexItemIds;
      Require(scope.Contains(atHome) && scope.Contains(atWork) && !scope.Contains(before) && !scope.Contains(far), $"A moved home concerns the items at it and around its new spot, not those around its old spot it never held: {string.Join(", ", scope)}.");
    }

    library.Name(atHome, atWork);
    Require(library.Rows("SELECT minnex_item_id, target_kind FROM item_at_places ORDER BY minnex_item_id, seq;").SequenceEqual([$"{atWork}|home", $"{atWork}|workplace_site"]), "Home records come before workplace places, and the moved home takes the items in its radius.");
  }

  private static void ResolvesWhosePlaceByMonthWithDynamicAdultNamingAndMePriority()
  {
    using var library = new PlacesTestLibrary();
    var grandpa = library.Person("Olav Lund");
    var grandma = library.Person("Maren Lund");
    var dad = library.Person("Erik Lund");
    var me = library.Person("Sander Lund");
    var teen = library.Person("Nora Berg");
    var unagedChild = library.Person("Lukas Dahl");
    library.Run("people.update", new { born = "1925-02-01", died = "1999-04-30" }, [grandpa], surface: "person_page");
    library.Run("people.update", new { born = "1928-06-15", died = "1999-09-10" }, [grandma], surface: "person_page");
    library.Run("people.update", new { born = "1950-03-10" }, [dad], surface: "person_page");
    library.Run("people.update", new { born = "1978-05-10" }, [me], surface: "person_page");
    library.Run("people.update", new { born = "1995-07-01" }, [teen], surface: "person_page");
    library.Run("links.add", new { kind = "child" }, [unagedChild, dad], surface: "person_page");
    library.Run("people.setMe", targets: [me], surface: "people_page");

    // Multi-generation family home at Fjellveien 12:
    // - Grandpa & Grandma: 1948-01..1999-04
    // - Dad: 1950-03..1970-06 (child) AND 1981-04..2016-04 (returns as adult!)
    // - Me: 2002-01..2016-04 (co-resident, NOT first stay)
    var familyHome = library.Run("homes.add", new
    {
      kind = "home",
      label = "Fjellveien 12",
      location = new { lat = Town.Lat, lon = Town.Lon },
      stays = new object[]
      {
        new { personId = grandpa, from = "1948-01", to = "1999-04" },
        new { personId = grandma, from = "1948-01", to = "1999-04" },
        new { personId = dad, from = "1950-03", to = "1970-06" },
        new { personId = dad, from = "1981-04", to = "2016-04" },
        new { personId = me, from = "2002-01", to = "2016-04" },
      },
    }).Created["homeId"]!.GetValue<string>();

    // Overlapping second home at the same coordinates for another person (created first in seq if checked, but me's home must win!).
    var otherAtSameSpot = library.Run("homes.add", new
    {
      kind = "home",
      label = "Annex",
      location = new { lat = Town.Lat, lon = Town.Lon },
      from = "2000-01",
      to = "2020-12",
    }, [teen]).Created["homeId"]!.GetValue<string>();

    // Minor-only stay home and link-fallback home (unagedChild has no born date, linked as child of dad).
    var minorOnlyHome = library.Run("homes.add", new
    {
      kind = "home",
      label = "Boarding House",
      location = new { lat = Suburb.Lat, lon = Suburb.Lon },
      from = "2010-01",
      to = "2012-12",
    }, [teen]).Created["homeId"]!.GetValue<string>();
    var linkFallbackHome = library.Run("homes.add", new
    {
      kind = "home",
      label = "Parkveien 4",
      location = new { lat = Hillside.Lat, lon = Hillside.Lon },
      stays = new object[]
      {
        new { personId = dad, from = "1990-01", to = "1995-12" },
        new { personId = unagedChild, from = "1990-01", to = "1995-12" },
      },
    }).Created["homeId"]!.GetValue<string>();

    var gapOnlyHome = library.Run("homes.add", new
    {
      kind = "home",
      label = "Strandveien 22",
      location = new { lat = Farmland.Lat, lon = Farmland.Lon },
      stays = new object[]
      {
        new { personId = dad, from = "1950-03", to = "1970-06" },
        new { personId = dad, from = "1981-04", to = "2016-04" },
      },
    }).Created["homeId"]!.GetValue<string>();

    var p1955 = library.AddItem(Stamp(1955, 6, 10, 12, 0), Town.Lat, Town.Lon);
    var p1975Gap = library.AddItem(Stamp(1975, 6, 10, 12, 0), Town.Lat, Town.Lon);
    var p1985 = library.AddItem(Stamp(1985, 6, 10, 12, 0), Town.Lat, Town.Lon);
    var p2005 = library.AddItem(Stamp(2005, 6, 10, 12, 0), Town.Lat, Town.Lon);
    var p2011Minor = library.AddItem(Stamp(2011, 6, 10, 12, 0), Suburb.Lat, Suburb.Lon);
    var p1992Link = library.AddItem(Stamp(1992, 6, 10, 12, 0), Hillside.Lat, Hillside.Lon);
    library.Name(p1955, p1975Gap, p1985, p2005, p2011Minor, p1992Link);

    using (var connection = library.Open())
    {
      var labels = WhosePlaceLabels.Load(connection);
      // 1955: Grandpa (30) + Grandma (27) are adults; Dad (5) is minor -> "At Maren and Olav’s place"
      Require(WhosePlaceLabels.LabelAt(labels, familyHome, Minnex.Photos.Sidecar.People.MonthNumber.Of(1955, 6)) == "At Maren and Olav’s place",
          $"1955 should name only adults Maren and Olav; got '{WhosePlaceLabels.LabelAt(labels, familyHome, Minnex.Photos.Sidecar.People.MonthNumber.Of(1955, 6))}'.");
      // 1985: Grandpa (60) + Grandma (57) + Dad (35) are all adults; me is not active -> "At Maren and family’s place"
      Require(WhosePlaceLabels.LabelAt(labels, familyHome, Minnex.Photos.Sidecar.People.MonthNumber.Of(1985, 6)) == "At Maren and family’s place",
          $"1985 should name the 3 active adults as Maren and family; got '{WhosePlaceLabels.LabelAt(labels, familyHome, Minnex.Photos.Sidecar.People.MonthNumber.Of(1985, 6))}'.");
      // 2005: me is active -> "At home"
      var resolved2005 = labels[familyHome].Resolve(Minnex.Photos.Sidecar.People.MonthNumber.Of(2005, 6));
      Require(resolved2005.Label == "At home" && resolved2005.Mine && resolved2005.Baseline,
          $"2005 should resolve to At home for me; got '{resolved2005.Label}' (mine={resolved2005.Mine}).");
      // 2011 minor-only fallback -> names Nora (only resident, age 16)
      Require(WhosePlaceLabels.LabelAt(labels, minorOnlyHome, Minnex.Photos.Sidecar.People.MonthNumber.Of(2011, 6)) == "At Nora’s place",
          "When only minors lived at a home in that month, fall back to naming all active residents.");
      // 1975 gap month (between 1970-06 and 1981-04): must NOT fall back to naming residents from other decades.
      var resolvedGap = labels[gapOnlyHome].Resolve(Minnex.Photos.Sidecar.People.MonthNumber.Of(1975, 6));
      Require(resolvedGap.Label == "At Strandveien 22" && !resolvedGap.Mine && !resolvedGap.Baseline,
          $"Gap month with no active stay must fall back to the place label rather than naming residents; got '{resolvedGap.Label}'.");
      // 1992 person_links child fallback when born is null -> names Erik only, not unagedChild
      Require(WhosePlaceLabels.LabelAt(labels, linkFallbackHome, Minnex.Photos.Sidecar.People.MonthNumber.Of(1992, 6)) == "At Erik’s place",
          $"When born is unset, child link excludes child from adult residents; got '{WhosePlaceLabels.LabelAt(labels, linkFallbackHome, Minnex.Photos.Sidecar.People.MonthNumber.Of(1992, 6))}'.");

      // PlaceDetailPart prioritizes me's active home ahead of overlapping otherAtSameSpot in 2005.
      using var stream = new MemoryStream();
      using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
      {
        new PlaceDetailPart().Write(writer, connection, p2005, CancellationToken.None);
      }

      var detail = System.Text.Json.Nodes.JsonNode.Parse(stream.ToArray())!.AsObject();
      var atPlaces = detail["atPlaces"]!.AsArray();
      Require(atPlaces.Count == 2 && atPlaces[0]!["id"]!.GetValue<string>() == familyHome && atPlaces[0]!["label"]!.GetValue<string>() == "At home",
          $"PlaceDetailPart must prioritize me's active home first in 2005; got {atPlaces.ToJsonString()} (other={otherAtSameSpot}).");

      // StoryLibraryContext.Load finds homes where me is a co-resident via home_stays.
      var storyCtx = Minnex.Photos.Sidecar.Stories.StoryLibraryContext.Load(connection);
      Require(storyCtx.Homes.Any(h => Math.Abs(h.Position.Latitude - Town.Lat) < 1e-6 && h.FromMonth == new DateOnly(2002, 1, 1) && h.ToMonth == new DateOnly(2016, 4, 1)),
          "StoryLibraryContext.Load must find homes where me is a resident via home_stays.");
    }
  }

  private static void InfersPlacesFromPhotosMinutesApart()
  {
    using var library = new PlacesTestLibrary();
    var gps = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
    var twelve = library.AddItem(Stamp(2021, 5, 17, 14, 12));
    var sixteen = library.AddItem(Stamp(2021, 5, 17, 13, 44));
    var given = library.AddItem(Stamp(2021, 5, 17, 14, 5));
    library.Run("setPlace", new { location = new { lat = Farmland.Lat, lon = Farmland.Lon } }, [given]);
    library.Name(gps, twelve, sixteen, given);
    var results = library.Infer(gps, twelve, sixteen, given);
    Require(results.Select(result => result.Result.OutputFields!["inferred_location"]).SequenceEqual(["none", "nearby", "none", "none"]), "A photo 12 minutes from a GPS photo is placed from it; 16 minutes is too far; own positions are not inferred.");
    Require(
        library.Scalar<string>("SELECT how || '|' || from_minnex_item_id || '|' || minutes_apart || '|' || place_id || '|' || context_only || '|' || (latitude = $lat AND longitude = $lon) FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", twelve), ("$lat", Town.Lat), ("$lon", Town.Lon))
            == $"nearby|{gps}|12|no:municipality:0301/local-area:03010101|0|1",
        "The inferred place names the GPS photo, the minutes and its place.");
    Require(library.Scalar<object>("SELECT latitude FROM minnex_items WHERE id = $id;", ("$id", twelve)) is null, "An inferred place is never written into GPS.");
    Require(library.Scalar<string>("SELECT place_source || '|' || own_position || '|' || place_id || '|' || derived_by FROM item_places WHERE minnex_item_id = $id;", ("$id", twelve)) == "nearby|0|no:municipality:0301/local-area:03010101|place_in_time", "The item's place follows its inferred place without a lookup.");
    Require(library.Rows("SELECT label, total FROM subtask_counts WHERE subtask_id = 'subtask_place_in_time' ORDER BY label;").SequenceEqual(["nearby|1", "none|3"]), "The sweep counts its sources.");
    Require(library.Changes.Published.Last().Cause == LibraryChangeCause.Sweep && library.Changes.Published.Last().MinnexItemIds.SequenceEqual([twelve]), "The sweep publishes the items it placed.");
  }

  private static void StandInAndFileTimesInferOnlyFromCopies()
  {
    using var library = new PlacesTestLibrary();
    var gps = library.AddItem(Stamp(2021, 5, 17, 16, 5), Town.Lat, Town.Lon);
    var standIn = library.AddItem("2021-05-17T16:00:00", precision: "date");
    var midnight = library.AddItem("2021-05-18T00:00:00", precision: "datetime");
    var nearMidnight = library.AddItem(Stamp(2021, 5, 17, 23, 55), Farmland.Lat, Farmland.Lon);
    var fileDate = library.AddItem(Stamp(2021, 5, 17, 16, 7), category: "filesystem");
    var copy = library.AddItem("2021-05-17T16:00:00", precision: "date");
    library.Sources.LookAlike(copy, nearMidnight, 0.96f);
    library.Name(gps, standIn, midnight, nearMidnight, fileDate, copy);
    var results = library.Infer(gps, standIn, midnight, nearMidnight, fileDate, copy);
    Require(results.Select(result => result.Result.OutputFields!["inferred_location"]).SequenceEqual(["none", "none", "none", "none", "none", "copy"]),
        $"A stand-in time, a midnight time and a file date give no time inference; a copy with GPS places even a stand-in time: {string.Join(", ", results.Select(result => result.Result.OutputFields!["inferred_location"]))}.");
    Require(library.Scalar<string>("SELECT from_minnex_item_id || '|' || place_id FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", copy)) == $"{nearMidnight}|no:municipality:3001/name:102", "The copy's GPS and place are used.");
  }

  private static void SavedImagesKeepTheirPlaceAsContextOnly()
  {
    using var library = new PlacesTestLibrary();
    var anna = library.Person("Anna");
    library.Run("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01" }, [anna]);
    var gps = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
    var screenshot = library.AddItem(Stamp(2021, 5, 17, 14, 3));
    var photo = library.AddItem(Stamp(2021, 5, 17, 14, 4));
    library.Sources.Types[screenshot] = "screenshot";
    library.Sources.Types[photo] = "photo";
    library.Name(gps, screenshot, photo);
    library.Infer(gps, screenshot, photo);
    Require(library.Scalar<long>("SELECT context_only FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", screenshot)) == 1
            && library.Scalar<long>("SELECT context_only FROM item_places WHERE minnex_item_id = $id;", ("$id", screenshot)) == 1,
        "A screenshot's inferred place is kept as context only.");
    Require(library.Rows("SELECT minnex_item_id, inferred FROM item_at_places ORDER BY minnex_item_id;").SequenceEqual([$"{gps}|0", $"{photo}|1"]), "A saved image is at nobody's place; a photo placed by inference is, marked inferred.");

    // A user place never takes an inferred item.
    var venue = library.Run("venues.add", new { name = "Kafé", kind = "cafe", location = new { lat = Town.Lat, lon = Town.Lon }, radius = 60 }, surface: "what_is_this_place").Created["userPlaceId"]!.GetValue<string>();
    library.Name(gps, photo);
    Require(library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", gps)) == venue
            && library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", photo)) == "no:municipality:0301/local-area:03010101",
        "A user place takes own positions only.");
  }

  private static void APhotoWithGpsArrivingLaterPlacesItsNeighbours()
  {
    using var library = new PlacesTestLibrary();
    var early = library.AddItem(Stamp(2021, 5, 17, 14, 10));
    var weather = new FetchWeatherStageExecutor(library.Weather, null, new LibraryStoryFacts());
    void Weather(string id) => PipelineEngineTestSupport.RunLaneBatch(weather, library.Path, "job_places", "subtask_fetch_weather", StoryStageContracts.FetchWeatherStageId, PlacesTestLibrary.WorkItems([id]), default);
    library.Name(early);
    library.Infer(early);
    Weather(early);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_inferred_places;") == 0, "Alone, the photo has no place.");
    Require(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", early)) == "no_location", "Without a place it has no weather.");
    Require(!library.Derivations.AnyPending, "A pass that placed no other photo asks for nothing.");
    var gps = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
    library.Name(gps);
    library.Changes.Clear();
    library.Infer(gps);
    Require(library.Scalar<string>("SELECT how || '|' || from_minnex_item_id FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", early)) == $"nearby|{gps}", "A pass over the GPS photo places its neighbour in time.");
    Require(library.Changes.Items.SequenceEqual([early]), "The neighbour is published.");

    // The neighbour is in no job that names its place or fetches its weather: the pass asks for both, and never for
    // placing it again, so placing the photos around a change does not go round in circles.
    var asked = library.Derivations.Take(_ => false);
    Require(asked.Count == 1 && asked[0].Derivation == EngineDerivationRequests.NeighbourPlaces && asked[0].MinnexItemIds.SequenceEqual([early]), "The neighbour placed again is asked for its place name, weather, day and trip.");
    Require(
        IntentDerivationRoutes.For(EngineDerivationRequests.NeighbourPlaces)!.StageIds.Select(stage => stage.Value).SequenceEqual(["name_places", "weather_from_cache", "fetch_weather", "summarize_days", "find_trips"]),
        "The neighbour's place name, weather, day and trip follow; its place is not worked out again.");
    Weather(early);
    Require(library.Scalar<string>("SELECT state || '|' || inferred_kind FROM item_weather WHERE minnex_item_id = $id;", ("$id", early)) == "off|nearby", "Its weather now follows the place the photo around it gave it.");

    // A copy with GPS places its copies the same way.
    var copy = library.AddItem("2019-01-01", precision: "date");
    var copyWithGps = library.AddItem(Stamp(2018, 1, 1, 9, 0), Farmland.Lat, Farmland.Lon);
    library.Sources.LookAlike(copy, copyWithGps, 0.97f);
    library.Name(copy);
    library.Infer(copy);
    Require(library.Scalar<string>("SELECT how || '|' || coalesce(place_id, '-') FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", copy)) == "copy|-", "A copy with GPS places its copy before its own place is named.");
    library.Name(copyWithGps);
    library.Infer(copyWithGps);
    Require(library.Scalar<string>("SELECT how || '|' || place_id FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", copy)) == "copy|no:municipality:3001/name:102"
            && library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", copy)) == "no:municipality:3001/name:102", "Once the GPS copy is named, its copy takes the name.");
  }

  private static void InfersFromVisitsAndRoutesAndHonoursNotHere()
  {
    using var library = new PlacesTestLibrary();
    var named = library.AddItem(Stamp(2020, 1, 1, 9, 0), Hillside.Lat, Hillside.Lon);
    var atVisit = library.AddItem(Stamp(2021, 5, 17, 14, 30));
    var roughVisit = library.AddItem(Stamp(2021, 5, 17, 16, 30));
    var onRoute = library.AddItem(Stamp(2021, 5, 17, 18, 30));
    var visitSpot = new GeoPoint(North(Hillside.Lat, Hillside.Lon, 100).Lat, Hillside.Lon);
    library.Sources.StayList.Add(new Stay(null, "visit_1", "Hytta", new DateTime(2021, 5, 17, 12, 0, 0), new DateTime(2021, 5, 17, 13, 0, 0), 120, visitSpot, 30));
    library.Sources.StayList.Add(new Stay(null, "visit_2", "Somewhere", new DateTime(2021, 5, 17, 14, 0, 0), new DateTime(2021, 5, 17, 15, 0, 0), 120, new GeoPoint(Farmland.Lat, Farmland.Lon), 800));
    library.Sources.Routes[onRoute] = ("workout_1", new GeoPoint(Farmland.Lat, Farmland.Lon));
    library.Name(named, atVisit, roughVisit, onRoute);
    library.Infer(named, atVisit, roughVisit, onRoute);
    Require(
        library.Scalar<string>("SELECT how || '|' || visit_id || '|' || visit_name || '|' || place_id FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", atVisit))
            == "visit|visit_1|Hytta|no:municipality:3001/local-area:30010204",
        "A precise visit places a photo at its UTC time and takes the name of the GPS photos in its cell.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", roughVisit)) == 0, "A visit rougher than 250 m places nothing.");
    Require(library.Scalar<string>("SELECT how || '|' || activity_id || '|' || coalesce(place_id, '-') FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", onRoute)) == "route|workout_1|-", "A route position places the photo and has no place name.");

    // "Not here" removes it for good; Put back brings it back.
    var notHere = library.Run("rejectInferredPlace", targets: [atVisit]);
    Require(library.Scalar<string>("SELECT rejected_source FROM item_place_rejections WHERE minnex_item_id = $id;", ("$id", atVisit)) == "visit", "The rejection records what it rejected.");
    library.Infer(atVisit);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", atVisit)) == 0
            && library.Scalar<long>("SELECT COUNT(*) FROM item_places WHERE minnex_item_id = $id;", ("$id", atVisit)) == 0,
        "Not here removes the inferred place and the place row.");
    library.Infer(atVisit, named);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", atVisit)) == 0, "Not here holds when inference runs again.");
    library.Run("undo", new { changeSetId = notHere.ChangeSetId });
    library.Infer(atVisit);
    Require(library.Scalar<string>("SELECT how FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", atVisit)) == "visit", "Put back restores the inferred place.");

    // A route position the user set is the item's own position: named, never inferred.
    library.Sources.Dragged[onRoute] = new GeoPoint(Town.Lat, Town.Lon);
    library.Infer(onRoute);
    library.Name(onRoute);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", onRoute)) == 0
            && library.Scalar<string>("SELECT place_source || '|' || own_position || '|' || place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", onRoute)) == "route|1|no:municipality:0301/local-area:03010101",
        "A dragged route position is named like the item's own position.");
  }

  private static void AMovedPhotoLeavesThePhotosItPlaced()
  {
    using var library = new PlacesTestLibrary();
    var gps = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
    var placed = library.AddItem(Stamp(2021, 5, 17, 14, 10));
    library.Name(gps, placed);
    library.Infer(gps, placed);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_inferred_places;") == 1, "The photo is placed.");
    library.Run("setCaptureTime", new { at = "2021-05-18T09:00:00" }, [gps]);
    library.Infer(gps);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_inferred_places;") == 0 && library.Scalar<long>("SELECT COUNT(*) FROM item_places WHERE minnex_item_id = $id;", ("$id", placed)) == 0, "A new time of the GPS photo takes the place from the photo it placed.");

    // A photo the moved one placed takes the next GPS photo of its own moment, however far the
    // moved photo went.
    var first = library.AddItem(Stamp(2021, 6, 1, 10, 0), Town.Lat, Town.Lon);
    var second = library.AddItem(Stamp(2021, 6, 1, 10, 24), Suburb.Lat, Suburb.Lon);
    var between = library.AddItem(Stamp(2021, 6, 1, 10, 10));
    library.Name(first, second, between);
    library.Infer(first, second, between);
    Require(library.Scalar<string>("SELECT from_minnex_item_id FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", between)) == first, "The nearest GPS photo in time places the photo.");
    library.Run("setCaptureTime", new { at = "2021-06-02T09:00:00" }, [first]);
    library.Infer(first);
    Require(
        library.Scalar<string>("SELECT how || '|' || from_minnex_item_id || '|' || minutes_apart FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", between)) == $"nearby|{second}|14",
        "When the GPS photo moves away, the photo it placed takes the other GPS photo of its moment.");
  }

  private static async Task PlaceFacetsFollowTheHierarchyAsync()
  {
    using var library = new PlacesTestLibrary();
    var anna = library.Person("Anna");
    var home = library.Run("homes.add", new { kind = "cabin", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01" }, [anna]).Created["homeId"]!.GetValue<string>();
    var oslo = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
    var farm = library.AddItem(Stamp(2021, 5, 17, 10, 0), Farmland.Lat, Farmland.Lon);
    var sea = library.AddItem(Stamp(2021, 5, 17, 12, 0), 66.0, 2.0);
    var inferred = library.AddItem(Stamp(2021, 5, 17, 14, 5));
    var nowhere = library.AddItem();
    var items = new[] { oslo, farm, sea, inferred, nowhere };
    library.Name(items);
    library.Infer(items);
    var index = new FacetIndex();
    Apply(library, index, items);
    string Parent(string node) => index.FindNode("place", node)?.ParentId ?? "-";
    Require(Parent("place:no:municipality:0301/local-area:03010101") == "place:admin1:NOR-TEST" && index.FindNode("place", "place:no:municipality:0301/local-area:03010101")!.Label == "Sentrum, Oslo", "A town's only place sits under the county with its whole name.");
    Require(Parent("place:no:municipality:3001/name:102") == "place:no:county:39" && Parent("place:no:county:39") == "place:country:NO" && Parent("place:admin1:NOR-TEST") == "place:country:NO", "Counties sit under their country.");
    Require(Parent("place:area:66.0,2.0") == PlaceFacetSources.UnnamedAreas, "Unnamed areas sit under Unnamed areas.");
    Require(index.LeavesOf(library.Ordinal(inferred), "place").SequenceEqual([PlaceFacetSources.NoPlaceYet]) && index.LeavesOf(library.Ordinal(nowhere), "place").SequenceEqual([PlaceFacetSources.NoPlaceYet]), "Items without a position of their own have no place yet.");

    // A second place in the town gives the town a row; both places move under it without the town part.
    var hill = library.AddItem(Stamp(2021, 5, 17, 15, 0), Hillside.Lat, Hillside.Lon);
    library.Name(hill);
    Apply(library, index, [hill]);
    Require(Parent("place:no:municipality:3001") == "place:no:county:39" && Parent("place:no:municipality:3001/name:102") == "place:no:municipality:3001"
            && index.FindNode("place", "place:no:municipality:3001/name:102")!.Label == "Nedre Gard", "A town with two places has its own row, and its places lose the town part.");
    Require(index.LeavesOf(library.Ordinal(farm), "place").SequenceEqual(["place:no:municipality:3001/name:102"]), "The first place keeps its items when it moves under the town.");

    // Whose place: groups per owner and kind, rows with their period, and somewhere else.
    Require(index.LeavesOf(library.Ordinal(oslo), "home").SequenceEqual([$"home:home:{home}"]) && index.LeavesOf(library.Ordinal(inferred), "home").SequenceEqual([$"home:home:{home}"]), "Items at the cabin, also through an inferred place, hold its row.");
    Require(index.LeavesOf(library.Ordinal(farm), "home").SequenceEqual([PlaceFacetSources.SomewhereElse]) && index.LeavesOf(library.Ordinal(nowhere), "home").Count == 0, "Located, dated items elsewhere are somewhere else; items without a position are in no row.");
    Require(index.FindNode("home", $"home:home:{home}") is { Label: "Address", Note: "2020–now" } node && node.ParentId == $"home:group:{home}" && index.FindNode("home", node.ParentId!)!.Label == "At Anna’s cabin", "The row names the record with its period under the group's label.");
    await Task.CompletedTask;
  }

  private static void Apply(PlacesTestLibrary library, FacetIndex index, IReadOnlyList<string> items)
  {
    var batch = new FacetIndexBatch();
    var sources = new IFacetSource[] { new PlaceFacetSource(), new HomeFacetSource() };
    foreach (var definition in sources.SelectMany(source => source.Dimensions))
    {
      batch.DefineDimension(definition);
    }

    var facetItems = items.Select(id => new FacetItem(id, library.Ordinal(id))).ToArray();
    foreach (var item in facetItems)
    {
      batch.AddItem(item.Ordinal);
    }

    using var connection = library.Open();
    foreach (var source in sources)
    {
      source.Fill(batch, connection, facetItems, CancellationToken.None);
    }

    index.Apply(batch);
  }

  private static void DetailPartSaysWhereAndHow()
  {
    using var library = new PlacesTestLibrary();
    var anna = library.Person("Anna");
    library.Run("homes.add", new { kind = "home", location = new { lat = Town.Lat, lon = Town.Lon }, from = "2020-01" }, [anna]);
    var gps = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
    var inferred = library.AddItem(Stamp(2021, 5, 17, 14, 12));
    var notNamed = library.AddItem(Stamp(2021, 5, 17, 18, 0), Farmland.Lat, Farmland.Lon);
    var nowhere = library.AddItem();
    library.Name(gps, inferred);
    library.Infer(gps, inferred);
    JsonElement Part(string id)
    {
      using var connection = library.Open();
      using var stream = new MemoryStream();
      using (var writer = new Utf8JsonWriter(stream))
      {
        new PlaceDetailPart().Write(writer, connection, id, CancellationToken.None);
      }

      return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
    }

    var own = Part(gps);
    Require(own.GetProperty("state").GetString() == "placed" && own.GetProperty("source").GetString() == "gps" && own.GetProperty("address").GetString() == "Storgata 5"
            && own.GetProperty("place").GetProperty("name").GetString() == "Sentrum, Oslo" && own.GetProperty("place").GetProperty("county").GetString() == "Testregion"
            && own.GetProperty("placeHow").GetString() == "local area"
            && own.GetProperty("atPlaces")[0].GetProperty("label").GetString() == "At Anna’s place" && own.GetProperty("provenance").GetProperty("stage").GetString() == "name_places",
        $"The place part holds the address, the hierarchy, placeHow, whose place and the provenance: {own}.");
    var near = Part(inferred);
    Require(near.GetProperty("source").GetString() == "nearby" && !near.GetProperty("ownPosition").GetBoolean()
            && near.GetProperty("inferred").GetProperty("minutesApart").GetInt32() == 12 && near.GetProperty("inferred").GetProperty("fromMinnexItemId").GetString() == gps
            && near.GetProperty("atPlaces")[0].GetProperty("inferred").GetBoolean(),
        $"An inferred place says how and how many minutes apart: {near}.");
    var waiting = Part(notNamed);
    Require(waiting.GetProperty("state").GetString() == "not_named_yet" && Math.Abs(waiting.GetProperty("position").GetProperty("lat").GetDouble() - Farmland.Lat) < 1e-9, "A position naming has not reached shows its coordinates.");
    Require(Part(nowhere).GetProperty("state").GetString() == "no_location", "An item without a position says so.");
  }

  private static void MapIndexFollowsThePlaceStages()
  {
    using var library = new PlacesTestLibrary();
    var map = new MapPointIndex(library.Path);
    var sink = new PlaceChangeSink(map, () => library.Changes);
    var naming = new NamePlacesStageExecutor(library.Path, library.Geodata, () => library.Sources, () => sink);
    var items = Enumerable.Range(0, 30).Select(minute => library.AddItem(Stamp(2021, 5, 17, 14, minute), North(Town.Lat, Town.Lon, minute).Lat, Town.Lon)).ToArray();
    PipelineEngineTestSupport.RunLaneBatch(naming, library.Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, PlacesTestLibrary.WorkItems(items), default);
    var built = map.Current();
    Require(built.Count == 30, "The index is built from the place rows.");

    // A few changes patch the index instead of building it again.
    var second = library.AddItem(Stamp(2021, 5, 17, 15, 0), Farmland.Lat, Farmland.Lon);
    PipelineEngineTestSupport.RunLaneBatch(naming, library.Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, PlacesTestLibrary.WorkItems([second]), default);
    var patched = map.Current();
    Require(patched != built && patched.Count == 31 && patched.Ordinals.ToArray().Contains(library.Ordinal(second)) && patched.PlaceTable.Any(place => place.Id == "no:municipality:3001/name:102"), "A named item joins the index with its place through the change the stage published.");
    library.Execute("UPDATE minnex_items SET latitude = NULL, longitude = NULL WHERE id = $id;", ("$id", items[0]));
    PipelineEngineTestSupport.RunLaneBatch(naming, library.Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, PlacesTestLibrary.WorkItems([items[0]]), default);
    var removed = map.Current();
    Require(removed.Count == 30 && !removed.Ordinals.ToArray().Contains(library.Ordinal(items[0])) && library.Changes.Items.Contains(items[0]), "An item that lost its position leaves the index, and the change reaches the library's sink.");
    var keys = removed.Keys.ToArray();
    Require(keys.Zip(keys.Skip(1)).All(pair => pair.First <= pair.Second), "A patched index stays in curve order.");

    // Every change is taken in, however many builds ended before it.
    for (var round = 1; round <= 10; round++)
    {
      library.Execute("UPDATE minnex_items SET latitude = NULL, longitude = NULL WHERE id = $id;", ("$id", items[round]));
      PipelineEngineTestSupport.RunLaneBatch(naming, library.Path, "job_places", "subtask_name_places", PipelineReferenceStages.NamePlacesStageId, PlacesTestLibrary.WorkItems([items[round]]), default);
      var after = map.Current();
      Require(after.Count == 30 - round && !after.Ordinals.ToArray().Contains(library.Ordinal(items[round])), $"Change {round} is taken in after the builds before it ended.");
    }
  }

  /// <summary>
  /// A persistent NamePlacesStageExecutor lane picks up the current geodata generation on each batch rather than
  /// pinning a stale PlaceNamingCache from OpenLane: reloading geodata and disposing retired PMTiles handles mid-import
  /// must not throw ObjectDisposedException on subsequent batches.
  /// </summary>
  private static void NamePlacesOpenLaneSurvivesGeodataReloadAndRetiredHandleDisposal()
  {
    var secondRoot = GeodataTests.WriteFixtureWorld();
    try
    {
      using var library = new PlacesTestLibrary();
      var first = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
      var second = library.AddItem(Stamp(2021, 5, 17, 15, 0), Farmland.Lat, Farmland.Lon);

      var context = new StageLaneContext(
          library.Path,
          "job_places",
          "subtask_name_places",
          PipelineReferenceStages.NamePlacesStageId,
          PipelineExecutionClass.StreamingItemWorker,
          JsonDocument.Parse("{}").RootElement,
          0,
          (_, _) => { });
      using var lane = library.NamePlaces.OpenLane(context);

      static IReadOnlyList<StageItemResult> RunOnOpenLane(PlacesTestLibrary lib, IStageLane openLane, params string[] ids)
      {
        var commit = openLane.ExecuteBatch(PlacesTestLibrary.WorkItems(ids), CancellationToken.None);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = lib.Path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var results = commit(command);
        transaction.Commit();
        foreach (var result in results)
        {
          result.AfterCommit?.Invoke();
        }

        return results;
      }

      var batch1 = RunOnOpenLane(library, lane, first);
      Require(batch1.Single().Result.Success, "First batch on persistent lane succeeds before geodata reload.");

      // Reload geodata from a second folder (simulating a newly finished map pack download) and dispose retired handles.
      var reloaded = library.Geodata.Refresh(TestGeodata.AllIn(secondRoot));
      Require(reloaded, "Refreshing geodata with new folders must advance generation.");
      library.Geodata.FlushRetired();

      var batch2 = RunOnOpenLane(library, lane, second);
      Require(batch2.Single().Result.Success, "Second batch on the same already-open lane succeeds after retired geodata handles are disposed.");
      var namedPlace = library.Scalar<string>("SELECT place_id FROM item_places WHERE minnex_item_id = $id;", ("$id", second));
      Require(namedPlace == "no:municipality:3001/name:102", $"Second batch names its place using the reloaded geodata; got '{namedPlace}'.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(secondRoot);
    }
  }

  private static void MapClusters()
  {
    MapClustersNameAreas();
    MapClustersNameTheCountyWhenTheCountryHasOtherCircles();
    MapClustersMatchAReferenceAndHoldStillWhilePanning();
    MapBoxesHoldThePhotosPlacedInThem();
  }

  private static void MapBoxesHoldThePhotosPlacedInThem()
  {
    var snapshot = Snapshot(new (int, double, double, bool, string?)[]
    {
      (1, 59.91, 10.75, false, null),
      (2, 60.39, 5.32, false, null),
      (3, 59.92, 10.76, true, null),
      (4, -17.7, 178.0, false, null),
      (5, -17.8, -179.5, false, null),
    });
    Require(snapshot.OrdinalsIn(59, 10, 60, 11, inferred: false).SequenceEqual(new[] { 1 }), "A map box holds the photos with a position of their own inside it.");
    Require(snapshot.OrdinalsIn(59, 10, 60, 11, inferred: true).Order().SequenceEqual(new[] { 1, 3 }), "With the photos placed from the photos around them, it holds those too.");
    Require(snapshot.OrdinalsIn(-20, 170, -10, -170, inferred: false).Order().SequenceEqual(new[] { 4, 5 }), "A box across the date line holds both sides of it.");
    Require(snapshot.OrdinalsIn(0, 0, 1, 1, inferred: true).Length == 0, "An empty box holds nothing.");
  }

  private static MapPointIndex.Snapshot Snapshot(IReadOnlyList<(int Ordinal, double Lat, double Lon, bool Inferred, string? Place)> points, IReadOnlyList<MapPlace>? places = null) =>
      MapPointIndex.Snapshot.From(points, places ?? []);

  private static void MapClustersNameAreas()
  {
    var places = new[]
    {
      new MapPlace("p:vika", "Vika", "Oslo", "Norway", "t:oslo"),
      new MapPlace("p:sentrum", "Sentrum", "Oslo", "Norway", "t:oslo"),
      new MapPlace("p:bergen", "Bryggen", null, "Norway", null),
      new MapPlace("p:stockholm", "Stockholm", null, "Sweden", null),
      new MapPlace("p:area", "Near 66.0, 2.0", null, PlaceNamer.UnnamedCountry, null),
    };
    var points = new List<(int, double, double, bool, string?)>();
    var ordinal = 0;
    void Add(int count, double lat, double lon, string? place, bool inferred = false)
    {
      for (var i = 0; i < count; i++)
      {
        points.Add((ordinal++, lat + (i * 1e-5), lon, inferred, place));
      }
    }

    Add(9, 59.91, 10.73, "p:vika");
    Add(1, 59.91, 10.74, "p:sentrum");
    var snapshot = Snapshot(points, places);
    var all = Enumerable.Range(0, points.Count).ToArray();
    var clusters = MapClusterer.Cluster(snapshot, all, -85, -180, 85, 180, 3, 38, 1);
    Require(clusters.Own.Count == 1 && clusters.Own[0].Count == 10 && clusters.Own[0].Name == "Vika" && clusters.Own[0].PlaceId == "p:vika", "A place with 80% of the photos names the cluster.");

    Add(10, 59.91, 10.75, "p:sentrum");
    snapshot = Snapshot(points, places);
    all = Enumerable.Range(0, points.Count).ToArray();
    var townCluster = MapClusterer.Cluster(snapshot, all, -85, -180, 85, 180, 3, 38, 1);
    Require(townCluster.Own.Count == 1 && townCluster.Own[0].Name == "Oslo", $"Else a town with 80% names it: {string.Join(", ", townCluster.Own.Select(c => $"{c.Name} {c.Count}"))}.");

    Add(10, 60.39, 5.32, "p:bergen");
    Add(10, 59.33, 18.06, "p:stockholm");
    snapshot = Snapshot(points, places);
    all = Enumerable.Range(0, points.Count).ToArray();
    Require(MapClusterer.Cluster(snapshot, all, -85, -180, 85, 180, 0, 200, 1).Own.Single().Name == "Norway and Sweden", "Two countries are both named.");
    Add(80, 66.0, 2.0, "p:area");
    snapshot = Snapshot(points, places);
    all = Enumerable.Range(0, points.Count).ToArray();
    Require(MapClusterer.Cluster(snapshot, all, -85, -180, 85, 180, 0, 400, 1).Own.Single().Name == string.Empty, "A cluster mostly in unnamed areas has no name.");

    Add(5, 61.0, 9.0, null, inferred: true);
    snapshot = Snapshot(points, places);
    all = Enumerable.Range(0, points.Count).ToArray();
    var withInferred = MapClusterer.Cluster(snapshot, all, -85, -180, 85, 180, 4, 38, 3);
    Require(withInferred.Inferred.Sum(cluster => cluster.Count) == 5 && withInferred.Own.Sum(cluster => cluster.Count) == points.Count - 5 && withInferred.InferredLocated == 5, "Inferred places come as their own set.");
    var view = all.Where(o => o % 2 == 0).ToArray();
    var halved = MapClusterer.Cluster(snapshot, view, -85, -180, 85, 180, 4, 38, 3);
    Require(halved.Own.Sum(cluster => cluster.Count) + halved.Inferred.Sum(cluster => cluster.Count) == view.Length, "Only the view's items are clustered.");
    Require(halved.Own.All(cluster => cluster.Representatives.All(pick => pick % 2 == 0)) && halved.Own.First().Representatives.Count == 3, "Representatives come from the view.");
  }

  /// <summary>
  /// A circle that would take its country's name takes its county's when another circle in view lies in the same
  /// country, and keeps the country's name when it is the only one there.
  /// </summary>
  private static void MapClustersNameTheCountyWhenTheCountryHasOtherCircles()
  {
    var places = new[]
    {
      new MapPlace("p:ostfjord", "Østfjord", "Østfjord", "Norway", "t:ostfjord", "Vestland"),
      new MapPlace("p:fjell", "Fjellstue", null, "Norway", null, "Innlandet"),
      new MapPlace("p:dal", "Dalen", null, "Norway", null, "Innlandet"),
    };
    var points = new List<(int, double, double, bool, string?)>();
    var ordinal = 0;
    void Add(int count, double lat, double lon, string place)
    {
      for (var i = 0; i < count; i++)
      {
        points.Add((ordinal++, lat + (i * 1e-4), lon, false, place));
      }
    }

    Add(6, 61.4, 9.9, "p:fjell");
    Add(4, 61.5, 10.1, "p:dal");
    var alone = MapClusterer.Cluster(Snapshot(points, places), Enumerable.Range(0, points.Count).ToArray(), -85, -180, 85, 180, 5, 38, 1);
    Require(alone.Own.Count == 1 && alone.Own[0].Name == "Norway", $"The only circle in a country takes the country's name: {string.Join(", ", alone.Own.Select(c => c.Name))}.");

    Add(10, 61.2, 7.1, "p:ostfjord");
    var both = MapClusterer.Cluster(Snapshot(points, places), Enumerable.Range(0, points.Count).ToArray(), -85, -180, 85, 180, 5, 38, 1);
    var names = both.Own.Select(c => c.Name).Order(StringComparer.Ordinal).ToArray();
    Require(names.SequenceEqual(new[] { "Innlandet", "Østfjord" }), $"With another circle in the country, it takes its county's name: {string.Join(", ", names)}.");
    Require(both.Own.All(c => c.Country == "Norway"), "Both still say their country.");
  }

  /// <summary>
  /// The clusters inside any view are exactly those of clustering the whole world, computed by a
  /// straightforward reference, and a pan keeps the clusters the two views share.
  /// </summary>
  private static void MapClustersMatchAReferenceAndHoldStillWhilePanning()
  {
    var random = new Random(17);
    var points = new List<(int, double, double, bool, string?)>();
    for (var town = 0; town < 40; town++)
    {
      var lat = 58 + (random.NextDouble() * 6);
      var lon = 5 + (random.NextDouble() * 12);
      var count = 1 + random.Next(300);
      for (var i = 0; i < count; i++)
      {
        points.Add((points.Count, lat + (random.NextDouble() - 0.5) * 0.2, lon + (random.NextDouble() - 0.5) * 0.4, false, null));
      }
    }

    var snapshot = Snapshot(points);
    var all = Enumerable.Range(0, points.Count).ToArray();
    foreach (var zoom in new[] { 4.0, 6.0, 7.5, 9.0 })
    {
      var reference = ReferenceClusters(points, zoom, 38);
      var world = MapClusterer.Cluster(snapshot, all, -85, -180, 85, 180, zoom, 38, 0);
      Require(Same(world.Own, reference), $"At zoom {zoom}, the world view equals the reference ({world.Own.Count} and {reference.Count} clusters).");
      for (var pan = 0; pan < 6; pan++)
      {
        var south = 58 + (random.NextDouble() * 4);
        var west = 5 + (random.NextDouble() * 8);
        var view = MapClusterer.Cluster(snapshot, all, south, west, south + 2, west + 4, zoom, 38, 0);
        var expected = reference.Where(cluster => cluster.Latitude >= south && cluster.Latitude <= south + 2 && cluster.Longitude >= west && cluster.Longitude <= west + 4).ToArray();
        Require(Same(view.Own, expected), $"A view at zoom {zoom} holds the same clusters as the whole world there ({view.Own.Count} and {expected.Length}).");
      }
    }
  }

  private static bool Same(IReadOnlyList<MapCluster> actual, IReadOnlyList<MapCluster> expected)
  {
    static string Key(MapCluster cluster) => $"{cluster.Count}@{cluster.Latitude:F5},{cluster.Longitude:F5}";
    return actual.Select(Key).Order(StringComparer.Ordinal).SequenceEqual(expected.Select(Key).Order(StringComparer.Ordinal));
  }

  /// <summary>
  /// The clustering rule written plainly over every point of the world: cells as wide as the radius
  /// on the Z-order grid, densest cells first (ties in curve order), seeds at the free point nearest
  /// to the centre of a cell's free points, the points within the radius in the 3 × 3 cells, then
  /// merges of centres within 0.85 of the radius, biggest first, until none are left.
  /// </summary>
  private static List<MapCluster> ReferenceClusters(IReadOnlyList<(int Ordinal, double Lat, double Lon, bool Inferred, string? Place)> points, double zoom, double radiusPx)
  {
    var step = Math.Round(zoom * 2) / 2;
    var radius = radiusPx / (256 * Math.Pow(2, step)) * 4_294_967_296.0;
    var level = (int)Math.Floor(Math.Log2(4_294_967_296.0 / radius));
    var cellSize = Math.Pow(2, 32 - level);
    var fixedPoints = points.Select(point => (X: (double)WebMercator.X(point.Lon), Y: (double)WebMercator.Y(point.Lat))).ToArray();
    long CellX(double x) => (long)Math.Floor(x / cellSize);
    long CellY(double y) => (long)Math.Floor(y / cellSize);
    var cells = Enumerable.Range(0, fixedPoints.Length)
        .GroupBy(index => (CellX(fixedPoints[index].X), CellY(fixedPoints[index].Y)))
        .ToDictionary(group => group.Key, group => group.OrderBy(index => WebMercator.Interleave((uint)fixedPoints[index].X, (uint)fixedPoints[index].Y)).ToList());
    ulong CurveKey((long X, long Y) cell) => WebMercator.Interleave((uint)cell.X, (uint)cell.Y);
    var order = cells.Keys.OrderByDescending(cell => cells[cell].Count).ThenBy(CurveKey).ToArray();
    var used = new bool[fixedPoints.Length];
    var clusters = new List<(double SumX, double SumY, int Count, List<int> Members)>();
    foreach (var cell in order)
    {
      while (cells[cell].Any(index => !used[index]))
      {
        var free = cells[cell].Where(index => !used[index]).ToArray();
        var cx = free.Average(index => fixedPoints[index].X);
        var cy = free.Average(index => fixedPoints[index].Y);
        var seed = free.OrderBy(index => Math.Pow(fixedPoints[index].X - cx, 2) + Math.Pow(fixedPoints[index].Y - cy, 2)).ThenBy(index => Array.IndexOf(free, index)).First();
        var members = new List<int>();
        for (var dy = -1; dy <= 1; dy++)
        {
          for (var dx = -1; dx <= 1; dx++)
          {
            if (!cells.TryGetValue((cell.Item1 + dx, cell.Item2 + dy), out var list))
            {
              continue;
            }

            foreach (var index in list)
            {
              if (!used[index] && (index == seed || Math.Pow(fixedPoints[index].X - fixedPoints[seed].X, 2) + Math.Pow(fixedPoints[index].Y - fixedPoints[seed].Y, 2) <= radius * radius))
              {
                used[index] = true;
                members.Add(index);
              }
            }
          }
        }

        clusters.Add((members.Sum(index => fixedPoints[index].X), members.Sum(index => fixedPoints[index].Y), members.Count, members));
      }
    }

    var alive = clusters.Select((cluster, id) => (Id: id, cluster.SumX, cluster.SumY, cluster.Count)).ToList();
    for (var merged = true; merged;)
    {
      merged = false;
      var start = alive.ToDictionary(c => c.Id, c => (X: c.SumX / c.Count, Y: c.SumY / c.Count));
      var touched = new HashSet<int>();
      foreach (var id in alive.OrderByDescending(c => c.Count).ThenBy(c => c.Id).Select(c => c.Id).ToArray())
      {
        if (touched.Contains(id))
        {
          continue;
        }

        var near = alive.Where(c => c.Id != id && !touched.Contains(c.Id)
            && Math.Pow(start[c.Id].X - start[id].X, 2) + Math.Pow(start[c.Id].Y - start[id].Y, 2) <= Math.Pow(radius * MapClusterer.MergeShare, 2)).OrderBy(c => c.Id).ToArray();
        if (near.Length == 0)
        {
          continue;
        }

        var index = alive.FindIndex(c => c.Id == id);
        var (_, sumX, sumY, count) = alive[index];
        foreach (var other in near)
        {
          sumX += other.SumX;
          sumY += other.SumY;
          count += other.Count;
          touched.Add(other.Id);
        }

        touched.Add(id);
        alive[index] = (id, sumX, sumY, count);
        alive.RemoveAll(c => near.Any(n => n.Id == c.Id));
        merged = true;
      }
    }

    return alive.Select(cluster => new MapCluster(cluster.Count, WebMercator.Latitude(cluster.SumY / cluster.Count), WebMercator.Longitude(cluster.SumX / cluster.Count), 0, 0, 0, 0, string.Empty, null, null, [])).ToList();
  }

  private static async Task PlaceRoutesAsync()
  {
    using var library = new PlacesTestLibrary();
    var a = library.AddItem(Stamp(2021, 5, 17, 14, 0), Town.Lat, Town.Lon);
    var b = library.AddItem(Stamp(2021, 5, 17, 15, 0), Farmland.Lat, Farmland.Lon);
    var c = library.AddItem(Stamp(2021, 5, 17, 16, 0), Hillside.Lat, Hillside.Lon);
    var hidden = library.AddItem(Stamp(2021, 5, 17, 17, 0), Hillside.Lat, Hillside.Lon);
    library.Name(a, b, c, hidden);
    library.Run("venues.add", new { name = "Storgata kafé", kind = "cafe", location = new { lat = Town.Lat, lon = Town.Lon }, town = "Oslo" }, surface: "what_is_this_place");

    var map = new MapPointIndex(library.Path);
    var visible = new[] { a, b, c }.Select(library.Ordinal).ToArray();
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton<ILibraryResultSource>(new FixedResults(visible));
    await using var app = builder.Build();
    app.MapGeodataEndpoints(library.Geodata, library.Path);
    app.MapPlaceEndpoints(library.Path, map);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    async Task<(System.Net.HttpStatusCode Status, JsonElement Body)> Post(string path, object body)
    {
      var response = await client.PostAsync(path, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
      using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
      return (response.StatusCode, document.RootElement.Clone());
    }

    var (status, clusters) = await Post("/api/app/map/clusters", new { query = new { }, bbox = new { south = 59.0, west = 9.0, north = 61.0, east = 11.0 }, zoom = 12, radiusPx = 38, representatives = 2 });
    Require(status == System.Net.HttpStatusCode.OK && clusters.GetProperty("clusters").GetArrayLength() == 3 && clusters.GetProperty("located").GetInt32() == 3, $"The view's three photos are three clusters at street zoom, and the hidden one is not drawn: {clusters}.");
    var single = clusters.GetProperty("clusters").EnumerateArray().First(cluster => cluster.GetProperty("minnexItemId").GetString() == a);
    Require(single.GetProperty("name").GetString() == "Sentrum" && single.GetProperty("representatives")[0].GetString() == a, "A cluster of one names its photo and its place.");
    var (world, worldBody) = await Post("/api/app/map/clusters", new { bbox = new { south = -85, west = -180, north = 85, east = 180 }, zoom = 2 });
    Require(world == System.Net.HttpStatusCode.OK && worldBody.GetProperty("clusters").GetArrayLength() == 1 && worldBody.GetProperty("clusters")[0].GetProperty("name").GetString() == "Norway", "At world zoom the photos are one cluster named by their country.");
    var (bad, badBody) = await Post("/api/app/map/clusters", new { bbox = new { south = 10, west = 0, north = 5, east = 1 }, zoom = 3 });
    Require(bad == System.Net.HttpStatusCode.BadRequest && badBody.GetProperty("error").GetProperty("details").GetProperty("field").GetString() == "bbox", "An inverted box is refused on its field.");

    // A trip's day cards are named in one request: each day by the most photographed named group of its own photos.
    library.Execute("""
        INSERT INTO trip_items (minnex_item_id, trip_id) VALUES ($a, 'trip_x'), ($b, 'trip_x'), ($c, 'trip_x'), ($hidden, 'trip_x');
        INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ($a, '2021-05-17', 0, 1, 0), ($b, '2021-05-18', 0, 1, 0), ($c, '2021-05-18', 0, 1, 0), ($hidden, '2021-05-19', 0, 1, 0);
        """, ("$a", a), ("$b", b), ("$c", c), ("$hidden", hidden));
    string Expected(params string[] ids)
    {
      var named = MapClusterer.Cluster(map.Current(), ids.Select(library.Ordinal).ToArray(), -85, -180, 85, 180, 8, 60, 0).Own
          .Where(cluster => cluster.Name.Length > 0 && !cluster.Name.StartsWith("Photo area near", StringComparison.Ordinal)).OrderByDescending(cluster => cluster.Count).FirstOrDefault();
      return named is null ? string.Empty : named.Name.Split(',')[0].Trim();
    }

    var (dayStatus, dayPlaces) = await Post("/api/app/map/day-places", new { tripId = "trip_x", dates = new[] { "2021-05-17", "2021-05-18", "2021-05-19" } });
    var lines = dayPlaces.GetProperty("places");
    Require(dayStatus == System.Net.HttpStatusCode.OK && lines.GetProperty("2021-05-17").GetString() is { Length: > 0 } first && first == Expected(a)
            && lines.GetProperty("2021-05-18").GetString() == Expected(b, c) && lines.GetProperty("2021-05-19").GetString() == string.Empty && !lines.TryGetProperty("2021-05-20", out _),
        $"Each day asked for is named from its own photos, a day of hidden photos only has no name: {dayPlaces}.");
    Require(lines.GetProperty("2021-05-17").GetString() == "Sentrum" && lines.GetProperty("2021-05-18").GetString() == "Fjellkommune",
        $"A day of one photo is named by its place, and a day of photos in two places by the municipality around both: {dayPlaces}.");
    var (noTrip, _) = await Post("/api/app/map/day-places", new { dates = new[] { "2021-05-17" } });
    Require(noTrip == System.Net.HttpStatusCode.BadRequest, "The day places need the trip.");

    var (photosStatus, photos) = await Post("/api/app/places/photos", new { placeId = "no:municipality:3001" });
    Require(photosStatus == System.Net.HttpStatusCode.OK && photos.GetProperty("total").GetInt32() == 2 && photos.GetProperty("name").GetString() == "Fjellkommune"
            && photos.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("minnexItemId").GetString()).SequenceEqual([b, c]), $"A town's photos are those of its places, in time order, without the hidden one: {photos}.");

    var search = JsonDocument.Parse(await client.GetStringAsync("/api/app/geodata/search?q=storgata")).RootElement;
    Require(search.GetProperty("userPlaces")[0].GetProperty("name").GetString() == "Storgata kafé" && search.GetProperty("results").GetArrayLength() > 0, "Search lists the user's places before the register's addresses.");
    Require((await client.GetAsync("/api/app/map/clusters")).StatusCode == System.Net.HttpStatusCode.MethodNotAllowed, "The map query is a POST.");
    await app.StopAsync();
  }

  private sealed class FixedResults(IReadOnlyList<int> ordinals) : ILibraryResultSource
  {
    public Task<IReadOnlyList<int>> ResultOrdinalsAsync(JsonElement query, CancellationToken cancellationToken) => Task.FromResult(ordinals);

    public FacetIndex? Facets => null;
  }
}
